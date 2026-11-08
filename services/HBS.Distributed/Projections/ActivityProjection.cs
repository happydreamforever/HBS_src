using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HBS.Distributed.Contracts;
using MongoDB.Bson;
using MongoDB.Bson.IO;
using MongoDB.Driver;

namespace HBS.Distributed.Projections;

/// <summary>
/// Durable, reconstructible per-player activity inbox. Only allowlisted public
/// event fields are stored: authentication state, tokens and full player homes
/// must never become notification records. Gameplay remains authoritative in its owner.
/// </summary>
public sealed class ActivityProjection
{
    private readonly IMongoCollection<BsonDocument> inbox;
    private readonly TimeSpan retention;

    public ActivityProjection(string uri, string database, TimeSpan? retention = null)
    {
        this.retention = retention ?? TimeSpan.FromDays(30);
        if (this.retention <= TimeSpan.Zero || this.retention > TimeSpan.FromDays(365)) throw new ArgumentOutOfRangeException(nameof(retention));
        var client = new MongoClient(uri);
        inbox = client.GetDatabase(database).WithWriteConcern(WriteConcern.WMajority)
            .GetCollection<BsonDocument>("notifications_inbox");
    }

    public async Task InitializeAsync(CancellationToken ct)
    {
        await inbox.Indexes.CreateManyAsync(new[]
        {
            new CreateIndexModel<BsonDocument>(Builders<BsonDocument>.IndexKeys.Ascending("PlayerId").Descending("CreatedAtUtc").Ascending("_id")),
            new CreateIndexModel<BsonDocument>(Builders<BsonDocument>.IndexKeys.Ascending("ExpiresAtUtc"), new CreateIndexOptions { ExpireAfter = TimeSpan.Zero })
        }, ct);
    }

    public async Task ApplyAsync(IntegrationEvent message, CancellationToken ct)
    {
        if (message.EventId.Length is < 1 or > 256 || message.Revision < 0) throw new ArgumentException("Invalid activity event identity.");
        string[] fields;
        string[] recipients;
        switch ((message.Service, message.Type))
        {
            case ("player", "player.upgradeStarted"):
                fields = ["playerId", "building", "completesAt"];
                recipients = [Text(message.Payload, "playerId")];
                break;
            case ("alliance", "alliance.membershipChanged"):
                fields = ["allianceId", "playerId", "joined"];
                recipients = [Text(message.Payload, "playerId")];
                break;
            case ("battle", "battle.ready"):
            case ("battle", "battle.completed"):
                fields = ["battleId", "attackerId", "defenderId", "expiresAt", "won"];
                recipients = [Text(message.Payload, "attackerId"), Text(message.Payload, "defenderId")];
                break;
            case ("jobs", "npc.generated"):
                fields = ["playerId", "jobId"];
                recipients = [Text(message.Payload, "playerId")];
                break;
            default:
                return;
        }
        var publicPayload = new JsonObject();
        foreach (string field in fields)
            if (message.Payload[field] is JsonNode value) publicPayload[field] = value.DeepClone();
        string fingerprint = Hash(message.Service + "\n" + message.EntityId + "\n" + message.Type + "\n" + message.Revision + "\n" + publicPayload.ToJsonString());
        foreach (string recipient in recipients.Distinct(StringComparer.Ordinal))
        {
            if (recipient.Length is < 1 or > 128) throw new ArgumentException("Invalid activity recipient.");
            string id = Hash(recipient + "\n" + message.Service + "\n" + message.EntityId + "\n" + message.EventId);
            DateTime now = DateTime.UtcNow;
            var insert = Builders<BsonDocument>.Update
                .SetOnInsert("PlayerId", recipient).SetOnInsert("EventId", message.EventId)
                .SetOnInsert("Service", message.Service).SetOnInsert("EntityId", message.EntityId)
                .SetOnInsert("Type", message.Type).SetOnInsert("Revision", message.Revision)
                .SetOnInsert("Fingerprint", fingerprint).SetOnInsert("Payload", BsonDocument.Parse(publicPayload.ToJsonString()))
                .SetOnInsert("CreatedAtUtc", now).SetOnInsert("ExpiresAtUtc", now + retention)
                .SetOnInsert("AcknowledgedAtUtc", BsonNull.Value);
            await inbox.UpdateOneAsync(new BsonDocument("_id", id), insert, new UpdateOptions { IsUpsert = true }, ct);
            var existing = await inbox.Find(new BsonDocument("_id", id)).Project(new BsonDocument("Fingerprint", 1)).FirstAsync(ct);
            if (existing["Fingerprint"].AsString != fingerprint)
                throw new InvalidDataException("Activity event ID reused for different content.");
        }
    }

