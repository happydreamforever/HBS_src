using System;
using UCS.Core;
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
			AttackerNumberOnePosCounter = avatar.NumberOnePosCounter
		};
		// Rides 24412, NOT 24312: the alliance stream factory only builds types
		// 2..6 and derefs a null result unchecked; the avatar factory builds
		// type 30 and null-checks.
		ResourcesManager.SendAvatarStreamEntryToAllianceMembers(alliance.AllianceId, entry);
		new CoopBaseRealTimeStatusMessage(Device)
		{
			CoopBase = coopBase.ToRealTime()
		}.Send();
		if (alliance.CoopMission?.Bases != null && alliance.CoopMission.Bases.Count > 0 && alliance.CoopMission.Bases.TrueForAll((CoopBase b) => b.State == 2) && AllianceManager.TryMarkCoopSummaryReported(alliance.AllianceId, out Alliance completedAlliance))
		{
			int attackCount = 0;
			int sabotageCount = 0;
			foreach (CoopBase b in completedAlliance.CoopMission.Bases)
			{
				attackCount += b.AttackCount;
				sabotageCount += b.SabotageCount;
			}
			CoopMissionSummaryStreamEntry summaryEntry = new CoopMissionSummaryStreamEntry
			{
				MissionId = completedAlliance.CoopMission.MissionId,
				Difficulty = completedAlliance.CoopMission.Difficulty,
				VpsGained = attackCount * 10 + sabotageCount * 5,
				TotalVps = completedAlliance.Score + attackCount * 10 + sabotageCount * 5,
				AttackCount = attackCount,
				SabotageCount = sabotageCount,
				ReportCount = attackCount + sabotageCount,
				NewItemsCount = 0
			};
			ResourcesManager.SendAvatarStreamEntryToAllianceMembers(completedAlliance.AllianceId, summaryEntry);
		}
	}
}
