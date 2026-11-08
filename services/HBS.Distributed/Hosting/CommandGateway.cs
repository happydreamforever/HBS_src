using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HBS.Distributed.Contracts;
using HBS.Distributed.Domain;
using HBS.Distributed.Messaging;
using StackExchange.Redis;

namespace HBS.Distributed.Hosting;

public sealed record GatewayRequest
{
    public string OperationId { get; init; } = "";
    public string Service { get; init; } = "";
    public string EntityId { get; init; } = "";
    public string Type { get; init; } = "";
    public JsonObject Payload { get; init; } = new();
    public string? Token { get; init; }
    public long? Sequence { get; init; }
}

// The explicit distributed command protocol is length-prefixed UTF-8 JSON over
// TLS. It is not the native v30 game packet codec. Legacy server remains separate.
public sealed class CommandGateway(ServiceSettings settings, RedisStreamBus bus, ILogger logger)
{
    private readonly TokenService tokens = new(settings.TokenKey, TimeSpan.FromSeconds(settings.TokenLifetimeSeconds));
    private readonly ConcurrentDictionary<int, Task> connections = new();
    private int nextConnection;
    private const string RateScript = "local n=redis.call('INCR',KEYS[1]); if n==1 then redis.call('EXPIRE',KEYS[1],60) end; return n";

