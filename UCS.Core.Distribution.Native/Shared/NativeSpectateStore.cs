#if HBS_NATIVE
using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UCS.Database;
using UCS.Helpers.List;
using UCS.Logic.Clan;
using UCS.Logic.Manager;
using UCS.Packets;
using UCS.Packets.Messages.Server;

namespace UCS.Core.Distribution.Native;

// Central native live-replay registry stores IDs and replay data, never Devices.
// Calls run under the shared-role transaction; push effects run on viewer owners.
internal static class NativeSpectateStore
{
    private const string Path = "Saves/native_live_spectate.json";
    private const int MaxCommands = 65536;
    private static JObject Load()
    {
        JObject root = GameStateStore.TryReadAllText(Path, out string json) ? JObject.Parse(json) : new JObject { ["sessions"] = new JObject() };
        var sessions = (JObject)root["sessions"];
        bool changed = false;
        foreach (JProperty row in sessions.Properties().Where(row => row.Value.Value<long>("expires") <= DateTimeOffset.UtcNow.ToUnixTimeSeconds()).ToList())
        {
            ClearMarker((JObject)row.Value);
            row.Remove(); changed = true;
        }
        if (changed) Save(root);
        return root;
    }
    private static void Save(JObject root) => GameStateStore.WriteAllText(Path, root.ToString(Formatting.None));
    internal static void Open(long attackerId, long allianceId, int baseIndex, CoopBase coopBase, CoopReplayManager.Recording recording, string name)
    {
        JObject root = Load(), sessions = (JObject)root["sessions"];
        foreach (JProperty row in sessions.Properties().Where(row => row.Name == attackerId.ToString()
            || (row.Value.Value<long>("alliance") == allianceId && row.Value.Value<int>("baseIndex") == baseIndex)).ToList())
        { ClearMarker((JObject)row.Value); row.Remove(); }
        RemoveSpectator(root, attackerId);
        coopBase.AttackerName = string.IsNullOrEmpty(name) ? "Attacker" : name;
        var session = new JObject { ["attacker"] = attackerId, ["alliance"] = allianceId, ["baseIndex"] = baseIndex,
            ["base"] = JObject.FromObject(coopBase), ["recording"] = JObject.FromObject(recording), ["commands"] = new JArray(),
            ["spectators"] = new JObject(), ["end"] = 0, ["marker"] = NativeFrameContext.Current.OperationId, ["expires"] = DateTimeOffset.UtcNow.AddMinutes(15).ToUnixTimeSeconds() };
        sessions[attackerId.ToString()] = session;
        Save(root);
        AllianceManager.SetNativeCoopAttacker(allianceId, baseIndex, coopBase.AttackerName, session.Value<string>("marker"));
        BroadcastBase(session, coopBase);
    }
    internal static void Append(long attackerId, int subTick, List<CoopSpectateManager.RawCommand> commands)
    {
        if (commands == null || commands.Count > 4096 || commands.Any(command => command.Payload?.Length > 65536))
            throw new ArgumentException("Invalid live command batch");
        JObject root = Load();
        if (!(root["sessions"][attackerId.ToString()] is JObject session)) return;
        var stored = (JArray)session["commands"];
        if (stored.Count + commands.Count > MaxCommands) throw new InvalidOperationException("Live replay command limit reached");
        if (commands.Count == 0 && subTick <= session.Value<int>("end")) return;
        foreach (var command in commands) stored.Add(JObject.FromObject(command));
        session["end"] = Math.Max(session.Value<int>("end"), subTick);
        session["recording"]["LastSubTick"] = session["end"].DeepClone();
        session["expires"] = DateTimeOffset.UtcNow.AddMinutes(15).ToUnixTimeSeconds();
        Save(root);
        PushData(session, commands);
    }
    internal static void Join(long allianceId, int baseIndex, long spectatorId, string subscription, bool inBattle)
    {
        JObject root = Load();
        JObject session = ((JObject)root["sessions"]).Properties().Select(row => row.Value as JObject)
            .FirstOrDefault(row => row != null && row.Value<long>("alliance") == allianceId && row.Value<int>("baseIndex") == baseIndex);
        int reason = session == null ? LiveReplayFailedMessage.ReasonNoData
            : inBattle || session.Value<long>("attacker") == spectatorId ? LiveReplayFailedMessage.ReasonGeneric
            : ((JObject)session["spectators"]).Count >= CoopSpectateManager.MaxSpectators && session["spectators"][spectatorId.ToString()] == null ? LiveReplayFailedMessage.ReasonNoSlots : -1;
        if (reason >= 0)
        {
            NativeFrameContext.EnqueuePlayerEffect(spectatorId, "spectate.failed", new JObject { ["reason"] = reason, ["subscription"] = subscription });
            return;
        }
        RemoveSpectator(root, spectatorId);
        session["spectators"][spectatorId.ToString()] = subscription;
        Save(root);
        var recording = session["recording"].ToObject<CoopReplayManager.Recording>();
        JObject header = CoopReplayManager.BuildLiveReplayJson(recording);
        header["cmd"] = new JArray(); header["end_tick"] = (int)Math.Min(int.MaxValue, (long)session.Value<int>("end") + CoopSpectateManager.LiveEndTickSlack);
        List<CoopSpectateManager.RawCommand> commands = session["commands"].ToObject<List<CoopSpectateManager.RawCommand>>();
        NativeFrameContext.EnqueuePlayerEffect(spectatorId, "spectate.header", new JObject
        { ["header"] = header.ToString(Formatting.None), ["streamEnd"] = session.Value<int>("end"), ["subscription"] = subscription,
            ["commands"] = JArray.FromObject(commands.Take(CoopSpectateManager.MaxCommandsPerMessage).ToList()) });
        for (int index = CoopSpectateManager.MaxCommandsPerMessage; index < commands.Count; index += CoopSpectateManager.MaxCommandsPerMessage)
            PushOne(spectatorId, subscription, session.Value<int>("end"), commands.Skip(index).Take(CoopSpectateManager.MaxCommandsPerMessage).ToList());
    }
    internal static void Leave(long spectatorId)
    {
        JObject root = Load(); RemoveSpectator(root, spectatorId); Save(root);
    }
    internal static void Finish(long attackerId)
    {
        JObject root = Load(); var sessions = (JObject)root["sessions"];
        if (!(sessions[attackerId.ToString()] is JObject session)) return;
        var commands = session["commands"].ToObject<List<CoopSpectateManager.RawCommand>>();
        int tick = session.Value<int>("end");
        int end = commands.Count == 0 ? tick : (int)Math.Min(int.MaxValue, (long)tick + CoopSpectateManager.BattleEndPlaybackSubticks);
        if (commands.Count > 0 && !commands.Any(command => command.Type == 603))
        {
            var payload = new List<byte>(); payload.AddInt(tick);
            PushData(session, new List<CoopSpectateManager.RawCommand> { new CoopSpectateManager.RawCommand { Type = 603, SubTick = tick, Payload = payload.ToArray() } }, end);
        }
        else PushData(session, new List<CoopSpectateManager.RawCommand>(), end);
        ClearMarker(session); sessions.Remove(attackerId.ToString()); Save(root);
    }
    internal static void Gone(long playerId) { Leave(playerId); Finish(playerId); }
    private static void RemoveSpectator(JObject root, long playerId)
    { foreach (var row in ((JObject)root["sessions"]).Properties()) ((JObject)row.Value["spectators"]).Remove(playerId.ToString()); }
    private static void PushData(JObject session, List<CoopSpectateManager.RawCommand> commands, int? end = null)
    {
        foreach (JProperty spectator in ((JObject)session["spectators"]).Properties())
        {
            if (commands.Count == 0) PushOne(long.Parse(spectator.Name), spectator.Value.Value<string>(), end ?? session.Value<int>("end"), commands);
            for (int i = 0; i < commands.Count; i += CoopSpectateManager.MaxCommandsPerMessage)
                PushOne(long.Parse(spectator.Name), spectator.Value.Value<string>(), end ?? session.Value<int>("end"), commands.Skip(i).Take(CoopSpectateManager.MaxCommandsPerMessage).ToList());
        }
    }
    private static void PushOne(long player, string subscription, int end, List<CoopSpectateManager.RawCommand> commands)
        => NativeFrameContext.EnqueuePlayerEffect(player, "spectate.data", new JObject
        { ["streamEnd"] = end, ["subscription"] = subscription, ["commands"] = JArray.FromObject(commands) });
    private static void ClearMarker(JObject session)
    {
        var coopBase = session["base"].ToObject<CoopBase>(); coopBase.AttackerName = null;
        if (AllianceManager.SetNativeCoopAttacker(session.Value<long>("alliance"), session.Value<int>("baseIndex"), null, null, session.Value<string>("marker")))
            BroadcastBase(session, coopBase);
    }
    private static void BroadcastBase(JObject session, CoopBase coopBase)
    {
        Alliance alliance = AllianceManager.Get(session.Value<long>("alliance"));
        if (alliance?.Members != null) foreach (AllianceMember member in alliance.Members)
            NativeFrameContext.EnqueuePlayerEffect(member.AvatarId, "alliance.sync", new JObject
            { ["previousAllianceId"] = alliance.AllianceId, ["coop"] = true, ["base"] = JObject.FromObject(coopBase), ["reason"] = "spectate" });
    }
}

internal static class NativeSpectateSubscription
{
    internal static string Open(Device device)
    {
        string id = NativeFrameContext.NextEffectId(); device.PendingLiveSpectateSubscription = id; return id;
    }
    internal static void Close(Device device)
    { if (device != null) { device.PendingLiveSpectateSubscription = null; device.ActiveLiveSpectateSubscription = null; } }
    internal static bool Header(Device device, JObject payload)
    {
        if (device == null || device.PendingLiveSpectateSubscription == null || device.PendingLiveSpectateSubscription != payload.Value<string>("subscription")) return false;
        device.ActiveLiveSpectateSubscription = device.PendingLiveSpectateSubscription;
        device.PendingLiveSpectateSubscription = null; return true;
    }
    internal static bool Data(Device device, JObject payload) => device?.ActiveLiveSpectateSubscription != null
        && device.ActiveLiveSpectateSubscription == payload.Value<string>("subscription");
    internal static bool Failed(Device device, JObject payload)
    {
        if (device == null || device.PendingLiveSpectateSubscription == null || device.PendingLiveSpectateSubscription != payload.Value<string>("subscription")) return false;
        device.PendingLiveSpectateSubscription = null; return true;
    }
}
#endif
