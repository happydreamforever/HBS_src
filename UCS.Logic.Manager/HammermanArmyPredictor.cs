using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using UCS.Core;

namespace UCS.Logic.Manager;

// Hammerman Strikes Back -- the enemy fleet the client will show on the event
// screen ("what will attack me"), and now also the fleet the replay lands.
//
// The fleet is not read from any CSV that lists an army, and it is not the
// replay either. 30.125 builds it locally in
//   PlayerActionMenu::addDefenceEventInfo (0x252af4)
//     -> LogicGameMode::getHammermanAvatar (0x2f7620)
//       -> LogicHammermanAttackHelper::C2 (0x2f7658)
//         -> setHammermanAttackDataToAvatar (0x2f791c)
// Every number below was read out of libg.so:
//
//   progress = commodity 17000005 = the value this server stores as HammermanStage
//   a        = progress * 100 + 300                       (helper+0x08)
//   tier     = (int)((progress + 0.5) * 50.0 + 99.0) / 100 (helper+0x04, literals at 0x2f7758/0x2f7760)
//   boats    = 8 * tier                                    (helper+0x0c: 8 / 16 / 24 / 32)
//   unit type with N levels: b = N - 1
//   level    = b - (C0 * (1000 - a)) / (C1 + b) / 100      (LogicEventData::getDefenseEventAttackLevel,
//                                                           0x2c7b6c; both divisions are integer)
//   a type joins the fleet when level >= 1, it is not an NPC and HousingSpace > 0
//   per boat: count = 24 / HousingSpace, and the per-type caps come from
//             LogicHammermanAttackHelper::canAddUnit (0x2f7d58)
//   the event row's C0/C1/C2 come from csv/events.csv (row 7 = "Hammerman",
//   70 / 15 / 5 for this config)
//
// The level count is LogicData+0x60: LogicAvatar::setUpgradeLevel (0x2a5288)
// rejects a level >= item->[0x60] ("Level is out of bounds!") and drops it to
// item->[0x60] - 1, and LogicClientAvatar::loadForReplay (0x2a8741) clamps the
// unit_upgrades count the same way. It is taken here as the number of rows in the
// unit's block of characters.csv that carry a Hitpoints value -- Rifleman 25,
// Heavy 25, Zooka 24, Warrior 23, Tank 20, Healer 16, Grenadier 15, Flamer 12 --
// which is also the block's highest UpgradeHouseLevel.
//
// setHammermanAttackDataToAvatar also fixes the shape of the army the panel and
// the replay both have to carry. Per landing boat i it calls
//   avatar->setUpgradeLevel(unitData, level)                (vtable 0xd8)
//   avatar->commodityCountSetHelperBoatTroops(i, unitData, 24 / HousingSpace)  (0xbc)
//   avatar->setCommodityBoatLevelHelper(i, 19)              (0x88)
// so "units" is one slot per landing boat (the deploy command's "i" is that boat
// index: LogicDeployLandingShipCommand::execute calls getUnitCount(i)/getUnitData(i),
// both of which index the list at LogicAvatar+0xc that loadForReplay fills from
// "units"), "landing_boat_levels" carries cnt 19 for every boat, and the unit's
// level rides in "unit_upgrades" as {id: unit global id, cnt: level}.
internal static class HammermanArmyPredictor
{
	// canAddUnit only ever accepts characters items 0..8 (global ids 4000000-4000008);
	// anything else returns false, so those nine are the whole fleet pool.
	private const int FirstCharacterGlobalId = 4000000;
	private const int LastUsableCharacterGlobalId = 4000008;

	private sealed class EventRow
	{
		internal string Name;
		internal int C0;
		internal int C1;
		internal int C2;
	}

	private sealed class Unit
	{
		internal int GlobalId;
		internal string Name;
		internal int Levels;
		internal int HousingSpace;
		internal bool IsNpc;
	}

	private sealed class Candidate
	{
		internal Unit Unit;
		internal int Level;
	}

