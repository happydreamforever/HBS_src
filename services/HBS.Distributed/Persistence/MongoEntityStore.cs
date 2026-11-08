using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using HBS.Distributed.Contracts;
using MongoDB.Bson;
using MongoDB.Bson.IO;
using MongoDB.Driver;

namespace HBS.Distributed.Persistence;

/// <summary>
/// Transactional entity store. Ownership, fencing and revision live in the same
/// document as state. Redis leases/routing are deliberately not write authority.
/// Transition callbacks must be pure: the Mongo driver can invoke them again.
/// </summary>
public sealed class MongoEntityStore
{
    private const string RuntimeKind = "HBS.Distributed.v1";
    private static readonly JsonWriterSettings StoredJson = new() { OutputMode = JsonOutputMode.RelaxedExtendedJson };
    private readonly MongoClient client;
    private readonly IMongoDatabase database;
    private readonly IMongoCollection<BsonDocument> entities;
    private readonly IMongoCollection<BsonDocument> receipts;
    private readonly IMongoCollection<BsonDocument> outbox;
    private readonly string service;
    private readonly string ownerId;
    private readonly long leaseMs;
    private static readonly TransactionOptions TransactionSettings = new(
        readConcern: ReadConcern.Snapshot, readPreference: ReadPreference.Primary,
        writeConcern: WriteConcern.WMajority);

    public MongoEntityStore(string uri, string databaseName, string service, string ownerId, TimeSpan? leaseDuration = null)
    {
        if (string.IsNullOrWhiteSpace(databaseName)) throw new ArgumentException("Database is required", nameof(databaseName));
        if (string.IsNullOrWhiteSpace(ownerId)) throw new ArgumentException("A unique process incarnation ID is required", nameof(ownerId));
        if (!System.Text.RegularExpressions.Regex.IsMatch(service, "^[a-z][a-z0-9_-]{0,31}$"))
            throw new ArgumentException("Invalid service name", nameof(service));
        leaseMs = (long)(leaseDuration ?? TimeSpan.FromSeconds(30)).TotalMilliseconds;
        if (leaseMs < 100 || leaseMs > 300000) throw new ArgumentOutOfRangeException(nameof(leaseDuration));
        var settings = MongoClientSettings.FromConnectionString(uri);
        settings.ReadPreference = ReadPreference.Primary;
        settings.WriteConcern = WriteConcern.WMajority;
        client = new MongoClient(settings);
        database = client.GetDatabase(databaseName);
        this.service = service;
        this.ownerId = ownerId;
        entities = database.GetCollection<BsonDocument>(service + "_entities");
        receipts = database.GetCollection<BsonDocument>(service + "_receipts");
        outbox = database.GetCollection<BsonDocument>(service + "_outbox");
    }

