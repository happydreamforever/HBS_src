using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using Boom.Connection;
using UCS.Core;
using UCS.Core.Network;
using UCS.Helpers;
using UCS.Packets;

internal static class Program
{
    private static int _checks;
    private static readonly string[] Settings = {
        "BOOM_GAME_TLS_PFX", "BOOM_GAME_TLS_PFX_PASSWORD", "BOOM_GAME_TLS_PORT",
        "BOOM_GAME_TLS_MAX_PAYLOAD", "BOOM_GAME_TLS_MAX_CONNECTIONS",
        "BOOM_GAME_TLS_HANDSHAKE_TIMEOUT_SECONDS", "BOOM_GAME_TLS_WRITE_TIMEOUT_SECONDS"
    };

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception(name);
        _checks++;
    }

    private static void Reject(Action action, string name)
    {
        try { action(); }
        catch (ArgumentException) { _checks++; return; }
        throw new Exception("Accepted " + name);
    }

    private static async Task Until(Func<bool> condition)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Condition was not reached");
            await Task.Delay(10);
        }
    }

    private static async Task<T> Bounded<T>(Task<T> task)
    {
        if (await Task.WhenAny(task, Task.Delay(5000)) != task) throw new TimeoutException("I/O timed out");
        return await task;
    }

    private static async Task<byte[]> ReadExact(Stream stream, int count)
    {
        byte[] bytes = new byte[count];
        for (int n = 0; n < count;)
        {
            int got = await Bounded(stream.ReadAsync(bytes, n, count - n));
            if (got == 0) throw new EndOfStreamException();
            n += got;
        }
        return bytes;
    }

    private static byte[] Int(int value) => new[] {
        (byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value
    };

    private static byte[] Hello()
    {
        byte[] payload = new[] { 1, 5, 30, 0, 125, 0, 2, 2 }.SelectMany(Int).ToArray();
        return new byte[] { 0x27, 0x74, 0, 0, (byte)payload.Length, 0, 0 }.Concat(payload).ToArray();
    }

    private static async Task Reply(Stream stream)
    {
        byte[] header = await ReadExact(stream, 7);
        Check(header.SequenceEqual(new byte[] { 0x4e, 0x84, 0, 0, 28, 0, 0 }), "real 20100 header");
        byte[] payload = await ReadExact(stream, 28);
        Check(payload.Take(4).SequenceEqual(Int(24)), "real server nonce length");
    }

    private static int FreePort()
    {
        var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        int port = ((IPEndPoint)socket.LocalEndpoint).Port;
        socket.Stop();
        return port;
    }

    private static SslStream Wrap(TcpClient client, X509Certificate2 certificate) =>
        new SslStream(client.GetStream(), false, (sender, cert, chain, errors) =>
            (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == SslPolicyErrors.None
            && cert != null && cert.GetRawCertData().SequenceEqual(certificate.RawData));

    private static async Task GatewayChecks(X509Certificate2 certificate)
    {
        new MessageFactory();
        Environment.SetEnvironmentVariable("BOOM_GAME_TLS_PORT", FreePort().ToString());
        using var options = HbsTlsOptions.LoadFromEnvironment();
        using var gateway = new Gateway(options);
        Resources.Gateway = gateway;
        int rawPort = ((IPEndPoint)gateway.Listener.LocalEndPoint).Port;
        int rawPool = gateway.ReadPool.Pool.Count;
        byte[] hello = Hello();
        for (int cycle = 0; cycle < 6; cycle++)
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, options.Port);
            using var ssl = Wrap(client, certificate);
            await ssl.AuthenticateAsClientAsync("localhost", null, SslProtocols.Tls12, false);
            await Until(() => gateway.ConnectedSockets == 1);
            Device device = ResourcesManager.GetConnectedClients().Single();
            Check(device.IPAddress == "127.0.0.1", "real TLS peer IP");
            Check(device.Connected && device.IsClientSocketConnected(), "TLS connectivity without raw Available");
            Check(gateway.ReadPool.Pool.Count == rawPool, "TLS does not borrow raw receive args");
            // Fragment header and payload; then coalesce two frames.
            foreach (byte b in hello) await ssl.WriteAsync(new[] { b }, 0, 1);
            await Reply(ssl);
            byte[] pair = hello.Concat(hello).ToArray();
            await ssl.WriteAsync(pair, 0, pair.Length);
            await Reply(ssl);
            await Reply(ssl);
            if (cycle == 0)
            {
                gateway.Disconnect(device.Token.Args);
                gateway.Disconnect(device.Token.Args);
            }
            else ssl.Dispose();
            await Until(() => gateway.ConnectedSockets == 0 && ResourcesManager.GetConnectedClients().Count == 0);
            Check(gateway.ReadPool.Pool.Count == rawPool, "TLS disconnect keeps raw pool intact");
        }
        using (var raw = new TcpClient())
        {
            await raw.ConnectAsync(IPAddress.Loopback, rawPort);
            await raw.GetStream().WriteAsync(hello, 0, hello.Length);
            await Reply(raw.GetStream());
            Check(ResourcesManager.GetConnectedClients().Single().TlsConnection == null, "raw listener remains independent");
        }
        await Until(() => gateway.ConnectedSockets == 0);
        // Stop with both an authenticated TLS session and pending handshake.
        using var active = new TcpClient();
        await active.ConnectAsync(IPAddress.Loopback, options.Port);
        using var activeSsl = Wrap(active, certificate);
        await activeSsl.AuthenticateAsClientAsync("localhost", null, SslProtocols.Tls12, false);
        using var stalled = new TcpClient();
        await stalled.ConnectAsync(IPAddress.Loopback, options.Port);
        await Until(() => gateway.ConnectedSockets == 1);
        await Bounded(Task.Run(() => { gateway.Dispose(); return true; }));
        Check(ResourcesManager.GetConnectedClients().Count == 0 && gateway.ConnectedSockets == 0, "shutdown drains TLS devices");
    }

    private static async Task ListenerChecks(X509Certificate2 certificate)
    {
        Reject(() => new GameTlsListener(new IPEndPoint(IPAddress.Loopback, 0), certificate, null, (c, f) => { }, null, null, -1), "negative frame limit");
        Reject(() => new GameTlsListener(new IPEndPoint(IPAddress.Loopback, 0), certificate, null, (c, f) => { }, null, null, maximumConnections: 0), "zero connection limit");
        Reject(() => new GameTlsListener(new IPEndPoint(IPAddress.Loopback, 0), certificate, null, (c, f) => { }, null, null, handshakeTimeoutMs: 0), "zero handshake timeout");
        var errors = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
        using var listener = new GameTlsListener(new IPEndPoint(IPAddress.Loopback, 0), certificate,
            null, (c, f) => c.Send(f, 0, f.Length), null, errors.Enqueue,
            maximumPayload: 16, maximumConnections: 1, handshakeTimeoutMs: 250);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndPoint).Port;
        using var stalled = new TcpClient();
        await stalled.ConnectAsync(IPAddress.Loopback, port);
        await Until(() => errors.Any(e => e.Message.Contains("deadline")));
        Check(true, "stalled handshake times out and releases its slot");
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        using var ssl = Wrap(client, certificate);
        await ssl.AuthenticateAsClientAsync("localhost", null, SslProtocols.Tls12, false);
        using var overflow = new TcpClient();
        await overflow.ConnectAsync(IPAddress.Loopback, port);
        Check(await Bounded(overflow.GetStream().ReadAsync(new byte[1], 0, 1)) == 0, "connection limit closes overflow");
        await ssl.WriteAsync(new byte[] { 0, 1, 0, 0, 17, 0, 0 }, 0, 7);
        await Until(() => errors.Any(e => e.Message.Contains("maximum")));
        Check(true, "oversize header rejected before payload allocation");
        await listener.StopAsync();
        await listener.StopAsync();
        Check(true, "listener shutdown is repeatable");
    }

    private static async Task Main()
    {
        var saved = Settings.ToDictionary(s => s, Environment.GetEnvironmentVariable);
        string previous = Directory.GetCurrentDirectory();
        string temporary = Path.Combine(Path.GetTempPath(), "hbs-connection-regression-" + Guid.NewGuid());
        Directory.CreateDirectory(temporary);
        try
        {
            Directory.SetCurrentDirectory(temporary);
            ConfigurationManager.AppSettings = new Dictionary<string, string> {
                ["LogLevel"] = "0", ["MaxOnlinePlayers"] = "8", ["ServerPort"] = "0", ["startDebugCommand"] = "false"
            };
            foreach (string key in Settings) Environment.SetEnvironmentVariable(key, null);
            Check(HbsTlsOptions.LoadFromEnvironment() == null, "TLS is opt-in");
            using var keyPair = RSA.Create(2048);
            var request = new CertificateRequest("CN=localhost", keyPair, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var san = new SubjectAlternativeNameBuilder();
            san.AddDnsName("localhost");
            request.CertificateExtensions.Add(san.Build());
            using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
            string pfx = Path.Combine(temporary, "server.pfx");
            File.WriteAllBytes(pfx, certificate.Export(X509ContentType.Pfx, "fixture-only"));
            Environment.SetEnvironmentVariable("BOOM_GAME_TLS_PFX", pfx);
            Environment.SetEnvironmentVariable("BOOM_GAME_TLS_PFX_PASSWORD", "fixture-only");
            foreach (var item in new[] {
                ("BOOM_GAME_TLS_PORT", "65536"), ("BOOM_GAME_TLS_PORT", " "), ("BOOM_GAME_TLS_PORT", "abc"),
                ("BOOM_GAME_TLS_MAX_PAYLOAD", "16777216"), ("BOOM_GAME_TLS_MAX_CONNECTIONS", "0"),
                ("BOOM_GAME_TLS_HANDSHAKE_TIMEOUT_SECONDS", "0"), ("BOOM_GAME_TLS_WRITE_TIMEOUT_SECONDS", "601")
            })
            {
                Environment.SetEnvironmentVariable(item.Item1, item.Item2);
                Reject(() => HbsTlsOptions.LoadFromEnvironment(), item.Item1);
                Environment.SetEnvironmentVariable(item.Item1, null);
            }
            using (var defaults = HbsTlsOptions.LoadFromEnvironment())
            {
                Check(defaults.Port == 19339 && defaults.MaximumConnections == 8 && defaults.MaximumPayload == 1048576, "archive port and deployment limits");
                Check(defaults.HandshakeTimeoutMs == 10000 && defaults.WriteTimeoutMs == 10000, "default deadlines");
            }
            string leaf = Path.Combine(temporary, "public.cer");
            File.WriteAllBytes(leaf, certificate.Export(X509ContentType.Cert));
            Environment.SetEnvironmentVariable("BOOM_GAME_TLS_PFX", leaf);
            Reject(() => HbsTlsOptions.LoadFromEnvironment(), "certificate without private key");
            using (var expired = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-2), DateTimeOffset.UtcNow.AddDays(-1)))
                File.WriteAllBytes(Path.Combine(temporary, "expired.pfx"), expired.Export(X509ContentType.Pfx, "fixture-only"));
            Environment.SetEnvironmentVariable("BOOM_GAME_TLS_PFX", Path.Combine(temporary, "expired.pfx"));
            Reject(() => HbsTlsOptions.LoadFromEnvironment(), "expired certificate");
            Environment.SetEnvironmentVariable("BOOM_GAME_TLS_PFX", pfx);
            CompatibilityChecks.Run(Check);
            await ListenerChecks(certificate);
            await GatewayChecks(certificate);
            Console.WriteLine("PASS " + _checks + " production TLS, gateway lifecycle and Core 3.1 compatibility assertions");
        }
        finally
        {
            foreach (var setting in saved) Environment.SetEnvironmentVariable(setting.Key, setting.Value);
            Directory.SetCurrentDirectory(previous);
            Directory.Delete(temporary, true);
        }
    }
}
