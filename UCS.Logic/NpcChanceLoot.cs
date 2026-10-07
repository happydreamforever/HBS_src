using System;
using System.Collections.Generic;
using UCS.Core;
using UCS.Files;
using UCS.Files.CSV_Logic;
using UCS.Logic.DataSlots;

namespace UCS.Logic;

// The "Chance to get" side of an npc_base raid: the artifact pieces (power
// stones), their rarity and the prototype part the client rolls per destroyed
// building in LogicHitpointComponent::loot (libg 30.125):
//
//   LogicHitpointComponent::loot                    0x3081a8  once per destroyed building
//   LogicHitpointComponent::getRandomArtifactPiece  0x3085e4  chance + rarity walk
//   LogicHitpointComponent::getRandomProtoPiece     0x3087e8  townhall path only
//   LogicHitpointComponent::shouldDropIntel         0x3089f0  townhall path only
//
// The rolls are SEEDED, not free-running: every loot() call constructs fresh
// LogicRandoms (xorshift32 — ctor 0x3a3a38, setSeed 0x3a3a88, rand 0x3a3af2)
// and seeds them with the attacked tile's map-node seed (LogicMapNode+0x58 —
// NpcTileLoot.NodeRollSeed is what our EncodeNode writes) plus getInstanceID
// of the level's npc row (gid % 1e6 — the num8 of the 24133 tail, captured on
// the Device as PendingBattleNpcGlobalId):
//
//   artifact  seed = nodeSeed + npcGid%1e6            rand(1000) vs chance‰, then rand(Σweights)
//   proto     seed = nodeSeed + npcGid%1e6 + 0x5ffc   rand(1000) vs 80‰,    then rand(4)
//   intel     seed = nodeSeed                         rand(100)  vs 25%     (not credited, below)
//
// The seed is battle-wide, so every building draws identically — a tile's
// drops are frozen, and this class REPLAYS them exactly: what the player
// watched fly in during the battle is what the avatar keeps. (30.125 reports
// no outcome, and the OwnHomeData that follows GoHome overwrites the client's
// self-granted pieces with these counts; without the replay the watched drops
// would be replaced by something else.)
//
// Odds (globals.csv, mirrored from libg +0x1ac/+0x1b0/+0x1b8), each raised by
// the statue boost (base + boost*base/100, slot 30000010 "BoostArtifactDrop"):
//   ARTIFACT_DROP_CHANCE_BUILDING   20 permille per regular building
//   ARTIFACT_DROP_CHANCE_TOWNHALL  250 permille once (the npc row's TH)
//   PROTO_PART_DROP_CHANCE_TOWNHALL 80 permille once, then rand(4) over parts
// plus the guaranteed TH piece counts on the npc row (npcs.csv
// Common/Rare/EpicArtifactPiecesFromTownHall — set on the boss-fight rows).
//
// Deliberately not replayed (the server has no counterpart to credit):
//   intel (25% + 10%/held, seeded with the node seed alone — ClientAvatar has
//   no intel counter and 24352 is a stub), the TH extra-VP roll, the epic
//   stage bonus (level[+0x110] — plain npc_base levels carry 0) and the
//   first-piece pity (needs getArtifactTutorial()'s mission id, a no-op once
//   the artifact tutorial is completed).
internal static class NpcChanceLoot
{
	// artifact_bonuses.csv row 10 ("BoostArtifactDrop") — the statue category
	// the client multiplies both artifact chances with (base + boost*base/100).
	private const int BoostArtifactDropSlotId = 30000010;

	// The proto roll's seed offset (getRandomProtoPiece 0x308838:
	// add r0, nodeSeed; movw r1, #0x5ffc; add r1, r0) — keeps its stream
	// decorrelated from the artifact roll seeded with nodeSeed + instanceId.
	private const int ProtoSeedOffset = 0x5ffc;

	private static readonly Dictionary<int, List<(string Piece, int Weight)>> RarityTables = new();

