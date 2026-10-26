// Adapted from issues/try_25/connection/connection/tls/server/HbsTlsAdapter.cs.
using System;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using Boom.Connection;
using UCS.Core;
using UCS.Packets;

namespace UCS.Core.Network
{
    internal sealed class HbsTlsAdapter : IDisposable
    {
        private readonly Gateway _gateway;
        private readonly GameTlsListener _listener;
        private readonly ConcurrentDictionary<GameTlsConnection, Device> _devices =
            new ConcurrentDictionary<GameTlsConnection, Device>();

        internal HbsTlsAdapter(Gateway gateway, HbsTlsOptions options)
        {
            _gateway = gateway;
            _listener = new GameTlsListener(new IPEndPoint(IPAddress.Any, options.Port), options.Certificate,
                Connected, Frame, Closed, e => Logger.WriteWarning("[GameTLS] " + e.GetType().Name + ": " + e.Message),
                options.MaximumPayload, options.MaximumConnections, options.HandshakeTimeoutMs, options.WriteTimeoutMs);
        }

        internal void Start()
        {
            _listener.Start();
            Logger.Write("[GameTLS] TLS 1.2 listener started on " + _listener.LocalEndPoint);
        }

        private void Connected(GameTlsConnection connection)
        {
            Device device = new Device(connection.Socket)
            {
                IPAddress = ((IPEndPoint)connection.RemoteEndPoint).Address.ToString(),
                TlsConnection = connection
            };
            // Device.Process ends each complete frame with Token.Reset(). It must
            // have a real Token even though raw SocketAsync reads are not used.
            SocketAsyncEventArgs args = new SocketAsyncEventArgs();
            new Token(args, device);
            _devices[connection] = device;
            ResourcesManager.AddClient(device);
            Interlocked.Increment(ref _gateway.ConnectedSockets);
            Logger.Write("[GameTLS] client connected from " + device.IPAddress);
        }

        private void Frame(GameTlsConnection connection, byte[] packet)
        {
            Device device;
            if (!_devices.TryGetValue(connection, out device)) throw new InvalidOperationException("Missing TLS device");
            // One exact original 7-byte-header frame; no TLS-record assumptions.
            if (device.Token.Aborting) { connection.Dispose(); return; }
            device.Process(packet);
        }

        private void Closed(GameTlsConnection connection)
        {
            Device device;
            if (!_devices.TryRemove(connection, out device)) return;
            device.Token.Aborting = true;
            try { ResourcesManager.DropClient(device); }
            finally
            {
                // Dedicated TLS args never enter the raw TCP receive pool.
                device.Token.Args.Dispose();
                Interlocked.Decrement(ref _gateway.ConnectedSockets);
            }
        }

        public void Dispose()
        {
            _listener.Dispose();
        }
    }
}
