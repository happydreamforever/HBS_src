using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Files;
using UCS.Files.CSV_Logic;
using UCS.Helpers.List;
using UCS.Logic.Enums;
using UCS.Logic.Manager;

namespace UCS.Logic;

internal sealed class PlayerMapState
{
	private const long HammermanTestPlayerId = 100026L;

	private const string HammermanNodeName = "defence_event";

	private const int HammermanRegionIndex = 0;

	private const int HammermanNodeIndex = 5;

	private const int HammermanTestUnixTime = 1789387200;

	private const string MapRoomBuildingName = "Map Room";

	private const int ResourceBundleCount = 5;

	private static int[] _validRegionRowIndices;

	private readonly List<int> exploredRegions = new List<int>();

	internal int ExploringRegionIndex = -1;

	internal bool ExplorationInProgress;

	internal int MutationCounter;

	internal int PlayerFragmentCount;

	internal int OutpostCount;

	internal int DeepseaMissionTileIndex = -1;

	internal int DeepseaMissionIndex = -1;

	internal int DeepseaMissionProgressA;

	internal int DeepseaMissionProgressB;

	internal int DeepseaMissionProgressC;

	internal bool DeepseaUpgrading;

	internal static PlayerMapState LoadOrCreate(JObject avatarJson, HomeBaseManager homeBaseManager)
	{
		PlayerMapState playerMapState = new PlayerMapState();
		JObject jObject = avatarJson?["PlayerMap"] as JObject;
		if (jObject != null)
		{
			JArray jArray = jObject["ExploredRegions"] as JArray;
			if (jArray != null)
			{
				for (int i = 0; i < jArray.Count; i++)
				{
					if (jArray[i] != null && jArray[i].Type == JTokenType.Integer)
					{
						playerMapState.AddExploredRegion(jArray[i].Value<int>());
					}
				}
			}
			playerMapState.ExploringRegionIndex = jObject.Value<int?>("ExploringRegionIndex") ?? -1;
			playerMapState.ExplorationInProgress = jObject.Value<bool?>("ExplorationInProgress") ?? false;
			playerMapState.MutationCounter = jObject.Value<int?>("MutationCounter") ?? 0;
			playerMapState.PlayerFragmentCount = jObject.Value<int?>("PlayerFragmentCount") ?? 0;
			playerMapState.OutpostCount = jObject.Value<int?>("OutpostCount") ?? 0;
			playerMapState.DeepseaMissionTileIndex = jObject.Value<int?>("DeepseaMissionTileIndex") ?? -1;
			playerMapState.DeepseaMissionIndex = jObject.Value<int?>("DeepseaMissionIndex") ?? -1;
			playerMapState.DeepseaMissionProgressA = jObject.Value<int?>("DeepseaMissionProgressA") ?? 0;
			playerMapState.DeepseaMissionProgressB = jObject.Value<int?>("DeepseaMissionProgressB") ?? 0;
			playerMapState.DeepseaMissionProgressC = jObject.Value<int?>("DeepseaMissionProgressC") ?? 0;
			playerMapState.DeepseaUpgrading = jObject.Value<bool?>("DeepseaUpgrading") ?? false;
		}
		playerMapState.Normalize(homeBaseManager);
		return playerMapState;
	}

	internal JObject Save()
	{
		JArray jArray = new JArray();
		for (int i = 0; i < exploredRegions.Count; i++)
		{
			jArray.Add(exploredRegions[i]);
		}
		return new JObject
		{
			{ "ExploredRegions", jArray },
			{ "ExploringRegionIndex", ExploringRegionIndex },
			{ "ExplorationInProgress", ExplorationInProgress },
			{ "MutationCounter", MutationCounter },
			{ "PlayerFragmentCount", PlayerFragmentCount },
			{ "OutpostCount", OutpostCount },
			{ "DeepseaMissionTileIndex", DeepseaMissionTileIndex },
			{ "DeepseaMissionIndex", DeepseaMissionIndex },
			{ "DeepseaMissionProgressA", DeepseaMissionProgressA },
			{ "DeepseaMissionProgressB", DeepseaMissionProgressB },
			{ "DeepseaMissionProgressC", DeepseaMissionProgressC },
			{ "DeepseaUpgrading", DeepseaUpgrading }
		};
	}

