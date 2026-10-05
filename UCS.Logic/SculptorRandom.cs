using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Files;
using UCS.Logic.Manager;
using UCS.Packets;

namespace UCS.Logic;

// Server mirror of the sculptor's per-player statue RNG — libg 30.125
// LogicArtifactProductionComponent. The client rolls every statue locally
// (522 is client-simulated), so the server must keep the SAME RNG state, or
// the device shows one statue while the save holds another.
//
// State (sculptor building JSON "artifact_prod"; save @0x301d54, load @0x301f69):
//   r0..r11  one LogicRandom seed per artifacts.csv item. The index is
//            LogicData::getInstanceID() = GlobalID % 1000000 (@0x2e3a48) = the
//            NAMED-row index: Common 0, Rare 1, Epic 2, Common Ice 3 ... Epic Dark 11.
//            load reads r0, r1, ... until the first missing key.
//   c0..c35  anti-duplicate counters, index bonusCount * tier + bonusInstance
//            (ctor @0x30140c sizes it to 3 * 12 zeros; load reads leading keys).
//   t/id/a/b production timer, produced building gid, rolled bonus, rolled %.
//
// The state moves in exactly two places:
//   * createRandomAttribute (@0x30173c) reads the seed, rolls, then restores it
//     with setIteratedRandomSeed(entrySeed) (@0x301cb6): a roll never moves it.
//   * iterateRandoms (@0x3022ac), reached through artifactRemoved(true), runs
//     when a FINISHED statue leaves the sculptor: placed (BuyBuilding 500 ->
//     executeBuild -> artifactPlaced @0x302240), scrapped (524, index -1,
//     @0x2b4ac2) or stored (525, @0x2b5fce). It steps that type's seed once
//     (rand(100)) and bumps c[12 * tier + a] by one. Cancel (537) passes false:
//     no step, no bump.
// Missing seeds are appended by initializeRandomIfNeeded (@0x3016ac) at the
// 522, seeded clientSeconds + 8 * appendOrdinal.
internal static class SculptorRandom
{
	internal const int SculptorGlobalId = 1000011;

	internal const int Tiers = 3;

	internal sealed class ArtifactRow
	{
		public string Name;
		public int Instance;          // named-row index = LogicRandom slot = r-key index
		public int PiecesNeeded;      // LogicArtifactData +0x60
		public int SellResourceAmount;// +0x64
		public string PieceResource;  // +0x68
		public string SellResource;   // +0x6c
		public int BuildTimeS;        // +0x80
		public int ArtifactType;      // +0x84 (1 Standard, 2 Ice, 3 Fire, 4 Dark)
		public int Tier;              // 0 Common, 1 Rare, 2 Epic
		public int[] BoostPercentage; // +0x74
		public int[] BoostProbability;// +0x78
	}

	internal sealed class BonusRow
	{
		public string Name;
		public int Instance;
		public int Multiplier;        // BoostMultiplier, LogicArtifactBonusData +0x60
		public int ArtifactType;      // +0x78
	}

	internal sealed class RollResult
	{
		public int Bonus;             // a = bonus instance (artifact_bonuses.csv row)
		public int Value;             // b = rolled percentage
		public int Slot;
		public int Roll1;
		public int Roll2;
		public int Seed;
	}

	private static ArtifactRow[] _artifacts;
	private static BonusRow[] _bonuses;

	internal static ArtifactRow[] Artifacts
	{
		get
		{
			if (_artifacts == null)
			{
				Load();
			}
			return _artifacts;
		}
	}

	internal static BonusRow[] Bonuses
	{
		get
		{
			if (_bonuses == null)
			{
				Load();
			}
			return _bonuses;
		}
	}

	// c0..c35: the ctor sizes the counter list to getItemCount(bonuses) * 3.
	internal static int CounterCount => Bonuses.Length * Tiers;

