using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Core.Distribution.Native;
using UCS.Helpers;
using UCS.Logic.Enums;
using UCS.Packets;
using UCS.Utilities.Sodium;

internal static class Program
{
    private static int checks;
    private static void Check(bool condition, string label) { if (!condition) throw new Exception(label); checks++; }
    private static void Reject<T>(Action action, string label) where T : Exception
    {
        try { action(); } catch (T) { checks++; return; }
        throw new Exception("Expected " + typeof(T).Name + ": " + label);
    }
    private static byte[] Int(int value) => new[] { (byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value };
    private static byte[] Frame(int id, byte[] payload) => new[] { (byte)(id >> 8), (byte)id,
        (byte)(payload.Length >> 16), (byte)(payload.Length >> 8), (byte)payload.Length, (byte)0, (byte)0 }.Concat(payload).ToArray();
    private static byte[] Hello() => Frame(10100, new[] { 1, 5, 30, 0, 125, 0, 2, 2 }.SelectMany(Int).ToArray());
    private static byte[] CipherFrame(byte[] key, byte nonce)
    {
        var bytes = new byte[24]; bytes[0] = nonce;
        return Frame(10108, Sodium.Encrypt(Array.Empty<byte>(), bytes, key).Skip(16).ToArray());
    }
    private static void Reply(byte[] frame, byte[] key, byte nonce)
    {
        Check(frame[0] == (byte)(20108 >> 8) && frame[1] == (byte)(20108 & 255), "original 20108 identifier");
        var bytes = new byte[24]; bytes[0] = nonce;
        var payload = Sodium.Decrypt(new byte[16].Concat(frame.Skip(7)).ToArray(), bytes, key);
        Check(payload != null && payload.Length == 0, "original SecretBox response decrypts at expected nonce");
    }
    private static void Main()
    {
        ConfigurationManager.AppSettings = new Dictionary<string, string> { ["LogLevel"] = "0", ["startDebugCommand"] = "false" };
        new MessageFactory();
        var output = new List<byte[]>(); int closes = 0;
        using var engine = new NativeSessionEngine(2, 1024);
        engine.Open("native-session", 10001, "bound-native-token", "127.0.0.1", output.Add, () => closes++);
        Check(engine.Contains("native-session") && engine.PlayerId("native-session") == 10001, "player-bound virtual session");
        Check(ResourcesManager.GetConnectedClients().Single().Socket == null, "worker session has no socket");
        engine.Receive("native-session", Hello());
        Check(output.Count == 1 && output[0].Take(7).SequenceEqual(new byte[] { 0x4e, 0x84, 0, 0, 28, 0, 0 }), "real native 10100->20100 exchange");
        var snapshot = JObject.Parse(engine.Capture("native-session"));
        Check(snapshot["fields"].Value<int>("PlayerState") == (int)State.SESSION_OK, "native state captured");
        Check(snapshot["fields"]["Socket"] == null && snapshot["fields"]["NativePassToken"] == null, "snapshot excludes transport fields and duplicate credentials");
        byte[] key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
        snapshot["fields"]["PlayerState"] = (int)State.LOGGED;
        snapshot["fields"]["PendingBattleTargetId"] = 9876543210123L;
        snapshot["fields"]["PendingBattleIsCoop"] = true;
        snapshot["fields"]["PendingLiveSpectateSubscription"] = "pending-generation";
        snapshot["fields"]["ActiveLiveSpectateSubscription"] = "active-generation";
        snapshot["fields"]["PendingCoopRecording"] = new JObject { ["AllianceId"] = 12345L, ["Commands"] = new JArray(new JObject { ["ct"] = 605 }) };
        snapshot["keys"]["publicKey"] = Convert.ToBase64String(key);
        engine.Forget("native-session");
        Check(closes == 0 && !engine.Contains("native-session"), "handoff discards local session without closing gateway");
        engine.Restore("native-session", snapshot.ToString(), null, output.Add, () => closes++);
        var restored = JObject.Parse(engine.Capture("native-session"));
        Check(restored["fields"].Value<long>("PendingBattleTargetId") == 9876543210123L, "exact native battle ID survives snapshot");
        Check(restored["fields"].Value<bool>("PendingBattleIsCoop") && restored["fields"]["PendingCoopRecording"]["Commands"].Count() == 1,
            "in-flight cooperative replay survives snapshot");
        Check(restored["fields"].Value<string>("PendingLiveSpectateSubscription") == "pending-generation"
            && restored["fields"].Value<string>("ActiveLiveSpectateSubscription") == "active-generation", "spectator generations survive session restore");
        output.Clear(); engine.Receive("native-session", CipherFrame(key, 2));
        Check(output.Count == 1, "keepalive captured without real Gateway singleton"); Reply(output[0], key, 2);
        string committed = engine.Capture("native-session");
        Check(JObject.Parse(committed)["keys"].Value<string>("sNonce") == Convert.ToBase64String(new byte[] { 2 }.Concat(new byte[23]).ToArray()), "input nonce committed in snapshot");
        engine.Forget("native-session");
        engine.Restore("native-session", committed, null, output.Add, () => closes++);
        output.Clear(); engine.Receive("native-session", CipherFrame(key, 4)); Reply(output.Single(), key, 4);
        Reject<ArgumentException>(() => engine.Receive("native-session", new byte[6]), "partial header rejected before advancing crypto");
        Reject<ArgumentException>(() => engine.Receive("native-session", Frame(10108, new byte[1025])), "oversized frame rejected");
        Reject<System.Security.Cryptography.CryptographicException>(() => engine.Receive("native-session", Frame(10108, new byte[16])), "native decrypt failure reaches transaction boundary");
        engine.Abort("native-session");
        Check(closes == 1 && ResourcesManager.GetConnectedClients().Count == 0, "abort discards state and closes transport");
        engine.Open("send-failure", 10001, "bound-token", "127.0.0.1", _ => throw new IOException("test sink unavailable"), () => { });
        Reject<IOException>(() => engine.Receive("send-failure", Hello()), "send failure must not be swallowed before commit");
        engine.Abort("send-failure");
        var bad = JObject.Parse(committed); bad["sessionId"] = "wrong";
        Reject<InvalidOperationException>(() => engine.Restore("native-session", bad.ToString(), null, output.Add, () => closes++), "mismatched session snapshot rejected");
        Check(ResourcesManager.GetConnectedClients().Count == 0, "failed restore leaves no online transport");
        Console.WriteLine("Native session assertions: " + checks);
    }
}