	internal byte[] Encode(ClientAvatar avatar)
	{
		Normalize(avatar?.homeBaseManager);
		DataTable dataTable = CSVManager.Tables.Get(38);
		List<byte> list = new List<byte>();
		int regionCount = dataTable?.Datas.Count ?? 0;
		Logger.WriteDebug($"Encode: dataTable.Datas.Count={regionCount}, exploredRegions=[{string.Join(",", exploredRegions)}]");
		int bitBuf = 0;
		int bitPos = 0;
		for (int i = 0; i < regionCount; i++)
		{
			bool explored = exploredRegions.BinarySearch(i) >= 0;
			if (explored)
			{
				bitBuf |= (1 << bitPos);
			}
			bitPos++;
			if (bitPos == 8)
			{
				list.Add((byte)bitBuf);
				bitBuf = 0;
				bitPos = 0;
			}
			if (!explored)
			{
				continue;
			}
			if (bitPos > 0)
			{
				list.Add((byte)bitBuf);
				bitBuf = 0;
				bitPos = 0;
			}
			Regions region = dataTable.Datas[i] as Regions;
			if (region?.Nodes == null)
			{
				continue;
			}
			for (int j = 0; j < region.Nodes.Length; j++)
			{
				EncodeNode(list, i, j, region, avatar?.UserID == HammermanTestPlayerId, avatar?.HammermanStage ?? 1);
			}
		}
		if (bitPos > 0)
		{
			list.Add((byte)bitBuf);
		}
		list.AddInt(ExploringRegionIndex);
		list.AddBool(ExplorationInProgress);
		list.AddInt(MutationCounter);
		list.AddInt(PlayerFragmentCount);
		list.AddInt(OutpostCount);
		list.AddInt(DeepseaMissionTileIndex);
		list.AddInt(DeepseaMissionIndex);
		list.AddInt(DeepseaMissionProgressA);
		list.AddInt(DeepseaMissionProgressB);
		list.AddInt(DeepseaMissionProgressC);
		list.AddBool(DeepseaUpgrading);
		Logger.WriteDebug($"Encode: total bytes={list.Count}");
		return list.ToArray();
	}

	internal bool TryExploreRegion(int regionId, HomeBaseManager homeBaseManager)
	{
		Normalize(homeBaseManager);
		int[] validIndices = GetOrBuildValidRegionRowIndices();
		Logger.WriteDebug($"TryExploreRegion: regionId={regionId}, validIndices.Length={validIndices.Length}, exploredRegions=[{string.Join(",", exploredRegions)}]");
		if (regionId < 0 || regionId >= validIndices.Length)
		{
			Logger.WriteDebug($"TryExploreRegion: FAIL - regionId {regionId} out of range [0,{validIndices.Length})");
			return false;
		}
		int csvRow = validIndices[regionId];
		DataTable dataTable = CSVManager.Tables.Get(38);
		Regions region = dataTable?.Datas[csvRow] as Regions;
		string regionName = region?.Name ?? "null";
		Logger.WriteDebug($"TryExploreRegion: csvRow={csvRow}, region.Name={regionName}");
		if (region == null)
		{
			Logger.WriteDebug($"TryExploreRegion: FAIL - region is null at csvRow {csvRow}");
			return false;
		}
		if (exploredRegions.BinarySearch(csvRow) >= 0)
		{
			Logger.WriteDebug($"TryExploreRegion: FAIL - csvRow {csvRow} already explored");
			return false;
		}
		int requiredMapRoomLevel = GetFirst(region.RequiredMapRoomLevel);
		int mapRoomLevel = GetMapRoomLevel(homeBaseManager);
		Logger.WriteDebug($"TryExploreRegion: mapRoomLevel={mapRoomLevel}, required={requiredMapRoomLevel}");
		if (mapRoomLevel < requiredMapRoomLevel)
		{
			Logger.WriteDebug($"TryExploreRegion: FAIL - mapRoomLevel {mapRoomLevel} < required {requiredMapRoomLevel}");
			return false;
		}
		exploredRegions.Add(csvRow);
		exploredRegions.Sort();
		ExploringRegionIndex = -1;
		ExplorationInProgress = false;
		MutationCounter = NextMutationCounter(MutationCounter);
		Logger.WriteDebug($"TryExploreRegion: SUCCESS - region {regionName} explored, exploredRegions=[{string.Join(",", exploredRegions)}]");
		return true;
	}

	internal int GetExploredRegionCount()
	{
		return exploredRegions.Count;
	}

	private static int[] GetOrBuildValidRegionRowIndices()
	{
		if (_validRegionRowIndices != null)
		{
			return _validRegionRowIndices;
		}
		DataTable dataTable = CSVManager.Tables.Get(38);
		if (dataTable == null)
		{
			return _validRegionRowIndices = Array.Empty<int>();
		}
		List<int> list = new List<int>();
		for (int i = 0; i < dataTable.Datas.Count; i++)
		{
			if (dataTable.Datas[i] is Regions region && !string.IsNullOrEmpty(region.Name))
			{
				list.Add(i);
			}
		}
		_validRegionRowIndices = list.ToArray();
		string dump = "validIndices[0..29] = [";
		for (int j = 0; j < 30 && j < _validRegionRowIndices.Length; j++)
		{
			if (j > 0) dump += ",";
			dump += _validRegionRowIndices[j].ToString();
		}
		dump += "] (cnt=" + _validRegionRowIndices.Length + ")";
		Logger.WriteDebug(dump);
		return _validRegionRowIndices;
	}

