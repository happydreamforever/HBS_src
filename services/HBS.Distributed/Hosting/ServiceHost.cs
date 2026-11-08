using System.Diagnostics;
using System.Text.Json;
using HBS.Distributed.Contracts;
using HBS.Distributed.Domain;
using HBS.Distributed.Messaging;
using HBS.Distributed.Persistence;
using HBS.Distributed.Projections;

namespace HBS.Distributed.Hosting;

public sealed class ServiceHost(ServiceSettings settings, RedisStreamBus bus, ILogger logger)
{
    private readonly List<Task> running = new();
    public async Task RunAsync(CancellationToken cancellation)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        try { await RunCoreAsync(stop.Token); }
        finally
        {
            stop.Cancel();
            try { await Task.WhenAll(running); } catch (Exception) { /* Original failure is propagated by RunCoreAsync. */ }
        }
    }
    private async Task RunCoreAsync(CancellationToken ct)
    {
        if (settings.Role == "gateway")
        {
            await new CommandGateway(settings, bus, logger).RunAsync(ct);
            return;
        }
        // Read model roles also initialize the marker and verify transactional
        // topology before touching their collections.
        string domain = settings.Role is "rankings" ? "rankings" : settings.Role;
        var store = new MongoEntityStore(settings.MongoUri, settings.Database, domain, settings.WorkerId);
        await store.InitializeAsync(ct);
        using var metrics = new ServiceMetrics();
        if (settings.Role == "outbox")
        {
            string[] sources = ["auth", "player", "alliance", "battle", "jobs", "scheduler"];
            if (settings.ReplayFromUtc is DateTime fromUtc)
            {
                foreach (string source in sources)
                {
                    var replayStore = new MongoEntityStore(settings.MongoUri, settings.Database, source, settings.WorkerId);
                    await replayStore.InitializeAsync(ct);
                    await replayStore.ReplayOutboxAsync(fromUtc, ct);
                }
                if (settings.ReplayOnly) return;
            }
            var relays = sources.Select(async source =>
            {
                var sourceStore = new MongoEntityStore(settings.MongoUri, settings.Database, source, settings.WorkerId);
                await sourceStore.InitializeAsync(ct);
                await new OutboxRelay(sourceStore, bus, source, logger).RunAsync(ct);
            });
            await RunTogetherAsync(relays, ct);
            return;
        }
        if (settings.Role == "rankings")
        {
            var projection = new RankingProjection(settings.MongoUri, settings.Database);
            await projection.InitializeAsync(ct);
            await RunTogetherAsync(new[]
            {
                bus.RunEventsAsync("player", settings.Partitions, "rankings", settings.WorkerId,
                    (delivery, token) => projection.ApplyAsync(WireJson.Deserialize<IntegrationEvent>(delivery.Payload), token), ct),
                bus.RunCommandsAsync("rankings", settings.Partitions, settings.WorkerId, async (delivery, token) =>
                    WireJson.Serialize(await projection.QueryAsync(WireJson.Deserialize<CommandEnvelope>(delivery.Payload), token)), ct)
            }, ct);
            return;
        }
        if (settings.Role == "notifications")
        {
            var projection = new ActivityProjection(settings.MongoUri, settings.Database);
            await projection.InitializeAsync(ct);
            var consumers = new[] { "player", "alliance", "battle", "jobs" }.Select(source =>
                bus.RunEventsAsync(source, settings.Partitions, "notifications", settings.WorkerId,
                    (delivery, token) => projection.ApplyAsync(WireJson.Deserialize<IntegrationEvent>(delivery.Payload), token), ct)).ToList();
            consumers.Add(bus.RunCommandsAsync("notifications", settings.Partitions, settings.WorkerId, async (delivery, token) =>
                WireJson.Serialize(await projection.QueryAsync(WireJson.Deserialize<CommandEnvelope>(delivery.Payload), token)), ct));
            await RunTogetherAsync(consumers, ct);
            return;
        }
        if (settings.Role == "scheduler")
        {
            var scheduler = new TimerScheduler(settings, store, logger);
            await scheduler.InitializeAsync(ct);
            await RunTogetherAsync(new[]
            {
                bus.RunEventsAsync("player", settings.Partitions, "scheduler", settings.WorkerId,
                    (delivery, token) => scheduler.ApplyAsync(WireJson.Deserialize<IntegrationEvent>(delivery.Payload), token), ct),
                bus.RunEventsAsync("battle", settings.Partitions, "scheduler", settings.WorkerId,
                    (delivery, token) => scheduler.ApplyAsync(WireJson.Deserialize<IntegrationEvent>(delivery.Payload), token), ct),
                scheduler.RunAsync(ct), new OutboxRelay(store, bus, "scheduler", logger).RunAsync(ct)
            }, ct);
            return;
        }
        var catalogPath = Environment.GetEnvironmentVariable("HBS_DOMAIN_CATALOG");
        DomainCatalog? catalog = catalogPath is null ? null : WireJson.Deserialize<DomainCatalog>(await File.ReadAllTextAsync(catalogPath, ct));
        if (settings.Role is "player" or "battle" && catalog is null)
            throw new InvalidOperationException("Set HBS_DOMAIN_CATALOG to an explicitly reviewed server catalog; fixture defaults are not a production game balance.");
        var router = new DomainRouter(catalog);
        var auth = new AuthHandler();
        TokenService? tokens = settings.Role == "auth" ? new(settings.TokenKey, TimeSpan.FromSeconds(settings.TokenLifetimeSeconds)) : null;
        async Task<string> Handle(RedisDelivery delivery, CancellationToken token)
        {
            CommandEnvelope command;
            try { command = WireJson.Deserialize<CommandEnvelope>(delivery.Payload); }
            catch (JsonException) { return WireJson.Serialize(CommandResult.Reject("invalid_envelope")); }
            if (command.Payload is null || command.Service != settings.Role || command.EntityId != delivery.EntityId || command.OperationId != delivery.OperationId)
                return WireJson.Serialize(CommandResult.Reject("invalid_route"));
            if (command.Type == "operation.get" && command.SourceService == "gateway")
            {
                if (command.Payload["operationId"] is not System.Text.Json.Nodes.JsonValue operationValue
                    || !operationValue.TryGetValue<string>(out string? operation) || string.IsNullOrWhiteSpace(operation) || operation.Length > 200)
                    return WireJson.Serialize(CommandResult.Reject("invalid_operation_id"));
                string actor = command.Payload["actorPlayerId"]?.GetValue<string>() ?? "";
                var receipt = await store.ReadOperationAsync(command.EntityId, operation, actor, token);
                return WireJson.Serialize(receipt ?? CommandResult.Reject("operation_pending_or_unknown"));
            }
            if (settings.Role == "auth")
            {
                try { command = AuthPayloadCipher.Open(command, settings.TokenKey); }
                catch (Exception error) when (error is System.Security.Cryptography.CryptographicException or FormatException or JsonException or InvalidOperationException)
                { return WireJson.Serialize(CommandResult.Reject("invalid_authentication_envelope")); }
            }
            var clock = Stopwatch.StartNew();
            CommandResult result;
            try
            {
                result = await store.ExecuteAsync(command, (state, envelope) => settings.Role == "auth"
                    ? auth.Handle(envelope, state, DateTimeOffset.UtcNow)
                    : DomainTransition(router, envelope, state), token);
            }
            catch (OperationConflictException) { result = CommandResult.Reject("operation_conflict"); }
            catch (CommandSequenceException) { result = CommandResult.Reject("sequence_conflict"); }
            // Ownership failures deliberately escape: no transport ACK, and the
            // supervisor can restart/reclaim after the former entity lease expires.
            if (result.Success && tokens is not null)
            {
                var data = (System.Text.Json.Nodes.JsonObject)result.Data.DeepClone();
                data["token"] = tokens.Issue(data["playerId"]!.GetValue<string>(), DateTimeOffset.UtcNow);
                result = result with { Data = data };
            }
            metrics.Command(command.Service, command.Type, result.Success, clock.Elapsed);
            return WireJson.Serialize(result);
        }
        await RunTogetherAsync(new[]
        {
            bus.RunCommandsAsync(settings.Role, settings.Partitions, settings.WorkerId, Handle, ct),
            new OutboxRelay(store, bus, settings.Role, logger).RunAsync(ct)
        }, ct);
    }

    private static Transition DomainTransition(DomainRouter router, CommandEnvelope envelope, System.Text.Json.Nodes.JsonObject state)
    {
        Transition transition = router.Handle(envelope, state, DateTimeOffset.UtcNow);
        if (envelope.Internal && envelope.SourceService == "scheduler" && transition.Result.Code is "upgrade_not_due" or "not_due" or "not_expired")
            throw new InvalidOperationException("Timer is not yet due on this worker; retain command for retry");
        return transition;
    }

    private async Task RunTogetherAsync(IEnumerable<Task> operations, CancellationToken ct)
    {
        Task[] tasks = operations.ToArray();
        running.AddRange(tasks);
        Task first = await Task.WhenAny(tasks);
        await first; // Propagate failure so process supervisor restarts; never hide a dead role.
        ct.ThrowIfCancellationRequested();
        throw new InvalidOperationException("A service loop ended unexpectedly");
    }
}
