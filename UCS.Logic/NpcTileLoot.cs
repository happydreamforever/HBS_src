using System;
using System.Collections.Concurrent;
using UCS.Core;
using UCS.Files;
using UCS.Files.CSV_Logic;

namespace UCS.Logic;

// Native 30.125 reads this normal-resource bundle from the map-node wire.
// LogicGameMode::setLootForAttacker uses it as available gold/wood/stone/iron.
// It is separate from the "Chance to get" bonus icons: Power Stones,
// prototype parts and Intel are rolled natively, reported by 14101's CGT
// extension and persisted by BattleBonusLoot. GoHome credits this bundle
// only after a confirmed NPC victory.
//
// This existing ordinary-NPC policy uses server-designed amounts, scaled
// with the npc row's ExpLevel and gated per resource. BossBaseRewards handles
// boss CSV Loot and generated-event multipliers separately. Bundle
// index 0 is Diamonds and stays 0; 1..4 are Resource1..Resource4
// (gold/wood/stone/iron) in resources.csv row order.
internal static class NpcTileLoot
{
	internal const int BundleResources = 5;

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
		// and unique_npc boss islands use BossBaseRewards with their native
		// CSV/event amounts instead of this ordinary-NPC formula.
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
}