	// One landing boat of a wave's fleet. BoatIndex is the number the deploy
	// command has to carry, Count is what commodityCountSetHelperBoatTroops stores
	// and Level is what setUpgradeLevel stores in the attacker's unit_upgrades slot.
	internal sealed class FleetBoat
	{
		internal int BoatIndex;
		internal int UnitGlobalId;
		internal string UnitName;
		internal int Count;
		internal int Level;
	}

	// A wave's fleet: the boats that carry troops, in landing order, plus the
	// inputs the client's generator used (logged so a disagreement with the panel
	// can be traced back to one of them).
	internal sealed class Fleet
	{
		internal int Stage;
		internal string EventName;
		internal int C0;
		internal int C1;
		internal int C2;
		internal int A;
		internal int Tier;
		internal int BoatCount;
		internal int TypeCount;
		internal List<FleetBoat> Boats = new List<FleetBoat>();
	}

	// The wave's fleet, or null when the CSVs the generator needs are missing.
	// Never throws: a broken CSV must not break the Defend press.
	internal static Fleet ComputeFleet(int stage)
	{
		try
		{
			return ComputeFleetInternal(stage);
		}
		catch (Exception ex)
		{
			Logger.WriteDebug($"[Hammerman] fleet generator unavailable for wave {stage}: {ex.Message}");
			return null;
		}
	}

	// Logs the fleet the client will draw for this wave, plus the reward table the
	// panel shows.
	internal static void LogFleet(int stage, long playerId)
	{
		try
		{
			LogFleetInternal(stage, playerId);
		}
		catch (Exception ex)
		{
			Logger.WriteDebug($"[Hammerman] fleet preview unavailable for wave {stage}: {ex.Message}");
		}
	}

	private static void LogFleetInternal(int stage, long playerId)
	{
		Fleet fleet = ComputeFleetInternal(stage);
		if (fleet == null)
		{
			Logger.WriteDebug("[Hammerman] fleet preview: no defence-event row in csv/events.csv.");
			return;
		}

		Logger.Write($"[Hammerman] wave {stage} enemy fleet for player {playerId} " +
			$"(client-side generator, csv/events.csv row \"{fleet.EventName}\" C0/C1/C2={fleet.C0}/{fleet.C1}/{fleet.C2}, " +
			$"a={fleet.A}, tier={fleet.Tier}, boats={fleet.BoatCount}, types={fleet.TypeCount}):");

		// The boat index is the one a deploy command carries, so it is also the one
		// the replay has to use.
		int next = 0;
		for (int i = 0; i < fleet.BoatCount; i++)
		{
			if (next < fleet.Boats.Count && fleet.Boats[next].BoatIndex == i)
			{
				FleetBoat boat = fleet.Boats[next++];
				Logger.Write($"[Hammerman]   boat {i}: {boat.UnitName} x{boat.Count} (level {boat.Level})");
			}
			else
			{
				Logger.Write($"[Hammerman]   boat {i}: (empty)");
			}
		}

		Logger.Write("[Hammerman]   gunboat: level 19 with the abilities of csv/spells.csv (setGunboatLevels)");

		LogRewards();
	}

