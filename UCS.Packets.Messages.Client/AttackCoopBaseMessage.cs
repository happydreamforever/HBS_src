using UCS.Core;
using UCS.Core.Network;
using UCS.Helpers.Binary;
using UCS.Logic.Clan.StreamEntry.Entries;
using UCS.Logic.Clan;
using UCS.Logic.Manager;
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
		if (!CoopSpectateManager.TryStartAttack(Device, CoopBaseIndex, out Alliance alliance, out CoopBase coopBase))
		{
			Logger.Write($"[CoopSpectate] attack refused: player={Device.Player?.Avatar?.UserID} base={CoopBaseIndex} (unavailable, busy or not a member)");
			new AttackCoopBaseFailedMessage(Device) { Reason = 1 }.Send();
			return;
		}
		// TryStartAttack atomically loads 24133, snapshots the real army and
		// publishes the under-attack marker before another attack can enter.
		// No stream entry is broadcast at attack START: the battle-log entry
		// for a coop attack is the Watch vehicle itself (its BattleReport
		// carries the replay id the View battle button needs), and no replay
		// exists until the battle ends. A replay-less type-30 entry here was
		// the live "View battle not available" bug - BattleLogPopover::
		// isReplayEnabled (0x229ea8) disables the button whenever
		// getAttackReplayId() is 0. CoopReplayManager.Finish broadcasts the
		// entry with the stored replay once GoHome lands; the under-attack
		// state meanwhile rides 24333/24166, not the stream.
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
				Difficulty = completedAlliance.CoopMission.AreaIndex,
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
