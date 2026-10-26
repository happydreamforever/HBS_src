using System;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace UCS.Core.Network
{
    internal class ReadyNotifier : IDisposable
    {
        private TcpListener _listener;
        private volatile bool _running;
        private static readonly ManualResetEvent _readyEvent = new ManualResetEvent(false);

        public static void SignalReady()
        {
            _readyEvent.Set();
        }

        public static void ResetReady()
        {
            _readyEvent.Reset();
        }

        public void Start(int port = 9877)
        {
            _running = true;
            _listener = new TcpListener(IPAddress.Any, port);
            _listener.Start();
            Logger.Write("ReadyNotifier: TCP listener started on port " + ((IPEndPoint)_listener.LocalEndpoint).Port);
            Task.Run(() => AcceptLoop());
        }

        private async Task AcceptLoop()
        {
            while (_running)
            {
                try
                {
                    // Async accepts can be cancelled by Stop on Core 3.1/Linux.
                    TcpClient client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
                    Logger.Write("ReadyNotifier: client connected from " + client.Client.RemoteEndPoint);
                    Task.Run(() => HandleClient(client));
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    Logger.Write("ReadyNotifier accept error: " + ex.Message);
                }
            }
        }

        private static void HandleClient(TcpClient client)
        {
            try
            {
                client.ReceiveTimeout = 300000;
                NetworkStream stream = client.GetStream();
                if (!_readyEvent.WaitOne(TimeSpan.FromMinutes(5)))
                {
                    Logger.Write("ReadyNotifier: timeout waiting for READY signal");
                    return;
                }
                byte[] data = Encoding.UTF8.GetBytes("READY");
                stream.Write(data, 0, data.Length);
                Logger.Write("ReadyNotifier: sent READY to " + client.Client.RemoteEndPoint);
            }
            catch (Exception ex)
            {
                Logger.Write("ReadyNotifier handle error: " + ex.Message);
            }
            finally
            {
                client.Close();
            }
        }

        public void Stop()
        {
            _running = false;
            _listener?.Stop();
        }

        public void Dispose()
        {
            Stop();
        }
    }
}