	private void Normalize(HomeBaseManager homeBaseManager)
	{
		int[] validIndices = GetOrBuildValidRegionRowIndices();
		for (int num = exploredRegions.Count - 1; num >= 0; num--)
		{
			if (Array.IndexOf(validIndices, exploredRegions[num]) < 0)
			{
				exploredRegions.RemoveAt(num);
			}
		}
		exploredRegions.Sort();
		if (exploredRegions.Count == 0 && validIndices.Length > 0)
		{
			SeedExploredRegions(homeBaseManager);
		}
		if (ExploringRegionIndex < -1 || ExploringRegionIndex >= validIndices.Length)
		{
			ExploringRegionIndex = -1;
		}
		if (DeepseaMissionTileIndex < -1 || DeepseaMissionTileIndex >> 8 >= validIndices.Length)
		{
			DeepseaMissionTileIndex = -1;
		}
		if (DeepseaMissionTileIndex == -1)
		{
			DeepseaMissionIndex = -1;
			DeepseaMissionProgressA = 0;
			DeepseaMissionProgressB = 0;
			DeepseaMissionProgressC = 0;
		}
	}

	private void SeedExploredRegions(HomeBaseManager homeBaseManager)
	{
		exploredRegions.Clear();
		int[] validIndices = GetOrBuildValidRegionRowIndices();
		DataTable dataTable = CSVManager.Tables.Get(38);
		for (int i = 0; i < validIndices.Length; i++)
		{
			int csvRow = validIndices[i];
			if (dataTable?.Datas[csvRow] is Regions region && region.ExplorationOrder == 0)
			{
				AddExploredRegion(csvRow);
			}
		}
		if (exploredRegions.Count == 0 && validIndices.Length > 0)
		{
			AddExploredRegion(validIndices[0]);
		}
	}

	private bool IsRegionExplored(int regionIndex)
	{
		return exploredRegions.BinarySearch(regionIndex) >= 0;
	}

	private void AddExploredRegion(int regionIndex)
	{
		if (regionIndex < 0)
		{
			return;
		}
		int num = exploredRegions.BinarySearch(regionIndex);
		if (num < 0)
		{
			exploredRegions.Insert(~num, regionIndex);
		}
	}

	private static void EncodeNode(List<byte> list, int regionIndex, int nodeIndex, Regions region, bool activateHammerman, int hammermanStage)
	{
		string nodeName = region?.Nodes?[nodeIndex] ?? string.Empty;
		if (activateHammerman && regionIndex == HammermanRegionIndex && nodeIndex == HammermanNodeIndex &&
			string.Equals(nodeName, HammermanNodeName, StringComparison.Ordinal))
		{
			EncodeActiveHammermanNode(list, hammermanStage);
			Logger.WriteDebug($"Hammerman Strikes Back: encoded active fleet map node 14 at region 0, node 5 (stage {hammermanStage}) for player 100026.");
			return;
		}

		list.AddInt(regionIndex);
		list.AddInt(nodeIndex);
		list.AddString(nodeName ?? string.Empty);
		// The five per-resource ints LogicMapNode::decode (0x2eea8a) reads into
		// the node's LogicResourceBundle — the island popup's "Victory Reward:"
		// rows and the battle's loot pool both read them through
		// getTileLootAmount (0x2f13a4) / setLootForAttacker (0x2f7164). Only
		// plain npc_base tiles carry a bundle (see NpcTileLoot).
		bool isNpcBase = string.Equals(nodeName, "npc_base", StringComparison.Ordinal);
		int[] tileLoot = isNpcBase ? NpcTileLoot.ForTile((long)(regionIndex << 8) + nodeIndex) : null;
		for (int i = 0; i < ResourceBundleCount; i++)
		{
			list.AddInt(tileLoot != null && i < tileLoot.Length ? tileLoot[i] : 0);
		}
		if (tileLoot != null && tileLoot[1] + tileLoot[2] + tileLoot[3] + tileLoot[4] > 0)
		{
			Logger.WriteDebug($"[NpcTileLoot] tile {regionIndex << 8 | nodeIndex} loot g/w/s/i = {NpcTileLoot.Describe(tileLoot)}.");
		}
		list.AddInt((int)MapNodeTypeFromName(nodeName));
		list.AddInt(GetNodeSubtype(region, nodeIndex, nodeName));
		list.AddBool(false);
		list.AddInt(0);
		list.AddInt(regionIndex);
		// -> LogicMapNode+0x58, the battle-roll seed (LogicMapNode::decode
		// 0x2eea8a reads it right before the note string). The client's
		// artifact/proto/intel chance rolls seed from it — see NpcTileLoot.
		list.AddInt(NpcTileLoot.NodeRollSeed);
		list.AddString(null);
		list.AddInt(0);
	}

