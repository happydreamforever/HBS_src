using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using UCS.Core;

namespace UCS.Logic.Manager;

// Hammerman Strikes Back -- the "Defend" event base.
//
// The defence is a canned replay: the server ships Lt. Hammerman's attack in
// Config/hammerman_replay.json and the 30.125 client plays it back against the
// player's own base, then builds the victory/defeat screen from its own battle
// log. Nothing about the outcome travels back over the wire (the client sends
// no AttackResultMessage for a defence -- only GoHomeMessage, which its own
// battle-end screen sends when the player leaves the result screen), so the wave
// cannot be decided from the protocol.
//
// What the config carries instead is the stage ladder: one entry per wave with
// its own command list, its own end tick, and a "player_wins" flag saying
// whether that wave is one the player is expected to hold. The replay is
// deterministic, so the outcome really is fixed per wave -- which is how the
// live event behaves too (Hammerman's deployment is identical on every retry).
//
// The army the wave lands is *not* the ladder's: it is whatever the client's own
// generator draws on the Defend panel (HammermanArmyPredictor), so the replay
// lands the fleet the panel promised instead of the handful of Flamers the
// captured replay happened to carry. ApplyStage therefore rebuilds the attacker
// avatar and the landing commands from that fleet, and keeps the ladder's own
// "units" only as the fallback for when the generator cannot run.
//
// A wave must also declare exactly the army its command list lands. The
// attacker avatar's "units" array is one slot per landing boat, and a boat that
// is never deployed has to carry cnt 0 -- that is how the captured replay marks
// its own two undeployed boats. A boat that is declared but never lands leaves
// the client with a unit that can never die, so the battle can never satisfy
// "all attacker units destroyed" and the replay aborts with "replay failed"
// instead of reaching the result screen. The same goes for "hero": the wave
// only carries it when its command list deploys it.
internal static class HammermanEventManager
{
	internal const string ReplayConfigPath = "Config/hammerman_replay.json";

	// LogicCommand ids and landing-ship data the deploy commands are built from.
	// 605 is LogicDeployLandingShipCommand (command dispatch table at 0x2b02a6),
	// and 28000000 is the "LandingShip" data the panel's own
	// setCommodityBoatLevelHelper (0x2a4b84) resolves by name.
	private const int DeployLandingShipCommandType = 605;
	private const int LandingShipDataId = 28000000;
	private const int EmptyBoatUnitId = 4000000;

	// setHammermanAttackDataToAvatar passes a literal 19 (0x13) to
	// setCommodityBoatLevelHelper for every boat, so the panel's whole fleet
	// sails at landing-boat level 19.
	private const int LandingShipLevel = 19;

	// The sub-tick ladder of the captured replay: its six boats land at 251, 262,
	// 269, 276, 283 and 290, seven sub-ticks apart after the first pair.
	private const int FirstDeploySubTick = 251;
	private const int DeploySubTickStep = 7;

	// Where the landing boats are put ashore. The first six are the positions the
	// captured replay itself lands on; the last two repeat a tile of an earlier
	// entry with the world position nudged inside it. That is safe because
	// LogicDeployLandingShipCommand::execute (0x2b123e) tests the *tile*
	// ((x >> 9, y >> 9)) with LogicTileMap::isValidAttackPos (0x312752), which only
	// asks for a tile that is water or shore -- and the captured replay already
	// lands three of its six boats on tile (16, 57) at three different positions.
	// A wave never needs more than eight: the generator has eight usable types.
	private static readonly int[][] LandingPositions =
	{
		new[] { 12739, 30061 }, // tile (24, 58)
		new[] { 9732, 29565 },  // tile (19, 57)
		new[] { 8933, 29389 },  // tile (17, 57)
		new[] { 8433, 29478 },  // tile (16, 57)
		new[] { 8529, 29670 },  // tile (16, 57)
		new[] { 8602, 29596 },  // tile (16, 57)
		new[] { 12611, 30061 }, // tile (24, 58)
		new[] { 9988, 29565 }   // tile (19, 57)
	};

	internal static bool ReplayConfigExists()
	{
		return File.Exists(ReplayConfigPath);
	}