	private static void Load()
	{
		var artifacts = new Table("Gamefiles/csv/artifacts.csv");
		var list = new List<ArtifactRow>();
		for (int i = 0; i < artifacts.GetRowCount(); i++)
		{
			Row row = artifacts.GetRowAt(i);
			var pctCol = artifacts.Columns["BoostPercentage"]._data;
			var probCol = artifacts.Columns["BoostProbability"]._data;
			var pct = new List<int>();
			var prob = new List<int>();
			for (int j = row._start; j < row._end; j++)
			{
				if (pctCol[j] == string.Empty && probCol[j] == string.Empty)
				{
					continue;
				}
				pct.Add(ParseInt(pctCol[j]));
				prob.Add(ParseInt(probCol[j]));
			}
			string pieceResource = Cell(artifacts, "PieceResource", row._start);
			list.Add(new ArtifactRow
			{
				Name = row.Name,
				Instance = i,
				PiecesNeeded = ParseInt(Cell(artifacts, "PiecesNeeded", row._start)),
				SellResourceAmount = ParseInt(Cell(artifacts, "SellResourceAmount", row._start)),
				PieceResource = pieceResource,
				SellResource = Cell(artifacts, "SellResource", row._start),
				BuildTimeS = ParseInt(Cell(artifacts, "BuildTimeS", row._start)),
				ArtifactType = ParseInt(Cell(artifacts, "ArtifactType", row._start)),
				// isRareArtifact @0x302398 / isEpicArtifact @0x231bcc compare PieceResource
				// with the four RarePiece* / EpicPiece* resources.
				Tier = pieceResource.StartsWith("RarePiece", StringComparison.Ordinal) ? 1
					: pieceResource.StartsWith("EpicPiece", StringComparison.Ordinal) ? 2 : 0,
				BoostPercentage = pct.ToArray(),
				BoostProbability = prob.ToArray(),
			});
		}

		var bonusTable = new Table("Gamefiles/csv/artifact_bonuses.csv");
		var bonuses = new List<BonusRow>();
		for (int i = 0; i < bonusTable.GetRowCount(); i++)
		{
			Row row = bonusTable.GetRowAt(i);
			bonuses.Add(new BonusRow
			{
				Name = row.Name,
				Instance = i,
				Multiplier = ParseInt(Cell(bonusTable, "BoostMultiplier", row._start)),
				ArtifactType = ParseInt(Cell(bonusTable, "ArtifactType", row._start)),
			});
		}

		_bonuses = bonuses.ToArray();
		_artifacts = list.ToArray();
	}

	// getArtifactData @0x30161c: the artifacts.csv item whose name equals the
	// buildings.csv row name of the produced statue.
	internal static ArtifactRow FindByBuilding(int buildingGlobalId)
	{
		string name = CSVManager.Tables.GetWithGlobalID(buildingGlobalId)?.GetName();
		if (name == null)
		{
			return null;
		}
		foreach (ArtifactRow row in Artifacts)
		{
			if (row.Name.Equals(name, StringComparison.Ordinal))
			{
				return row;
			}
		}
		return null;
	}

	internal static string BonusName(int instance) =>
		instance >= 0 && instance < Bonuses.Length ? Bonuses[instance].Name : $"bonus{instance}";

	// The client's LogicGameMode::getServerTimeInSecondsSince1970 (@0x2f6784) at
	// the 522: the startTime it got in 24101 plus subtick * 16 / 1000. Used only
	// to seed missing r-keys (a sculptor built this session).
	internal static int ClientSeconds(Device device, int subtick)
	{
		if (device != null && device.HomeClientUnixTime > 0 && subtick >= 0)
		{
			return device.HomeClientUnixTime + (int)((long)subtick * 16 / 1000);
		}
		return (int)TimeManager.getLocalTimeStamp();
	}

	// Leading-consecutive r-keys, then append the missing ones exactly like
	// initializeRandomIfNeeded: base + 8 * appendOrdinal.
	internal static int[] ReadSeeds(JObject prod, int clientSeconds)
	{
		var seeds = new int[Artifacts.Length];
		int saved = 0;
		for (int i = 0; i < seeds.Length && prod[$"r{i}"] != null; i++)
		{
			seeds[i] = prod.Value<int>($"r{i}");
			saved = i + 1;
		}
		for (int i = saved; i < seeds.Length; i++)
		{
			seeds[i] = clientSeconds + 8 * (i - saved);
		}
		return seeds;
	}

	internal static int[] ReadCounters(JObject prod)
	{
		var c = new int[CounterCount];
		for (int i = 0; i < c.Length && prod[$"c{i}"] != null; i++)
		{
			c[i] = prod.Value<int>($"c{i}");
		}
		return c;
	}

	// Writes r0..r11 / c0..c35 and drops stale extra r-keys (r12+ from the
	// withdrawn physical-row build): the client only ever indexes 0..11.
	internal static void WriteState(JObject prod, int[] seeds, int[] c)
	{
		for (int i = seeds.Length; prod[$"r{i}"] != null; i++)
		{
			prod.Remove($"r{i}");
		}
		for (int i = 0; i < seeds.Length; i++)
		{
			prod[$"r{i}"] = seeds[i];
		}
		for (int i = 0; i < c.Length; i++)
		{
			prod[$"c{i}"] = c[i];
		}
	}

