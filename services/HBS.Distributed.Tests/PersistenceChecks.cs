using System.Text.Json.Nodes;
using HBS.Distributed.Contracts;
using HBS.Distributed.Persistence;
using MongoDB.Driver;
using MongoDB.Bson;

namespace HBS.Distributed.Tests;

public static class PersistenceChecks
{
    public static async Task<int> RunAsync(string uri, string database)
    {
        if (!database.StartsWith("hbs_test_", StringComparison.Ordinal)) throw new ArgumentException("Disposable test database required");
        int assertions = 0;
        void Check(bool condition, string reason) { if (!condition) throw new Exception(reason); assertions++; }
        async Task Fails<T>(Func<Task> operation) where T : Exception
        {
            try { await operation(); } catch (T) { assertions++; return; }
            throw new Exception("Expected " + typeof(T).Name);
        }
        var first = new MongoEntityStore(uri, database, "player", "owner-a", TimeSpan.FromSeconds(20));
        var second = new MongoEntityStore(uri, database, "player", "owner-b", TimeSpan.FromSeconds(20));
        await first.InitializeAsync(); await second.InitializeAsync();
        CommandEnvelope System(string entity, string operation, string type = "test.change") => new()
        {
            Service = "player", EntityId = entity, OperationId = operation, Type = type, Internal = true,
            Payload = new JsonObject { ["value"] = 1 }
        };
        int invocations = 0;
        Transition Increment(JsonObject state, CommandEnvelope command)
        {
            invocations++;
            state["count"] = (state["count"]?.GetValue<int>() ?? 0) + 1;
            return new Transition { State = state, Result = CommandResult.Ok(new JsonObject { ["count"] = state["count"]!.DeepClone() }),
                Outbox = new[] { new OutboundMessage { Kind = "event", Service = "ranking", EntityId = command.EntityId,
                    Type = "player.changed", Payload = new JsonObject { ["count"] = state["count"]!.DeepClone() } } } };
        }
        var create = System("alice", "create-alice");
        var created = await first.ExecuteAsync(create, Increment);
        var duplicate = await first.ExecuteAsync(create, Increment);
        Check(created.Revision == 1 && duplicate.Duplicate && duplicate.Revision == 1 && invocations == 1, "Duplicate operation returns durable result without executing again");
        Check((await first.ReadOperationAsync("alice", "create-alice", "alice"))?.Revision == 1,
            "Authenticated actor can recover a committed operation after reconnect");
        Check(await first.ReadOperationAsync("alice", "create-alice", "bob") == null &&
            await first.ReadOperationAsync("bob", "create-alice", "bob") == null,
            "Operation lookup cannot disclose another entity or actor receipt");
        await Fails<OperationConflictException>(() => first.ExecuteAsync(create with { Payload = new JsonObject { ["value"] = 2 } }, Increment));
        var otherPlayer = await first.ExecuteAsync(create with { EntityId = "bob" },
            (state, _) => { state["count"] = 1; return new Transition { State = state }; });
        Check(!otherPlayer.Duplicate && (await first.ReadAsync("bob"))!.State["count"]!.GetValue<int>() == 1,
            "Two players may independently use the same raw operation ID");
        await Fails<OwnershipUnavailableException>(() => second.AcquireAsync("alice"));
        var lease = (await first.ReadAsync("alice"))!;
        Check(await first.RenewAsync("alice", lease.OwnerEpoch), "Active owner can renew");

        var open = System("alice", "session-one", "session.open") with { SessionId = "session-one", Sequence = 0 };
        await Fails<CommandSequenceException>(() => first.ExecuteAsync(open with { Internal = false }, Increment));
        await first.ExecuteAsync(open, (state, _) => new Transition { State = state });
        var sequenceOne = System("alice", "ordered-one") with { Internal = false, SessionId = "session-one", Sequence = 1 };
        await first.ExecuteAsync(sequenceOne, Increment);
        await Fails<CommandSequenceException>(() => first.ExecuteAsync(sequenceOne with { OperationId = "gap", Sequence = 3 }, Increment));
        await first.ExecuteAsync(sequenceOne with { OperationId = "ordered-two", Sequence = 2 }, Increment);
        await first.ExecuteAsync(open with { OperationId = "session-two", SessionId = "session-two" }, (state, _) => new Transition { State = state });
        await Fails<CommandSequenceException>(() => first.ExecuteAsync(sequenceOne with { OperationId = "old-session", Sequence = 3 }, Increment));
        await Fails<CommandSequenceException>(() => first.ExecuteAsync(sequenceOne with { OperationId = "anonymous", SessionId = null }, Increment));

        var prior = (await first.ReadAsync("alice"))!;
        await Fails<InvalidOperationException>(() => first.ExecuteAsync(System("alice", "rollback"), (state, _) =>
        { state["count"] = 9999; throw new InvalidOperationException("injected handler failure"); }));
        Check((await first.ReadAsync("alice"))!.Revision == prior.Revision &&
            (await first.ReadAsync("alice"))!.State["count"]!.GetValue<int>() == prior.State["count"]!.GetValue<int>(),
            "Failed transition cannot mutate state or revision");
        await first.ExecuteAsync(System("alice", "rollback"), Increment);
        Check((await first.ReadAsync("alice"))!.Revision == prior.Revision + 1, "Aborted operation can retry safely");

        var pending = await first.ReadPendingOutboxAsync();
        Check(pending.Count == 4 && pending.Select(row => row.Id).Distinct().Count() == 4, "State and one outbox event commit per executed increment");
        foreach (var row in pending) await first.MarkOutboxPublishedAsync(row.Id);
        Check((await first.ReadPendingOutboxAsync()).Count == 0, "Published outbox entries leave the pending queue");
        await first.ReplayOutboxAsync(DateTime.UnixEpoch);
        Check((await first.ReadPendingOutboxAsync()).Count == 4, "Retained outbox history can recover broker loss");

        var beforeRejected = (await first.ReadAsync("alice"))!;
        var rejected = await first.ExecuteAsync(System("alice", "business-rejection"), (state, command) =>
        {
            state["count"] = 99999;
            return new Transition { State = state, Result = CommandResult.Reject("insufficient_resources"),
                Outbox = new[] { new OutboundMessage { Service = "ranking", Type = "must-not-publish", EntityId = command.EntityId } } };
        });
        Check(!rejected.Success && (await first.ReadAsync("alice"))!.State["count"]!.GetValue<int>() == beforeRejected.State["count"]!.GetValue<int>(),
            "Rejected business transition cannot persist partial state mutations");
        Check((await first.ReadPendingOutboxAsync()).Count == 4, "Rejected transition discards its uncommitted effects");
        Check((await first.ExecuteAsync(System("alice", "business-rejection"), Increment)).Duplicate,
            "Negative result is durably deduplicated");
        await first.ExecuteAsync(open with { OperationId = "rejected-session", SessionId = "must-not-open" },
            (state, _) => new Transition { State = state, Result = CommandResult.Reject("player_not_found") });
        Check((await first.ReadAsync("alice"))!.SessionId == "session-two", "Rejected session.open cannot install a session");

        await first.ReleaseAsync("alice");
        var transferred = await second.AcquireAsync("alice");
        Check(transferred.OwnerEpoch > lease.OwnerEpoch && transferred.OwnerId == "owner-b", "Handoff advances the ownership epoch");
        Check(!await first.RenewAsync("alice", lease.OwnerEpoch), "Superseded owner cannot renew");
        await Fails<OwnershipUnavailableException>(() => first.ExecuteAsync(System("alice", "stale-owner"), Increment));

        var slowFirst = new MongoEntityStore(uri, database, "player", "slow-owner-a", TimeSpan.FromMilliseconds(500));
        var slowSecond = new MongoEntityStore(uri, database, "player", "slow-owner-b", TimeSpan.FromMilliseconds(500));
        var blocked = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var finish = new ManualResetEventSlim(false);
        var staleTask = Task.Run(() => slowFirst.ExecuteAsync(System("inflight", "inflight"), (state, command) =>
        { blocked.TrySetResult(true); if (!finish.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException(); return Increment(state, command); }));
        await blocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(650);
        var replacement = await slowSecond.AcquireAsync("inflight");
        finish.Set();
        await Fails<OwnershipLostException>(async () => await staleTask);
        Check((await slowSecond.ReadAsync("inflight"))!.Revision == 0, "Old in-flight transaction cannot commit after takeover");
        await slowSecond.ExecuteAsync(System("inflight", "replacement"), Increment);
        Check((await slowSecond.ReadAsync("inflight"))!.Revision == 1, "Replacement continues from committed state");

        var reordered = System("canonical", "canonical") with { Payload = new JsonObject { ["z"] = 1, ["a"] = new JsonObject { ["b"] = 2, ["a"] = 1 } } };
        await first.ExecuteAsync(reordered, Increment);
        Check((await first.ExecuteAsync(reordered with { Payload = new JsonObject { ["a"] = new JsonObject { ["a"] = 1, ["b"] = 2 }, ["z"] = 1 }, Deadline = DateTimeOffset.UtcNow.AddSeconds(10), TraceId = "retry" }, Increment)).Duplicate,
            "Canonical payload equivalence survives key order and retry metadata changes");
        var beforeCollision = (await first.ReadAsync("canonical"))!;
        await Fails<MongoWriteException>(() => first.ExecuteAsync(System("canonical", "outbox-collision"), (state, command) =>
        {
            state["count"] = 99999;
            var effect = new OutboundMessage { Id = "duplicate-event-id", EntityId = command.EntityId, Service = "ranking", Type = "collision" };
            return new Transition { State = state, Outbox = new[] { effect, effect } };
        }));
        Check((await first.ReadAsync("canonical"))!.Revision == beforeCollision.Revision &&
            (await first.ReadAsync("canonical"))!.State["count"]!.GetValue<int>() == beforeCollision.State["count"]!.GetValue<int>(),
            "Outbox insertion failure rolls back state and receipt atomically");
        var collisionRetry = await first.ExecuteAsync(System("canonical", "outbox-collision"), Increment);
        Check(!collisionRetry.Duplicate, "Receipt from an aborted outbox transaction is absent");

        var racedCommand = System("concurrent", "same-concurrent-operation");
        var raced = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => first.ExecuteAsync(racedCommand, Increment)));
        Check(raced.Count(result => !result.Duplicate) == 1 && raced.All(result => result.Revision == 1),
            "Concurrent retries share exactly one committed operation receipt");
        Check((await first.ReadAsync("concurrent"))!.State["count"]!.GetValue<int>() == 1,
            "Concurrent delivery cannot repeat a gameplay effect");

