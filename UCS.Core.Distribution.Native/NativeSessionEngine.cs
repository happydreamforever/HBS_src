using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UCS.Core.Network;
using UCS.Database;
using UCS.Logic;
using UCS.Logic.Manager;
using UCS.Packets;

namespace UCS.Core.Distribution.Native;

// Executes the real native packet/command classes. It does not introduce a
// second gameplay model. Caller provides durable session ordering, ownership and
// transactional output buffering; Send callbacks must publish only after commit.
internal sealed class NativeSessionEngine : IDisposable
{
    private readonly ConcurrentDictionary<string, Session> sessions = new ConcurrentDictionary<string, Session>(StringComparer.Ordinal);
    private readonly int maximumPayload;
    private readonly int maximumSessions;
    private static readonly FieldInfo[] SnapshotFields = typeof(Device)
        .GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
        .Where(IsSnapshotField).ToArray();

    internal NativeSessionEngine(int maximumSessions = 10000, int maximumPayload = 1024 * 1024)
    {
        if (maximumSessions < 1 || maximumPayload < 1 || maximumPayload > 0xffffff) throw new ArgumentOutOfRangeException();
        this.maximumSessions = maximumSessions;
        this.maximumPayload = maximumPayload;
    }

    internal void Open(string sessionId, long playerId, string passToken, string ipAddress, Action<byte[]> send, Action close)
    {
        if (sessions.Count >= maximumSessions) throw new InvalidOperationException("Native session capacity reached");
        if (send == null || close == null) throw new ArgumentNullException();
        var transport = new NativeTransport(send, close, maximumPayload);
        var device = new Device(sessionId, playerId, passToken, transport) { IPAddress = ipAddress ?? "" };
        new Token(new SocketAsyncEventArgs(), device);
        var session = new Session(device, transport);
        if (!sessions.TryAdd(sessionId, session)) { device.Token.Args.Dispose(); throw new InvalidOperationException("Native session already exists"); }
        ResourcesManager.AddClient(device);
    }

    internal bool Contains(string sessionId) => sessions.ContainsKey(sessionId);
    internal long PlayerId(string sessionId) => Get(sessionId).Device.NativeAuthenticatedPlayerId;
    internal Level Player(string sessionId) => Get(sessionId).Device.Player;
    internal bool LoggedIn(string sessionId) => Get(sessionId).Device.Player != null;

    internal void Receive(string sessionId, byte[] frame)
    {
        if (frame == null || frame.Length < 7) throw new ArgumentException("A complete native frame is required", nameof(frame));
        int payload = (frame[2] << 16) | (frame[3] << 8) | frame[4];
        if (payload > maximumPayload || payload != frame.Length - 7) throw new ArgumentException("Invalid native frame length", nameof(frame));
        Session session = Get(sessionId);
        lock (session.Sync)
        {
            if (!session.Transport.IsConnected) throw new InvalidOperationException("Native session was closed");
            session.Device.Process(frame);
            if (session.Device.Token.Packet.Count != 0) throw new InvalidOperationException("Native frame was not consumed completely");
        }
    }

    internal string Capture(string sessionId)
    {
        Session session = Get(sessionId);
        lock (session.Sync)
        {
            var device = session.Device;
            var fields = new JObject();
            foreach (FieldInfo field in SnapshotFields)
            {
                object value = field.GetValue(device);
                // JsonSerializer instances are not shared across concurrent player
                // work: fields can contain mutable JObject lists during recording.
                fields[field.Name] = value == null ? JValue.CreateNull() : JToken.FromObject(value, NewSerializer());
            }
            return new JObject
            {
                ["schema"] = 1, ["sessionId"] = sessionId,
                ["playerId"] = device.NativeAuthenticatedPlayerId, ["passToken"] = device.NativePassToken,
                ["hasPlayer"] = device.Player != null,
                ["resourceShipIndex"] = device.Player == null ? null : CoopRewardShipService.CapturePersistentSessionIndex(device, device.Player.homeBaseManager?.jsonObject),
                ["keys"] = new JObject
                {
                    ["publicKey"] = Convert.ToBase64String(device.Keys.PublicKey),
                    ["rNonce"] = Convert.ToBase64String(device.Keys.RNonce),
                    ["sNonce"] = Convert.ToBase64String(device.Keys.SNonce)
                },
                ["fields"] = fields
            }.ToString(Formatting.None);
        }
    }