	// createRandomAttribute @0x30173c, all on the artifact's own LogicRandom.
	internal static RollResult Roll(ArtifactRow art, int seed, int[] c, int stone, int metal)
	{
		var rng = new LogicRandom(seed);
		var result = new RollResult { Bonus = -1, Slot = -1, Roll1 = -1, Roll2 = -1, Seed = seed };

		// Three warm-up draws (@0x3017a4).
		rng.Rand(100);
		rng.Rand(100);
		rng.Rand(100);

		// Slot: roll1 = rand(sum), descending scan, first roll1 < acc + prob[i].
		int[] prob = art.BoostProbability;
		int total = 0;
		foreach (int p in prob)
		{
			total += p;
		}
		result.Roll1 = rng.Rand(total);
		int acc = 0;
		for (int i = prob.Length - 1; i >= 0; i--)
		{
			if (result.Roll1 < acc + prob[i])
			{
				result.Slot = i;
				break;
			}
			acc += prob[i];
		}
		if (result.Slot < 0)
		{
			return null; // client asserts here
		}

		// Bonus: same-element rows, minus BoostStone with 0 stone and BoostMetal
		// with 0 iron (@0x30194c-0x301994). w = max(1, maxC + 1 - c), maxC floor 0.
		var candidates = new List<BonusRow>();
		var counters = new List<int>();
		int maxC = 0;
		foreach (BonusRow bonus in Bonuses)
		{
			if (bonus.ArtifactType != art.ArtifactType)
			{
				continue;
			}
			if (stone == 0 && bonus.Name == "BoostStone")
			{
				continue;
			}
			if (metal == 0 && bonus.Name == "BoostMetal")
			{
				continue;
			}
			int v = c[Bonuses.Length * art.Tier + bonus.Instance];
			candidates.Add(bonus);
			counters.Add(v);
			maxC = Math.Max(maxC, v);
		}
		var weights = new int[candidates.Count];
		int weightSum = 0;
		for (int k = 0; k < weights.Length; k++)
		{
			weights[k] = Math.Max(1, maxC + 1 - counters[k]);
			weightSum += weights[k];
		}
		result.Roll2 = rng.Rand(weightSum);
		acc = 0;
		BonusRow picked = null;
		for (int k = weights.Length - 1; k >= 0; k--)
		{
			if (result.Roll2 < acc + weights[k])
			{
				picked = candidates[k];
				break;
			}
			acc += weights[k];
		}
		if (picked == null)
		{
			return null; // client asserts here
		}
		result.Bonus = picked.Instance;

		// Value: neighbour percentages around the slot, scaled by the multiplier.
		int[] pct = art.BoostPercentage;
		int slot = result.Slot;
		int lo;
		int hi;
		if (slot == 0)
		{
			lo = pct[0];
			hi = pct[1];
		}
		else if (slot == prob.Length - 1)
		{
			lo = pct[slot - 1];
			hi = pct[slot];
		}
		else
		{
			lo = pct[slot - 1];
			hi = pct[slot + 1];
		}
		int loScaled = lo * picked.Multiplier / 100;
		int hiScaled = hi * picked.Multiplier / 100;
		result.Value = Math.Max(1, loScaled + rng.Rand(Math.Max(1, hiScaled - loScaled + 1)));

		// setIteratedRandomSeed(entrySeed) (@0x301cb6): the seed is NOT moved.
		return result;
	}

	// iterateRandoms @0x3022ac — call BEFORE the production fields are cleared,
	// whenever a finished statue leaves the sculptor (place, scrap -1, store).
	// Returns a log fragment, or null when there was no production to remove.
	internal static string IterateOnRemoval(JObject prod)
	{
		if (prod == null || prod["id"] == null)
		{
			return null;
		}
		ArtifactRow art = FindByBuilding(prod.Value<int>("id"));
		if (art == null)
		{
			return null;
		}
		// The client skips the whole step (seed AND counter) unless it holds the
		// seed: instance < randoms count, and the count is the leading r-keys.
		int held = 0;
		while (prod[$"r{held}"] != null)
		{
			held++;
		}
		if (art.Instance >= held)
		{
			return $"{art.Name}: client holds {held} seeds, r{art.Instance} not stepped";
		}
		int before = prod.Value<int>($"r{art.Instance}");
		var rng = new LogicRandom(before);
		rng.Rand(100);
		prod[$"r{art.Instance}"] = rng.State;

		int[] c = ReadCounters(prod);
		int a = prod.Value<int?>("a") ?? 0;
		int index = Bonuses.Length * art.Tier + a;
		string bump = "c index out of range";
		if (index >= 0 && index < c.Length)
		{
			c[index]++;
			bump = $"c{index} -> {c[index]}";
		}
		for (int i = 0; i < c.Length; i++)
		{
			prod[$"c{i}"] = c[i];
		}
		return $"{art.Name}: r{art.Instance} {before} -> {rng.State}, {bump}";
	}

