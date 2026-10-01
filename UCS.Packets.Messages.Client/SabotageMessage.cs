using System;
using UCS.Core;
using UCS.Core.Network;
using UCS.Helpers.Binary;
using UCS.Logic.Clan.StreamEntry.Entries;
using UCS.Logic;
using UCS.Logic.Clan;
using UCS.Packets.Commands.Server;
using UCS.Packets.Messages.Server;

namespace UCS.Packets.Messages.Client;

// 14311 — sent by the sabotage confirm popup while SCOUTING a coop base. The
// client only offers the button when its cached intel (MM+0x84, fed by 24352)
// covers its cached cost (MM+0x90, fed by 24377/24166-int6) and an
// Officer-or-above permission bit holds, so by the time we get here the player
// has already seen the price; the server still re-validates against its own
// intel pool. Wire: one int = the coop base tile index (the same raw index the
// client sends on 14310/24133 and re-checks at LogicLevel+0xd0).
internal class SabotageMessage : Message
{
	internal int CoopBaseIndex;

	public SabotageMessage(Device device, Reader reader)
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
		Logger.Write($"[Alliance] Sabotage player={avatar.UserID} base={CoopBaseIndex}");
		// One seed drives BOTH sides: the client re-runs the pick in its running
		// level from the SabotageCommand wire, we run the mirrored algorithm over
		// the same stored JSON — same seed + same filter + same order = same
		// building.
		int seed = SabotageLogic.CreateSeed();
		int result = AllianceManager.TryExecuteCoopSabotage(avatar.AllianceId, CoopBaseIndex, seed, out Alliance alliance, out CoopBase coopBase, out SabotagePick pick, out int cost);
		if (result != SabotageLogic.ResultOk)
		{
			// 24314 failure codes: 0 = not enough intel, 5 = nothing left to
			// sabotage; both localize a TID and clear the HUD pending lock.
			new SabotageResultMessage(Device)
			{
				Result = result == SabotageLogic.ResultNotEnoughIntel ? 0 : 5
			}.Send();
			new SabotageCostMessage(Device)
			{
				Cost = alliance == null ? SabotageLogic.GetSabotageCost(0) : SabotageLogic.GetSabotageCost(alliance.CoopMission)
			}.Send();
			return;
		}
		// 1. The command itself — int1 MUST be the raw coop base tile index
		//    (makeSabotage bails unless int1 == LogicLevel+0xd0, which is the
		//    TileIndex the scout's 24133 carried), int2 the seed. The client
		//    destroys the building locally ~30 ticks after executing
		//    (LogicLevel::tick @0x2e5df6) — the server never needs to tell the
		//    client which building, only which base and which seed.
		new AvailableServerCommandMessage(Device)
		{
			server_command = new SabotageCommand(Device)
			{
				BaseIndex = coopBase.TileIndex,
				Seed = seed
			},
			ForceExecute = true
		}.Send();
		// 2. Refresh the tapped base on the operation map (hp bar / label).
		new CoopBaseStatusMessage(Device)
		{
			CoopBase = coopBase
		}.Send();
		// 3. Silent success — code -1 (>5 unsigned) just clears the pending lock.
		new SabotageResultMessage(Device)
		{
			Result = SabotageLogic.WireSuccess
		}.Send();
		// 4. The NEXT sabotage's price, before the button is pressed again.
		new SabotageCostMessage(Device)
		{
			Cost = SabotageLogic.GetSabotageCost(alliance.CoopMission)
		}.Send();
		// 5. The spent intel pool back to the client (the sabotage gate compares
		//    this against the cost on every press).
		new IntelMessage(Device)
		{
			IntelCount = alliance.Intel,
			IntelCapacity = 1000
		}.Send();
		// 6. Battle-log entry for the whole task force. Rides 24412, NOT 24312:
		//    the alliance factory only builds stream types 2..6 and derefs the
		//    null unchecked (that was the round-2 device crash); the avatar
		//    factory builds type 9 and null-checks.
		SabotageStreamEntry entry = new SabotageStreamEntry
		{
			MissionId = alliance.CoopMission?.MissionId ?? -1,
			IntelSpent = cost,
			BuildingCount = 1,
			SabotagerName = avatar.AvatarName ?? "",
			SabotagerAvatarID = avatar.UserID
		};
		ResourcesManager.SendAvatarStreamEntryToAllianceMembers(alliance.AllianceId, entry);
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