        const long timestamp = 1794100000123L;
        const long exactInteger = 9007199254740993L;
        var longCommand = System("long-values", "long-values");
        var longResult = await first.ExecuteAsync(longCommand, (state, command) =>
        {
            state["completesAt"] = timestamp;
            state["exactInteger"] = exactInteger;
            return new Transition { State = state,
                Result = CommandResult.Ok(new JsonObject { ["completesAt"] = timestamp, ["exactInteger"] = exactInteger }),
                Outbox = new[] { new OutboundMessage { Id = "long-values-event", Kind = "event", Service = "scheduler",
                    EntityId = command.EntityId, Type = "player.upgradeStarted",
                    Payload = new JsonObject { ["completesAt"] = timestamp, ["exactInteger"] = exactInteger } } } };
        });
        var longDuplicate = await first.ExecuteAsync(longCommand, (_, _) => throw new Exception("Duplicate must not execute"));
        Check(longDuplicate.Duplicate && longDuplicate.Data["completesAt"]!.GetValue<long>() == timestamp &&
            longDuplicate.Data["exactInteger"]!.GetValue<long>() == exactInteger,
            "Duplicate BSON receipt preserves Unix-millisecond timestamps and exact Int64 JSON values");
        var longSnapshot = (await first.ReadAsync("long-values"))!;
        Check(longSnapshot.State["completesAt"]!.GetValue<long>() == timestamp &&
            longSnapshot.State["exactInteger"]!.GetValue<long>() == exactInteger,
            "BSON state snapshot converts Int64 values to valid JSON without precision loss");
        var longEffect = (await first.ReadPendingOutboxAsync()).Single(row => row.Message.Id == "long-values-event");
        Check(longEffect.Message.Payload["completesAt"]!.GetValue<long>() == timestamp &&
            longEffect.Message.Payload["exactInteger"]!.GetValue<long>() == exactInteger,
            "BSON outbox message converts Int64 values to valid JSON without precision loss");
        var longRecovered = await first.ReadOperationAsync("long-values", "long-values", "long-values");
        Check(longRecovered!.Data["completesAt"]!.GetValue<long>() == timestamp &&
            longRecovered.Data["exactInteger"]!.GetValue<long>() == exactInteger,
            "Operation recovery preserves stored Int64 results");