	// Finds the sculptor's artifact_prod object (there is only one sculptor).
	internal static JObject FindProduction(JObject home)
	{
		if (home?["buildings"] is not JArray buildings)
		{
			return null;
		}
		foreach (JToken building in buildings)
		{
			if (building.Value<int?>("data") == SculptorGlobalId)
			{
				return building["artifact_prod"] as JObject;
			}
		}
		return null;
	}

	// Statue-economy resources (PieceResource / SellResource names in artifacts.csv).
	internal static int GetResource(ClientAvatar avatar, string resource) =>
		resource switch
		{
			"CommonPiece" => avatar.Resource_CommonPiece,
			"RarePiece" => avatar.Resource_RarePiece,
			"EpicPiece" => avatar.Resource_EpicPiece,
			"CommonPieceIce" => avatar.Resource_CommonPieceIce,
			"RarePieceIce" => avatar.Resource_RarePieceIce,
			"EpicPieceIce" => avatar.Resource_EpicPieceIce,
			"CommonPieceFire" => avatar.Resource_CommonPieceFire,
			"RarePieceFire" => avatar.Resource_RarePieceFire,
			"EpicPieceFire" => avatar.Resource_EpicPieceFire,
			"CommonPieceDark" => avatar.Resource_CommonPieceDark,
			"RarePieceDark" => avatar.Resource_RarePieceDark,
			"EpicPieceDark" => avatar.Resource_EpicPieceDark,
			"PowerStone" => avatar.Resource_PowerStone,
			_ => 0
		};

	internal static void AddResource(ClientAvatar avatar, string resource, int delta)
	{
		switch (resource)
		{
			case "CommonPiece": avatar.Resource_CommonPiece += delta; break;
			case "RarePiece": avatar.Resource_RarePiece += delta; break;
			case "EpicPiece": avatar.Resource_EpicPiece += delta; break;
			case "CommonPieceIce": avatar.Resource_CommonPieceIce += delta; break;
			case "RarePieceIce": avatar.Resource_RarePieceIce += delta; break;
			case "EpicPieceIce": avatar.Resource_EpicPieceIce += delta; break;
			case "CommonPieceFire": avatar.Resource_CommonPieceFire += delta; break;
			case "RarePieceFire": avatar.Resource_RarePieceFire += delta; break;
			case "EpicPieceFire": avatar.Resource_EpicPieceFire += delta; break;
			case "CommonPieceDark": avatar.Resource_CommonPieceDark += delta; break;
			case "RarePieceDark": avatar.Resource_RarePieceDark += delta; break;
			case "EpicPieceDark": avatar.Resource_EpicPieceDark += delta; break;
			case "PowerStone": avatar.Resource_PowerStone += delta; break;
			default: Logger.Write($"[Sculptor] unknown statue resource '{resource}' ({delta:+#;-#;0})"); break;
		}
	}

	private static string Cell(Table table, string column, int row) =>
		table.Columns[column]._data[row];

	private static int ParseInt(string cell) =>
		int.TryParse((cell ?? string.Empty).Trim(), out int value) ? value : 0;

	// The client's LogicRandom (@0x3a3a60-0x3a3b4e).
	internal sealed class LogicRandom
	{
		internal int State;

		internal LogicRandom(int seed)
		{
			State = seed;
		}

		// iterateRandomSeed @0x3a3ac0: 0 -> -1, then x ^= x << 13; x ^= x >> 17
		// (ASR, C# int >> matches); x ^= x << 5.
		private static int Next(int x)
		{
			if (x == 0)
			{
				x = -1;
			}
			x ^= x << 13;
			x ^= x >> 17;
			x ^= x << 5;
			return x;
		}

		// rand @0x3a3af2: bound < 1 -> 0 without stepping; else step, store,
		// return x % bound for x >= 0, (-x) % bound otherwise.
		internal int Rand(int bound)
		{
			if (bound < 1)
			{
				return 0;
			}
			State = Next(State);
			return State >= 0 ? State % bound : -State % bound;
		}
	}
}
