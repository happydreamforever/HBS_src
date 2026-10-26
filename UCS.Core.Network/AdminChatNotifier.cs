using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MySql.Data.MySqlClient;

namespace UCS.Core.Network
{
    internal class AdminChatNotifier : IDisposable
    {
        private TcpListener _listener;
        private volatile bool _running;
        private readonly int _port;
        private readonly ConcurrentDictionary<string, TcpClient> _clients = new ConcurrentDictionary<string, TcpClient>();
        private static readonly string _connectionString = "server=localhost;port=3306;user id=root;CharSet=utf8mb4;database=ubsdb";

        public AdminChatNotifier(int port = 9878)
        {
            _port = port;
        }

        public void Start()
        {
            _running = true;
            _listener = new TcpListener(IPAddress.Any, _port);
            _listener.Start();
            Logger.Write("AdminChatNotifier: TCP listener started on port " + _port);
            Task.Run(() => AcceptLoop());
        }

        private async Task AcceptLoop()
        {
            while (_running)
            {
                try
                {
                    TcpClient client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
                    string clientId = client.Client.RemoteEndPoint.ToString();
                    _clients.TryAdd(clientId, client);
                    Logger.Write("AdminChatNotifier: client connected from " + clientId);
                    Task.Run(() => HandleClient(client, clientId));
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    Logger.Write("AdminChatNotifier accept error: " + ex.Message);
                }
            }
        }

        private void HandleClient(TcpClient client, string clientId)
        {
            try
            {
                client.ReceiveTimeout = 0;
                NetworkStream stream = client.GetStream();
                var reader = new StreamReader(stream, Encoding.UTF8);

                while (_running && client.Connected)
                {
                    string message = reader.ReadLine();
                    if (message == null)
                        break;

                    message = message.Trim();
                    Logger.Write("AdminChatNotifier: received from " + clientId + ": " + message);

                    if (message.StartsWith("CHAT:"))
                    {
                        string payload = message.Substring(5);
                        string[] parts = payload.Split(new[] { ':' }, 3);
                        long playerId = 0;
                        string playerName = "Player";
                        string chatMessage = payload;
                        if (parts.Length >= 3)
                        {
                            long.TryParse(parts[0], out playerId);
                            playerName = parts[1];
                            chatMessage = parts[2];
                        }
                        SaveAndBroadcast(clientId, playerId, playerName, chatMessage);
                    }
                    else if (message == "GET_MESSAGES")
                    {
                        SendRecentMessages(stream);
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Write("AdminChatNotifier handle error from " + clientId + ": " + ex.Message);
            }
            finally
            {
                _clients.TryRemove(clientId, out _);
                client.Close();
                Logger.Write("AdminChatNotifier: client disconnected " + clientId);
            }
        }

        private void SaveAndBroadcast(string senderId, long playerId, string playerName, string message)
        {
            try
            {
                using (var conn = new MySqlConnection(_connectionString))
                {
                    conn.Open();
                    var cmd = new MySqlCommand(
                        "INSERT INTO admin_chat_messages (player_id, player_name, message) VALUES (@pid, @pname, @msg)",
                        conn);
                    cmd.Parameters.AddWithValue("@pid", playerId);
                    cmd.Parameters.AddWithValue("@pname", playerName);
                    cmd.Parameters.AddWithValue("@msg", message);
                    cmd.ExecuteNonQuery();
                }

                string broadcast = "NEW_MESSAGE:" + playerName + ": " + message;
                byte[] data = Encoding.UTF8.GetBytes(broadcast);
                foreach (var client in _clients)
                {
                    try
                    {
                        if (client.Value.Connected)
                        {
                            client.Value.GetStream().Write(data, 0, data.Length);
                        }
                    }
                    catch { }
                }
            }
            catch (Exception ex)
            {
                Logger.Write("AdminChatNotifier save error: " + ex.Message);
            }
        }

        private void SendRecentMessages(NetworkStream stream)
        {
            try
            {
                using (var conn = new MySqlConnection(_connectionString))
                {
                    conn.Open();
                    var cmd = new MySqlCommand(
                        "SELECT player_name, message, created_at FROM admin_chat_messages ORDER BY id DESC LIMIT 50",
                        conn);
                    using (var reader = cmd.ExecuteReader())
                    {
                        var messages = new System.Collections.Generic.List<string>();
                        while (reader.Read())
                        {
                            string name = reader.GetString(0);
                            string msg = reader.GetString(1);
                            string time = reader.GetDateTime(2).ToString("HH:mm:ss");
                            messages.Add(time + " [" + name + "]: " + msg);
                        }

                        if (messages.Count > 0)
                        {
                            messages.Reverse();
                            foreach (var m in messages)
                            {
                                string line = "MSG:" + m + "\n";
                                byte[] data = Encoding.UTF8.GetBytes(line);
                                stream.Write(data, 0, data.Length);
                            }
                        }
                        byte[] endData = Encoding.UTF8.GetBytes("END\n");
                        stream.Write(endData, 0, endData.Length);
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Write("AdminChatNotifier send messages error: " + ex.Message);
            }
        }

        public void Stop()
        {
            _running = false;
            foreach (var client in _clients)
            {
                // Core 3.1/Linux needs Shutdown to interrupt a blocking ReadLine.
                try { client.Value.Client.Shutdown(SocketShutdown.Both); } catch { }
                try { client.Value.Close(); } catch { }
            }
            _clients.Clear();
            _listener?.Stop();
        }

        public void Dispose()
        {
            Stop();
        }
    }
}