	private static Fleet ComputeFleetInternal(int stage)
	{
		EventRow row = LoadEventRow(ClientAvatar.HammermanEventIndex);
		if (row == null)
		{
			return null;
		}

		Fleet fleet = new Fleet
		{
			Stage = stage,
			EventName = row.Name,
			C0 = row.C0,
			C1 = row.C1,
			C2 = row.C2,
			A = stage * 100 + 300,
			Tier = (int)((stage + 0.5) * 50.0 + 99.0) / 100
		};
		fleet.BoatCount = 8 * fleet.Tier;

		List<Candidate> candidates = new List<Candidate>();
		foreach (Unit unit in LoadUnits())
		{
			if (unit.IsNpc || unit.HousingSpace <= 0 || unit.Levels <= 1) continue;
			if (unit.GlobalId > LastUsableCharacterGlobalId) continue;

			int b = unit.Levels - 1;
			int level = b - (row.C0 * (1000 - fleet.A)) / (row.C1 + b) / 100;
			if (level < 1) continue;

			candidates.Add(new Candidate { Unit = unit, Level = level });
		}
		fleet.TypeCount = candidates.Count;

		// The client walks its candidate list in CSV order and writes each one into
		// boat (boats * i / count), so a boat that is hit twice keeps the last type
		// that was allowed -- canAddUnit caps how often a type may be repeated.
		Candidate[] slots = new Candidate[fleet.BoatCount];
		Dictionary<int, int> used = new Dictionary<int, int>();
		for (int i = 0; i < candidates.Count; i++)
		{
			int slot = fleet.BoatCount * i / candidates.Count;
			if (slot < 0 || slot >= fleet.BoatCount) continue;

			int globalId = candidates[i].Unit.GlobalId;
			int have;
			if (!used.TryGetValue(globalId, out have)) have = 0;
			if (!CanAddUnit(globalId, have)) continue;

			slots[slot] = candidates[i];
			used[globalId] = have + 1;
		}

		for (int i = 0; i < fleet.BoatCount; i++)
		{
			Candidate placed = slots[i];
			if (placed == null) continue;

			fleet.Boats.Add(new FleetBoat
			{
				BoatIndex = i,
				UnitGlobalId = placed.Unit.GlobalId,
				UnitName = placed.Unit.Name,
				Count = 24 / placed.Unit.HousingSpace,
				Level = placed.Level
			});
		}

		return fleet;
	}

	// canAddUnit(int globalId, int alreadyPlaced) -- 0x2f7d58, read straight out of
	// the jump table. It is a whitelist as much as a cap: only these nine character
	// items can ever be placed.
	private static bool CanAddUnit(int globalId, int alreadyPlaced)
	{
		switch (globalId)
		{
			case 4000000: // Rifleman
				return true;
			case 4000004: // Tank
			case 4000006: // Healer
				return alreadyPlaced < 3;
			case 4000001: // Heavy
			case 4000002: // Zooka
			case 4000003: // Warrior
			case 4000007: // Grenadier
				return alreadyPlaced <= 7;
			case 4000008: // Flamer -- never in this event
				return alreadyPlaced < 1;
			default:
				return false;
		}
	}

	// The reward rows the panel lists under the fleet: csv/persistent_event_rewards.csv
	// (table 42, LogicEventManager::getRewardsForPersistentEvent).
	private static void LogRewards()
	{
		List<string[]> rows = ReadCsv("persistent_event_rewards.csv");
		if (rows.Count < 3) return;

		int cBuildings = Column(rows[0], "BuildingsDestroyed"),
			cWood = Column(rows[0], "WoodReward"),
			cStone = Column(rows[0], "StoneReward"),
			cMetal = Column(rows[0], "MetalReward"),
			cProto = Column(rows[0], "ProtopartReward");

		Logger.Write("[Hammerman]   reward if the wave is held (by buildings destroyed):");
		for (int i = 2; i < rows.Count; i++)
		{
			string[] row = rows[i];
			Logger.Write($"[Hammerman]     {Int(row, cBuildings)} buildings -> " +
				$"{Int(row, cWood)} wood / {Int(row, cStone)} stone / {Int(row, cMetal)} metal + " +
				$"{Int(row, cProto)} prototype part(s)");
		}
	}

	// The client picks the event row as getTable(40).getItemAt(commodity(17000004) - 1),
	// i.e. the 1-based event index minus one over the data rows.
	private static EventRow LoadEventRow(int eventIndex)
	{
		List<string[]> rows = ReadCsv("events.csv");
		if (rows.Count < 3) return null;

		int cName = Column(rows[0], "Name"),
			cC0 = Column(rows[0], "C0"),
			cC1 = Column(rows[0], "C1"),
			cC2 = Column(rows[0], "C2"),
			cDefence = Column(rows[0], "PlayerDefenceEvent"),
			cBoombox = Column(rows[0], "BoomboxEntry");

		int wanted = 2 + eventIndex - 1;
		if (wanted < rows.Count && IsHammermanDefenceRow(rows[wanted], cDefence, cBoombox))
		{
			return Build(rows[wanted], cName, cC0, cC1, cC2);
		}

		// The index moved: fall back to the last defence row that is Hammerman's.
		for (int i = rows.Count - 1; i >= 2; i--)
		{
			if (IsHammermanDefenceRow(rows[i], cDefence, cBoombox))
			{
				Logger.WriteDebug($"[Hammerman] fleet preview: events.csv row {eventIndex} is not Hammerman's, " +
					$"using \"{Value(rows[i], cName)}\" instead.");
				return Build(rows[i], cName, cC0, cC1, cC2);
			}
		}

		return null;
	}

