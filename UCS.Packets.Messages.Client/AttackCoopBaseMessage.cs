using System;
using UCS.Core;
using UCS.Database;
using UCS.Core.Network;
using UCS.Helpers.Binary;
using UCS.Logic.Clan.StreamEntry.Entries;
using UCS.Logic.Clan;
using UCS.Logic.Enums;
using UCS.Logic;
using UCS.Packets.Messages.Server;

namespace UCS.Packets.Messages.Client;

internal class AttackCoopBaseMessage : Message
{
	internal int CoopBaseIndex;

	public AttackCoopBaseMessage(Device device, Reader reader)
		: base(device, reader)
	{
	}

	internal override void Decode()
	{
		CoopBaseIndex = Reader.ReadInt32();
	}

	internal override void Process()
	{
		ClientAvatar avatar = Device.Player.Avatar;
		if (!AllianceManager.TryGetCoopBase(avatar.AllianceId, CoopBaseIndex, out Alliance alliance, out CoopBase coopBase))
		{
			new AttackCoopBaseFailedMessage(Device) { Reason = 1 }.Send();
			return;
		}
		// Expire/sanitize before the quota check so a stale window can't eat the
		// player's single attack of the day.
		AllianceManager.PrepareCoopMissionForWire(alliance.AllianceId);
		if (AllianceManager.GetRemainingCoopAttacks(alliance.AllianceId, avatar.UserID) <= 0)
		{
			new AttackCoopBaseFailedMessage(Device) { Reason = 2 }.Send();
			return;
		}
		Device.PlayerState = State.IN_BATTLE;
		Device.PendingBattleTargetId = coopBase.BaseId;
		Device.PendingBattleIsNpc = true;
		Logger.Write($"[Alliance] AttackCoopBase player={avatar.UserID} alliance={alliance.AllianceId} base={CoopBaseIndex}");
		new NpcDataMessage(Device)
		{
			LevelID = Math.Max(1, coopBase.TileIndex),
			CoopBaseTileIndex = coopBase.TileIndex,
			ScoutMode = false,
			LevelFileOverride = string.IsNullOrEmpty(coopBase.LevelFile) ? "level/generate/harbor_empty.json" : coopBase.LevelFile,
			// The live level — sabotage deletes buildings from this JSON, and the
			// client's own sabotage pick indexes the same array.
			LevelJsonOverride = coopBase.LevelJson,
			NpcGlobalIdOverride = coopBase.NpcGlobalId
		}.Send();
		// Arm the GoHome settle marker AFTER the 24133: NpcDataMessage.Encode
		// overwrites PendingBattleTargetId with the tile LevelID, so the coop
		// raid needs its own device fields (consumed in GoHomeMessage).
		Device.PendingBattleIsCoop = true;
		Device.PendingCoopBaseId = coopBase.BaseId;
		// Start the raid recording: the id rides the type-30 battle-log entry
		// below (the client's Watch Replay button sends 14366 with it), the raw
		// 14102 command slices accumulate on the device, and the GoHome settle
		// freezes them into CoopRaidReplayStore.
		long replayId = CoopRaidReplayStore.Begin(Device, alliance.AllianceId, coopBase.BaseId,
			coopBase.TileIndex, avatar.UserID, coopBase.LevelJson);
		// Consume the quota only once the battle payload is actually on the wire.
		AllianceManager.TryMarkCoopAttackUsed(alliance.AllianceId, avatar.UserID, out _);
		AllianceManager.SendCoopOwnAttacks(Device);
		CoopAttackStreamEntry entry = new CoopAttackStreamEntry
		{
			MissionId = alliance.CoopMission?.MissionId ?? -1,
			TileIndex = coopBase.TileIndex,
			AttackerAvatarID = avatar.UserID,
			AttackerName = avatar.AvatarName ?? "",
			AttackerLevel = avatar.AvatarLevel,
			AttackerScore = avatar.m_vScore,
			AttackerNumberOnePosCounter = avatar.NumberOnePosCounter,
			// Battle-log replay stamp: majorVersion 30 is the coop marker and
			// contentVersion must equal the sender's login echo or the client
			// hides the Watch Replay button (isReplayEnabled @0x229ea9).
			AttackReplayId = (int)replayId,
			MajorVersion = 30,
			Build = 0,
			ContentVersion = Device.LoginContentVersion
		};
		// Rides 24412, NOT 24312: the alliance stream factory only builds types
		// 2..6 and derefs a null result unchecked; the avatar factory builds
		// type 30 and null-checks.
		ResourcesManager.SendAvatarStreamEntryToAllianceMembers(alliance.AllianceId, entry);
		// The live push only reaches members online RIGHT NOW — the "Active"
		// tab itself is rebuilt from the activity store (24411 reads
		// ActivityLogManager), so persist one row per member or the entry
		// vanishes at the next panel refresh. The entry's own id goes out as
		// the shared sequence, so every rebuilt copy keeps the EntryID the
		// live push already carried (and the Watch Replay stamp stays valid).
		string entryData = entry.SaveToJObject.ToString(Newtonsoft.Json.Formatting.None);
		foreach (AllianceMember member in alliance.Members)
		{
			ActivityLogManager.StoreActivityForActivityLog(member.AvatarId, 1, entryData, entry.EntryID, true);
		}
		new CoopBaseRealTimeStatusMessage(Device)
		{
			CoopBase = coopBase.ToRealTime()
		}.Send();
		// A launch destroys nothing itself, but the target may already be the last
		// standing base of an operation the sabotages finished — the shared check
		// covers every completion path in one place.
		AllianceManager.TryReportCoopMissionSummary(alliance);
	}
}
