#if HBS_NATIVE
using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HBS.Distributed.Messaging;
using Newtonsoft.Json.Linq;
using UCS.Database;

namespace UCS.Core.Distribution.Native;

internal sealed class NativeGateway
{
    private readonly NativeSettings settings;
    private readonly RedisStreamBus bus;
    private readonly ConcurrentDictionary<string, Connection> sessions = new ConcurrentDictionary<string, Connection>();
    internal NativeGateway(NativeSettings settings, RedisStreamBus bus) { this.settings = settings; this.bus = bus; }
    internal async Task RunAsync(CancellationToken cancellation)
    {
        IPAddress address = IPAddress.Parse(settings.Listen);
        if (string.IsNullOrEmpty(settings.Certificate) && !(settings.PlaintextLoopback && IPAddress.IsLoopback(address)))
            throw new InvalidOperationException("Native gateway requires TLS; plaintext is permitted only for explicit loopback tests");
        using X509Certificate2 certificate = string.IsNullOrEmpty(settings.Certificate) ? null : new X509Certificate2(settings.Certificate, settings.CertificatePassword);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        using var capacity = new SemaphoreSlim(settings.MaxConnections);
        var listener = new TcpListener(address, settings.Port);
        var active = new ConcurrentDictionary<long, Task>(); long next = 0;
        Task pushes = bus.RunCommandsAsync("native-push-" + settings.WorkerId, new[] { bus.GetPartition("gateway") }, settings.WorkerId,
            async (delivery, token) =>
            {
                var push = NativeWire.Open<NativePush>(delivery.Payload, settings.Secret, delivery.OperationId);
                if (sessions.TryGetValue(push.SessionId, out Connection connection)) await connection.Deliver(push.OutputSequence, push.Packets, push.Close, token);
                return "ok";
            }, stop.Token);
        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task presence = NativeRecovery.KeepGatewayAlive(settings, stop.Token, ready);
        try
        {
            Task started = await Task.WhenAny(ready.Task, presence);
            await started;
            listener.Start(512);
            while (!stop.IsCancellationRequested)
            {
                Task<TcpClient> accepted = listener.AcceptTcpClientAsync(stop.Token).AsTask();
                Task completed = await Task.WhenAny(accepted, pushes, presence);
                if (completed != accepted) { await completed; throw new InvalidOperationException("Native gateway background service ended"); }
                TcpClient tcp = await accepted;
                if (!await capacity.WaitAsync(0, stop.Token)) { tcp.Dispose(); continue; }
                long id = Interlocked.Increment(ref next);
                Task task = Serve(tcp, certificate, stop.Token);
                active[id] = task;
                _ = task.ContinueWith(completed => { active.TryRemove(id, out _); capacity.Release(); }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally
        {
            stop.Cancel(); listener.Stop();
            foreach (Connection connection in sessions.Values) connection.Dispose();
            try { await Task.WhenAll(active.Values); } catch { }
            try { await pushes; } catch (OperationCanceledException) { }
            try { await presence; } catch (OperationCanceledException) { }
        }
    }
    private async Task Serve(TcpClient tcp, X509Certificate2 certificate, CancellationToken stop)
    {
        string sessionId = null; long playerId = 0, sequence = 0;
        Connection connection = null;
        bool registered = false;
        try
        {
            using (tcp)
            {
                tcp.NoDelay = true;
                Stream stream = tcp.GetStream();
                if (certificate != null)
                {
                    var tls = new SslStream(stream, false);
                    using var handshake = CancellationTokenSource.CreateLinkedTokenSource(stop); handshake.CancelAfter(TimeSpan.FromSeconds(5));
                    await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate, EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13 }, handshake.Token);
                    stream = tls;
                }
                using (stream)
                {
                    using var prefaceTimeout = CancellationTokenSource.CreateLinkedTokenSource(stop); prefaceTimeout.CancelAfter(TimeSpan.FromSeconds(5));
                    byte[] prefaceHeader = new byte[8]; await stream.ReadExactlyAsync(prefaceHeader, prefaceTimeout.Token);
                    if (!prefaceHeader.AsSpan(0, 4).SequenceEqual(Encoding.ASCII.GetBytes("HBSN"))) throw new InvalidDataException("Missing native authentication preface");
                    int count = BinaryPrimitives.ReadInt32BigEndian(prefaceHeader.AsSpan(4));
                    if (count < 2 || count > 4096) throw new InvalidDataException("Invalid native authentication size");
                    byte[] data = new byte[count]; await stream.ReadExactlyAsync(data, prefaceTimeout.Token);
                    JObject preface = JObject.Parse(new UTF8Encoding(false, true).GetString(data));
                    playerId = preface.Value<long>("playerId"); string token = preface.Value<string>("passToken"); sessionId = preface.Value<string>("connectionId");
                    if (preface.Value<int>("version") != 1 || playerId <= 0 || string.IsNullOrEmpty(token) || token.Length > 256 || !Guid.TryParse(sessionId, out _)
                        || !new AuthRepository("").VerifyToken(playerId, token)) throw new InvalidDataException("Invalid native credentials");
                    connection = new Connection(tcp, stream);
                    if (!sessions.TryAdd(sessionId, connection)) throw new InvalidDataException("Duplicate native connection ID");
                    registered = true;
                    NativeReply opened = await Request(new NativeRequest { Kind = "open", PlayerId = playerId, SessionId = sessionId,
                        GatewayId = settings.WorkerId, PassToken = token, IPAddress = ((IPEndPoint)tcp.Client.RemoteEndPoint).Address.ToString(), Sequence = 0 }, sessionId + ":0", stop);
                    if (!opened.Success) throw new InvalidDataException("Native worker refused session");
                    await connection.Deliver(opened.OutputSequence, opened.Packets, opened.Close, stop);
                    byte[] header = new byte[7];
                    while (!stop.IsCancellationRequested && !connection.Closed)
                    {
                        using var idle = CancellationTokenSource.CreateLinkedTokenSource(stop); idle.CancelAfter(TimeSpan.FromMinutes(2));
                        int first = await stream.ReadAsync(header.AsMemory(0, 1), idle.Token);
                        if (first == 0) break;
                        await stream.ReadExactlyAsync(header.AsMemory(1), idle.Token);
                        int length = (header[2] << 16) | (header[3] << 8) | header[4];
                        if (length > settings.MaxFrame) throw new InvalidDataException("Native frame exceeds limit");
                        byte[] frame = new byte[7 + length]; Buffer.BlockCopy(header, 0, frame, 0, 7);
                        await stream.ReadExactlyAsync(frame.AsMemory(7), idle.Token);
                        sequence++;
                        NativeReply reply = await Request(new NativeRequest { Kind = "frame", PlayerId = playerId, SessionId = sessionId,
                            GatewayId = settings.WorkerId, Sequence = sequence, Frame = Convert.ToBase64String(frame) }, sessionId + ":" + sequence, stop);
                        if (!reply.Success) throw new InvalidDataException("Native command was rejected");
                        await connection.Deliver(reply.OutputSequence, reply.Packets, reply.Close, stop);
                    }
                }
            }
        }
        catch (Exception error) when (error is IOException or SocketException or AuthenticationException or OperationCanceledException or InvalidOperationException or FormatException
            or Newtonsoft.Json.JsonException or System.Security.Cryptography.CryptographicException or ArgumentException or OverflowException)
        {
            if (Environment.GetEnvironmentVariable("HBS_NATIVE_DIAGNOSTICS") == "1") Console.Error.WriteLine("Native gateway: " + error);
            // The original client performs a fresh handshake. Never replay across connections.
        }
        finally
        {
            connection?.Dispose();
            if (registered && ((ICollection<KeyValuePair<string, Connection>>)sessions)
                .Remove(new KeyValuePair<string, Connection>(sessionId, connection)) && playerId > 0)
            {
                try
                {
                    using var close = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    await Request(new NativeRequest { Kind = "close", PlayerId = playerId, SessionId = sessionId, GatewayId = settings.WorkerId,
                        Sequence = sequence + 1 }, sessionId + ":close", close.Token);
                }
                catch { /* Pending close remains recoverable in the durable command stream. */ }
            }
        }
    }
    private async Task<NativeReply> Request(NativeRequest request, string operation, CancellationToken cancellation)
    {
        string encoded = NativeWire.Seal(request, settings.Secret, operation);
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                string reply = await bus.RequestAsync("native-player", request.PlayerId.ToString(), operation, encoded, TimeSpan.FromSeconds(40), cancellation);
                return NativeWire.Open<NativeReply>(reply, settings.Secret, operation);
            }
            catch (TimeoutException) when (attempt < 2) { /* Same operation/frame only; receipt replay cannot advance crypto or spend twice. */ }
        }
    }
    private sealed class Connection : IDisposable
    {
        private readonly TcpClient tcp;
        private readonly Stream stream;
        private readonly SemaphoreSlim sends = new SemaphoreSlim(1);
        private readonly SortedDictionary<long, NativePush> pending = new SortedDictionary<long, NativePush>();
        private long next = 1;
        internal bool Closed;
        internal Connection(TcpClient tcp, Stream stream) { this.tcp = tcp; this.stream = stream; }
        internal async Task Deliver(long output, string[] packets, bool close, CancellationToken cancellation)
        {
            await sends.WaitAsync(cancellation);
            try
            {
                if (Closed || output < next) return;
                if (output < 1 || pending.Count >= 64) throw new IOException("Native output sequence overflow");
                pending[output] = new NativePush { Packets = packets, Close = close };
                while (pending.TryGetValue(next, out NativePush message))
                {
                    pending.Remove(next++);
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation); timeout.CancelAfter(TimeSpan.FromSeconds(10));
                    foreach (string packet in message.Packets) await stream.WriteAsync(Convert.FromBase64String(packet), timeout.Token);
                    if (message.Close) { Dispose(); break; }
                }
            }
            finally { sends.Release(); }
        }
        public void Dispose() { Closed = true; tcp.Dispose(); }
    }
}
#endif
