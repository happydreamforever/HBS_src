using System;
using System.Collections.Concurrent;
using UCS.Core;
using UCS.Files;
using UCS.Files.CSV_Logic;

namespace UCS.Logic;

// 30.125 has no battle-result message: the only battle-end traffic is the
// payload-less EndCombatCommand (603) inside ExecuteCommandsMessage (14102)
// and GoHomeMessage (14101, a bool its ctor never sets), so the server can
// never learn stars, destruction percent or looted amounts. What the client
// DOES read from the server is the loot bundle on the map-node wire —
// LogicMapNode::decode (0x2eea8a) reads five per-resource ints into the node's
// embedded LogicResourceBundle, and LogicGameMode::setLootForAttacker
// (0x2f7164) uses that bundle as the battle's available loot through
// LogicPlayerMap::getTileLootAmount (0x2f13a4), only falling back to a
// snapshot of the defender avatar's resources when the tile has none. That
// bundle is therefore this server's authoritative NPC tile loot:
// PlayerMapState.EncodeNode states it on the wire, and GoHomeMessage credits
// the same numbers when the attacker comes home, so the battle screens and
// the resource bars agree.
//
// Amounts are server-designed — npcs.csv carries no loot data (its Loot
// column is 0 on every row and the level JSONs give buildings no stored
// resources, so the client's own storage/producer math nets zero for NPC
// defenders). They scale with the npc row's ExpLevel, the same level the map
// badge shows, gated per resource the way progression gates them. Bundle
// index 0 is Diamonds and stays 0; 1..4 are Resource1..Resource4
// (gold/wood/stone/iron) in resources.csv row order.
internal static class NpcTileLoot
{
	internal const int BundleResources = 5;

	// The map node's battle-roll seed (LogicMapNode+0x58, ctor default -1):
	// PlayerMapState.EncodeNode writes this into the node wire, and the
	// client's three battle-time chance rolls seed from it — artifact piece
	// nodeSeed + npcGid%1e6, prototype part nodeSeed + npcGid%1e6 + 0x5ffc,
	// intel nodeSeed alone (getRandomArtifactPiece 0x3085e4 / getRandomProtoPiece
	// 0x3087e8 / shouldDropIntel 0x3089f0). A fixed value keeps every tile's
	// drops deterministic, which is what lets NpcChanceLoot replay them exactly;
	// -1 would switch the client to the battle level's own random stream
	// (LogicLevel+0xd4, ctor seed 112) instead.
	internal const int NodeRollSeed = 0;

	// Encode() runs on every OwnHomeData and iterates every explored node;
	// the loot depends only on the CSVs, so compute each tile once.
	private static readonly ConcurrentDictionary<long, int[]> Cache = new ConcurrentDictionary<long, int[]>();

	internal static int[] ForTile(long tileIndex)
	{
		return Cache.GetOrAdd(tileIndex, ComputeTile);
	}

	private static int[] ComputeTile(long tileIndex)
	{
		int[] loot = new int[BundleResources];
		int regionIndex = (int)(tileIndex >> 8);
		int nodeIndex = (int)(tileIndex & 255);
		Regions region = CSVManager.Tables.GetWithGlobalID(38000000 + regionIndex) as Regions;
		if (region?.Nodes == null || nodeIndex < 0 || nodeIndex >= region.Nodes.Length)
		{
			return loot;
		}
		// Only plain npc_base tiles carry a loot bundle. Outposts are paid
		// through their own capture flow (EndCombatCommand → OutpostProduction),
		// and the unique_npc boss islands (Dr. T / Gearheart / Hammerman) settle
		// through their stage logic instead of a material reward.
		if (!string.Equals(region.Nodes[nodeIndex], "npc_base", StringComparison.Ordinal))
		{
			return loot;
		}
		string levelFile = region.LevelFile != null && nodeIndex >= 0 && nodeIndex < region.LevelFile.Length
			? region.LevelFile[nodeIndex]
			: null;
		if (string.IsNullOrEmpty(levelFile))
		{
			return loot;
		}
		foreach (Data data in CSVManager.Tables.DataTables[17].Datas)
		{
			if (data is Npcs npc && npc.LevelFile == levelFile)
			{
				int level = Math.Max(0, npc.ExpLevel);
				loot[1] = 400 * level;                       // gold
				loot[2] = 250 * level;                       // wood
				if (level >= 10)
				{
					loot[3] = 120 * level;                   // stone
				}
				if (level >= 20)
				{
					loot[4] = 60 * level;                    // iron
				}
				return loot;
			}
		}
		return loot;
	}

	// "gold/wood/stone/iron" for logs; index 0 (Diamonds) is always 0.
	internal static string Describe(int[] loot)
	{
		return $"{loot[1]}/{loot[2]}/{loot[3]}/{loot[4]}";
	}

	// Shared tile -> csv lookup for the settle path (NpcChanceLoot rolls the
	// "chance to get" drops for the same tile the bundle was stated for).
	// Resolves any tile, not just plain npc_base — callers gate themselves.
	internal static bool TryResolve(long tileIndex, out Regions region, out int nodeIndex, out Npcs npc)
	{
		region = null;
		npc = null;
		nodeIndex = (int)(tileIndex & 255);
		int regionIndex = (int)(tileIndex >> 8);
		region = CSVManager.Tables.GetWithGlobalID(38000000 + regionIndex) as Regions;
		if (region?.Nodes == null || nodeIndex < 0 || nodeIndex >= region.Nodes.Length)
		{
			return false;
		}
		string levelFile = region.LevelFile != null && nodeIndex < region.LevelFile.Length
			? region.LevelFile[nodeIndex]
			: null;
		if (string.IsNullOrEmpty(levelFile))
		{
			return false;
		}
		foreach (Data data in CSVManager.Tables.DataTables[17].Datas)
		{
			if (data is Npcs candidate && candidate.LevelFile == levelFile)
			{
				npc = candidate;
				return true;
			}
		}
		return false;
	}
}
