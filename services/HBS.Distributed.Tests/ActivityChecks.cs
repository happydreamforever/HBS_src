using System.Text.Json.Nodes;
using HBS.Distributed.Contracts;
using HBS.Distributed.Projections;
using MongoDB.Bson;
using MongoDB.Driver;

namespace HBS.Distributed.Tests;

public static class ActivityChecks
{
    public static async Task<int> RunAsync(string uri, string database)
    {
        if (!database.StartsWith("hbs_test_", StringComparison.Ordinal)) throw new ArgumentException("Disposable test database required.");
        var projection = new ActivityProjection(uri, database);
        await projection.InitializeAsync(CancellationToken.None);
        int assertions = 0;
        void Check(bool condition, string description) { if (!condition) throw new InvalidOperationException(description); assertions++; }
        var message = new IntegrationEvent
        {
            EventId = "upgrade-1", Service = "player", EntityId = "activity-alice", Revision = 2, Type = "player.upgradeStarted",
            Payload = new JsonObject { ["playerId"] = "activity-alice", ["building"] = "hq", ["completesAt"] = 1234567890123L, ["passToken"] = "must-not-appear" }
        };
        await projection.ApplyAsync(message, CancellationToken.None);
        await projection.ApplyAsync(message, CancellationToken.None);
        CommandEnvelope Query(string player, string type = "inbox.get", JsonObject? payload = null) => new()
        {
            Service = "notifications", EntityId = player, OperationId = Guid.NewGuid().ToString("N"), Type = type,
            Payload = payload ?? new JsonObject { ["actorPlayerId"] = player }
        };
        CommandResult inbox = await projection.QueryAsync(Query("activity-alice"), CancellationToken.None);
        var entries = inbox.Data["entries"]!.AsArray();
        Check(entries.Count == 1, "Duplicate event is idempotent.");
        Check(!inbox.Data.ToJsonString().Contains("must-not-appear", StringComparison.Ordinal) && !inbox.Data.ToJsonString().Contains("passToken", StringComparison.Ordinal), "Only allowlisted public event fields enter the inbox.");
        Check(entries[0]!["payload"]!["completesAt"]!.GetValue<long>() == 1234567890123L, "Long-valued event fields preserve JSON types.");
        string id = entries[0]!["id"]!.GetValue<string>();
        try
        {
            await projection.ApplyAsync(message with { Revision = 3 }, CancellationToken.None);
            throw new Exception("Expected conflicting event rejection.");
        }
        catch (InvalidDataException) { assertions++; }
        await projection.ApplyAsync(message with { EventId = "upgrade-old", Revision = 1 }, CancellationToken.None);
        Check((await projection.QueryAsync(Query("activity-alice"), CancellationToken.None)).Data["entries"]!.AsArray().Count == 2,
            "Delayed distinct event cannot overwrite existing activity.");
        CommandResult forbidden = await projection.QueryAsync(Query("activity-alice", payload: new JsonObject { ["actorPlayerId"] = "mallory" }), CancellationToken.None);
        Check(!forbidden.Success && forbidden.Code == "forbidden", "A player cannot query another player's inbox.");
        var ack = new JsonObject { ["actorPlayerId"] = "activity-alice", ["ids"] = new JsonArray(id) };
        Check((await projection.QueryAsync(Query("activity-alice", "inbox.ack", ack), CancellationToken.None)).Data["acknowledged"]!.GetValue<long>() == 1,
            "Acknowledgment changes only the requested player's message.");
        Check((await projection.QueryAsync(Query("activity-alice", "inbox.ack", ack), CancellationToken.None)).Data["acknowledged"]!.GetValue<long>() == 0,
            "Repeated acknowledgment is idempotent.");
        Check((await projection.QueryAsync(Query("activity-alice", payload: new JsonObject { ["actorPlayerId"] = "activity-alice", ["unreadOnly"] = true }), CancellationToken.None)).Data["entries"]!.AsArray().Count == 1,
            "Unread queries exclude acknowledged events.");
        Check(!(await projection.QueryAsync(Query("activity-alice", payload: new JsonObject { ["actorPlayerId"] = "activity-alice", ["limit"] = 101 }), CancellationToken.None)).Success,
            "Inbox queries enforce a bounded limit.");
        var battle = new IntegrationEvent
        {
            EventId = "battle-completed", Service = "battle", EntityId = "battle-activity", Revision = 4, Type = "battle.completed",
            Payload = new JsonObject { ["battleId"] = "battle-activity", ["attackerId"] = "activity-alice", ["defenderId"] = "activity-bob", ["won"] = true }
        };
        await projection.ApplyAsync(battle, CancellationToken.None);
        Check((await projection.QueryAsync(Query("activity-bob"), CancellationToken.None)).Data["entries"]!.AsArray().Count == 1,
            "Battle completion reaches both participant inboxes.");
        await projection.ApplyAsync(message with { EventId = "ignored-auth", Service = "auth", Type = "auth.registered", EntityId = "account",
            Payload = new JsonObject { ["password"] = "never-store", ["playerId"] = "activity-bob" } }, CancellationToken.None);
        Check((await projection.QueryAsync(Query("activity-bob"), CancellationToken.None)).Data["entries"]!.AsArray().Count == 1,
            "Authentication events never become inbox records.");
        var collection = new MongoClient(uri).GetDatabase(database).GetCollection<BsonDocument>("notifications_inbox");
        await collection.UpdateOneAsync(new BsonDocument("_id", id), Builders<BsonDocument>.Update.Set("ExpiresAtUtc", DateTime.UtcNow.AddMinutes(-1)));
        Check((await projection.QueryAsync(Query("activity-alice"), CancellationToken.None)).Data["entries"]!.AsArray().Count == 2,
            "Expired entries are excluded even before the Mongo TTL monitor deletes them.");
        return assertions;
    }
}
