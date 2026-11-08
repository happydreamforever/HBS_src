#if HBS_NATIVE
using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Core.Network;
using UCS.Database;
using UCS.Helpers.List;
using UCS.Logic;
using UCS.Logic.Clan;
using UCS.Logic.Clan.StreamEntry;
using UCS.Logic.Manager;
using UCS.Logic.StreamEntry;
using UCS.Packets;
using UCS.Packets.Commands.Server;
using UCS.Packets.Messages.Server;

namespace UCS.Core.Distribution.Native;

internal static class NativePlayerEffects
{
    internal static bool RouteDefenderScore(long playerId, int delta)
    {
        if (NativeFrameContext.Current == null) return false;
        NativeFrameContext.EnqueuePlayerEffect(playerId, "score.delta", new JObject { ["delta"] = delta });
        return true;
    }
    internal static bool RouteMembership(long playerId, long previousAllianceId)
    {
        if (NativeFrameContext.Current == null) return false;
        NativeFrameContext.EnqueuePlayerEffect(playerId, "alliance.sync", new JObject { ["previousAllianceId"] = previousAllianceId });
        return true;
    }
    internal static bool RouteAlliancePacket(long allianceId, ushort identifier, byte[] body)
    {
        if (NativeFrameContext.Current == null) return false;
        Alliance alliance = AllianceManager.Get(allianceId);
        if (alliance?.Members != null)
            foreach (AllianceMember member in alliance.Members)
                NativeFrameContext.EnqueuePlayerEffect(member.AvatarId, "packet", new JObject
                { ["identifier"] = identifier, ["body"] = Convert.ToBase64String(body), ["allianceId"] = allianceId });
        return true;
    }
    internal static bool RouteAllPacket(ushort identifier, byte[] body)
    {
        if (NativeFrameContext.Current == null) return false;
        foreach (long player in GameStateStore.GetPlayerIds())
            NativeFrameContext.EnqueuePlayerEffect(player, "packet", new JObject
            { ["identifier"] = identifier, ["body"] = Convert.ToBase64String(body) });
        return true;
    }

    // Root invokes this only in the target player's ordered, fenced transaction.
    // Nothing here changes another worker's Level or consumes its crypto nonce.
    internal static void Apply(Level player, string type, JObject payload)
    {
        if (player?.Avatar == null) throw new ArgumentException("Native effect has no player");
        Device device = player.Client;
        switch (type)
        {
            case "session.error":
                if (device != null) device.SendServerErrorMessage(payload.Value<int>("reason"));
                return;
            case "admin.ban":
                player.Avatar.BanPlayer();
                if (device != null) device.SendServerErrorMessage(403);
                return;
            case "score.delta":
                VictoryPointManager.ApplyScoreChange(player.Avatar, payload.Value<int>("delta"));
                VictoryPointManager.PersistAvatar(player.Avatar);
                return;
            case "alliance.sync":
                SyncAlliance(player, payload);
                return;
            case "packet":
                long packetAlliance = payload.Value<long?>("allianceId") ?? 0;
                if (packetAlliance != 0 && AllianceManager.FindByMember(player.Avatar.UserID)?.AllianceId != packetAlliance) return;
                if (device != null)
                    new EncodedMessage(device, checked((ushort)payload.Value<int>("identifier")),
                        Convert.FromBase64String(payload.Value<string>("body") ?? "")).Send();
                return;
            case "coop.pending":
                if (device?.FirstExecuteCommandsProcessed == true) CoopReplayManager.SendPendingEntries(device);
                return;
            case "spectate.header":
                if (NativeSpectateSubscription.Header(device, payload))
                    new LiveReplayHeaderMessage(device) { HeaderJson = payload.Value<string>("header"),
                        InitialStreamEndSubtick = payload.Value<int>("streamEnd"), ModeStartSubtick = payload.Value<int>("streamEnd"),
                        Commands = payload["commands"].ToObject<List<CoopSpectateManager.RawCommand>>() }.Send();
                return;
            case "spectate.data":
                if (NativeSpectateSubscription.Data(device, payload))
                    new LiveReplayDataMessage(device) { StreamEndSubtick = payload.Value<int>("streamEnd"),
                        Commands = payload["commands"].ToObject<List<CoopSpectateManager.RawCommand>>() }.Send();
                return;
            case "spectate.failed":
                if (NativeSpectateSubscription.Failed(device, payload)) new LiveReplayFailedMessage(device) { Reason = payload.Value<int>("reason") }.Send();
                return;
            default: throw new InvalidOperationException("Unknown native player effect: " + type);
        }
    }

    private static void SyncAlliance(Level player, JObject payload)
    {
        var avatar = player.Avatar;
        long previous = avatar.AllianceId != 0 ? avatar.AllianceId : payload.Value<long>("previousAllianceId");
        int priorRole = avatar.AllianceRole;
        Alliance alliance = AllianceManager.FindByMember(avatar.UserID);
        AllianceMember member = alliance?.GetMember(avatar.UserID);
        avatar.AllianceId = alliance?.AllianceId ?? 0;
        avatar.AllianceName = alliance?.AllianceName;
        avatar.AllianceBadge = alliance?.AllianceBadge ?? 0;
        avatar.AllianceRole = member?.Role ?? 0;
        avatar.EnableAlliance = member != null;
        if (player.Client == null) return;
        Device device = player.Client;
        if (alliance == null)
        {
            if (previous != 0)
            {
                new AllianceLeaveOkMessage(device) { AllianceId = previous }.Send();
                new AvailableServerCommandMessage(device) { server_command = new LeaveAllianceCommand(device) { AllianceId = previous } }.Send();
            }
            return;
        }
        if (previous != alliance.AllianceId)
        {
            new AllianceJoinOkMessage(device) { Alliance = alliance }.Send();
            new AvailableServerCommandMessage(device) { server_command = new JoinAllianceCommand(device)
            { AllianceId = alliance.AllianceId, AllianceName = alliance.AllianceName, Badge = alliance.AllianceBadge, IsLeader = member.Role == 2 } }.Send();
        }
        else if (priorRole != avatar.AllianceRole)
            new AvailableServerCommandMessage(device) { server_command = new ChangeAllianceRoleCommand(device)
            { AllianceId = alliance.AllianceId, AllianceRole = avatar.AllianceRole } }.Send();
        new ChangeAllianceSettingsOkMessage(device) { Alliance = alliance }.Send();
        new AllianceDataMessage(device) { Alliance = alliance }.Send();
        if (payload.Value<string>("reason") == "UpdateSettings")
            new AvailableServerCommandMessage(device) { server_command = new AllianceSettingsChangedCommand(device)
            { AllianceId = alliance.AllianceId, Badge = alliance.AllianceBadge } }.Send();
        if (payload.Value<bool?>("coop") == true && payload.Value<long>("previousAllianceId") == alliance.AllianceId)
        {
            new CoopMissionDataMessage(device).Send();
            SabotageCostMessage.SendCurrent(device);
            if (payload["base"] is JObject encodedBase)
            {
                CoopBase coopBase = encodedBase.ToObject<CoopBase>();
                new CoopBaseStatusMessage(device) { CoopBase = coopBase }.Send();
                if (payload.Value<string>("reason") == "TryUpdateCoopBaseNote")
                    new NoteEditedMessage(device) { CoopBaseNote = new CoopBaseNote(coopBase.Note, coopBase.NoteEditorName, 0) }.Send();
            }
        }
    }
    private sealed class EncodedMessage : Message
    {
        internal EncodedMessage(Device device, ushort identifier, byte[] body) : base(device)
        { Identifier = identifier; Data.AddRange(body); }
    }
}
#endif