        var sourceOpen = System("source-collision", "source-session-open", "session.open") with
        { SourceService = "gateway", SourceEntityId = "source-collision", SessionId = "scope-session", Sequence = 0 };
        await first.ExecuteAsync(sourceOpen, (state, _) => new Transition { State = state });
        var publicCollision = System("source-collision", "shared-settlement-id", "player.get") with
        { Internal = false, SourceService = "gateway", SourceEntityId = "source-collision", SessionId = "scope-session", Sequence = 1 };
        await first.ExecuteAsync(publicCollision, (state, _) => new Transition { State = state, Result = CommandResult.Ok(new JsonObject { ["origin"] = "public" }) });
        var internalCollision = System("source-collision", "shared-settlement-id", "player.settleBattle") with
        { SourceService = "battle", SourceEntityId = "battle-123" };
        var settled = await first.ExecuteAsync(internalCollision, Increment);
        Check(!settled.Duplicate && (await first.ReadAsync("source-collision"))!.State["count"]!.GetValue<int>() == 1,
            "A public command cannot preempt an internal settlement ID on the same player");
        Check((await first.ReadOperationAsync("source-collision", "shared-settlement-id", "source-collision"))!.Data["origin"]!.GetValue<string>() == "public",
            "Operation recovery prefers the public actor receipt over an internal ID collision");
        var sameEventA = System("event-source-a", "shared-event-operation");
        var sameEventB = sameEventA with { EntityId = "event-source-b" };
        await first.ExecuteAsync(sameEventA, Increment);
        await first.ExecuteAsync(sameEventB, Increment);
        var sameMessages = (await first.ReadPendingOutboxAsync()).Where(row => row.OperationId == "shared-event-operation").ToArray();
        Check(sameMessages.Length == 2 && sameMessages[0].Id != sameMessages[1].Id && sameMessages[0].Message.Id == sameMessages[1].Message.Id,
            "Different source entities retain independent outbox rows even when raw message IDs match");

        var legacyClient = new MongoClient(uri);
        string legacyName = database + "_legacy";
        await legacyClient.GetDatabase(legacyName).GetCollection<BsonDocument>("Players").InsertOneAsync(new BsonDocument("_id", 1));
        await Fails<InvalidOperationException>(() => new MongoEntityStore(uri, legacyName, "player", "guard").InitializeAsync());
        await legacyClient.DropDatabaseAsync(legacyName);
        Console.WriteLine("Persistence assertions: " + assertions);
        return assertions;
    }
}