	private static bool IsHammermanDefenceRow(string[] row, int cDefence, int cBoombox)
	{
		return Value(row, cDefence).Equals("true", StringComparison.OrdinalIgnoreCase)
			&& Value(row, cBoombox).Equals("hammerman", StringComparison.OrdinalIgnoreCase);
	}

	private static EventRow Build(string[] row, int cName, int cC0, int cC1, int cC2)
	{
		return new EventRow
		{
			Name = Value(row, cName),
			C0 = Int(row, cC0),
			C1 = Int(row, cC1),
			C2 = Int(row, cC2)
		};
	}

	// csv/characters.csv holds one row per unit level; a row with a Name starts a new
	// unit and the following nameless rows are its levels, which is what the client
	// folds into one LogicData item with per-level array columns. The item index is
	// therefore the block index, and the global id is 4000000 + block index.
	private static List<Unit> LoadUnits()
	{
		List<string[]> rows = ReadCsv("characters.csv");
		List<Unit> units = new List<Unit>();
		if (rows.Count < 3) return units;

		int cName = Column(rows[0], "Name"),
			cHousing = Column(rows[0], "HousingSpace"),
			cHitpoints = Column(rows[0], "Hitpoints"),
			cNpc = Column(rows[0], "IsNpc");

		Unit current = null;
		for (int i = 2; i < rows.Count; i++)
		{
			string[] row = rows[i];
			string name = Value(row, cName);
			if (name.Length > 0)
			{
				current = new Unit
				{
					GlobalId = FirstCharacterGlobalId + units.Count,
					Name = name,
					HousingSpace = Int(row, cHousing)
				};
				units.Add(current);
			}

			if (current == null) continue;
			if (Value(row, cHitpoints).Length > 0) current.Levels++;
			string npc = Value(row, cNpc);
			if (npc.Length > 0) current.IsNpc = npc.Equals("true", StringComparison.OrdinalIgnoreCase);
		}

		return units;
	}

	private static List<string[]> ReadCsv(string fileName)
	{
		List<string[]> rows = new List<string[]>();
		string path = Path.Combine("Gamefiles", "csv", fileName);
		if (!File.Exists(path))
		{
			throw new FileNotFoundException($"missing {path}");
		}

		foreach (string line in File.ReadAllLines(path))
		{
			rows.Add(SplitLine(line));
		}

		return rows;
	}

	// Quoted fields are real here (dates, "1,000"-style costs, TIDs), so this cannot
	// just be line.Split(',').
	private static string[] SplitLine(string line)
	{
		List<string> fields = new List<string>();
		StringBuilder field = new StringBuilder();
		bool quoted = false;

		for (int i = 0; i < line.Length; i++)
		{
			char c = line[i];
			if (quoted)
			{
				if (c != '"')
				{
					field.Append(c);
				}
				else if (i + 1 < line.Length && line[i + 1] == '"')
				{
					field.Append('"');
					i++;
				}
				else
				{
					quoted = false;
				}
			}
			else if (c == '"')
			{
				quoted = true;
			}
			else if (c == ',')
			{
				fields.Add(field.ToString());
				field.Length = 0;
			}
			else
			{
				field.Append(c);
			}
		}

		fields.Add(field.ToString());
		return fields.ToArray();
	}

	private static int Column(string[] header, string name)
	{
		for (int i = 0; i < header.Length; i++)
		{
			if (string.Equals(header[i].Trim(), name, StringComparison.OrdinalIgnoreCase)) return i;
		}

		return -1;
	}

	private static string Value(string[] row, int column)
	{
		if (column < 0 || column >= row.Length) return string.Empty;
		return row[column].Trim();
	}

	private static int Int(string[] row, int column)
	{
		int value;
		if (int.TryParse(Value(row, column), NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
		{
			return value;
		}

		return 0;
	}
}
