using System.Text.Json.Nodes;
using HBS.Distributed.Contracts;
using MongoDB.Bson;
using MongoDB.Driver;

namespace HBS.Distributed.Projections;

public sealed class RankingProjection
{
    private readonly IMongoCollection<BsonDocument> players;
    public RankingProjection(string uri, string database)
    {
        var client = new MongoClient(uri);
        players = client.GetDatabase(database).WithWriteConcern(WriteConcern.WMajority).GetCollection<BsonDocument>("ranking_players");
    }
    public async Task InitializeAsync(CancellationToken ct)
    {
        await players.Indexes.CreateManyAsync(new[]
        {
            new CreateIndexModel<BsonDocument>(Builders<BsonDocument>.IndexKeys.Descending("VictoryPoints").Ascending("_id")),
            new CreateIndexModel<BsonDocument>(Builders<BsonDocument>.IndexKeys.Ascending("AllianceId").Descending("VictoryPoints").Ascending("_id"))
        }, ct);
    }
    public async Task ApplyAsync(IntegrationEvent message, CancellationToken ct)
    {
        if (message.Service != "player" || message.Type != "player.changed") return;
        JsonObject data = message.Payload;
        var filter = new BsonDocument("_id", message.EntityId);
        // Seed once, then version-conditional replacement: duplicate delivery and
        // delayed older events cannot overwrite a newer score or membership.
        try { await players.UpdateOneAsync(filter, Builders<BsonDocument>.Update.SetOnInsert("Revision", -1L), new UpdateOptions { IsUpsert = true }, ct); }
        catch (MongoWriteException error) when (error.WriteError.Category == ServerErrorCategory.DuplicateKey) { }
        await players.UpdateOneAsync(filter & Builders<BsonDocument>.Filter.Lt("Revision", message.Revision),
            Builders<BsonDocument>.Update.Set("Revision", message.Revision)
                .Set("Name", data["name"]?.GetValue<string>() ?? "")
                .Set("VictoryPoints", data["victoryPoints"]?.GetValue<long>() ?? 0)
                .Set("AllianceId", data["allianceId"]?.GetValue<string>() ?? "")
                .Set("UpdatedAtUtc", DateTime.UtcNow), cancellationToken: ct);
    }
    public async Task<CommandResult> QueryAsync(CommandEnvelope command, CancellationToken ct)
    {
        if (command.Type != "rankings.get") return CommandResult.Reject("unsupported_command");
        int limit = 100;
        if (command.Payload["limit"] != null && (command.Payload["limit"] is not JsonValue limitValue || !limitValue.TryGetValue<int>(out limit)))
            return CommandResult.Reject("invalid_limit");
        if (limit is < 1 or > 100) return CommandResult.Reject("invalid_limit");
        string alliance = "";
        if (command.Payload["allianceId"] != null && (command.Payload["allianceId"] is not JsonValue allianceValue || !allianceValue.TryGetValue<string>(out alliance!)))
            return CommandResult.Reject("invalid_alliance_id");
        var filter = alliance.Length == 0 ? Builders<BsonDocument>.Filter.Empty : Builders<BsonDocument>.Filter.Eq("AllianceId", alliance);
        List<BsonDocument> top = await players.Find(filter).Sort(Builders<BsonDocument>.Sort.Descending("VictoryPoints").Ascending("_id")).Limit(limit).ToListAsync(ct);
        var entries = new JsonArray();
        foreach (BsonDocument doc in top)
            entries.Add(new JsonObject { ["playerId"] = doc["_id"].AsString, ["name"] = doc.GetValue("Name", "").AsString,
                ["victoryPoints"] = doc.GetValue("VictoryPoints", 0L).ToInt64(), ["allianceId"] = doc.GetValue("AllianceId", "").AsString,
                ["revision"] = doc["Revision"].ToInt64() });
        return CommandResult.Ok(new JsonObject { ["entries"] = entries, ["consistency"] = "eventual" });
    }
    public async Task RebuildAsync(IEnumerable<IntegrationEvent> retainedEvents, CancellationToken ct)
    {
        foreach (IntegrationEvent message in retainedEvents) await ApplyAsync(message, ct);
    }
}