	private static void EncodeActiveHammermanNode(List<byte> list, int stage)
	{
		// This mirrors LogicEventManager::spawnEventNpc for a player-defence
		// event. The patched 30.125 client preserves type 14 when
		// LogicPlayerMap::fixEventNode refreshes the archipelago.
		list.AddInt(0);
		list.AddInt(0);
		list.AddString(string.Empty);
		for (int i = 0; i < ResourceBundleCount; i++)
		{
			list.AddInt(0);
		}
		list.AddInt((int)MapNodeType.Node0E);
		// LogicEventManager::spawnEventNpc (0x2d7a5e) adds the player-defence
		// event's map node via LogicPlayerMap::addElement with subtype =
		// progress (positive) — the -(stage+3) encoding belongs to the type-3
		// ATTACK event islands (Dr. T, 8f78842), not to this node type.
		// isPlayerDefenceEventActive (0x2f365a) gates the Defend button on
		// node type 0x0E and progress (commodity 17000005) <= events.csv
		// row 7's [0x74] cap.
		list.AddInt(stage);
		list.AddBool(false);
		list.AddInt(-1);
		list.AddInt(stage);
		list.AddInt(0);
		list.AddString(null);
		list.AddInt(HammermanTestUnixTime);
	}

	private static int GetNodeSubtype(Regions region, int nodeIndex, string nodeName)
	{
		if (!string.Equals(nodeName, "npc_outpost", StringComparison.Ordinal))
		{
			return nodeIndex;
		}

		// LogicMapNode offset 0x44 is the producing resource for an NPC
		// outpost, not its position inside the region. PlayerMapItem accepts
		// exactly 1=wood, 2=stone, or 3=metal and aborts on any other value.
		string levelFile = null;
		if (region?.LevelFile != null && nodeIndex >= 0 && nodeIndex < region.LevelFile.Length)
		{
			levelFile = region.LevelFile[nodeIndex];
		}
		if (!string.IsNullOrEmpty(levelFile))
		{
			if (levelFile.IndexOf("/stone_", StringComparison.OrdinalIgnoreCase) >= 0)
			{
				return 2;
			}
			if (levelFile.IndexOf("/metal_", StringComparison.OrdinalIgnoreCase) >= 0)
			{
				return 3;
			}
		}
		return 1;
	}

	private static MapNodeType MapNodeTypeFromName(string nodeName)
	{
		return nodeName switch
		{
			"home" => MapNodeType.Home,
			"player_base" => MapNodeType.PlayerBase,
			"playerbase" => MapNodeType.PlayerBase,
			"player_outpost" => MapNodeType.PlayerOutpost,
			"npc_base" => MapNodeType.Npc,
			"npc_outpost" => MapNodeType.NpcOutpost,
			"home_outpost" => MapNodeType.HomeOutpost,
			"treasure" => MapNodeType.Treasure,
			"liberated" => MapNodeType.Liberated,
			"boss_base" => MapNodeType.BossBase,
			"treasure_empty" => MapNodeType.TreasureEmpty,
			"deepsea" => MapNodeType.Deepsea,
			"defence_event" => MapNodeType.DefenseEvent,
			"megabase_event" => MapNodeType.MegabaseEvent,
			_ => MapNodeType.Node0B,
		};
	}

	private static int GetFirst(int[] array)
	{
		if (array == null || array.Length == 0)
		{
			return 0;
		}
		return array[0];
	}

	private static int NextMutationCounter(int currentValue)
	{
		if (currentValue >= 999)
		{
			return 0;
		}
		return currentValue + 1;
	}

	private static int GetMapRoomLevel(HomeBaseManager homeBaseManager)
	{
		if (homeBaseManager?.jsonObject?["buildings"] is not JArray jArray)
		{
			return 1;
		}
		Buildings buildingsWithName = CSVManager.Tables.GetBuildingsWithName(MapRoomBuildingName);
		int globalID = buildingsWithName?.GetGlobalID() ?? -1;
		for (int i = 0; i < jArray.Count; i++)
		{
			JObject jObject = jArray[i] as JObject;
			if (jObject != null && jObject.Value<int>("data") == globalID)
			{
				return jObject.Value<int>("lvl") + 1;
			}
		}
		return 1;
	}
}