	// Overlays the wave's command list, end tick and attacker army onto the
	// shared replay body and returns whether the wave is one the player is
	// expected to hold.
	//
	// The ladder entry is removed from the object either way: everything left in
	// it is sent straight to the client, and the client has no business seeing
	// the server's own bookkeeping.
	internal static bool ApplyStage(JObject replay, int stage)
	{
		JObject entry = FindStage(replay, stage);
		if (entry == null)
		{
			// No ladder (an older config) or a wave past the end of it: play the
			// shared body as-is and never clear the wave.
			replay.Remove("stages");
			Logger.WriteDebug($"Hammerman Strikes Back: no ladder entry for wave {stage}, playing the shared replay body.");
			return false;
		}

		// The fleet the Defend panel draws for this wave. It is what the replay has
		// to land, or the player sees one army promised and another one attacking.
		HammermanArmyPredictor.Fleet fleet = HammermanArmyPredictor.ComputeFleet(stage);

		if (entry["cmd"] is JArray commands)
		{
			replay["cmd"] = BuildCommands(commands, fleet);
		}
		if (entry["end_tick"] != null)
		{
			replay["end_tick"] = entry.Value<int>("end_tick");
		}

		// Trim the attacker's declared army down to what this wave actually
		// lands. Without this the client would hold the undeployed boats' units
		// on the map forever and abort the replay instead of ending the battle.
		if (replay["attacker"] is JObject attacker)
		{
			if (fleet != null)
			{
				ApplyFleet(attacker, fleet);
			}
			else if (entry["units"] is JArray units)
			{
				attacker["units"] = units.DeepClone();
			}

			JToken hero = entry["hero"];
			if (hero != null && hero.Type != JTokenType.Null)
			{
				attacker["hero"] = hero.DeepClone();
			}
			else
			{
				// The wave does not deploy a hero, so it must not declare one.
				attacker.Remove("hero");
			}
		}

		bool playerWins = entry.Value<bool?>("player_wins") ?? false;
		replay.Remove("stages");

		LogWave(stage, entry, replay, fleet, playerWins);
		return playerWins;
	}

	// The ladder's command list with this wave's landings in it. The ladder's own
	// deploy commands are dropped -- they land the fleet the config was written
	// with, which is not the fleet the panel shows -- while its artillery strikes
	// and its trailing end marker are kept as they are.
	private static JArray BuildCommands(JArray ladder, HammermanArmyPredictor.Fleet fleet)
	{
		if (fleet == null)
		{
			return (JArray)ladder.DeepClone();
		}

		List<JToken> commands = new List<JToken>();
		foreach (JToken command in ladder)
		{
			if (command.Value<int?>("ct") == DeployLandingShipCommandType
				&& command["c"]?.Value<int?>("d") == LandingShipDataId)
			{
				continue;
			}

			commands.Add(command.DeepClone());
		}

		for (int i = 0; i < fleet.Boats.Count; i++)
		{
			HammermanArmyPredictor.FleetBoat boat = fleet.Boats[i];
			int[] position = LandingPositions[i % LandingPositions.Length];
			commands.Add(new JObject
			{
				{ "ct", DeployLandingShipCommandType },
				{ "c", new JObject
					{
						{ "base", new JObject { { "t", FirstDeploySubTick + DeploySubTickStep * i } } },
						{ "d", LandingShipDataId },
						{ "i", boat.BoatIndex },
						{ "x", position[0] },
						{ "y", position[1] }
					}
				}
			});
		}

		// The captured replay lists its commands in execute sub-tick order, so keep
		// the landings sorted into the ladder's strikes the same way.
		JArray ordered = new JArray();
		foreach (JToken command in commands.OrderBy(SubTick))
		{
			ordered.Add(command);
		}

		return ordered;
	}

