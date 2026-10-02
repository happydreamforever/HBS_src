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
//
// The rolls happen ON THE DEVICE (the client's own csv + the node seed), so
// the server can never reproduce the exact stream — but 30.125 also reports no
// outcome, and the OwnHomeData that follows GoHome overwrites the client's
// self-granted pieces with the server's counts. Unless the server credits its
// own roll the drops the player watched fly in during the battle evaporate the
// moment they come home. This class therefore rolls the SAME distribution
// (same csv constants, same statue boost, same per-building odds) and credits
// the result to the avatar's piece counters, which ride 24101 as the
// 3000005..3000021 commodity pairs and persist in the pp save.
//
// Odds (globals.csv, mirrored from libg +0x1ac/+0x1b0/+0x1b8):
//   ARTIFACT_DROP_CHANCE_BUILDING  20 permille per regular building
//   ARTIFACT_DROP_CHANCE_TOWNHALL 250 permille once (the npc row's TH)
//   PROTO_PART_DROP_CHANCE_TOWNHALL 80 permille once, then rand(4) over parts
// plus the guaranteed TH piece counts on the npc row (npcs.csv
// Common/Rare/EpicArtifactPiecesFromTownHall — set on the boss-fight rows).
internal static class NpcChanceLoot
{
	// artifact_bonuses.csv row 10 ("BoostArtifactDrop") — the statue category
	// the client multiplies both artifact chances with (base + boost*base/100).
	private const int BoostArtifactDropSlotId = 30000010;

	private static readonly Dictionary<int, List<(string Piece, int Weight)>> RarityTables = new();

	// Rolls and credits the chance drops for one settled raid. buildingCount
	// is what NpcDataMessage actually served for the fight (captured on the
	// Device), town hall included; the roll assumes the base fell, the same
	// full-grant stance the resource bundle takes (no outcome on the wire).
	internal static string RollAndCredit(ClientAvatar avatar, long tile, int buildingCount, Npcs npc, Regions region, int nodeIndex)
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
		// Per-settle Random: System.Random is not thread-safe, and one roll per
		// settle keeps contention impossible.
		Random rng = new Random();

		List<string> granted = new List<string>();
		int regularBuildings = Math.Max(0, buildingCount - 1);
		for (int i = 0; i < regularBuildings; i++)
		{
			if (rng.Next(1000) < chanceRegular)
			{
				granted.Add(RollRarity(rng, rarities));
			}
		}
		if (rng.Next(1000) < chanceTownhall)
		{
			granted.Add(RollRarity(rng, rarities));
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
		// Prototype part: townhall roll, then rand(4) over ProtoPart1..4.
		if (rng.Next(1000) < GlobalInt("PROTO_PART_DROP_CHANCE_TOWNHALL"))
		{
			granted.Add("ProtoPart" + (rng.Next(4) + 1));
		}

		if (granted.Count == 0)
		{
			return "no chance drop (rolled " + regularBuildings + " regular@" + chanceRegular + "permille + TH@" + chanceTownhall + ")";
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

	private static string RollRarity(Random rng, List<(string Piece, int Weight)> rarities)
	{
		int total = 0;
		foreach (var r in rarities)
		{
			total += r.Weight;
		}
		if (total <= 0 || rarities.Count == 0)
		{
			return "CommonPiece";
		}
		int pick = rng.Next(total);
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
