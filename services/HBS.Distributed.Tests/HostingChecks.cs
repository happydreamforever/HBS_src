using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using HBS.Distributed.Contracts;
using HBS.Distributed.Hosting;
using HBS.Distributed.Messaging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HBS.Distributed.Tests;

public static class HostingChecks
{
    public static async Task<int> RunAsync(string redis)
    {
        int assertions = 0;
        void Check(bool condition, string description) { if (!condition) throw new InvalidOperationException(description); assertions++; }
        var firstSettings = ServiceSettings.Load(["--role", "player", "--worker-id", "logical-worker"]);
        var nextSettings = ServiceSettings.Load(["--role", "player", "--worker-id", "logical-worker"]);
        Check(firstSettings.WorkerId != nextSettings.WorkerId && firstSettings.WorkerId.StartsWith("logical-worker-", StringComparison.Ordinal),
            "Configured worker names cannot reuse a Mongo ownership incarnation across processes");
        const string secret = "test-secret-at-least-thirty-two-bytes";
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var tokens = new TokenService(secret, TimeSpan.FromHours(1));
        string token = tokens.Issue("host-alice", now);
        Check(tokens.Validate(token, now) == "host-alice", "Valid HMAC token identifies its player.");
        Check(tokens.Validate(token, now.AddHours(2)) == null, "Expired tokens are rejected.");
        Check(new TokenService(secret + "different", TimeSpan.FromHours(1)).Validate(token, now) == null, "Tokens signed with a different secret are rejected.");
        Check(tokens.Validate(token + "tampered", now) == null, "Tampered token signatures are rejected.");
        foreach (string malformed in new[] { "", ".", "a.b", "a.b.c", new string('x', 2049) })
            Check(tokens.Validate(malformed, now) == null, "Malformed tokens do not escape validation.");
        try { _ = new TokenService("weak", TimeSpan.FromHours(1)); throw new Exception("Expected weak-key rejection."); }
        catch (ArgumentException) { assertions++; }
        string ns = "hosting_" + Guid.NewGuid().ToString("N");
        await using var bus = new RedisStreamBus(new MessagingOptions { Namespace = ns, RedisConfiguration = redis, PartitionCount = 2, PollMilliseconds = 10 });
        var settings = new ServiceSettings { Role = "gateway", Namespace = ns, RedisConfiguration = redis, PartitionCount = 2,
            Partitions = [0, 1], TokenKey = secret, RequestTimeoutSeconds = 5 };
        var gateway = new CommandGateway(settings, bus, NullLogger.Instance);
        CommandResult invalidOperation = (await gateway.DispatchAsync(new GatewayRequest { Service = "player", Type = "player.get", Token = token }, "host-alice", "session", CancellationToken.None)).Result;
        Check(!invalidOperation.Success && invalidOperation.Code == "invalid_operation_id", "Ingress requires stable operation IDs.");
        CommandResult noToken = (await gateway.DispatchAsync(new GatewayRequest { OperationId = "notoken", Service = "player", Type = "player.get" }, "host-alice", "session", CancellationToken.None)).Result;
        Check(!noToken.Success && noToken.Code == "unauthenticated", "Gameplay requires authentication.");
        CommandResult noSession = (await gateway.DispatchAsync(new GatewayRequest { OperationId = "nosession", Service = "player", Type = "player.get", Token = token }, null, null, CancellationToken.None)).Result;
        Check(!noSession.Success && noSession.Code == "session_required", "Authenticated gameplay requires an opened player session.");
        CommandResult internalAttempt = (await gateway.DispatchAsync(new GatewayRequest { OperationId = "forgedinternal", Service = "player", Type = "player.reserveMembership", Token = token }, "host-alice", "session", CancellationToken.None)).Result;
        Check(!internalAttempt.Success && internalAttempt.Code == "forbidden", "Public ingress cannot invoke internal domain commands.");
        CommandResult fakeSession = (await gateway.DispatchAsync(new GatewayRequest { OperationId = "fakesession", Service = "player", Type = "player.get", Token = token }, "host-bob", "session", CancellationToken.None)).Result;
        Check(!fakeSession.Success && fakeSession.Code == "session_required", "A connection session cannot be reused with another player's token.");

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var captured = new ConcurrentQueue<CommandEnvelope>();
        Task worker = bus.RunCommandsAsync("player", [0, 1], "host-test", (delivery, cancellation) =>
        {
            captured.Enqueue(WireJson.Deserialize<CommandEnvelope>(delivery.Payload));
            return Task.FromResult(WireJson.Serialize(CommandResult.Ok()));
        }, stop.Token);
        try
        {
            var request = new GatewayRequest { OperationId = "boundary-check", Service = "player", Type = "player.get", Token = token,
                EntityId = "host-victim", Sequence = 1,
                Payload = new JsonObject { ["actorPlayerId"] = "host-victim", ["sourceService"] = "auth", ["internal"] = true } };
            CommandResult result = (await gateway.DispatchAsync(request, "host-alice", "session", stop.Token)).Result;
            Check(result.Success && captured.TryPeek(out _), "A valid public command reaches the worker.");
            captured.TryDequeue(out CommandEnvelope? delivered);
            Check(delivered is not null && delivered.EntityId == "host-alice" && delivered.Payload["actorPlayerId"]!.GetValue<string>() == "host-alice",
                "Gateway overwrites player identity using the authenticated principal.");
            Check(delivered is not null && !delivered.Internal && delivered.SourceService == "gateway" && delivered.SourceEntityId == "host-alice",
                "Public payload fields cannot override trusted source metadata.");
        }
        finally
        {
            stop.Cancel();
            try { await worker; } catch (OperationCanceledException) { }
        }
        try
        {
            var insecure = new CommandGateway(settings with { ListenAddress = "0.0.0.0", AllowPlaintextLoopback = true }, bus, NullLogger.Instance);
            await insecure.RunAsync(CancellationToken.None);
            throw new Exception("Expected non-loopback plaintext rejection.");
        }
        catch (InvalidOperationException) { assertions++; }
        return assertions;
    }
}