    public async Task RunAsync(CancellationToken ct)
    {
        IPAddress listen = IPAddress.Parse(settings.ListenAddress);
        if (settings.TlsCertificatePath == null && !(settings.AllowPlaintextLoopback && IPAddress.IsLoopback(listen)))
            throw new InvalidOperationException("A TLS certificate is required, except explicitly permitted loopback tests");
        using X509Certificate2? certificate = settings.TlsCertificatePath == null ? null : new(settings.TlsCertificatePath, settings.TlsCertificatePassword);
        using var redis = await ConnectionMultiplexer.ConnectAsync(settings.RedisConfiguration);
        using var slots = new SemaphoreSlim(settings.MaxConnections);
        var listener = new TcpListener(listen, settings.GatewayPort);
        listener.Start(512);
        logger.LogInformation("Distributed command gateway listening on {Address}:{Port}", settings.ListenAddress, settings.GatewayPort);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client = await listener.AcceptTcpClientAsync(ct);
                if (!await slots.WaitAsync(0, ct)) { client.Dispose(); continue; }
                int id = Interlocked.Increment(ref nextConnection);
                Task task = ServeAndReleaseAsync(client, certificate, redis.GetDatabase(), slots, ct);
                connections[id] = task;
                _ = task.ContinueWith(_ => { connections.TryRemove(id, out Task? _); }, CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            listener.Stop();
            await Task.WhenAll(connections.Values);
        }
    }
    private async Task ServeAndReleaseAsync(TcpClient client, X509Certificate2? certificate, IDatabase redis, SemaphoreSlim slots, CancellationToken ct)
    {
        try
        {
            using (client)
            {
                client.NoDelay = true;
                Stream stream = client.GetStream();
                if (certificate != null)
                {
                    var tls = new SslStream(stream, leaveInnerStreamOpen: false);
                    stream = tls;
                    using var handshake = CancellationTokenSource.CreateLinkedTokenSource(ct); handshake.CancelAfter(TimeSpan.FromSeconds(5));
                    await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate,
                        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13 }, handshake.Token);
                }
                using (stream)
                {
                    string? session = null, sessionPlayer = null;
                    string remote = ((IPEndPoint)client.Client.RemoteEndPoint!).Address.ToString();
                    string remoteHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(remote)));
                    while (!ct.IsCancellationRequested)
                    {
                        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct); idle.CancelAfter(TimeSpan.FromMinutes(2));
                        byte[] header = new byte[4];
                        int first = await stream.ReadAsync(header.AsMemory(0, 1), idle.Token);
                        if (first == 0) break;
                        await stream.ReadExactlyAsync(header.AsMemory(1), idle.Token);
                        int length = BinaryPrimitives.ReadInt32BigEndian(header);
                        if (length < 2 || length > settings.MaxFrameBytes) break;
                        byte[] body = new byte[length];
                        await stream.ReadExactlyAsync(body, idle.Token);
                        CommandResult result;
                        try
                        {
                            GatewayRequest request = WireJson.Deserialize<GatewayRequest>(Encoding.UTF8.GetString(body));
                            long count = (long)await redis.ScriptEvaluateAsync(RateScript,
                                [(RedisKey)$"hbs:{{{settings.Namespace}-admission-{remoteHash}}}:requests"], []);
                            if (count > settings.RequestsPerMinute) result = CommandResult.Reject("rate_limited");
                            else
                            {
                                if (request.Service == "auth")
                                {
                                    long attempts = (long)await redis.ScriptEvaluateAsync(RateScript,
                                        [(RedisKey)$"hbs:{{{settings.Namespace}-admission-{remoteHash}}}:auth"], []);
                                    if (attempts > 10) { await WriteAsync(stream, CommandResult.Reject("rate_limited"), ct); continue; }
                                }
                                (result, string? openedPlayer, string? openedSession) = await DispatchAsync(request, sessionPlayer, session, ct);
                                if (openedSession != null) { session = openedSession; sessionPlayer = openedPlayer; }
                            }
                        }
                        catch (QueueCapacityException) { result = CommandResult.Reject("overloaded"); }
                        catch (Exception error) when (error is JsonException or InvalidOperationException or ArgumentException or OverflowException or NullReferenceException)
                        { result = CommandResult.Reject("invalid_request"); }
                        catch (TimeoutException) { result = CommandResult.Reject("outcome_unknown_retry_same_operation"); }
                        catch (RedisException) { result = CommandResult.Reject("service_unavailable"); }
                        await WriteAsync(stream, result, ct);
                    }
                }
            }
        }
        catch (Exception error) when (error is IOException or SocketException or AuthenticationException or OperationCanceledException or RedisException)
        { logger.LogDebug("Gateway connection ended: {ErrorType}", error.GetType().Name); }
        finally { slots.Release(); }
    }
    public async Task<(CommandResult Result, string? Player, string? Session)> DispatchAsync(GatewayRequest request, string? sessionPlayer, string? session, CancellationToken ct)
    {
        if (request.Payload == null || string.IsNullOrWhiteSpace(request.OperationId) || request.OperationId.Length > 96)
            return (CommandResult.Reject("invalid_operation_id"), null, null);
        if (request.Service == "auth")
        {
            if (request.Type is not ("auth.register" or "auth.login")) return (CommandResult.Reject("forbidden"), null, null);
            string username = request.Payload["username"]?.GetValue<string>()?.ToLowerInvariant() ?? "";
            if (!System.Text.RegularExpressions.Regex.IsMatch(username, "^[a-z0-9_.-]{3,32}$"))
                return (CommandResult.Reject("invalid_credentials_format"), null, null);
            var auth = new CommandEnvelope { Service = "auth", EntityId = username, OperationId = "auth:" + username + ":" + request.OperationId, Type = request.Type,
                Payload = new JsonObject { ["username"] = username, ["password"] = request.Payload["password"]?.DeepClone() }, Deadline = DateTimeOffset.UtcNow.AddSeconds(settings.RequestTimeoutSeconds) };
            return (await SendAsync(AuthPayloadCipher.Seal(auth, settings.TokenKey), ct), null, null);
        }
        string? player = tokens.Validate(request.Token, DateTimeOffset.UtcNow);
        if (player == null) return (CommandResult.Reject("unauthenticated"), null, null);
        if (request.Service == "player" && request.Type == "session.open")
        {
            string generated = Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(settings.TokenKey),
                Encoding.UTF8.GetBytes(player + ":" + request.OperationId)))[..32];
            var open = new CommandEnvelope { Service = "player", EntityId = player, OperationId = PublicOperationId(player, request.OperationId), Type = "session.open",
                Internal = true, SourceService = "gateway", SourceEntityId = player, SessionId = generated, Sequence = 0,
                Payload = new JsonObject { ["actorPlayerId"] = player }, Deadline = DateTimeOffset.UtcNow.AddSeconds(settings.RequestTimeoutSeconds) };
            CommandResult result = await SendAsync(open, ct);
            if (!result.Success) return (result, null, null);
            var data = (JsonObject)result.Data.DeepClone(); data["sessionId"] = generated;
            return (result with { Data = data }, player, generated);
        }
        bool operationRead = request.Type == "operation.get" && request.Service is "player" or "alliance" or "battle";
        bool publicDomain = DomainRouter.IsPublicCommand(request.Service, request.Type);
        bool publicRead = request.Service == "rankings" && request.Type == "rankings.get"
            || request.Service == "notifications" && request.Type is "inbox.get" or "inbox.ack";
        if (!publicDomain && !publicRead && !operationRead) return (CommandResult.Reject("forbidden"), null, null);
        if (session == null || sessionPlayer != player) return (CommandResult.Reject("session_required"), null, null);
        string entity = request.Service is "player" or "notifications" ? player : request.EntityId;
        var payload = (JsonObject)request.Payload.DeepClone(); payload["actorPlayerId"] = player;
        if (operationRead)
        {
            if (payload["operationId"] is not JsonValue operationValue || !operationValue.TryGetValue<string>(out string? lookup) || string.IsNullOrWhiteSpace(lookup) || lookup.Length > 96)
                return (CommandResult.Reject("invalid_operation_id"), null, null);
            payload["operationId"] = PublicOperationId(player, lookup);
        }
        string operationId = PublicOperationId(player, request.OperationId);
        var command = new CommandEnvelope { Service = request.Service, EntityId = entity, OperationId = operationId, Type = request.Type,
            Payload = payload, SessionId = session, Sequence = request.Sequence,
            SourceService = "gateway", SourceEntityId = player, Deadline = DateTimeOffset.UtcNow.AddSeconds(settings.RequestTimeoutSeconds) };
        if (!operationRead && request.Service is "alliance" or "battle")
        {
            CommandResult authorized = await SendAsync(new CommandEnvelope { Service = "player", EntityId = player,
                OperationId = "authorize:" + operationId, Type = "player.authorize", SessionId = session, Sequence = request.Sequence,
                SourceService = "gateway", SourceEntityId = player,
                Payload = new JsonObject { ["actorPlayerId"] = player, ["targetService"] = request.Service,
                    ["targetEntity"] = entity, ["targetType"] = request.Type, ["targetOperationId"] = operationId, ["targetPayload"] = payload.DeepClone() } }, ct);
            if (!authorized.Success) return (authorized, null, null);
            command = command with { Internal = true, SourceService = "player", SourceEntityId = player, SessionId = null, Sequence = null };
        }
        return (await SendAsync(command, ct), null, null);
    }
    private static string PublicOperationId(string player, string operation) => "user:" + player + ":" + operation;
    private async Task<CommandResult> SendAsync(CommandEnvelope command, CancellationToken ct) => WireJson.Deserialize<CommandResult>(
        await bus.RequestAsync(command.Service, command.EntityId, command.OperationId, WireJson.Serialize(command), TimeSpan.FromSeconds(settings.RequestTimeoutSeconds), ct));
    private static async Task WriteAsync(Stream stream, CommandResult result, CancellationToken ct)
    {
        byte[] payload = Encoding.UTF8.GetBytes(WireJson.Serialize(result));
        if (payload.Length > 1048576) throw new IOException("Response exceeds send limit");
        byte[] header = new byte[4]; BinaryPrimitives.WriteInt32BigEndian(header, payload.Length);
        using var write = CancellationTokenSource.CreateLinkedTokenSource(ct); write.CancelAfter(TimeSpan.FromSeconds(10));
        await stream.WriteAsync(header, write.Token); await stream.WriteAsync(payload, write.Token);
    }
}
