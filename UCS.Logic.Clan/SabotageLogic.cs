using System;
using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Files.CSV_Logic;

namespace UCS.Logic.Clan;

// One picked sabotage target, kept alive so the caller can remove it from the
// stored level without re-parsing (the JArray positions ARE the wire contract —
// see below). Public because AllianceManager.TryExecuteCoopSabotage exposes it
// as an out parameter.
public class SabotagePick
{
	internal JObject Level;

	internal JArray Buildings;

	internal int Index;

	internal JObject Building;

	internal int DataId;

	internal int Hitpoints;

	internal string BuildingName = "";
}

// Server-side mirror of the client's sabotage pick, so both sides remove the
// SAME building from the SAME base.
//
// Client side (libg.so 30.125): LogicSabotageCommand::makeSabotage (@0x3001d1)
// runs when a 24111 command (id 9) executes: it requires LogicLevel state 4
// (scout) and command int1 == the coop base index at LogicLevel+0xd0, collects
// every building of the running level via
// LogicGameObjectManager::getGameObjects(manager, 0) — addGameObject (@0x2dd911)
// indexes those arrays BY GAME-OBJECT TYPE and 0 = buildings, so the candidate
// order is exactly the level-JSON "buildings" array order (the loader appends in
// JSON order) and traps/obstacles/decos/ships are never candidates — keeps
// those with LogicBuilding::isSabotageable (@0x2db1d1) = hitpoint component
// present && hitpoints >= 1 && (data->isPrototype() || data->getDamage(0) > 0),
// then picks candidates[Random(seed).nextInt(count)]. The chosen building is
// NOT destroyed by the command: setSabotageTarget (@0x2ed5c9) parks it at
// LogicLevel+0x128 with a 30-tick countdown and LogicLevel::tick (@0x2e5df6)
// calls HitpointComponent::sabotage() — the client removes the building itself,
// ~30 ticks later, with the sabotage animation. The server therefore only has to
// agree on WHICH building, and persist the removal in its stored LevelJson.
internal static class SabotageLogic
{
	// 24314 SabotageResultMessage codes (handler @0x282890): 0..5 localize a
	// failure TID and print it; anything >5 UNSIGNED (e.g. -1) is the silent
	// success path that just clears the HUD pending lock.
	internal const int ResultOk = 0;              // internal use only — wire value is WireSuccess
	internal const int ResultNotEnoughIntel = 1;  // wire code 0 = TID_REASON_NOT_ENOUGH_INTEL
	internal const int ResultNothingLeft = 2;     // wire code 5 = TID_SABOTAGE_FAILED_REASON_NOTHING_LEFT
	internal const int ResultNoMission = 3;       // no live operation/base — sent as code 5 too
	internal const int WireSuccess = -1;          // >5 unsigned => silent success

	// Live-game intel price (Operation wiki + the in-game confirm dialog
	// "Consecutive sabotages during this operation will cost more Intel"): the
	// n-th sabotage of an OPERATION costs 2n+1 intel (3, 5, 7, 9, ...), counted
	// across all bases of the operation, not per base.
	internal static int GetSabotageCost(int sabotagesAlreadyDoneThisOperation)
	{
		return 2 * (sabotagesAlreadyDoneThisOperation + 1) + 1;
	}

	internal static int GetSabotageCost(CoopMissionState mission)
	{
		int total = 0;
		if (mission?.Bases != null)
		{
			foreach (CoopBase coopBase in mission.Bases)
			{
				if (coopBase != null)
				{
					total += Math.Max(0, coopBase.SabotageCount);
				}
			}
		}
		return GetSabotageCost(total);
	}

	private static readonly Random _seedRandom = new Random();

	// libg Random (@0x3a3a38): the ctor zeroes the state, setSeed (@0x3a3a88)
	// stores the seed UNCHANGED (no scrambling). The core remaps a 0 seed to -1
	// before shifting, so 0 is legal on the wire — we still avoid it for variety.
	internal static int CreateSeed()
	{
		lock (_seedRandom)
		{
			int seed;
			do
			{
				seed = _seedRandom.Next(int.MinValue, int.MaxValue);
			}
			while (seed == 0);
			return seed;
		}
	}

	// xorshift32 core (@0x3a3ac0): a zero input is remapped to -1 first (cmp/bne
	// at 0x3a3aca — a 0 seed would never advance), then x^=x<<13; x^=x>>17
	// (ASR — signed int, so the sign bits propagate exactly like the ARM
	// instruction); x^=x<<5. nextInt stores the result back into the state.
	private static int XorshiftNext(ref int state)
	{
		unchecked
		{
			int x = state == 0 ? -1 : state;
			x ^= x << 13;
			x ^= x >> 17;
			x ^= x << 5;
			state = x;
			return x;
		}
	}

	// nextInt (@0x3a3af2): bound < 1 returns 0; x = next(); if (x < 0) x = -x
	// (ARM RSB — int.MinValue negates to itself); return x % bound (sdiv
	// remainder, sign of the dividend; a negative here is unreachable in practice
	// because it needs x == int.MinValue).
	internal static int NextInt(ref int state, int bound)
	{
		if (bound < 1)
		{
			return 0;
		}
		int x = XorshiftNext(ref state);
		if (x < 0)
		{
			x = -x;
		}
		return x % bound;
	}

