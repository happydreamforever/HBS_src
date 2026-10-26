// Adapted from issues/try_25/connection/connection/tls/server/GameTlsListener.cs.
// TLS wraps the original seven-byte game frames; Pepper remains unchanged.
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

namespace Boom.Connection
{
    public sealed class GameTlsConnection : IDisposable
    {
        private readonly TcpClient _client;
        private readonly SslStream _stream;
        private readonly object _writeLock = new object();
        private int _closed;
        public EndPoint RemoteEndPoint { get; private set; }
        public Socket Socket { get { return _client.Client; } }
        public bool IsConnected { get { return Volatile.Read(ref _closed) == 0; } }

        internal GameTlsConnection(TcpClient client, SslStream stream)
        {
            _client = client;
            _stream = stream;
            RemoteEndPoint = client.Client.RemoteEndPoint;
        }

        // Caller passes the original already-encoded/Pepper-encrypted frame.
        // HBS Processor.Send keeps encode, nonce advance and this write ordered.
        public void Send(byte[] bytes, int offset, int count)
        {
            lock (_writeLock)
            {
                if (!IsConnected) throw new IOException("TLS connection closed");
                try { _stream.Write(bytes, offset, count); }
                catch { Dispose(); throw; }
            }
        }

        internal async Task<byte[]> ReadFrameAsync(int maximumPayload)
        {
            byte[] header = new byte[7];
            if (!await ReadExactAsync(header, 0, 7, true).ConfigureAwait(false)) return null;
            int size = (header[2] << 16) | (header[3] << 8) | header[4];
            if (size > maximumPayload) throw new IOException("Game payload exceeds configured maximum");
            byte[] frame = new byte[7 + size];
            Buffer.BlockCopy(header, 0, frame, 0, 7);
            await ReadExactAsync(frame, 7, size, false).ConfigureAwait(false);
            return frame;
        }