    public async Task<CommandResult> QueryAsync(CommandEnvelope command, CancellationToken ct)
    {
        try
        {
            if (Text(command.Payload, "actorPlayerId") != command.EntityId) return CommandResult.Reject("forbidden");
            if (command.Type == "inbox.get")
            {
                int limit = command.Payload["limit"]?.GetValue<int>() ?? 50;
                if (limit is < 1 or > 100) return CommandResult.Reject("invalid_limit");
                var filter = Builders<BsonDocument>.Filter.Eq("PlayerId", command.EntityId)
                    & Builders<BsonDocument>.Filter.Gt("ExpiresAtUtc", DateTime.UtcNow);
                if (command.Payload["unreadOnly"]?.GetValue<bool>() == true)
                    filter &= Builders<BsonDocument>.Filter.Eq("AcknowledgedAtUtc", BsonNull.Value);
                var records = await inbox.Find(filter).Sort(Builders<BsonDocument>.Sort.Descending("CreatedAtUtc").Ascending("_id")).Limit(limit).ToListAsync(ct);
                var entries = new JsonArray();
                foreach (BsonDocument record in records)
                {
                    entries.Add(new JsonObject
                    {
                        ["id"] = record["_id"].AsString, ["eventId"] = record["EventId"].AsString,
                        ["type"] = record["Type"].AsString, ["service"] = record["Service"].AsString,
                        ["revision"] = record["Revision"].ToInt64(), ["payload"] = JsonNode.Parse(record["Payload"].ToJson(new JsonWriterSettings { OutputMode = JsonOutputMode.RelaxedExtendedJson })),
                        ["at"] = new DateTimeOffset(record["CreatedAtUtc"].ToUniversalTime()).ToUnixTimeMilliseconds(),
                        ["acknowledged"] = !record["AcknowledgedAtUtc"].IsBsonNull
                    });
                }
                return CommandResult.Ok(new JsonObject { ["entries"] = entries, ["consistency"] = "eventual" });
            }
            if (command.Type == "inbox.ack")
            {
                if (command.Payload["ids"] is not JsonArray ids || ids.Count is < 1 or > 100) return CommandResult.Reject("invalid_ids");
                var values = ids.Select(value => value?.GetValue<string>() ?? "").ToArray();
                if (values.Any(value => value.Length != 64)) return CommandResult.Reject("invalid_ids");
                var filter = Builders<BsonDocument>.Filter.Eq("PlayerId", command.EntityId)
                    & Builders<BsonDocument>.Filter.In("_id", values)
                    & Builders<BsonDocument>.Filter.Eq("AcknowledgedAtUtc", BsonNull.Value);
                var changed = await inbox.UpdateManyAsync(filter, Builders<BsonDocument>.Update.Set("AcknowledgedAtUtc", DateTime.UtcNow), cancellationToken: ct);
                return CommandResult.Ok(new JsonObject { ["acknowledged"] = changed.ModifiedCount });
            }
            return CommandResult.Reject("unsupported_command");
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or ArgumentException)
        {
            return CommandResult.Reject("invalid_payload");
        }
    }

    private static string Text(JsonObject payload, string key) => payload[key]?.GetValue<string>() ?? "";
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