    public async Task InitializeAsync(CancellationToken cancellation = default)
    {
        BsonDocument hello = await database.RunCommandAsync<BsonDocument>(new BsonDocument("hello", 1), cancellationToken: cancellation);
        bool transactions = hello.Contains("logicalSessionTimeoutMinutes") &&
            (hello.Contains("setName") || hello.GetValue("msg", "").AsString == "isdbgrid");
        if (!transactions) throw new InvalidOperationException("Distributed services require a MongoDB replica set or mongos with transactions.");
        var collections = await (await database.ListCollectionNamesAsync(cancellationToken: cancellation)).ToListAsync(cancellation);
        if (collections.Any(name => name is "Players" or "Users" or "GameState" or "Clans"))
            throw new InvalidOperationException("Refusing a legacy HBS database. Use a separate distributed database and an explicit offline migration.");
        var metadata = database.GetCollection<BsonDocument>("distributed_metadata");
        try
        {
            await metadata.UpdateOneAsync(new BsonDocument("_id", "runtime"),
                Builders<BsonDocument>.Update.SetOnInsert("Kind", RuntimeKind), new UpdateOptions { IsUpsert = true }, cancellation);
        }
        catch (MongoWriteException error) when (error.WriteError.Category == ServerErrorCategory.DuplicateKey) { }

        var marker = await metadata.Find(new BsonDocument("_id", "runtime")).FirstOrDefaultAsync(cancellation);
        if (marker?.GetValue("Kind", "").AsString != RuntimeKind)
            throw new InvalidOperationException("Database belongs to another runtime.");
        await outbox.Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(
            Builders<BsonDocument>.IndexKeys.Ascending("PublishedAtUtc").Ascending("CreatedAtUtc").Ascending("_id")), cancellationToken: cancellation);
        await receipts.Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(
            Builders<BsonDocument>.IndexKeys.Ascending("EntityId").Ascending("OperationId").Ascending("ActorPlayerId").Ascending("SourceService")), cancellationToken: cancellation);
    }

    public async Task<CommandResult> ExecuteAsync(CommandEnvelope command,
        Func<JsonObject, CommandEnvelope, Transition> handler, CancellationToken cancellation = default)
    {
        ValidateCommand(command);
        string fingerprint = Fingerprint(command);
        string receiptId = ReceiptKey(command);
        BsonDocument? completed = await receipts.Find(new BsonDocument("_id", receiptId)).FirstOrDefaultAsync(cancellation);
        if (completed != null) return ReadReceipt(completed, fingerprint);
        if (command.Deadline is { } deadline && deadline <= DateTimeOffset.UtcNow)
            return CommandResult.Reject("deadline_expired");
        EntitySnapshot lease = await AcquireAsync(command.EntityId, cancellation);
        using var session = await client.StartSessionAsync(cancellationToken: cancellation);
        try
        {
        return await session.WithTransactionAsync(async (transaction, token) =>
        {
            var prior = await receipts.Find(transaction, new BsonDocument("_id", receiptId)).FirstOrDefaultAsync(token);
            if (prior != null) return ReadReceipt(prior, fingerprint);
            var current = await entities.Find(transaction, new BsonDocument("_id", command.EntityId)).FirstOrDefaultAsync(token)
                ?? throw new OwnershipLostException(command.EntityId);
            if (current.GetValue("OwnerId", "").AsString != ownerId || current.GetValue("OwnerEpoch", 0L).ToInt64() != lease.OwnerEpoch)
                throw new OwnershipLostException(command.EntityId);
            ValidateSequence(command, current);
            var transition = handler(ParseObject(current["State"].AsBsonDocument), command)
                ?? throw new InvalidOperationException("Handler returned no transition");
            long revision = checked(current["Revision"].ToInt64() + 1);
            var result = transition.Result with { Revision = revision, Duplicate = false };
            var state = transition.Result.Success
                ? BsonDocument.Parse(transition.State.ToJsonString(WireJson.Options))
                : current["State"].AsBsonDocument;
            var changes = Builders<BsonDocument>.Update.Set("State", state).Set("Revision", revision).CurrentDate("UpdatedAtUtc");
            if (service == "player" && command.Type == "session.open" && transition.Result.Success)
                changes = changes.Set("SessionId", command.SessionId).Set("LastSequence", 0L);
            else if (service == "player" && command.Type != "session.open" && command.SessionId != null)
                changes = changes.Set("LastSequence", command.Sequence!.Value);
            var guarded = Guard(command.EntityId, lease.OwnerEpoch) & new BsonDocument("Revision", current["Revision"]);
            var changed = await entities.UpdateOneAsync(transaction, guarded, changes, cancellationToken: token);
            if (changed.MatchedCount != 1) throw new OwnershipLostException(command.EntityId);
            await receipts.InsertOneAsync(transaction, new BsonDocument
            {
                ["_id"] = receiptId, ["OperationId"] = command.OperationId, ["Fingerprint"] = fingerprint,
                ["SourceService"] = command.SourceService, ["SourceEntityId"] = command.SourceEntityId,
                ["EntityId"] = command.EntityId, ["ActorPlayerId"] = ActorOf(command),
                ["Result"] = BsonDocument.Parse(WireJson.Serialize(result)),
                ["CreatedAtUtc"] = DateTime.UtcNow
            }, cancellationToken: token);
            for (int index = 0; transition.Result.Success && index < transition.Outbox.Count; index++)
            {
                var effect = transition.Outbox[index];
                string id = string.IsNullOrEmpty(effect.Id) ? service + ":" + command.OperationId + ":" + index : effect.Id;
                var message = effect with { Id = id };
                string outboxId = ScopedKey(service, command.EntityId, command.SourceService, command.SourceEntityId, id);
                await outbox.InsertOneAsync(transaction, new BsonDocument
                {
                    ["_id"] = outboxId, ["OperationId"] = command.OperationId, ["EntityId"] = command.EntityId,
                    ["Revision"] = revision, ["EventIndex"] = index,
                    ["Message"] = BsonDocument.Parse(WireJson.Serialize(message)),
                    ["CreatedAtUtc"] = DateTime.UtcNow, ["PublishedAtUtc"] = BsonNull.Value
                }, cancellationToken: token);
            }
            return result;
        }, TransactionSettings, cancellation);
        }
        catch (MongoWriteException error) when (error.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            // Another delivery can race the same scoped operation ID. The
            // unique receipt index is the final authority after transaction abort.
            var winner = await receipts.Find(new BsonDocument("_id", receiptId)).FirstOrDefaultAsync(cancellation);
            if (winner != null) return ReadReceipt(winner, fingerprint);
            throw;
        }
    }

    // A reconnect may use a new session and cannot safely replay an old ordered
    // command under that session. Expose its committed receipt only to the actor
    // recorded at commit; credentials and other actors' receipts are never exposed.
    public async Task<CommandResult?> ReadOperationAsync(string entityId, string operationId,
        string actorPlayerId, CancellationToken cancellation = default)
    {
        if (service == "auth" || string.IsNullOrWhiteSpace(actorPlayerId)) return null;
        if (service == "player" && entityId != actorPlayerId) return null;
        FilterDefinition<BsonDocument> filter = new BsonDocument { ["OperationId"] = operationId, ["EntityId"] = entityId, ["ActorPlayerId"] = actorPlayerId };
        // Public recovery must not resolve to an unrelated internal settlement
        // that happens to reuse the client's raw operation ID. Empty provenance
        // is retained for explicitly trusted in-process integrations/tests only.
        string[] publicSources = service == "player" ? ["gateway", ""] : ["player", "gateway", ""];
        foreach (string source in publicSources)
        {
            var completed = await receipts.Find(filter & new BsonDocument("SourceService", source)).FirstOrDefaultAsync(cancellation);
            if (completed != null) return WireJson.Deserialize<CommandResult>(completed["Result"].ToJson(StoredJson)) with { Duplicate = true };
        }
        return null;
    }

    public async Task<EntitySnapshot> AcquireAsync(string entityId, CancellationToken cancellation = default)
    {
        if (string.IsNullOrWhiteSpace(entityId)) throw new ArgumentException("Entity ID is required", nameof(entityId));
        // Create-only seeding cannot replace existing gameplay or ownership state.
        try
        {
            await entities.UpdateOneAsync(new BsonDocument("_id", entityId),
                Builders<BsonDocument>.Update.SetOnInsert("State", new BsonDocument())
                    .SetOnInsert("Revision", 0L).SetOnInsert("OwnerEpoch", 0L)
                    .SetOnInsert("OwnerId", "").SetOnInsert("LeaseUntil", DateTime.UnixEpoch)
                    .SetOnInsert("SessionId", BsonNull.Value).SetOnInsert("LastSequence", 0L),
                new UpdateOptions { IsUpsert = true }, cancellation);
        }
        catch (MongoWriteException error) when (error.WriteError.Category == ServerErrorCategory.DuplicateKey) { }
        var renewFilter = new BsonDocument
        {
            ["_id"] = entityId, ["OwnerId"] = ownerId,
            ["$expr"] = new BsonDocument("$gt", new BsonArray { "$LeaseUntil", "$$NOW" })
        };
        var renewUpdate = new BsonDocument("$set", new BsonDocument("LeaseUntil", new BsonDocument("$add", new BsonArray { "$$NOW", leaseMs })));
        var renewed = await entities.FindOneAndUpdateAsync(renewFilter, Pipeline(renewUpdate),
            new FindOneAndUpdateOptions<BsonDocument> { ReturnDocument = ReturnDocument.After }, cancellation);
        if (renewed != null) return Snapshot(renewed);
        var expired = new BsonDocument
        {
            ["_id"] = entityId,
            ["$expr"] = new BsonDocument("$lte", new BsonArray { "$LeaseUntil", "$$NOW" })
        };
        var claim = new BsonDocument("$set", new BsonDocument
        {
            ["OwnerId"] = ownerId,
            ["OwnerEpoch"] = new BsonDocument("$add", new BsonArray { "$OwnerEpoch", 1L }),
            ["LeaseUntil"] = new BsonDocument("$add", new BsonArray { "$$NOW", leaseMs })
        });
        var claimed = await entities.FindOneAndUpdateAsync(expired, Pipeline(claim),
            new FindOneAndUpdateOptions<BsonDocument> { ReturnDocument = ReturnDocument.After }, cancellation);
        if (claimed != null) return Snapshot(claimed);
        // Another mailbox call in this same worker can acquire between our
        // failed renewal and expired-lease claim. Re-check current ownership;
        // an active owner with another incarnation must still be rejected.
        renewed = await entities.FindOneAndUpdateAsync(renewFilter, Pipeline(renewUpdate),
            new FindOneAndUpdateOptions<BsonDocument> { ReturnDocument = ReturnDocument.After }, cancellation);
        return renewed != null ? Snapshot(renewed) : throw new OwnershipUnavailableException(entityId);
    }

    public async Task<bool> RenewAsync(string entityId, long epoch, CancellationToken cancellation = default)
    {
        var update = new BsonDocument("$set", new BsonDocument("LeaseUntil", new BsonDocument("$add", new BsonArray { "$$NOW", leaseMs })));
        var result = await entities.UpdateOneAsync(Guard(entityId, epoch), Pipeline(update), cancellationToken: cancellation);
        return result.MatchedCount == 1;
    }

    public async Task ReleaseAsync(string entityId, CancellationToken cancellation = default)
    {
        await entities.UpdateOneAsync(new BsonDocument { ["_id"] = entityId, ["OwnerId"] = ownerId },
            Builders<BsonDocument>.Update.Set("LeaseUntil", DateTime.UnixEpoch), cancellationToken: cancellation);
    }

    public async Task<EntitySnapshot?> ReadAsync(string entityId, CancellationToken cancellation = default)
    {
        var document = await entities.Find(new BsonDocument("_id", entityId)).FirstOrDefaultAsync(cancellation);
        return document == null ? null : Snapshot(document);
    }

    public async Task<IReadOnlyList<PendingOutbox>> ReadPendingOutboxAsync(int limit = 100, CancellationToken cancellation = default)
        => await ReadOutbox(new BsonDocument("PublishedAtUtc", BsonNull.Value), limit, cancellation);

    public async Task<IReadOnlyList<PendingOutbox>> ReadOutboxAsync(DateTime fromUtc, int limit = 100, CancellationToken cancellation = default)
        => await ReadOutbox(new BsonDocument("CreatedAtUtc", new BsonDocument("$gte", fromUtc.ToUniversalTime())), limit, cancellation);

    public async Task MarkOutboxPublishedAsync(string id, CancellationToken cancellation = default)
        => await outbox.UpdateOneAsync(new BsonDocument("_id", id), Builders<BsonDocument>.Update.CurrentDate("PublishedAtUtc"), cancellationToken: cancellation);

    // Retained events can be replayed after broker loss. Consumers deduplicate by
    // event ID and entity revision. Retention must follow recoverable checkpoints.
    public async Task ReplayOutboxAsync(DateTime fromUtc, CancellationToken cancellation = default)
        => await outbox.UpdateManyAsync(new BsonDocument("CreatedAtUtc", new BsonDocument("$gte", fromUtc.ToUniversalTime())),
            Builders<BsonDocument>.Update.Set("PublishedAtUtc", BsonNull.Value), cancellationToken: cancellation);

    private async Task<IReadOnlyList<PendingOutbox>> ReadOutbox(FilterDefinition<BsonDocument> filter, int limit, CancellationToken cancellation)
    {
        if (limit < 1 || limit > 10000) throw new ArgumentOutOfRangeException(nameof(limit));
        var rows = await outbox.Find(filter).Sort(Builders<BsonDocument>.Sort.Ascending("CreatedAtUtc").Ascending("_id")).Limit(limit).ToListAsync(cancellation);
        return rows.Select(row => new PendingOutbox(row["_id"].AsString, row["OperationId"].AsString,
            row["EntityId"].AsString, row["Revision"].ToInt64(), row["EventIndex"].ToInt32(),
            WireJson.Deserialize<OutboundMessage>(row["Message"].ToJson(StoredJson)), row["CreatedAtUtc"].ToUniversalTime())).ToArray();
    }

    private FilterDefinition<BsonDocument> Guard(string entityId, long epoch) => new BsonDocument
    {
        ["_id"] = entityId, ["OwnerId"] = ownerId, ["OwnerEpoch"] = epoch,
        ["$expr"] = new BsonDocument("$gt", new BsonArray { "$LeaseUntil", "$$NOW" })
    };

    private void ValidateCommand(CommandEnvelope command)
    {
        if (command.Payload is null || command.SchemaVersion != 1 || command.Service != service || string.IsNullOrWhiteSpace(command.OperationId)
            || command.OperationId.Length > 200 || string.IsNullOrWhiteSpace(command.EntityId) || command.EntityId.Length > 200
            || string.IsNullOrWhiteSpace(command.Type)) throw new ArgumentException("Invalid command envelope");
        if (!command.Internal && service != "auth" && string.IsNullOrWhiteSpace(command.SessionId))
            throw new CommandSequenceException("An authenticated session is required");
        if (service == "player" && command.Type == "session.open" && (!command.Internal || string.IsNullOrWhiteSpace(command.SessionId) || command.Sequence != 0))
            throw new CommandSequenceException("Only authenticated internal session.open commands may replace a session");
        if (service == "player" && command.Type != "session.open" && command.SessionId != null && command.Sequence is null)
            throw new CommandSequenceException("Player commands require a sequence");
    }

    private void ValidateSequence(CommandEnvelope command, BsonDocument entity)
    {
        if (service != "player" || command.Type == "session.open") return;
        if (command.Internal && command.SessionId == null) return;
        if (entity.GetValue("SessionId", BsonNull.Value).IsBsonNull || entity["SessionId"].AsString != command.SessionId)
            throw new CommandSequenceException("Session was superseded or has not been opened");
        if (command.Sequence != entity.GetValue("LastSequence", 0L).ToInt64() + 1)
            throw new CommandSequenceException("Expected the next player command sequence");
    }

    private static string ActorOf(CommandEnvelope command)
    {
        if (command.Service == "player") return command.EntityId;
        return command.Payload["actorPlayerId"] is JsonValue value && value.TryGetValue<string>(out string? actor) ? actor ?? "" : "";
    }

    private static CommandResult ReadReceipt(BsonDocument receipt, string fingerprint)
    {
        if (receipt["Fingerprint"].AsString != fingerprint) throw new OperationConflictException(receipt["OperationId"].AsString);
        return WireJson.Deserialize<CommandResult>(receipt["Result"].ToJson(StoredJson)) with { Duplicate = true };
    }

    private static string ReceiptKey(CommandEnvelope command) => ScopedKey(command.Service, command.EntityId,
        command.SourceService, command.SourceEntityId, command.OperationId);

    private static string ScopedKey(params string[] values) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(new JsonArray(values.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray()).ToJsonString(WireJson.Options))));

    private static string Fingerprint(CommandEnvelope command)
    {
        var canonical = new JsonObject
        {
            ["schema"] = command.SchemaVersion, ["service"] = command.Service, ["entity"] = command.EntityId,
            ["type"] = command.Type, ["session"] = command.SessionId, ["sequence"] = command.Sequence,
            ["internal"] = command.Internal, ["sourceService"] = command.SourceService,
            ["sourceEntity"] = command.SourceEntityId, ["payload"] = Canonical(command.Payload)
        };
        byte[] bytes = Encoding.UTF8.GetBytes(canonical.ToJsonString(WireJson.Options));
        // Auth payloads include passwords. A fast SHA fingerprint would become
        // a cheaper offline password oracle than the actual salted credential.
        // Apply the credential work factor and an operation-specific salt.
        return command.Service == "auth"
            ? Convert.ToHexString(Rfc2898DeriveBytes.Pbkdf2(bytes,
                SHA256.HashData(Encoding.UTF8.GetBytes("hbs-receipt:" + command.OperationId)),
                210000, HashAlgorithmName.SHA256, 32))
            : Convert.ToHexString(SHA256.HashData(bytes));
    }

    private static JsonNode? Canonical(JsonNode? value) => value switch
    {
        JsonObject obj => new JsonObject(obj.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => new KeyValuePair<string, JsonNode?>(pair.Key, Canonical(pair.Value)))),
        JsonArray array => new JsonArray(array.Select(Canonical).ToArray()),
        _ => value?.DeepClone()
    };

    private static EntitySnapshot Snapshot(BsonDocument document) => new(document["_id"].AsString,
        ParseObject(document["State"].AsBsonDocument), document["Revision"].ToInt64(), document["OwnerEpoch"].ToInt64(),
        document["OwnerId"].AsString, document["LeaseUntil"].ToUniversalTime(),
        document.GetValue("SessionId", BsonNull.Value).IsBsonNull ? null : document["SessionId"].AsString,
        document.GetValue("LastSequence", 0L).ToInt64());
    private static JsonObject ParseObject(BsonDocument document) => JsonNode.Parse(document.ToJson(StoredJson))!.AsObject();
    private static UpdateDefinition<BsonDocument> Pipeline(params BsonDocument[] stages)
        => Builders<BsonDocument>.Update.Pipeline(stages);
}
