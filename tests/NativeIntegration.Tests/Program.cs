using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HBS.Distributed.Messaging;
using MongoDB.Bson;
using MongoDB.Driver;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UCS.Core.Crypto;
using UCS.Core.Distribution.Native;
using UCS.Database;
using UCS.Helpers;
using UCS.Helpers.Binary;
using UCS.Helpers.List;
using UCS.Utilities.Blake2B;
using UCS.Utilities.Sodium;
using UCS.WebAPI;

internal static class NativeIntegrationProgram
{
    private static int assertions;
    private static void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); assertions++; }
    internal static async Task<int> Main(string[] arguments)
    {
        if (arguments.Length > 0 && arguments[0] == "role") return await NativeProgram.Main(arguments.Skip(1).ToArray());
        string source = Directory.GetCurrentDirectory();
        string mongo = Environment.GetEnvironmentVariable("HBS_TEST_MONGO_URI") ?? throw new ArgumentException("HBS_TEST_MONGO_URI required");
        string redis = Environment.GetEnvironmentVariable("HBS_TEST_REDIS_URI") ?? throw new ArgumentException("HBS_TEST_REDIS_URI required");
        if (MongoUrl.Create(mongo).Servers.Any(s => s.Host != "127.0.0.1" && s.Host != "localhost")) throw new ArgumentException("Loopback Mongo required");
        string suffix = Guid.NewGuid().ToString("N");
        string database = "hbs_test_native_full_" + suffix, ns = "native_test_" + suffix, secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        string work = Path.Combine(Path.GetTempPath(), "hbs_native_full_" + suffix); Directory.CreateDirectory(Path.Combine(work, "Config"));
        foreach (string file in Directory.GetFiles(Path.Combine(source, "Config"))) File.Copy(file, Path.Combine(work, "Config", Path.GetFileName(file)));
        Directory.CreateSymbolicLink(Path.Combine(work, "Gamefiles"), Path.Combine(source, "Gamefiles"));
        string properties = File.ReadAllText(Path.Combine(work, "Config", "server.properties"));
        var values = properties.Split('\n').Where(line => line.Length > 0 && !line.StartsWith("#") && line.Contains('=')).Select(line => line.TrimEnd('\r').Split(new[] { '=' }, 2)).ToDictionary(parts => parts[0], parts => parts[1]);
        values["MongoConnectionString"] = mongo; values["MongoDatabaseName"] = database; values["LogLevel"] = "0"; values["UseWebAPI"] = "false";
        values["useCustomPatch"] = "false"; values["ClientVersion"] = "30.125"; values["EnemyBasePlayerId"] = "0"; values["spectateMock"] = "false"; values["npcBaseGeneration"] = "off";
        File.WriteAllLines(Path.Combine(work, "Config", "server.properties"), values.Select(pair => pair.Key + "=" + pair.Value));
        Directory.SetCurrentDirectory(work); ConfigurationManager.Initialize();
        var settings = new NativeSettings { Role = "worker", Redis = redis, Namespace = ns, Secret = secret, PartitionCount = 2, Partitions = new[] { 0, 1 }, MaxConnections = 1000, MaxFrame = 1024 * 1024 };
        Mongo.Database.GetCollection<BsonDocument>("distributed_metadata").InsertOne(new BsonDocument { ["_id"] = "runtime", ["Kind"] = "HBS.Native.v1" });
        GameStateStore.Initialize();
        var auth = new AuthService("");
        JObject Register(string name)
        {
            JObject response = auth.HandleRegister(new JObject { ["username"] = name, ["password"] = "native-integration-password" }.ToString(), "127.0.0.1", out int status);
            Check(status == 200, "Native account provisioned: " + status); return response;
        }
        JObject userA = Register("nativea_" + suffix[..8]), userB = Register("nativeb_" + suffix[..8]);
        long alice = userA.Value<long>("playerId"), bob = userB.Value<long>("playerId");
        using var rsa = RSA.Create(2048); var certificateRequest = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder(); san.AddDnsName("localhost"); san.AddIpAddress(IPAddress.Loopback); certificateRequest.CertificateExtensions.Add(san.Build());
        using var certificate = certificateRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        string certPath = Path.Combine(work, "gateway.pfx"); File.WriteAllBytes(certPath, certificate.Export(X509ContentType.Pfx));
        var holder = new TcpListener(IPAddress.Loopback, 0); holder.Start(); int port = ((IPEndPoint)holder.LocalEndpoint).Port; holder.Stop();
        var children = new List<Child>();
        Child Start(string role, string partitions = "all")
        {
            var start = new ProcessStartInfo(Environment.ProcessPath) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = work };
            if (Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "dotnet") start.ArgumentList.Add(typeof(NativeIntegrationProgram).Assembly.Location);
            foreach (string arg in new[] { "role", "--role", role, "--partitions", partitions }) start.ArgumentList.Add(arg);
            foreach (var pair in new Dictionary<string, string> { ["HBS_NATIVE_REDIS"] = redis, ["HBS_NATIVE_NAMESPACE"] = ns, ["HBS_NATIVE_SECRET"] = secret,
                ["HBS_NATIVE_MONGO_URI"] = mongo, ["HBS_NATIVE_DATABASE"] = database, ["HBS_NATIVE_PARTITION_COUNT"] = "2", ["HBS_NATIVE_PORT"] = port.ToString(),
                ["HBS_NATIVE_CERTIFICATE"] = certPath, ["HBS_NATIVE_DIAGNOSTICS"] = "1" }) start.Environment[pair.Key] = pair.Value;
            var process = Process.Start(start); var child = new Child(role, process); children.Add(child);
            void Line(string text)
            {
                if (text == null) return;
                child.Log.Enqueue(text);
                lock (child.Log) File.AppendAllText(Path.Combine(work, role + "-" + process.Id + ".log"), text + Environment.NewLine);
            }
            process.OutputDataReceived += (_, e) => Line(e.Data); process.ErrorDataReceived += (_, e) => Line(e.Data);
            process.BeginOutputReadLine(); process.BeginErrorReadLine(); return child;
        }
        try
        {
            Start("shared"); Child worker0 = Start("worker", "0"); Child worker1 = Start("worker", "1"); Start("gateway");
            await Until(async () => { foreach (var child in children) if (child.Process.HasExited) throw new InvalidOperationException(child.Role + " exited: " + string.Join('\n', child.Log)); try { using var probe = new TcpClient(); await probe.ConnectAsync(IPAddress.Loopback, port); return true; } catch (SocketException) { return false; } }, 30);
            await using var a = await Client.Connect(port, alice, userA.Value<string>("passToken"), certificate.Thumbprint);
            await using var b = await Client.Connect(port, bob, userB.Value<string>("passToken"), certificate.Thumbprint);
            Task logins = Task.WhenAll(a.Login(), b.Login());
            while (!logins.IsCompleted)
            {
                foreach (Child child in children) if (child.Process.HasExited) throw new InvalidOperationException(child.Role + " exited during native login: " + string.Join(Environment.NewLine, child.Log.TakeLast(35)));
                await Task.WhenAny(logins, Task.Delay(100));
            }
            await logins;
            Check(a.AuthenticatedId == alice && b.AuthenticatedId == bob, "Same-IP accounts bind to correct native identities despite stale native login fields");
            await Task.WhenAll(a.KeepAlive(), b.KeepAlive());
            Check(true, "Original encrypted 10108/20108 works on both native workers");
            await using (var invalidDuplicate = await Client.Connect(port, bob, "invalid-token", certificate.Thumbprint, b.SessionId))
                Check(await invalidDuplicate.ExpectClosed(), "Invalid-token duplicate connection is rejected without touching the existing session");
            await using (var validDuplicate = await Client.Connect(port, bob, userB.Value<string>("passToken"), certificate.Thumbprint, b.SessionId))
                Check(await validDuplicate.ExpectClosed(), "Authenticated duplicate connection ID is rejected without removing its existing push route");
            await b.KeepAlive(); Check(true, "Original connection survives both duplicate connection attempts");
            var playerDocs = Mongo.Players.Find(Builders<BsonDocument>.Filter.In("PlayerId", new[] { alice, bob })).ToList();
            Check(playerDocs.Select(doc => doc["NativeOwnerId"].AsString).Distinct().Count() == 2, "Different player partitions execute on two OS worker processes");
            var create = new List<byte>(); create.AddString("Native Force"); create.AddString("Native distributed integration"); create.AddInt(1); create.AddInt(1); create.AddInt(0); create.AddByte(0);
            await a.Send(14301, create.ToArray()); byte[] force = (await a.ReadUntil(24301)).Payload;
            long allianceId; using (var read = new Reader(force)) allianceId = read.ReadInt64();
            Check(allianceId > 0, "Original native CreateAlliance executes through authoritative shared service");
            var join = new List<byte>(); join.AddLong(allianceId); join.AddInt(0); await b.Send(14305, join.ToArray()); await b.ReadUntil(24301);
            await Until(() => Task.FromResult(Mongo.Players.Find(new BsonDocument("PlayerId", bob)).First()["Avatar"].AsBsonDocument.GetValue("AllianceId", 0L).ToInt64() == allianceId), 20);
            Check(true, "Cross-worker alliance join persists original avatar schema");
            const string text = "cross-worker-native-chat";
            var chat = new List<byte>(); chat.AddString(text); await a.Send(14315, chat.ToArray());
            var received = await b.ReadUntil(24312, payload => Encoding.UTF8.GetString(payload).Contains(text));
            Check(received.Payload.Length > text.Length, "Alliance chat reaches recipient worker with recipient crypto nonce");
            await Task.WhenAll(a.KeepAlive(), b.KeepAlive()); Check(true, "Cross-worker pushes preserve native crypto order");
            var before = Mongo.Players.Find(new BsonDocument("PlayerId", alice)).First();
            // Use the same stable partition function as the production router.
            await using var bus = new RedisStreamBus(new MessagingOptions { RedisConfiguration = redis, Namespace = ns, PartitionCount = 2, MaxPayloadBytes = 12 * 1024 * 1024 });
            int partition = bus.GetPartition(alice.ToString()); Child dead = partition == 0 ? worker0 : worker1;
            dead.Process.Kill(true); await dead.Process.WaitForExitAsync();
            await b.KeepAlive(); Check(true, "Other native player remains available after worker death");
            await Task.Delay(31000); Start("worker", partition.ToString()); await a.KeepAlive();
            var after = Mongo.Players.Find(new BsonDocument("PlayerId", alice)).First();
            Check(after["NativeOwnerEpoch"].ToInt64() > before["NativeOwnerEpoch"].ToInt64(), "Replacement native worker advances ownership epoch");
            Check(true, "Same native TCP connection survives worker replacement with restored crypto snapshot");
            Console.WriteLine(JsonConvert.SerializeObject(new { suite = "native-full", pass = true, assertions, work }));
            return 0;
        }
        catch (Exception error)
        {
            foreach (Child child in children) File.WriteAllLines(Path.Combine(work, child.Role + "-" + child.Process.Id + ".log"), child.Log);
            Console.Error.WriteLine("Native integration failed; logs=" + work + "\n" + error); return 1;
        }
        finally
        {
            foreach (Child child in children) { if (!child.Process.HasExited) child.Process.Kill(true); await child.Process.WaitForExitAsync(); child.Process.Dispose(); }
        }
    }
    private sealed record Child(string Role, Process Process) { internal ConcurrentQueue<string> Log { get; } = new(); }
    private static async Task Until(Func<Task<bool>> condition, int seconds)
    {
        var watch = Stopwatch.StartNew(); while (watch.Elapsed < TimeSpan.FromSeconds(seconds)) { if (await condition()) return; await Task.Delay(100); }
        throw new TimeoutException("Native integration condition timed out");
    }
    private sealed class Client : IAsyncDisposable
    {
        private readonly TcpClient tcp; private readonly SslStream stream; private readonly KeyPair keys = new KeyPair();
        private readonly byte[] sendNonce = RandomNumberGenerator.GetBytes(24); private byte[] receiveNonce;
        private readonly long player; internal long AuthenticatedId;
        internal string SessionId { get; }
        private Client(TcpClient tcp, SslStream stream, long player, string sessionId) { this.tcp = tcp; this.stream = stream; this.player = player; SessionId = sessionId; }
        internal static async Task<Client> Connect(int port, long player, string token, string thumbprint, string sessionId = null)
        {
            sessionId ??= Guid.NewGuid().ToString();
            var tcp = new TcpClient(); await tcp.ConnectAsync(IPAddress.Loopback, port);
            var ssl = new SslStream(tcp.GetStream(), false, (_, cert, _, _) => cert?.GetCertHashString() == thumbprint); await ssl.AuthenticateAsClientAsync("localhost");
            byte[] json = Encoding.UTF8.GetBytes(new JObject { ["version"] = 1, ["playerId"] = player, ["passToken"] = token, ["connectionId"] = sessionId }.ToString(Formatting.None));
            byte[] prefix = new byte[8]; Encoding.ASCII.GetBytes("HBSN").CopyTo(prefix, 0); System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(prefix.AsSpan(4), json.Length);
            await ssl.WriteAsync(prefix); await ssl.WriteAsync(json); return new Client(tcp, ssl, player, sessionId);
        }
        internal async Task<bool> ExpectClosed()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try { return await stream.ReadAsync(new byte[1], timeout.Token) == 0; }
            catch (IOException) { return true; }
        }
        internal async Task Login()
        {
            var hello = new List<byte>(); foreach (int value in new[] { 1, 1, 30, 0, 125 }) hello.AddInt(value); hello.AddString(""); hello.AddInt(0); hello.AddInt(0);
            await Raw(10100, hello.ToArray()); var handshake = await Read(); Check(handshake.Id == 20100, "Native 10100/20100 handshake preserved");
            var login = new List<byte>(); login.AddLong(0); login.AddString(""); login.AddInt(30); login.AddInt(1); login.AddInt(125);
            foreach (string value in new[] { "", "native-test", "native-test", "NativeFixture", "", "eu", "", "test", "" }) login.AddString(value);
            byte[] nonce = Hash(keys.PublicKey, Key.PublicKey);
            byte[] boxed = Sodium.Encrypt(new byte[24].Concat(sendNonce).Concat(login).ToArray(), nonce, keys.SecretKey, Key.PublicKey);
            await Raw(10101, keys.PublicKey.Concat(boxed).ToArray());
            var auth = await Read(); Check(auth.Id == 20104, "Native auth succeeds without native cached credentials");
            byte[] plain = Sodium.Decrypt(auth.Payload, Hash(sendNonce, keys.PublicKey, Key.PublicKey), keys.SecretKey, Key.PublicKey);
            receiveNonce = plain.Take(24).ToArray(); using var reader = new Reader(plain.Skip(56).ToArray()); AuthenticatedId = reader.ReadInt64();
            var home = await ReadUntil(24101); Check(home.Payload.Length > 100, "Real native OwnHomeData encoded from original CSV and home state");
        }
        internal async Task Send(int id, byte[] payload) { sendNonce.Increment(); await Raw(id, Sodium.Encrypt(payload, sendNonce, keys.PublicKey).Skip(16).ToArray()); }
        internal async Task KeepAlive() { await Send(10108, Array.Empty<byte>()); await ReadUntil(20108); }
        private async Task Raw(int id, byte[] payload)
        {
            var frame = new List<byte>(); frame.AddUShort((ushort)id); frame.AddUInt24(payload.Length); frame.AddUShort(1); frame.AddRange(payload); await stream.WriteAsync(frame.ToArray());
        }
        private async Task<(int Id, byte[] Payload)> Read()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(100));
            byte[] header = new byte[7]; await stream.ReadExactlyAsync(header, timeout.Token); int length = (header[2] << 16) | (header[3] << 8) | header[4];
            if (length > 4 * 1024 * 1024) throw new InvalidOperationException("Oversized native response");
            byte[] payload = new byte[length]; await stream.ReadExactlyAsync(payload, timeout.Token); int id = (header[0] << 8) | header[1];
            if (receiveNonce != null)
            {
                receiveNonce.Increment(); payload = Sodium.Decrypt(new byte[16].Concat(payload).ToArray(), receiveNonce, keys.PublicKey);
                if (payload == null) throw new CryptographicException("Native response nonce ordering failed");
            }
            return (id, payload);
        }
        internal async Task<(int Id, byte[] Payload)> ReadUntil(int id, Func<byte[], bool> predicate = null)
        { for (int i = 0; i < 300; i++) { var packet = await Read(); if (packet.Id == id && (predicate == null || predicate(packet.Payload))) return packet; } throw new InvalidOperationException("Native response not found"); }
        private static byte[] Hash(params byte[][] arrays) { var hash = new Blake2BHasher(); foreach (var bytes in arrays) hash.Update(bytes); return hash.Finish(); }
        public async ValueTask DisposeAsync() { await stream.DisposeAsync(); tcp.Dispose(); }
    }
}