	// Replays and credits the chance drops for one settled raid. buildingCount
	// is what NpcDataMessage actually served for the fight (captured on the
	// Device), town hall included; npcGlobalId is the tail's num8 of that
	// serve. The roll assumes the base fell, the same full-grant stance the
	// resource bundle takes (no outcome on the wire).
	internal static string RollAndCredit(ClientAvatar avatar, long tile, int buildingCount, int npcGlobalId, Npcs npc, Regions region, int nodeIndex)
	{
		int artifactType = 1;
		if (region?.ArtifactType != null && nodeIndex >= 0 && nodeIndex < region.ArtifactType.Length)
		{
			artifactType = Math.Max(1, Math.Min(4, region.ArtifactType[nodeIndex]));
		}
		int boost = avatar.ArtifactBoosts?.GetValueByGlobalID(BoostArtifactDropSlotId) ?? 0;
		int chanceRegular = Boosted(GlobalInt("ARTIFACT_DROP_CHANCE_BUILDING"), boost);
		int chanceTownhall = Boosted(GlobalInt("ARTIFACT_DROP_CHANCE_TOWNHALL"), boost);
		List<(string Piece, int Weight)> rarities = RarityTable(artifactType);
		int totalWeight = 0;
		foreach ((string _, int weight) in rarities)
		{
			totalWeight += weight;
		}
		// getInstanceID of the level's npc row — half of every roll's seed.
		int instanceId = npcGlobalId % 1000000;

		List<string> granted = new List<string>();
		// One fresh LogicRandom per loot() call, exactly like the device; since
		// the seed is battle-wide every regular building draws identically.
		int regularBuildings = Math.Max(0, buildingCount - 1);
		for (int i = 0; i < regularBuildings; i++)
		{
			LogicRandom rng = new LogicRandom(NpcTileLoot.NodeRollSeed + instanceId);
			if (rng.Rand(1000) < chanceRegular)
			{
				granted.Add(RollRarity(rng, totalWeight, rarities));
			}
		}
		LogicRandom thRng = new LogicRandom(NpcTileLoot.NodeRollSeed + instanceId);
		if (thRng.Rand(1000) < chanceTownhall)
		{
			granted.Add(RollRarity(thRng, totalWeight, rarities));
		}
		// Guaranteed TH pieces come straight from the npc row (client: the
		// npcData +0xb8/+0xbc/+0xc0 counters added when the TH falls).
		int common = npc?.CommonArtifactPiecesFromTownHall ?? 0;
		int rare = npc?.RareArtifactPiecesFromTownHall ?? 0;
		int epic = npc?.EpicArtifactPiecesFromTownHall ?? 0;
		string prefix = artifactType switch
		{
			2 => "CommonPieceIce",
			3 => "CommonPieceFire",
			4 => "CommonPieceDark",
			_ => "CommonPiece"
		};
		for (int i = 0; i < common; i++)
		{
			granted.Add(prefix);
		}
		for (int i = 0; i < rare; i++)
		{
			granted.Add(RarityName(artifactType, 1));
		}
		for (int i = 0; i < epic; i++)
		{
			granted.Add(RarityName(artifactType, 2));
		}
		// Prototype part: townhall roll on its own +0x5ffc-offset stream, then
		// rand(4) over ProtoPart1..4 (client: protoResources[rand(4)]).
		LogicRandom protoRng = new LogicRandom(NpcTileLoot.NodeRollSeed + instanceId + ProtoSeedOffset);
		if (protoRng.Rand(1000) < GlobalInt("PROTO_PART_DROP_CHANCE_TOWNHALL"))
		{
			granted.Add("ProtoPart" + (protoRng.Rand(4) + 1));
		}

		if (granted.Count == 0)
		{
			return "no chance drop (replayed " + regularBuildings + " regular@" + chanceRegular + "permille + TH@" + chanceTownhall + ")";
		}
		var counts = new Dictionary<string, int>();
		foreach (string piece in granted)
		{
			counts.TryGetValue(piece, out int n);
			counts[piece] = n + 1;
		}
		var parts = new List<string>();
		foreach (KeyValuePair<string, int> kv in counts)
		{
			if (Apply(avatar, kv.Key, kv.Value))
			{
				parts.Add("+" + kv.Value + " " + kv.Key);
			}
		}
		return string.Join(", ", parts);
	}

	// libg's LogicRandom: one int of state. rand(b): b < 1 -> 0 (no advance),
	// otherwise advance xorshift32 (0 -> -1; x^=x<<13; x^=x>>17 ARITHMETIC;
	// x^=x<<5) and return |x| % b. C# int >> is arithmetic like ARM's asr, and
	// unchecked << wraps like the 32-bit eor; the branchless abs wraps
	// int.MinValue exactly like the ARM rsbs.
	private struct LogicRandom
	{
		private int _x;

		internal LogicRandom(int seed)
		{
			_x = seed;
		}

		internal int Rand(int b)
		{
			if (b < 1)
			{
				return 0;
			}
			int x = _x == 0 ? -1 : _x;
			x ^= x << 13;
			x ^= x >> 17;
			x ^= x << 5;
			_x = x;
			int sign = x >> 31;
			return ((x ^ sign) - sign) % b;
		}
	}

