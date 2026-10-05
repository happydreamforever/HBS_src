using System;
using System.IO;
using UCS.Core;
using UCS.Files.CSV_Logic;
using UCS.Logic.Manager;

namespace UCS.Logic;

// Hammerman Strikes Back defence: arm / settle bookkeeping and the Defend price.
//
// Defend press -> the client sets transition 5 and sends an EMPTY 14185, then
// WAITS for a battle load. The 30.125 client never starts the event AI itself
// (LogicGameMode::startHammermanAttack has no caller in libg — it is the logic
// Supercell's server ran to simulate the attack). Two answers exist:
//   * LIVE (default): 24107 HammermanDefendHomeDataMessage loads a direct-attack
//     battle on the player's own base with Hammerman as the attacker; the client
//     patch patchLibgHammermanLiveBattle then calls startHammermanAttack, and the
//     native LogicNpcAttack fights it on the device, streaming 605/604 in 14102.
//   * REPLAY (rollback, Config/hammerman_replay_only.flag): the round-4 24114.
// Sending nothing (rounds 3b/5) leaves the client in transition 5 with no state
// to load — that, not the device, was the "native defence crash".
// The client never reports the outcome (14116 is dead in 30.125; its own
// progress bump increaseCurrentEventProgress is stubbed by our libg patch), so
// the settle stays outcome-agnostic: arm on the press, stage+1 (cap 7) when the
// armed player next comes home.
internal static class HammermanDefence
{
	internal const int MaxStage = 7;

	internal static void Arm(ClientAvatar avatar)
	{
		avatar.HammermanAttackArmed = true;
		Logger.Write($"[Hammerman] armed live defence for player {avatar.UserID}: stage {avatar.HammermanStage}");
		Save(avatar);
	}

	internal static void SettleIfArmed(ClientAvatar avatar)
	{
		if (avatar == null || !avatar.HammermanAttackArmed)
		{
			return;
		}
		avatar.HammermanAttackArmed = false;
		int previousStage = avatar.HammermanStage;
		if (previousStage < MaxStage)
		{
			avatar.HammermanStage = previousStage + 1;
		}
		// hammerman ("Victoriously defend against <n> Lt. Hammerman troops" =
		// Hammer Down): the client counts troops killed via
		// hammermanTroopsKilled (@0x2a4018) during the native defence — the
		// outcome-agnostic settle treats the defended wave as held, so credit
		// the wave's full fleet (the predictor = exactly what the Defend panel
		// and the wave deploy).
		HammermanArmyPredictor.Fleet fleet = HammermanArmyPredictor.ComputeFleet(previousStage);
		int troops = 0;
		if (fleet?.Boats != null)
		{
			for (int i = 0; i < fleet.Boats.Count; i++)
			{
				troops += fleet.Boats[i].Count;
			}
		}
		if (troops > 0)
		{
			Achievements.Bump(avatar, "hammerman", null, troops, "hammerman defence settled");
		}
		Logger.Write($"[Hammerman] settled defence for player {avatar.UserID}: stage {previousStage} -> {avatar.HammermanStage} (fleet {troops} troops)");
		Save(avatar);
	}

	// libg LogicLevel::payForAttack(owner, true) (@0x2e8952), which the client runs
	// inside startHammermanAttack as the live defence starts. Unless the home is a
	// megabase (LogicLevel+0x132 = home JSON "megabase"; never the player's own
	// base) it takes 5 x experience_levels.csv AttackCost[expLevel] gold
	// (LogicGlobals::getAttackCost @0x2cc02c = getExperienceLevel(level)->+0x6c,
	// getItemAt(level - 1)); when gold is short the missing part is bought with
	// diamonds — getResourceDiamondCost(gold, missing, cost), capped at the
	// diamonds held — and gold drops to 0. Mirrored here so the wallet the next
	// 24101 sends matches what the device already paid.
	internal static void ChargeDefendPrice(ClientAvatar avatar)
	{
		int level = Math.Max(1, avatar.AvatarLevel);
		var row = CSVManager.Tables.GetWithGlobalID(11000000 + level - 1) as ExperienceLevels;
		if (row == null)
		{
			Logger.Write($"[Hammerman] no experience_levels row for level {level}; Defend price not charged");
			return;
		}
		int cost = row.AttackCost * 5;
		int gold = avatar.Resource_Resource1;
		int missing = cost - gold;
		if (missing >= 1)
		{
			int diamonds = Math.Min(GamePlayUtil.getResourceDiamondCost(3000001, missing, cost), avatar.Resource_Diamonds);
			avatar.Resource_Diamonds -= diamonds;
			avatar.Resource_Resource1 = 0;
			Logger.Write($"[Hammerman] Defend price {cost} gold for player {avatar.UserID}: had {gold}, paid {gold} gold + {diamonds} diamonds");
		}
		else
		{
			avatar.Resource_Resource1 = gold - cost;
			Logger.Write($"[Hammerman] Defend price {cost} gold for player {avatar.UserID}: gold {gold} -> {avatar.Resource_Resource1}");
		}
		Save(avatar);
	}

	private static void Save(ClientAvatar avatar)
	{
		File.WriteAllText(avatar.PPFilePath, avatar.SaveTOJSONHBVer);
	}
}
