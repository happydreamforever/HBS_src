using System.Text.Json.Nodes;
using HBS.Distributed.Contracts;
using HBS.Distributed.Persistence;
using MongoDB.Bson;
using MongoDB.Driver;

namespace HBS.Distributed.Hosting;

public sealed class TimerScheduler
{
    private readonly MongoEntityStore store;
    private readonly IMongoCollection<BsonDocument> timers;
    private readonly ILogger logger;
    public TimerScheduler(ServiceSettings settings, MongoEntityStore store, ILogger logger)
    {
        this.store = store; this.logger = logger;
        timers = new MongoClient(settings.MongoUri).GetDatabase(settings.Database).GetCollection<BsonDocument>("scheduler_entities");
    }
    public async Task InitializeAsync(CancellationToken ct) => await timers.Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(
        Builders<BsonDocument>.IndexKeys.Ascending("State.fired").Ascending("State.dueAt")), cancellationToken: ct);

    public async Task ApplyAsync(IntegrationEvent message, CancellationToken ct)
    {
        string? targetType = message.Type switch { "player.upgradeStarted" => "player.finishUpgrade", "battle.started" => "battle.expire", _ => null };
        if (targetType == null) return;
        JsonObject data = message.Payload;
        long dueAt = data[message.Service == "player" ? "completesAt" : "expiresAt"]?.GetValue<long>() ?? 0;
        if (dueAt <= 0) throw new InvalidOperationException("Timer event has no due time");
        string id = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(message.EventId)));
        var payload = new JsonObject { ["actorPlayerId"] = message.EntityId };
        if (message.Service == "player")
        {
            payload["building"] = data["building"]!.GetValue<string>();
            payload["expectedCompletesAt"] = dueAt;
        }
        var command = new CommandEnvelope { Service = "scheduler", EntityId = id, OperationId = "schedule:" + id, Type = "timer.schedule", Internal = true,
            SourceService = message.Service, SourceEntityId = message.EntityId,
            Payload = new JsonObject { ["service"] = message.Service, ["entityId"] = message.EntityId, ["type"] = targetType,
                ["payload"] = payload, ["dueAt"] = dueAt } };
        await store.ExecuteAsync(command, Handle, ct);
    }
    public static Transition Handle(JsonObject state, CommandEnvelope command)
    {
        if (!command.Internal) return new() { State = state, Result = CommandResult.Reject("forbidden") };
        if (command.Type == "timer.schedule")
        {
            var next = (JsonObject)command.Payload.DeepClone(); next["fired"] = false;
            return new() { State = next };
        }
        if (command.Type != "timer.fire") return new() { State = state, Result = CommandResult.Reject("unsupported_command") };
        if (state["fired"]?.GetValue<bool>() != false) return new() { State = state };
        if (state["dueAt"]!.GetValue<long>() > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
            throw new InvalidOperationException("Clock moved before due time; retry without committing a negative receipt");
        var fired = (JsonObject)state.DeepClone(); fired["fired"] = true;
        return new() { State = fired, Outbox = new[] { new OutboundMessage { Id = "timer-effect:" + command.EntityId, Kind = "command",
            Service = state["service"]!.GetValue<string>(), EntityId = state["entityId"]!.GetValue<string>(), Type = state["type"]!.GetValue<string>(),
            Payload = (JsonObject)state["payload"]!.DeepClone() } } };
    }
    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var filter = Builders<BsonDocument>.Filter.Eq("State.fired", false) & Builders<BsonDocument>.Filter.Lte("State.dueAt", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            var due = await timers.Find(filter).Sort(Builders<BsonDocument>.Sort.Ascending("State.dueAt")).Limit(100).ToListAsync(ct);
            foreach (BsonDocument timer in due)
            {
                string id = timer["_id"].AsString;
                try
                {
                    await store.ExecuteAsync(new CommandEnvelope { Service = "scheduler", EntityId = id, OperationId = "fire:" + id,
                        Type = "timer.fire", Internal = true, SourceService = "scheduler", SourceEntityId = id }, Handle, ct);
                }
                catch (OwnershipUnavailableException) { }
                catch (Exception error) when (error is not OperationCanceledException)
                { logger.LogWarning("Timer {Timer} retry after {Error}", id, error.GetType().Name); }
            }
            await Task.Delay(250, ct);
        }
    }
}