    internal void Restore(string sessionId, string snapshot, Level current, Action<byte[]> send, Action close)
    {
        if (snapshot == null || snapshot.Length > 4 * 1024 * 1024) throw new ArgumentException("Invalid native session snapshot");
        var state = JObject.Parse(snapshot);
        long playerId = state.Value<long>("playerId");
        bool hasPlayer = state.Value<bool>("hasPlayer");
        if (state.Value<int>("schema") != 1 || state.Value<string>("sessionId") != sessionId || playerId <= 0
            || (hasPlayer && (current?.Avatar == null || current.Avatar.UserID != playerId)))
            throw new InvalidOperationException("Native snapshot does not match the player session");
        Open(sessionId, playerId, state.Value<string>("passToken"), state["fields"]?.Value<string>("IPAddress") ?? "", send, close);
        Session session = Get(sessionId);
        try
        {
            lock (session.Sync)
            {
                var fields = state["fields"] as JObject ?? throw new InvalidOperationException("Missing native fields");
                foreach (FieldInfo field in SnapshotFields)
                    if (fields.TryGetValue(field.Name, out JToken value))
                        field.SetValue(session.Device, value.Type == JTokenType.Null ? null : value.ToObject(field.FieldType, NewSerializer()));
                var keys = state["keys"] as JObject ?? throw new InvalidOperationException("Missing native keys");
                session.Device.Keys.PublicKey = KeyBytes(keys, "publicKey", 32);
                session.Device.Keys.RNonce = KeyBytes(keys, "rNonce", 24, 64);
                session.Device.Keys.SNonce = KeyBytes(keys, "sNonce", 24);
                if (hasPlayer)
                {
                    current.Avatar.UserToken = session.Device.NativePassToken;
                    ResourcesManager.LogPlayerIn(current, session.Device);
                    CoopRewardShipService.RestorePersistentSessionIndex(session.Device, current.homeBaseManager?.jsonObject, state["resourceShipIndex"] as JObject);
                }
            }
        }
        catch { Abort(sessionId); throw; }
    }

    internal void Close(string sessionId)
    {
        if (!sessions.TryRemove(sessionId, out Session session)) return;
        lock (session.Sync)
        {
            session.Device.Token.Aborting = true;
            session.Transport.Close();
            try
            {
                long playerId = session.Device.Player?.Avatar?.UserID ?? 0;
                ResourcesManager.DropClient(session.Device);
                if (playerId > 0 && ResourcesManager.PendingPlayerSaves.ContainsKey(playerId))
                    throw new InvalidOperationException("Native logout did not commit; dirty state remains");
            }
            finally { session.Device.Token.Args.Dispose(); }
        }
    }

    // Used after failed transactions/ownership loss. Never writes an uncommitted
    // Level during cleanup and never leaves it visible to a replacement login.
    internal void Abort(string sessionId)
    {
        if (!sessions.TryRemove(sessionId, out Session session)) return;
        lock (session.Sync)
        {
            session.Device.Token.Aborting = true;
            ResourcesManager.ForgetNativeClient(session.Device);
            try { session.Transport.Close(); }
            finally { session.Device.Token.Args.Dispose(); }
        }
    }

    internal void Forget(string sessionId)
    {
        if (!sessions.TryRemove(sessionId, out Session session)) return;
        lock (session.Sync)
        {
            session.Device.Token.Aborting = true;
            ResourcesManager.ForgetNativeClient(session.Device);
            // Ownership handoff discards local objects without closing the real
            // gateway connection; the replacement restores its committed snapshot.
            session.Transport.Detach();
            session.Device.Token.Args.Dispose();
        }
    }

    public void Dispose()
    {
        foreach (string id in sessions.Keys) Abort(id);
    }

    private Session Get(string id) => sessions.TryGetValue(id, out Session session) ? session : throw new InvalidOperationException("Unknown native session");
    private static JsonSerializer NewSerializer() => JsonSerializer.Create(new JsonSerializerSettings
    { TypeNameHandling = TypeNameHandling.None, ObjectCreationHandling = ObjectCreationHandling.Replace, MaxDepth = 64 });
    private static bool IsSnapshotField(FieldInfo field)
    {
        if (field.IsInitOnly || field.Name.StartsWith("Native", StringComparison.Ordinal) || field.Name == "SocketHandle") return false;
        Type type = field.FieldType;
        if (type == typeof(IntPtr) || type == typeof(UIntPtr)) return false;
        return type.IsPrimitive || type.IsEnum || type == typeof(string) || type == typeof(byte[])
            || type == typeof(JObject) || type == typeof(JArray) || type == typeof(List<JObject>)
            || type == typeof(CoopReplayManager.Recording);
    }
    private static byte[] KeyBytes(JObject keys, string name, params int[] lengths)
    {
        byte[] value = Convert.FromBase64String(keys.Value<string>(name) ?? "");
        if (!lengths.Contains(value.Length)) throw new InvalidOperationException("Invalid native key state");
        return value;
    }
    private sealed class Session(Device device, NativeTransport transport)
    {
        internal readonly object Sync = new object();
        internal readonly Device Device = device;
        internal readonly NativeTransport Transport = transport;
    }
    private sealed class NativeTransport(Action<byte[]> send, Action close, int maximumPayload) : INativeSessionTransport
    {
        private int closed;
        public bool IsConnected => Volatile.Read(ref closed) == 0;
        public void Send(byte[] frame)
        {
            if (!IsConnected) throw new InvalidOperationException("Native connection closed");
            if (frame == null || frame.Length < 7 || frame.Length - 7 > maximumPayload) throw new InvalidOperationException("Native output exceeds frame limit");
            send(frame);
        }
        public void Close() { if (Interlocked.Exchange(ref closed, 1) == 0) close(); }
        internal void Detach() => Interlocked.Exchange(ref closed, 1);
    }
}
