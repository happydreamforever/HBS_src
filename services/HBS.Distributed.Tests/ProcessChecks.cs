using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using HBS.Distributed.Contracts;
using HBS.Distributed.Domain;
using HBS.Distributed.Hosting;
using HBS.Distributed.Messaging;
using MongoDB.Bson;
using MongoDB.Driver;

namespace HBS.Distributed.Tests;

public static class ProcessChecks
{
    public static async Task<int> RunAsync(string mongo, string redis)
    {
        int checks = 0;
        void Check(bool condition, string message) { if (!condition) throw new Exception(message); checks++; }
        string suffix = Guid.NewGuid().ToString("N");
        string database = "hbs_test_dist_process_" + suffix;
        string ns = "process_" + suffix;
        string key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        string folder = Path.Combine(Path.GetTempPath(), "hbs_dist_process_" + suffix); Directory.CreateDirectory(folder);
        string catalog = Path.Combine(folder, "catalog.json"), certPath = Path.Combine(folder, "gateway.pfx");
        var fixture = new DomainCatalog { Buildings = new() { ["hq"] = new() { new() { Gold = 100, Wood = 100, DurationSeconds = 1, Defense = 20 } } }, BattleLifetimeSeconds = 30 };
        await File.WriteAllTextAsync(catalog, WireJson.Serialize(fixture));
        using RSA rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder(); san.AddDnsName("localhost"); san.AddIpAddress(IPAddress.Loopback); request.CertificateExtensions.Add(san.Build());
        using X509Certificate2 cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        await File.WriteAllBytesAsync(certPath, cert.Export(X509ContentType.Pfx));
        using var portHolder = new TcpListener(IPAddress.Loopback, 0); portHolder.Start(); int port = ((IPEndPoint)portHolder.LocalEndpoint).Port; portHolder.Stop();
        var children = new List<Child>();
        Child Start(string role, string partitions = "all", bool replay = false)
        {
            var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            if (Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "dotnet") start.ArgumentList.Add(typeof(ProcessChecks).Assembly.Location);
            foreach (string arg in new[] { "role", "--role", role, "--partitions", partitions }) start.ArgumentList.Add(arg);
            var values = new Dictionary<string, string> { ["HBS_MONGO_URI"] = mongo, ["HBS_REDIS"] = redis, ["HBS_DATABASE"] = database,
                ["HBS_NAMESPACE"] = ns, ["HBS_TOKEN_KEY"] = key, ["HBS_PARTITION_COUNT"] = "2", ["HBS_REQUEST_TIMEOUT"] = "10",
                ["HBS_PORT"] = port.ToString(), ["HBS_TLS_CERTIFICATE"] = certPath, ["HBS_DOMAIN_CATALOG"] = catalog,
                ["HBS_REQUESTS_PER_MINUTE"] = "6000" };
            if (replay) { values["HBS_REPLAY_FROM"] = "1970-01-01T00:00:00Z"; values["HBS_REPLAY_ONLY"] = "true"; }
            foreach (var value in values) start.Environment[value.Key] = value.Value;
            var process = Process.Start(start)!; var child = new Child(role, process); children.Add(child);
            process.OutputDataReceived += (_, e) => { if (e.Data != null) child.Log.Enqueue(e.Data); };
            process.ErrorDataReceived += (_, e) => { if (e.Data != null) child.Log.Enqueue(e.Data); };
            process.BeginOutputReadLine(); process.BeginErrorReadLine(); return child;
        }
        try
        {
            foreach (string role in new[] { "auth", "alliance", "battle", "jobs", "scheduler", "rankings", "notifications" }) Start(role);
            Child player0 = Start("player", "0"); Start("player", "1"); Start("gateway");
            await using var bus = new RedisStreamBus(new MessagingOptions { RedisConfiguration = redis, Namespace = ns, PartitionCount = 2 });
            await Until(async () =>
            {
                foreach (var child in children) if (child.Process.HasExited) throw new Exception(child.Role + " exited: " + string.Join('\n', child.Log));
                try { using var connection = new TcpClient(); await connection.ConnectAsync(IPAddress.Loopback, port); return true; } catch (SocketException) { return false; }
            }, TimeSpan.FromSeconds(30));
            string Name(int partition)
            {
                for (int i = 0; ; i++)
                {
                    string name = "u" + suffix[..6] + i;
                    long id = BinaryPrimitives.ReadInt64BigEndian(SHA256.HashData(Encoding.UTF8.GetBytes(name))) & long.MaxValue;
                    if (bus.GetPartition(id.ToString()) == partition) return name;
                }
            }
            await using var a = await Client.ConnectAsync(port, cert.Thumbprint);
            await using var b = await Client.ConnectAsync(port, cert.Thumbprint);
            async Task<(string Player, string Token)> Register(Client client, string name)
            {
                CommandResult registered = await client.Send(new GatewayRequest { Service = "auth", Type = "auth.register", OperationId = Guid.NewGuid().ToString("N"),
                    Payload = new JsonObject { ["username"] = name, ["password"] = "integration-password-2026" } });
                Check(registered.Success, "Account registration: " + registered.Code);
                return (registered.Data["playerId"]!.GetValue<string>(), registered.Data["token"]!.GetValue<string>());
            }
            var alice = await Register(a, Name(0)); var bob = await Register(b, Name(1));
            a.Token = alice.Token; b.Token = bob.Token;
            async Task Open(Client client)
            {
                await Until(async () => (await client.Send(new GatewayRequest { Service = "player", Type = "session.open", OperationId = Guid.NewGuid().ToString("N"), Token = client.Token })).Success, TimeSpan.FromSeconds(20));
            }
            await Open(a); await Open(b);
            long seqA = 0, seqB = 0;
            async Task<CommandResult> Player(Client client, string type, JsonObject? payload = null, bool first = true)
            {
                long sequence = client == a ? ++seqA : ++seqB;
                return await client.Send(new GatewayRequest { Service = "player", Type = type, OperationId = Guid.NewGuid().ToString("N"),
                    Token = client.Token, Sequence = sequence, Payload = payload ?? new() });
            }
            CommandResult state = await Player(a, "player.get");
            Check(state.Success && state.Data["resources"]!["gold"]!.GetValue<long>() == 1000, "Player is provisioned through outbox");
            Check((await Player(b, "player.get")).Success, "Two player partitions served by separate processes");
            string upgradeId = Guid.NewGuid().ToString("N"); long upgradeSequence = ++seqA;
            var upgrade = new GatewayRequest { Service = "player", Type = "player.upgrade", OperationId = upgradeId, Sequence = upgradeSequence,
                Token = a.Token, Payload = new JsonObject { ["building"] = "hq", ["goldCost"] = 0 } };
            Check((await a.Send(upgrade)).Success, "Upgrade committed");
            CommandResult duplicate = await a.Send(upgrade);
            Check(duplicate.Success && duplicate.Duplicate, "Same operation returns durable receipt");
            await Until(async () =>
            {
                CommandResult current = await Player(a, "player.get");
                return current.Success && current.Data["buildings"]!["hq"]!["level"]!.GetValue<long>() == 1;
            }, TimeSpan.FromSeconds(20));
            state = await Player(a, "player.get");
            Check(state.Data["resources"]!["gold"]!.GetValue<long>() == 900, "Duplicate operation never spends twice; scheduler completes upgrade");
            string allianceId = "alliance_" + suffix;
            CommandResult created = await a.Send(new GatewayRequest { Service = "alliance", EntityId = allianceId, Type = "alliance.create",
                OperationId = Guid.NewGuid().ToString("N"), Sequence = ++seqA, Token = a.Token, Payload = new JsonObject { ["name"] = "Integration" } });
            Check(created.Success, "Owner authorizes and durably dispatches alliance creation: " + created.Code);
            await Until(async () =>
            {
                CommandResult current = await Player(a, "player.get");
                return current.Success && current.Data["allianceId"]?.GetValue<string>() == allianceId;
            }, TimeSpan.FromSeconds(20));
            Check(true, "Alliance membership saga commits player-side ownership");
            CommandResult ranking = await a.Send(new GatewayRequest { Service = "rankings", EntityId = "global", Type = "rankings.get",
                Token = a.Token, OperationId = Guid.NewGuid().ToString("N") });
            Check(ranking.Success, "Ranking query served by separate projection role");
            CommandResult inbox = await a.Send(new GatewayRequest { Service = "notifications", Type = "inbox.get", Token = a.Token,
                OperationId = Guid.NewGuid().ToString("N") });
            Check(inbox.Success, "Durable notification inbox served independently");
            CommandResult forbidden = await a.Send(new GatewayRequest { Service = "player", Type = "player.settleBattle", Token = a.Token,
                OperationId = Guid.NewGuid().ToString("N"), Payload = new JsonObject { ["won"] = true } });
            Check(!forbidden.Success && forbidden.Code == "forbidden", "Client cannot invoke internal rewards");
            // Exercise a durable battle across the gateway, player workers,
            // battle coordinator and replay job roles. The combat result below
            // is an explicitly trusted integration fixture, never a product validator.
            async Task<CommandResult> Battle(string battleId, string type, JsonObject? payload = null)
            {
                return await a.Send(new GatewayRequest { Service = "battle", EntityId = battleId, Type = type,
                    OperationId = Guid.NewGuid().ToString("N"), Sequence = ++seqA, Token = a.Token, Payload = payload ?? new() });
            }
            string battleId = "battle_" + suffix;
            CommandResult started = await Battle(battleId, "battle.start", new JsonObject { ["defenderPlayerId"] = bob.Player });
            Check(started.Success, "Battle coordinator receives owner-authorized start: " + started.Code);
            await Until(async () =>
            {
                CommandResult current = await Battle(battleId, "battle.get");
                return current.Success && current.Data["status"]?.GetValue<string>() == "ready";
            }, TimeSpan.FromSeconds(20));
            Check(true, "Both player processes reserve battle participants");
            state = await Player(a, "player.get");
            Check(state.Data["resources"]!["gold"]!.GetValue<long>() == 890, "Battle reserves only the catalog attack cost");
            CommandResult finished = await Battle(battleId, "battle.finish", new JsonObject { ["won"] = true, ["goldReward"] = 999999,
                ["replay"] = new JsonArray(new JsonObject { ["command"] = "fixture-deploy", ["tick"] = 1 }) });
            Check(finished.Success && finished.Data["status"]?.GetValue<string>() == "awaitingValidation",
                "Client-supplied victory stays pending trusted validation");
            state = await Player(a, "player.get");
            Check(state.Data["resources"]!["gold"]!.GetValue<long>() == 890, "Client-reported outcome never grants a reward");
            var mongoDatabase = new MongoClient(mongo).GetDatabase(database);
            await Until(async () =>
            {
                var replay = await mongoDatabase.GetCollection<BsonDocument>("jobs_entities").Find(new BsonDocument("_id", battleId)).FirstOrDefaultAsync();
                return replay != null && replay["State"].AsBsonDocument.Contains("sha256");
            }, TimeSpan.FromSeconds(20));
            var storedReplay = await mongoDatabase.GetCollection<BsonDocument>("jobs_entities").Find(new BsonDocument("_id", battleId)).FirstAsync();
            Check(storedReplay["State"]["sha256"].AsString.Length == 64 && storedReplay["State"]["replay"]["battleId"].AsString == battleId,
                "Independent replay job stores bounded replay and content hash");
            var validationFixture = new CommandEnvelope { Service = "battle", EntityId = battleId, Type = "battle.validated",
                OperationId = "fixture-validation:" + suffix, Internal = true, SourceService = "combat", SourceEntityId = battleId,
                Payload = new JsonObject { ["valid"] = true, ["won"] = true } };
            async Task<CommandResult> ValidateFixture() => WireJson.Deserialize<CommandResult>(await bus.RequestAsync(
                "battle", battleId, validationFixture.OperationId, WireJson.Serialize(validationFixture), TimeSpan.FromSeconds(10)));
            Check((await ValidateFixture()).Success, "Trusted validation fixture initiates settlement");
            await Until(async () =>
            {
                CommandResult current = await Battle(battleId, "battle.get");
                return current.Success && current.Data["status"]?.GetValue<string>() == "completed";
            }, TimeSpan.FromSeconds(20));
            Check(true, "Both player effects acknowledge before coordinator completes settlement");
            state = await Player(a, "player.get");
            Check(state.Data["resources"]!["gold"]!.GetValue<long>() == 910 && state.Data["activeBattle"] == null,
                "Attacker receives one catalog reward and releases reservation");
            CommandResult defenderState = await Player(b, "player.get");
            Check(defenderState.Data["resources"]!["gold"]!.GetValue<long>() == 990 && defenderState.Data["activeBattle"] == null,
                "Defender applies its loss once and releases reservation");
            CommandResult repeatedValidation = await ValidateFixture();
            Check(repeatedValidation.Success && repeatedValidation.Duplicate, "Duplicate trusted validation returns its durable receipt");
            state = await Player(a, "player.get");
            Check(state.Data["resources"]!["gold"]!.GetValue<long>() == 910, "Repeated validation does not grant duplicate rewards");
            await using var reconnect = await Client.ConnectAsync(port, cert.Thumbprint); reconnect.Token = a.Token; await Open(reconnect);
            CommandResult lookup = await reconnect.Send(new GatewayRequest { Service = "player", Type = "operation.get", Token = a.Token,
                OperationId = Guid.NewGuid().ToString("N"), Payload = new JsonObject { ["operationId"] = upgradeId } });
            Check(lookup.Success && lookup.Duplicate, "New session recovers old committed result without repeating effect");
            CommandResult stale = await Player(a, "player.get"); Check(!stale.Success && stale.Code == "sequence_conflict", "Old session rejected after reconnect");
            var before = await new MongoClient(mongo).GetDatabase(database).GetCollection<BsonDocument>("player_entities").Find(new BsonDocument("_id", alice.Player)).FirstAsync();
            player0.Process.Kill(true); await player0.Process.WaitForExitAsync();
            Check((await Player(b, "player.get")).Success, "Other partition remains available while one worker is dead");
            await Task.Delay(TimeSpan.FromSeconds(31)); // Wait for authoritative Mongo lease expiry.
            Start("player", "0");
            CommandResult recovered = await reconnect.Send(new GatewayRequest { Service = "player", Type = "player.get", Token = a.Token,
                OperationId = Guid.NewGuid().ToString("N"), Sequence = 1 });
            Check(recovered.Success && recovered.Data["resources"]!["gold"]!.GetValue<long>() == 910, "Replacement worker reloads committed state");
            var after = await new MongoClient(mongo).GetDatabase(database).GetCollection<BsonDocument>("player_entities").Find(new BsonDocument("_id", alice.Player)).FirstAsync();
            Check(after["OwnerEpoch"].ToInt64() > before["OwnerEpoch"].ToInt64(), "Replacement worker advances ownership epoch");
            Child replayProcess = Start("outbox", replay: true);
            await replayProcess.Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Check(replayProcess.Process.ExitCode == 0, "Operator replay command completes successfully");
            await Task.Delay(1000);
            recovered = await reconnect.Send(new GatewayRequest { Service = "player", Type = "player.get", Token = a.Token,
                OperationId = Guid.NewGuid().ToString("N"), Sequence = 2 });
            Check(recovered.Success && recovered.Data["resources"]!["gold"]!.GetValue<long>() == 910,
                "Replayed outboxes cannot reapply upgrades or battle rewards");
            return checks;
        }
        catch
        {
            foreach (Child child in children) await File.WriteAllLinesAsync(Path.Combine(folder, child.Role + "-" + child.Process.Id + ".log"), child.Log);
            Console.Error.WriteLine("Process logs: " + folder); throw;
        }
        finally
        {
            foreach (Child child in children)
            {
                if (!child.Process.HasExited) child.Process.Kill(true);
                await child.Process.WaitForExitAsync(); child.Process.Dispose();
            }
        }
    }
    private sealed record Child(string Role, Process Process) { public ConcurrentQueue<string> Log { get; } = new(); }
    private static async Task Until(Func<Task<bool>> check, TimeSpan timeout)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < timeout) { if (await check()) return; await Task.Delay(100); }
        throw new TimeoutException("Process integration condition timed out");
    }
    private sealed class Client(TcpClient tcp, SslStream stream) : IAsyncDisposable
    {
        public string? Token { get; set; }
        public static async Task<Client> ConnectAsync(int port, string thumbprint)
        {
            var tcp = new TcpClient(); await tcp.ConnectAsync(IPAddress.Loopback, port);
            var tls = new SslStream(tcp.GetStream(), false, (_, certificate, _, _) => certificate?.GetCertHashString() == thumbprint);
            await tls.AuthenticateAsClientAsync("localhost"); return new(tcp, tls);
        }
        public async Task<CommandResult> Send(GatewayRequest request)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            byte[] bytes = Encoding.UTF8.GetBytes(WireJson.Serialize(request)); var header = new byte[4]; BinaryPrimitives.WriteInt32BigEndian(header, bytes.Length);
            await stream.WriteAsync(header, timeout.Token); await stream.WriteAsync(bytes, timeout.Token);
            await stream.ReadExactlyAsync(header, timeout.Token); int length = BinaryPrimitives.ReadInt32BigEndian(header);
            if (length is < 1 or > 1048576) throw new Exception("Invalid response frame");
            bytes = new byte[length]; await stream.ReadExactlyAsync(bytes, timeout.Token);
            return WireJson.Deserialize<CommandResult>(Encoding.UTF8.GetString(bytes));
        }
        public async ValueTask DisposeAsync() { await stream.DisposeAsync(); tcp.Dispose(); }
    }
}