        private async Task<bool> ReadExactAsync(byte[] bytes, int offset, int count, bool cleanEofAllowed)
        {
            int done = 0;
            while (done < count)
            {
                int received = await _stream.ReadAsync(bytes, offset + done, count - done).ConfigureAwait(false);
                if (received == 0)
                {
                    if (done == 0 && cleanEofAllowed) return false;
                    throw new EndOfStreamException("Truncated game frame");
                }
                done += received;
            }
            return true;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0) return;
            // Close the socket first to unblock a pending TLS read/write.
            _client.Close();
            _stream.Dispose();
        }
    }

    public sealed class GameTlsListener : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly X509Certificate2 _certificate;
        private readonly Action<GameTlsConnection> _connected;
        private readonly Action<GameTlsConnection, byte[]> _frame;
        private readonly Action<GameTlsConnection> _closed;
        private readonly Action<Exception> _error;
        private readonly int _maximumPayload;
        private readonly int _handshakeTimeoutMs, _writeTimeoutMs;
        private readonly SemaphoreSlim _slots;
        private readonly ConcurrentDictionary<int, TcpClient> _clients = new ConcurrentDictionary<int, TcpClient>();
        private readonly ConcurrentDictionary<int, Task> _pending = new ConcurrentDictionary<int, Task>();
        private readonly object _lifecycle = new object();
        private Task _acceptTask;
        private int _stopping, _nextId;

        public GameTlsListener(IPEndPoint address, X509Certificate2 certificate,
            Action<GameTlsConnection> connected, Action<GameTlsConnection, byte[]> frame,
            Action<GameTlsConnection> closed, Action<Exception> error,
            int maximumPayload = 1048576, int maximumConnections = 128,
            int handshakeTimeoutMs = 10000, int writeTimeoutMs = 10000)
        {
            if (certificate == null || !certificate.HasPrivateKey)
                throw new ArgumentException("A server certificate with its private key is required");
            if (frame == null) throw new ArgumentNullException("frame");
            if (maximumPayload < 0 || maximumPayload > 0xffffff || maximumConnections < 1
                || handshakeTimeoutMs < 1 || writeTimeoutMs < 1)
                throw new ArgumentOutOfRangeException("Invalid frame/connection limit");
            _listener = new TcpListener(address);
            _certificate = certificate; // Owner disposes after listener shutdown.
            _connected = connected;
            _frame = frame;
            _closed = closed;
            _error = error;
            _maximumPayload = maximumPayload;
            _handshakeTimeoutMs = handshakeTimeoutMs;
            _writeTimeoutMs = writeTimeoutMs;
            _slots = new SemaphoreSlim(maximumConnections, maximumConnections);
        }

        public EndPoint LocalEndPoint { get { return _listener.LocalEndpoint; } }

        public void Start()
        {
            lock (_lifecycle)
            {
                if (_acceptTask != null || Volatile.Read(ref _stopping) != 0)
                    throw new InvalidOperationException("Already started/stopped");
                _listener.Start(128);
                _acceptTask = AcceptAsync();
            }
        }

        private async Task AcceptAsync()
        {
            while (Volatile.Read(ref _stopping) == 0)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false); }
                catch (Exception e)
                {
                    if (Volatile.Read(ref _stopping) != 0) break;
                    Report(e);
                    continue;
                }
                if (Volatile.Read(ref _stopping) != 0 || !_slots.Wait(0)) { client.Close(); continue; }
                int id = Interlocked.Increment(ref _nextId);
                _clients[id] = client;
                if (Volatile.Read(ref _stopping) != 0) client.Close();
                Task task = Task.Run(() => HandleAsync(id, client));
                _pending[id] = task;
                _ = task.ContinueWith(t => { Task ignored; _pending.TryRemove(id, out ignored); },
                    CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }

        private async Task HandleAsync(int id, TcpClient client)
        {
            GameTlsConnection connection = null;
            try
            {
                client.NoDelay = true;
                using (SslStream ssl = new SslStream(client.GetStream(), false))
                {
                    // TLS 1.2 is intentional for the supplied Android 9 / net48 setup.
                    // No plaintext detection, downgrade, or RC4/SSLv3 TLS cipher configuration.
                    Task handshake = ssl.AuthenticateAsServerAsync(_certificate, false, SslProtocols.Tls12, false);
                    using (var deadline = new CancellationTokenSource())
                    {
                        if (await Task.WhenAny(handshake, Task.Delay(_handshakeTimeoutMs, deadline.Token)).ConfigureAwait(false) != handshake)
                        {
                            client.Close();
                            try { await handshake.ConfigureAwait(false); } catch { }
                            throw new IOException("TLS handshake exceeded its configured deadline");
                        }
                        deadline.Cancel();
                        await handshake.ConfigureAwait(false);
                    }
                    if (Volatile.Read(ref _stopping) != 0) return;
                    ssl.WriteTimeout = _writeTimeoutMs;
                    connection = new GameTlsConnection(client, ssl);
                    if (_connected != null) _connected(connection);
                    while (connection.IsConnected && Volatile.Read(ref _stopping) == 0)
                    {
                        byte[] packet = await connection.ReadFrameAsync(_maximumPayload).ConfigureAwait(false);
                        if (packet == null) break;
                        _frame(connection, packet);
                    }
                }
            }
            catch (Exception e)
            {
                if (Volatile.Read(ref _stopping) == 0 && (connection == null || connection.IsConnected)) Report(e);
            }
            finally
            {
                if (connection != null)
                {
                    connection.Dispose();
                    try { if (_closed != null) _closed(connection); } catch (Exception e) { Report(e); }
                }
                client.Close();
                TcpClient removed;
                _clients.TryRemove(id, out removed);
                _slots.Release();
            }
        }

        private void Report(Exception e)
        {
            try { if (_error != null) _error(e); } catch { }
        }

        // Call outside connection callbacks. Socket closure cancels pending net48 reads.
        public async Task StopAsync()
        {
            Task accept;
            lock (_lifecycle)
            {
                Interlocked.Exchange(ref _stopping, 1);
                _listener.Stop();
                accept = _acceptTask;
            }
            if (accept != null) await accept.ConfigureAwait(false);
            foreach (TcpClient client in _clients.Values) client.Close();
            await Task.WhenAll(_pending.Values).ConfigureAwait(false);
        }

        public void Dispose() { StopAsync().GetAwaiter().GetResult(); }
    }
}