	private static string RollRarity(LogicRandom rng, int totalWeight, List<(string Piece, int Weight)> rarities)
	{
		if (totalWeight <= 0 || rarities.Count == 0)
		{
			return "CommonPiece";
		}
		// Client walk (0x308718): pick = rand(total) on the SAME stream that
		// drew the gate, rows in csv order, row i wins when pick < cumsum(i).
		int pick = rng.Rand(totalWeight);
		foreach (var r in rarities)
		{
			pick -= r.Weight;
			if (pick < 0)
			{
				return r.Piece;
			}
		}
		return rarities[rarities.Count - 1].Piece;
	}

	// artifacts.csv rows of one element family (ArtifactType 1=Life 2=Ice
	// 3=Fire 4=Dark), weights = PieceDropChance 85/12/3. No typed csv class
	// exists for this table, so read the raw cells like
	// NpcAttackRewardChanceLog does.
	private static List<(string Piece, int Weight)> RarityTable(int artifactType)
	{
		lock (RarityTables)
		{
			if (RarityTables.TryGetValue(artifactType, out List<(string, int)> cached))
			{
				return cached;
			}
		}
		List<(string Piece, int Weight)> table = new List<(string, int)>();
		foreach (Data d in CSVManager.Tables.DataTables[29].Datas)
		{
			if (string.IsNullOrEmpty(d.Row.Name))
			{
				continue;
			}
			string rawType = Cell(d, "ArtifactType");
			string rawDrop = Cell(d, "PieceDropChance");
			string piece = Cell(d, "PieceResource");
			if (int.TryParse(rawType, out int type) && int.TryParse(rawDrop, out int weight) && type == artifactType)
			{
				table.Add((piece, weight));
			}
		}
		lock (RarityTables)
		{
			RarityTables[artifactType] = table;
		}
		return table;
	}

	private static string Cell(Data d, string column)
	{
		var col = d.Row.Table.Columns[column];
		return col == null ? "" : col._data[d.Row._start];
	}

	private static string RarityName(int artifactType, int tier)
	{
		// tier 1 = rare, 2 = epic (tier 0 common handled by the caller's prefix)
		string suffix = artifactType switch
		{
			2 => "Ice",
			3 => "Fire",
			4 => "Dark",
			_ => ""
		};
		return (tier == 2 ? "EpicPiece" : "RarePiece") + suffix;
	}

	private static int Boosted(int baseChance, int boost)
	{
		return baseChance + boost * baseChance / 100;
	}

	private static int GlobalInt(string name)
	{
		foreach (Data d in CSVManager.Tables.DataTables[14].Datas)
		{
			if (d is Globals g && g.Name == name)
			{
				return g.NumberValue;
			}
		}
		return 0;
	}

	// PieceResource string -> avatar counter (the fields 24101 encodes as
	// 3000005..3000021). Returns false for names with no counter.
	private static bool Apply(ClientAvatar avatar, string piece, int count)
	{
		switch (piece)
		{
			case "CommonPiece":
				avatar.Resource_CommonPiece += count;
				return true;
			case "RarePiece":
				avatar.Resource_RarePiece += count;
				return true;
			case "EpicPiece":
				avatar.Resource_EpicPiece += count;
				return true;
			case "CommonPieceIce":
				avatar.Resource_CommonPieceIce += count;
				return true;
			case "RarePieceIce":
				avatar.Resource_RarePieceIce += count;
				return true;
			case "EpicPieceIce":
				avatar.Resource_EpicPieceIce += count;
				return true;
			case "CommonPieceFire":
				avatar.Resource_CommonPieceFire += count;
				return true;
			case "RarePieceFire":
				avatar.Resource_RarePieceFire += count;
				return true;
			case "EpicPieceFire":
				avatar.Resource_EpicPieceFire += count;
				return true;
			case "CommonPieceDark":
				avatar.Resource_CommonPieceDark += count;
				return true;
			case "RarePieceDark":
				avatar.Resource_RarePieceDark += count;
				return true;
			case "EpicPieceDark":
				avatar.Resource_EpicPieceDark += count;
				return true;
			case "ProtoPart1":
				avatar.Resource_ProtoPart1 += count;
				return true;
			case "ProtoPart2":
				avatar.Resource_ProtoPart2 += count;
				return true;
			case "ProtoPart3":
				avatar.Resource_ProtoPart3 += count;
				return true;
			case "ProtoPart4":
				avatar.Resource_ProtoPart4 += count;
				return true;
			default:
				return false;
		}
	}
}