	// Rebuilds the attacker avatar's army the way the panel's own avatar holds it
	// (see HammermanArmyPredictor for the three calls that shape it).
	private static void ApplyFleet(JObject attacker, HammermanArmyPredictor.Fleet fleet)
	{
		JArray units = new JArray();
		JArray boatLevels = new JArray();
		Dictionary<int, int> levels = new Dictionary<int, int>();

		int next = 0;
		for (int i = 0; i < fleet.BoatCount; i++)
		{
			HammermanArmyPredictor.FleetBoat boat = null;
			if (next < fleet.Boats.Count && fleet.Boats[next].BoatIndex == i)
			{
				boat = fleet.Boats[next++];
			}

			units.Add(new JObject
			{
				{ "id", boat != null ? boat.UnitGlobalId : EmptyBoatUnitId },
				{ "cnt", boat != null ? boat.Count : 0 }
			});
			boatLevels.Add(new JObject { { "id", LandingShipDataId }, { "cnt", LandingShipLevel } });

			if (boat != null)
			{
				levels[boat.UnitGlobalId] = boat.Level;
			}
		}

		attacker["units"] = units;
		attacker["landing_boat_levels"] = boatLevels;

		// The unit's level travels in unit_upgrades: LogicLandingShip::subTick
		// (0x2defd9) spawns each unit at avatar->getUpgradeLevel(unitData), which
		// reads the slot for that data out of this list. Everything else the replay
		// carries -- the hero's own upgrades among them -- stays as it is.
		JArray upgrades = attacker["unit_upgrades"] as JArray;
		if (upgrades == null)
		{
			upgrades = new JArray();
			attacker["unit_upgrades"] = upgrades;
		}

		foreach (KeyValuePair<int, int> wanted in levels)
		{
			JObject slot = null;
			foreach (JToken candidate in upgrades)
			{
				if (candidate.Value<int?>("id") == wanted.Key)
				{
					slot = candidate as JObject;
					break;
				}
			}

			if (slot == null)
			{
				upgrades.Add(new JObject { { "id", wanted.Key }, { "cnt", wanted.Value } });
			}
			else
			{
				slot["cnt"] = wanted.Value;
			}
		}
	}

	private static int SubTick(JToken command)
	{
		return command["c"]?["base"]?.Value<int?>("t") ?? 0;
	}

	private static void LogWave(int stage, JObject entry, JObject replay,
		HammermanArmyPredictor.Fleet fleet, bool playerWins)
	{
		JArray landedUnits = replay["attacker"]?["units"] as JArray;
		int troops = 0;
		if (landedUnits != null)
		{
			foreach (JToken slot in landedUnits)
			{
				troops += slot.Value<int?>("cnt") ?? 0;
			}
		}

		string boats = fleet != null
			? "[" + string.Join(",", fleet.Boats.Select(boat => boat.BoatIndex)) + "]"
			: entry["deployed_boats"]?.ToString(Newtonsoft.Json.Formatting.None) ?? "?";

		Logger.WriteDebug($"Hammerman Strikes Back: wave {stage} -> \"{entry.Value<string>("note")}\" " +
			$"(commands={(replay["cmd"] as JArray)?.Count ?? 0}, end_tick={replay.Value<int?>("end_tick")}, " +
			$"boats={boats}, troops={troops}, hero={(replay["attacker"]?["hero"] != null ? "yes" : "no")}, " +
			$"declared={(playerWins ? "held" : "lost")}).");

		if (fleet == null)
		{
			Logger.Write($"[Hammerman] wave {stage}: no generated fleet, landing the config's own army " +
				$"(csv/events.csv row {ClientAvatar.HammermanEventIndex} unreadable).");
			return;
		}

		// The army the replay lands, boat by boat, so the CLI can be read against
		// the fleet the panel showed.
		Logger.Write($"[Hammerman] wave {stage} landing fleet for the replay " +
			$"(generator: a={fleet.A}, tier={fleet.Tier}, boats={fleet.BoatCount}, types={fleet.TypeCount}):");
		for (int i = 0; i < fleet.Boats.Count; i++)
		{
			HammermanArmyPredictor.FleetBoat boat = fleet.Boats[i];
			int[] position = LandingPositions[i % LandingPositions.Length];
			Logger.Write($"[Hammerman]   boat {boat.BoatIndex}: {boat.UnitName} x{boat.Count} (level {boat.Level}) " +
				$"-> lands at ({position[0]},{position[1]}) on sub-tick {FirstDeploySubTick + DeploySubTickStep * i}");
		}
	}

	private static JObject FindStage(JObject replay, int stage)
	{
		if (!(replay["stages"] is JArray stages))
		{
			return null;
		}

		foreach (JToken candidate in stages)
		{
			if (candidate is JObject entry && entry.Value<int?>("stage") == stage)
			{
				return entry;
			}
		}
		return null;
	}
}