	// isSabotageable, csv side. Damage is read the way the client does:
	// data->getDamage(0) — index 0 of the per-level "Damage" array, i.e. the
	// base damage of the row. Prototype rows are sabotageable even without a
	// Damage stat; this csv marks none, the OR clause is future-proofing.
	internal static bool IsSabotageable(JObject building)
	{
		if (building == null)
		{
			return false;
		}
		Buildings row = GetRow(building);
		if (row == null)
		{
			return false;
		}
		if (row.UnlockProtoAtLevel > 0 || !string.IsNullOrEmpty(row.PrototypeCost))
		{
			return true;
		}
		int[] damage = row.Damage;
		return damage != null && damage.Length > 0 && damage[0] > 0;
	}

	internal static Buildings GetRow(JObject building)
	{
		int dataId = building.Value<int?>("data") ?? 0;
		if (dataId < 1000000 || dataId >= 2000000)
		{
			return null; // not a buildings.csv global id
		}
		return CSVManager.Tables.GetWithGlobalID(dataId) as Buildings;
	}

	// Real hitpoints of one level-JSON building: the row's per-level "Hitpoints"
	// array indexed by lvl-1 (the csv groups one physical row per level).
	internal static int GetHitpoints(JObject building)
	{
		Buildings row = GetRow(building);
		int lvl = building.Value<int?>("lvl") ?? 1;
		int[] hp = row?.Hitpoints;
		if (hp == null || hp.Length == 0)
		{
			return 100;
		}
		int idx = lvl > 0 ? lvl - 1 : 0;
		if (idx >= hp.Length)
		{
			idx = hp.Length - 1;
		}
		return hp[idx] > 0 ? hp[idx] : 100;
	}

	// The base's real sabotage pool: every sabotageable building and the sum of
	// its hitpoints — the numbers CoopBase int3/int4 ("/{maxHp}" label) are
	// supposed to carry. CreateBases uses this instead of the old
	// npc.DefenseValue * 100 fake (harbor_1: 139 defenses, not 10 — the old pool
	// declared the base destroyed after 10 sabotages with 129 defenses standing).
	internal static void SummarizeDefenses(string levelJson, out int defenseCount, out int totalHitpoints)
	{
		defenseCount = 0;
		totalHitpoints = 0;
		if (string.IsNullOrEmpty(levelJson))
		{
			return;
		}
		JObject level;
		try
		{
			level = JObject.Parse(levelJson);
		}
		catch
		{
			return;
		}
		if (!(level["buildings"] is JArray buildings))
		{
			return;
		}
		for (int i = 0; i < buildings.Count; i++)
		{
			if (buildings[i] is JObject building && IsSabotageable(building))
			{
				defenseCount++;
				totalHitpoints += GetHitpoints(building);
			}
		}
	}

	// Runs the client's exact pick over the base's CURRENT stored level: the
	// buildings array in JSON order, filtered by IsSabotageable, indexed by the
	// mirrored RNG. Every building still present counts as alive — sabotage
	// deletes the building from the JSON instead of tracking per-building damage,
	// so "hitpoints >= 1" holds by construction and both sides agree as long as
	// the same seed meets the same JSON.
	internal static SabotagePick PickBuilding(CoopBase coopBase, int seed)
	{
		if (coopBase == null || string.IsNullOrEmpty(coopBase.LevelJson))
		{
			return null;
		}
		JObject level;
		try
		{
			level = JObject.Parse(coopBase.LevelJson);
		}
		catch
		{
			return null;
		}
		JArray buildings = level["buildings"] as JArray;
		if (buildings == null || buildings.Count == 0)
		{
			return null;
		}
		SabotagePick[] candidates = new SabotagePick[buildings.Count];
		int count = 0;
		for (int i = 0; i < buildings.Count; i++)
		{
			if (!(buildings[i] is JObject building) || !IsSabotageable(building))
			{
				continue;
			}
			candidates[count] = new SabotagePick
			{
				Level = level,
				Buildings = buildings,
				Index = i,
				Building = building,
				DataId = building.Value<int?>("data") ?? 0,
				Hitpoints = GetHitpoints(building),
				BuildingName = BuildingName(building)
			};
			count++;
		}
		if (count == 0)
		{
			return null;
		}
		int state = seed;
		return candidates[NextInt(ref state, count)];
	}

	internal static void RemovePicked(CoopBase coopBase, SabotagePick pick)
	{
		if (coopBase == null || pick?.Buildings == null || pick.Index < 0 || pick.Index >= pick.Buildings.Count)
		{
			return;
		}
		pick.Buildings.RemoveAt(pick.Index);
		coopBase.LevelJson = pick.Level.ToString(Newtonsoft.Json.Formatting.None);
		// Wire bookkeeping in REAL units: the picked building's csv hitpoints
		// leave the pool, so CoopBase int3 (destroyed hp) rises by exactly what
		// the "{destroyed}/{max}" label claims was destroyed. Legacy saves whose
		// MaxHp still is the old defenses*100 fake stay monotonic — 100 floor per
		// building via GetHitpoints.
		coopBase.RemainingDefenses = Math.Max(0, coopBase.RemainingDefenses - 1);
		coopBase.RemainingHp = Math.Max(0, coopBase.RemainingHp - Math.Max(1, pick.Hitpoints));
		int maxHp = coopBase.WireMaxHp;
		coopBase.RemainingHpPercent = maxHp > 0 ? Math.Max(0, 100 * coopBase.RemainingHp / maxHp) : 0;
		if (coopBase.RemainingHp == 0 || coopBase.RemainingDefenses == 0)
		{
			coopBase.State = 2;
		}
	}

	private static string BuildingName(JObject building)
	{
		int dataId = building.Value<int?>("data") ?? 0;
		if (dataId < 1000000 || dataId >= 2000000)
		{
			return "";
		}
		return (CSVManager.Tables.GetWithGlobalID(dataId) as Buildings)?.Name ?? "";
	}
}
