using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Files;
using UCS.Files.CSV_Logic;
using UCS.Helpers;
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

	private const int HammermanEventProgress = 1;

	private const int HammermanTestUnixTime = 1789387200;

	private const int ResourceBundleCount = 5;

	// Dr. T tropical island: regions.csv Datas row 23 ("r23") has exactly one
	// node, "unique_npc_drt" at node 0 — tile 23<<8|0 = 5888. The volcano
	// island (region 33 node 1, tile 8449) is NOT converted: fixEvents would
	// rewrite it to a placeholder because only the current event's tile is
	// exempt, and with the tropical island current it must stay the type-8
	// boss node it already works as.
	private const int DrTRegionIndex = 23;

	private const int DrTNodeIndex = 0;

	private const string DrTNodeName = "unique_npc_drt";

	private const string DrTTID = "TID_EVENT_1";

	private const int DrTFirstStage = 1;

	// Gearheart's War Factory island: regions.csv row 111 has exactly one
	// node, "unique_npc_gearheart" at node 0 — tile 111<<8|0 = 28416. Unlike
	// Dr. T this island is NOT converted to a type-3 event node: LogicPlayerMap::
	// fixEventNode (0x2f37ea/0x2f37f8) bails on type 8/9 before touching the
	// node, so the stock unique_npc node survives every map refresh without
	// owning the single "current event" slot (17000004 stays DrTEventIndex).
	// The stage travels in the node's own 0x54 field instead.
	private const int GearheartRegionIndex = 111;

	private const int GearheartNodeIndex = 0;

	private const string GearheartNodeName = "unique_npc_gearheart";

	private const int GearheartFirstStage = 1;

	private static int[] _validRegionRowIndices;

	private static bool _deepseaFixMarkerLogged;

	private static void LogDeepseaFixMarker()
	{
		if (_deepseaFixMarkerLogged)
		{
			return;
		}
		_deepseaFixMarkerLogged = true;
		Logger.WriteDebug("[Deepsea][Normalize] build marker: de08c65 active (stale-dive masking/pruning enabled).");
		if (IsDeepseaAutoSettleEnabled())
		{
			Logger.WriteDebug("[Deepsea][AutoSettle] toggle deepseaAutoSettleFinishedDive=ON (finished active dives will be settled to a fresh mission picker).");
		}
	}

	// Diagnostic toggle (deepseaAutoSettleFinishedDive in Config/server.properties).
	// When enabled, a dive whose remaining time has reached 0 is settled (cleared)
	// during Normalize so the client never presents the finished/unclaimed claim
	// screen. This isolates whether the client crash is caused by that presentation.
	private static bool IsDeepseaAutoSettleEnabled()
	{
		Dictionary<string, string> settings = ConfigurationManager.AppSettings;
		if (settings != null && settings.TryGetValue("deepseaAutoSettleFinishedDive", out string value))
		{
			return string.Equals(value?.Trim(), "on", StringComparison.OrdinalIgnoreCase)
				|| string.Equals(value?.Trim(), "true", StringComparison.OrdinalIgnoreCase)
				|| value?.Trim() == "1";
		}
		return false;
	}

	private readonly List<int> exploredRegions = new List<int>();

	private readonly Dictionary<int, int> deepseaCompletedMissionMasks = new Dictionary<int, int>();

	private readonly HashSet<int> deepseaExhaustedTiles = new HashSet<int>();

	internal int ExploringRegionIndex = -1;

	internal bool ExplorationInProgress;

	internal int MutationCounter;

	// Whose map this is - drives the per-player liberated-tile window and the
	// owned-outpost lookups in EncodeNode.
	internal long PlayerId;

	internal int PlayerFragmentCount;

	internal int OutpostCount;

	internal int DeepseaMissionTileIndex = -1;

	internal int DeepseaMissionIndex = -1;

	internal int DeepseaMissionProgressA;

	internal int DeepseaMissionProgressB;

	internal int DeepseaMissionProgressC;

	// This is the authoritative wall-clock completion time. ProgressA is the
	// equivalent absolute end timestamp in the client's clock domain and is
	// re-based whenever OwnHomeDataMessage is encoded.
	internal int DeepseaMissionServerEndUnix;

	internal bool DeepseaUpgrading;

	internal static PlayerMapState LoadOrCreate(JObject avatarJson, HomeBaseManager homeBaseManager, long playerId)
	{
		PlayerMapState playerMapState = new PlayerMapState();
		playerMapState.PlayerId = playerId;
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
			playerMapState.DeepseaMissionServerEndUnix = jObject.Value<int?>("DeepseaMissionServerEndUnix") ?? 0;
			playerMapState.DeepseaUpgrading = jObject.Value<bool?>("DeepseaUpgrading") ?? false;
			if (jObject["DeepseaCompletedMissionMasks"] is JObject completedMasks)
			{
				foreach (JProperty property in completedMasks.Properties())
				{
					if (int.TryParse(property.Name, out int tileIndex) && property.Value.Type == JTokenType.Integer)
					{
						playerMapState.deepseaCompletedMissionMasks[tileIndex] = property.Value.Value<int>() & 63;
					}
				}
			}
			if (jObject["DeepseaExhaustedTiles"] is JArray exhaustedTiles)
			{
				foreach (JToken token in exhaustedTiles)
				{
					if (token.Type == JTokenType.Integer)
					{
						playerMapState.deepseaExhaustedTiles.Add(token.Value<int>());
					}
				}
			}
		}
		playerMapState.Normalize(homeBaseManager);
		if (playerMapState.DeepseaMissionTileIndex >= 0 && playerMapState.DeepseaMissionServerEndUnix <= 0)
		{
			int clientNow = ClientTimeManager.GetClientUnixTime(playerId);
			int remaining = playerMapState.DeepseaMissionProgressA > 0
				? Math.Max(0, playerMapState.DeepseaMissionProgressA - clientNow)
				: Math.Max(0, playerMapState.DeepseaMissionProgressB);
			if (playerMapState.DeepseaMissionProgressB > 0)
			{
				remaining = Math.Min(remaining, playerMapState.DeepseaMissionProgressB);
			}
			playerMapState.DeepseaMissionServerEndUnix = checked(ClientTimeManager.GetServerUnixTime() + remaining);
		}
		return playerMapState;
	}

	internal JObject Save()
	{
		JArray jArray = new JArray();
		for (int i = 0; i < exploredRegions.Count; i++)
		{
			jArray.Add(exploredRegions[i]);
		}
		JObject completedMasks = new JObject();
		foreach (KeyValuePair<int, int> entry in deepseaCompletedMissionMasks)
		{
			if (entry.Value != 0)
			{
				completedMasks[entry.Key.ToString()] = entry.Value & 63;
			}
		}
		JArray exhaustedTiles = new JArray();
		foreach (int tileIndex in deepseaExhaustedTiles)
		{
			exhaustedTiles.Add(tileIndex);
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
			{ "DeepseaMissionServerEndUnix", DeepseaMissionServerEndUnix },
			{ "DeepseaCompletedMissionMasks", completedMasks },
			{ "DeepseaExhaustedTiles", exhaustedTiles },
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
				EncodeNode(list, i, j, region, avatar?.UserID == HammermanTestPlayerId, avatar?.HammermanStage ?? HammermanEventProgress,
					avatar?.UserID == HammermanTestPlayerId, avatar?.DrTStage ?? DrTFirstStage,
					avatar?.UserID == HammermanTestPlayerId, avatar?.GearheartStage ?? GearheartFirstStage);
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
		// Live ownership beats the persisted counter: the client reads this for
		// canConquerOutpost, and captures/releases happen outside the avatar save.
		list.AddInt(PlayerId != 0 ? OutpostManager.CountByOwner(PlayerId) : OutpostCount);
		list.AddInt(DeepseaMissionTileIndex);
		list.AddInt(DeepseaMissionIndex);
		int encodedDeepseaEndTime = GetEncodedDeepseaEndTime(avatar);
		list.AddInt(encodedDeepseaEndTime);
		list.AddInt(DeepseaMissionProgressB);
		list.AddInt(DeepseaMissionProgressC);
		list.AddBool(DeepseaUpgrading);
		if (DeepseaMissionTileIndex >= 0)
		{
			int clientNow = ClientTimeManager.GetClientUnixTime(avatar?.UserID ?? 0L);
			Logger.WriteDebug($"[Deepsea] encoded active dive: tile={DeepseaMissionTileIndex}, " +
				$"mission={DeepseaMissionIndex}, clientNow={clientNow}, endTime={encodedDeepseaEndTime}, " +
				$"duration={DeepseaMissionProgressB}s, remaining={Math.Max(0, encodedDeepseaEndTime - clientNow)}s.");
			// The client regenerates the mission list from the seed sent above,
			// so also dump what this server generates for the same seed — it
			// should match the on-screen list one-to-one.
			DeepseaMissionManager.DumpSite(avatar, DeepseaMissionTileIndex);
		}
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
		// No server-side Map Room gate. The client already gates the explore on
		// LogicPlayerMap::canExploreRegion (libg 0x2f22d8), which compares the
		// region's RequiredMapRoomLevel against the map-room level in the avatar's
		// building-level list, and that list is the wire list this server fills in
		// ClientAvatar.encodeNecessaryBuildings (1000010 = Map Room, value lvl+1
		// from the home, 1 when the home has none). A second gate here that scans
		// the home layout instead can only disagree with it: when it does, the
		// client has already lifted the cloud over the region (and offers its
		// deep-sea site, e.g. tile 7170 = 28<<8|2) while the server rejects the
		// command, so every later dive in that region fails "not an explored
		// deep-sea site". The client decides whether the explore button exists;
		// the server keeps only the structural checks.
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

	internal bool TryGetDeepseaSite(int tileIndex, out Regions region, out int regionIndex, out int nodeIndex)
	{
		region = null;
		regionIndex = tileIndex >> 8;
		nodeIndex = tileIndex & 255;
		DataTable dataTable = CSVManager.Tables.Get(38);
		if (regionIndex < 0 || regionIndex >= (dataTable?.Datas.Count ?? 0) || !IsRegionExplored(regionIndex))
		{
			return false;
		}
		region = dataTable.Datas[regionIndex] as Regions;
		return region?.Nodes != null && nodeIndex >= 0 && nodeIndex < region.Nodes.Length &&
			string.Equals(region.Nodes[nodeIndex], "deepsea", StringComparison.Ordinal);
	}

	internal int GetDeepseaCompletedMissionMask(int tileIndex)
	{
		return deepseaCompletedMissionMasks.TryGetValue(tileIndex, out int mask) ? mask & 63 : 0;
	}

	internal bool IsDeepseaTileExhausted(int tileIndex)
	{
		return deepseaExhaustedTiles.Contains(tileIndex);
	}

	internal void StartDeepseaMission(int tileIndex, int missionIndex, int durationSeconds, int missionsLeft,
		int clientNow, int serverNow)
	{
		DeepseaMissionTileIndex = tileIndex;
		DeepseaMissionIndex = missionIndex;
		DeepseaMissionProgressA = checked(clientNow + durationSeconds);
		DeepseaMissionProgressB = durationSeconds;
		DeepseaMissionProgressC = Math.Max(0, missionsLeft);
		DeepseaMissionServerEndUnix = checked(serverNow + durationSeconds);
		MutationCounter = NextMutationCounter(MutationCounter);
	}

	internal void FinishDeepseaMissionImmediately(int clientNow, int serverNow)
	{
		DeepseaMissionProgressA = clientNow;
		DeepseaMissionServerEndUnix = serverNow;
		MutationCounter = NextMutationCounter(MutationCounter);
	}

	internal int ClaimDeepseaMission(int missionQuota)
	{
		int completedCount = 0;
		if (DeepseaMissionTileIndex >= 0)
		{
			int mask = GetDeepseaCompletedMissionMask(DeepseaMissionTileIndex) | (1 << Math.Max(0, DeepseaMissionIndex));
			deepseaCompletedMissionMasks[DeepseaMissionTileIndex] = mask & 63;
			for (int m = 0; m < 6; m++)
			{
				if ((mask & (1 << m)) != 0)
				{
					completedCount++;
				}
			}
			if (completedCount >= missionQuota)
			{
				deepseaExhaustedTiles.Add(DeepseaMissionTileIndex);
			}
		}
		DeepseaMissionTileIndex = -1;
		DeepseaMissionIndex = -1;
		DeepseaMissionProgressA = 0;
		DeepseaMissionProgressB = 0;
		DeepseaMissionProgressC = 0;
		DeepseaMissionServerEndUnix = 0;
		MutationCounter = NextMutationCounter(MutationCounter);
		return completedCount;
	}

	internal int GetDeepseaRemainingSeconds(int clientNow, int serverNow)
	{
		if (DeepseaMissionTileIndex < 0)
		{
			return 0;
		}
		if (DeepseaMissionServerEndUnix > 0)
		{
			return Math.Max(0, DeepseaMissionServerEndUnix - serverNow);
		}
		return Math.Max(0, DeepseaMissionProgressA - clientNow);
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
		LogDeepseaFixMarker();
		int priorTile = DeepseaMissionTileIndex;
		if (priorTile >= 0)
		{
			Regions siteRegion = null;
			int siteRegionIndex = priorTile >> 8;
			int siteNodeIndex = priorTile & 255;
			string siteNodeName = siteRegion?.Nodes != null && siteNodeIndex >= 0 && siteNodeIndex < siteRegion.Nodes.Length
				? siteRegion.Nodes[siteNodeIndex]
				: "<none>";
			if (TryGetDeepseaSite(priorTile, out siteRegion, out siteRegionIndex, out siteNodeIndex))
			{
				Logger.WriteDebug($"[Deepsea][Normalize] KEEP dive tile={priorTile} (csv row {siteRegionIndex}, node {siteNodeIndex} = '{siteRegion?.Nodes[siteNodeIndex]}').");
			}
			else
			{
				Logger.WriteDebug($"[Deepsea][Normalize] WILL CLEAR dive tile={priorTile} (csv row {siteRegionIndex}, node {siteNodeIndex} = '{siteNodeName}').");
			}
		}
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
		if (DeepseaMissionTileIndex < -1 ||
			(DeepseaMissionTileIndex >= 0 && !TryGetDeepseaSite(DeepseaMissionTileIndex, out _, out _, out _)))
		{
			DeepseaMissionTileIndex = -1;
		}
		if (priorTile >= 0 && DeepseaMissionTileIndex == -1)
		{
			Logger.WriteDebug($"[Deepsea][Normalize] CLEARED stale dive tile={priorTile}.");
		}
		if (DeepseaMissionTileIndex == -1)
		{
			DeepseaMissionIndex = -1;
			DeepseaMissionProgressA = 0;
			DeepseaMissionProgressB = 0;
			DeepseaMissionProgressC = 0;
			DeepseaMissionServerEndUnix = 0;
		}
		if (DeepseaMissionTileIndex >= 0 && DeepseaMissionIndex >= 0 && DeepseaMissionIndex < 6)
		{
			int activeBit = 1 << DeepseaMissionIndex;
			int activeMask = GetDeepseaCompletedMissionMask(DeepseaMissionTileIndex);
			if ((activeMask & activeBit) != 0)
			{
				deepseaCompletedMissionMasks[DeepseaMissionTileIndex] = activeMask & ~activeBit & 63;
				Logger.WriteDebug($"[Deepsea][Normalize] removed completed-mask bit of ACTIVE dive (tile={DeepseaMissionTileIndex}, mission={DeepseaMissionIndex}); mask now={activeMask & ~activeBit & 63}.");
			}
		}
		if (IsDeepseaAutoSettleEnabled() && DeepseaMissionTileIndex >= 0)
		{
			int serverNow = ClientTimeManager.GetServerUnixTime();
			int remaining = GetDeepseaRemainingSeconds(serverNow, serverNow);
			if (remaining <= 0)
			{
				Logger.WriteDebug($"[Deepsea][AutoSettle] finished dive detected (tile={DeepseaMissionTileIndex}, mission={DeepseaMissionIndex}, remaining={remaining}s). Settling dive: clearing active dive so the client opens a fresh mission picker.");
				DeepseaMissionTileIndex = -1;
				DeepseaMissionIndex = -1;
				DeepseaMissionProgressA = 0;
				DeepseaMissionProgressB = 0;
				DeepseaMissionProgressC = 0;
				DeepseaMissionServerEndUnix = 0;
			}
		}
		int[] staleMaskTiles = new int[deepseaCompletedMissionMasks.Keys.Count];
		deepseaCompletedMissionMasks.Keys.CopyTo(staleMaskTiles, 0);
		int prunedMasks = 0;
		foreach (int staleTile in staleMaskTiles)
		{
			if (deepseaCompletedMissionMasks[staleTile] == 0 || !TryGetDeepseaSite(staleTile, out _, out _, out _))
			{
				deepseaCompletedMissionMasks.Remove(staleTile);
				prunedMasks++;
			}
		}
		int prunedExhausted = deepseaExhaustedTiles.RemoveWhere(staleTile => !TryGetDeepseaSite(staleTile, out _, out _, out _));
		if (prunedMasks > 0 || prunedExhausted > 0)
		{
			Logger.WriteDebug($"[Deepsea][Normalize] pruned {prunedMasks} completed-mask(s) and {prunedExhausted} exhausted tile(s) with no deep-sea node; masks left={deepseaCompletedMissionMasks.Count}.");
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

	private void EncodeNode(List<byte> list, int regionIndex, int nodeIndex, Regions region, bool activateHammerman, int hammermanStage,
		bool activateDrTEvent, int drtStage, bool activateGearheart, int gearheartStage)
	{
		string nodeName = region?.Nodes?[nodeIndex] ?? string.Empty;
		if (activateHammerman && regionIndex == HammermanRegionIndex && nodeIndex == HammermanNodeIndex &&
			string.Equals(nodeName, HammermanNodeName, StringComparison.Ordinal))
		{
			EncodeActiveHammermanNode(list, hammermanStage);
			Logger.Write($"Hammerman Strikes Back: encoded active fleet map node 14 at region 0, node 5, stage {hammermanStage}.");
			return;
		}
		if (activateDrTEvent && regionIndex == DrTRegionIndex && nodeIndex == DrTNodeIndex &&
			string.Equals(nodeName, DrTNodeName, StringComparison.Ordinal))
		{
			EncodeActiveDrTEventNode(list, regionIndex, nodeIndex, drtStage);
			Logger.Write($"Dr. T: encoded active stage map node 3 at region {regionIndex}, node {nodeIndex}, stage {drtStage}.");
			return;
		}
		if (activateGearheart && regionIndex == GearheartRegionIndex && nodeIndex == GearheartNodeIndex &&
			string.Equals(nodeName, GearheartNodeName, StringComparison.Ordinal))
		{
			EncodeActiveGearheartNode(list, regionIndex, nodeIndex, gearheartStage);
			Logger.Write($"Gearheart: encoded War Factory map node 8 at region {regionIndex}, node {nodeIndex}, stage {gearheartStage}.");
			return;
		}
		list.AddInt(regionIndex);
		list.AddInt(nodeIndex);
		int tileIndex = (regionIndex << 8) | nodeIndex;
		// A won npc_base stays LIBERATED (client node type 7) for the respawn
		// window - the fresh OwnHomeData after a battle must not resurrect a
		// live base on the tile the player just freed. Client law: the popup
		// builder (PlayerActionMenu ctor 0x252454) arms "Find new opponent"
		// only for type 1 (+0x44 == -2) and type 2 (+0x48 == -2), and
		// LogicLevel::updateMapSpawns (0x2e5ead) re-invades liberated tiles on
		// its own; the server just has to keep saying type 7 until the window
		// ends, then serves the next generation (NpcBaseGenerationManager).
		bool isNpcBase = string.Equals(nodeName, "npc_base", StringComparison.Ordinal);
		bool isLiberated = false;
		if (isNpcBase && PlayerId != 0)
		{
			long liberatedAt = LiberatedTiles.GetLiberatedAt(PlayerId, tileIndex);
			if (liberatedAt > 0)
			{
				long age = TimeManager.getLocalTimeStamp() - liberatedAt;
				if (age >= LiberatedTiles.RespawnWindowSeconds)
				{
					LiberatedTiles.Clear(PlayerId, tileIndex);
					Logger.Write($"[Liberation] tile {tileIndex} of player {PlayerId}: respawn window elapsed " +
						$"({age}s >= {LiberatedTiles.RespawnWindowSeconds}s) - encoding a live npc_base again.");
				}
				else
				{
					isLiberated = true;
				}
			}
		}
		// An npc_outpost this player has captured is THEIR resource base:
		// client node type 5 (HomeOutpost) is the only form whose popup shows
		// the "Go here" button (TID_GO_TO_BASE_BUTTON, ButtonType 2 arm at
		// 0x2527f4, gate [fp+0x30] == 5). Type 2 (PlayerOutpost) would render
		// an ENEMY outpost with Scout/Attack instead.
		bool ownsOutpost = false;
		int outpostRes = 0;
		if (string.Equals(nodeName, "npc_outpost", StringComparison.Ordinal) && PlayerId != 0)
		{
			long owner = OutpostManager.GetOwner(tileIndex);
			if (owner == PlayerId)
			{
				ownsOutpost = true;
				string outpostName = OutpostManager.GetNpcName(tileIndex);
				if (!string.IsNullOrEmpty(outpostName))
				{
					nodeName = outpostName;
				}
				outpostRes = OutpostManager.GetOutpostRes(tileIndex);
			}
		}
		list.AddString(nodeName ?? string.Empty);
		// The five bundle ints ARE the tile's loot: LogicMapNode::decode
		// (0x2eea8a) reads them into the node's embedded LogicResourceBundle and
		// LogicGameMode::setLootForAttacker (0x2f7164) uses that bundle as the
		// battle's normal resource loot; bonus-drop icons use separate native rolls. Order
		// is resources.csv row order: Diamonds, gold, wood, stone, iron. Only
		// npc_base tiles carry loot; see NpcTileLoot.
		int[] tileLoot = isNpcBase && !isLiberated ? NpcTileLoot.ForTile(tileIndex) : null;
		for (int i = 0; i < ResourceBundleCount; i++)
		{
			list.AddInt(tileLoot != null && i < tileLoot.Length ? tileLoot[i] : 0);
		}
		if (tileLoot != null && tileLoot[1] + tileLoot[2] + tileLoot[3] + tileLoot[4] > 0)
		{
			Logger.WriteDebug($"[NpcTileLoot] tile {tileIndex} loot g/w/s/i = {NpcTileLoot.Describe(tileLoot)}.");
		}
		bool isDeepsea = string.Equals(nodeName, "deepsea", StringComparison.Ordinal);
		MapNodeType nodeType = isLiberated
			? MapNodeType.Liberated
			: ownsOutpost
				? MapNodeType.HomeOutpost
				: isDeepsea && IsDeepseaTileExhausted(tileIndex)
					? MapNodeType.Node0D
					: MapNodeTypeFromName(nodeName);
		list.AddInt((int)nodeType);
		// An owned outpost states its producing resource (1/2/3) in the subtype
		// slot - the same node+0x44 law the npc_outpost resource subtype uses -
		// because the name above is no longer "npc_outpost" once the owner's
		// outpost name replaces it.
		list.AddInt(ownsOutpost ? outpostRes : GetNodeSubtype(region, nodeIndex, nodeName));
		list.AddBool(false);
		list.AddInt(0);
		list.AddInt(isDeepsea ? GetDeepseaCompletedMissionMask(tileIndex) : regionIndex);
		// Native node+0x58 is the per-building bonus-roll seed. A constant zero
		// repeated identical drops on every base. Keep the encounter's existing
		// procedural seed stable across scouting/retries and change it on a win.
		// A liberated tile has no encounter to roll for.
		list.AddInt(isNpcBase && !isLiberated ? NpcBaseGenerationManager.SeedFor(tileIndex) : 0);
		list.AddString(null);
		list.AddInt(0);
	}

	private int GetEncodedDeepseaEndTime(ClientAvatar avatar)
	{
		if (DeepseaMissionTileIndex < 0 || DeepseaMissionServerEndUnix <= 0)
		{
			return DeepseaMissionProgressA;
		}
		int serverNow = ClientTimeManager.GetServerUnixTime();
		int clientNow = ClientTimeManager.GetClientUnixTime(avatar?.UserID ?? 0L);
		return checked(clientNow + Math.Max(0, DeepseaMissionServerEndUnix - serverNow));
	}

	private static void EncodeActiveHammermanNode(List<byte> list, int hammermanStage)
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
		list.AddInt(hammermanStage); // native defence-node subtype is the stage
		list.AddBool(false);
		list.AddInt(-1);
		list.AddInt(hammermanStage);
		list.AddInt(0);
		list.AddString(null);
		list.AddInt(HammermanTestUnixTime);
	}

	// Mirrors LogicEventManager::spawnEventNpc's addElement for an attack-event
	// stage node (libg 0x2d7a80): node type 3, subtype -(stage+3), name = the
	// event TID. The client rebuilds everything stage-related from that
	// subtype, which LogicEventManager::getProgress reads back as
	// abs(subtype)-3 = stage:
	//   * PlayerMapItem::updateLevel (0x257814) type 3 ->
	//     LogicPlayerMap::getNpcExpLevel (0x2f13fc) event branch ->
	//     getClosestNpcWithDefenseValue(getDefenseValue(...))->getExpLevel(),
	//     so the map badge shows from the FIRST view (a type-8 unique_npc node
	//     instead shows the dummy row's ExpLevel 0 and keeps the badge hidden
	//     until the first post-battle updateNodeLevel rewrites node+0x54);
	//   * PlayerMapItem::setName (0x256490) type 3 -> StringTable::getString
	//     ("TID_EVENT_1" -> "Dr. T Stage <number>");
	//   * LogicGameMode::loadNpcAttackState (0x2f61f8) with subtype <= -3 ->
	//     handleEventLevel(stage) (0x2f63b4) -> generateDrTerrorLevel, which
	//     scales the dummy island NpcDataMessage loads by the stage.
	// The client keeps such a node only while commodity 17000004 names the
	// matching event row: LogicPlayerMap::fixEvents (0x2f36ac) skips the
	// current event's row and every row sharing its tile, and rewrites every
	// other event row's node to a placeholder — ClientAvatar.Encode therefore
	// states DrTEventIndex there.
	private static void EncodeActiveDrTEventNode(List<byte> list, int regionIndex, int nodeIndex, int drtStage)
	{
		list.AddInt(regionIndex);
		list.AddInt(nodeIndex);
		list.AddString(DrTTID);
		for (int i = 0; i < ResourceBundleCount; i++)
		{
			list.AddInt(0);
		}
		list.AddInt((int)MapNodeType.Npc);
		list.AddInt(-3 - drtStage);
		list.AddBool(false);
		// Node field 0x54 is the number the in-battle header draws for an
		// event-generated level (HUD::enterGame 0x2158ea). spawnEventNpc leaves
		// it 0; the stage itself is the value the player expects to see next to
		// "Dr. T Stage" from the first attack on.
		list.AddInt(drtStage);
		list.AddInt(regionIndex);
		list.AddInt(0);
		list.AddString(null);
		list.AddInt(0);
	}

	// The War Factory keeps the stock unique_npc_gearheart encoding (type 8,
	// boss-kind subtype 3 from GetNodeSubtype) and states the stage in the
	// node's own 0x54 field:
	//   * On the map, the patched PlayerMapItem::updateLevel (0x257814) reads
	//     0x54 for type 8 (the TST mask drops bit 8, so type 8 leaves the
	//     getNpcExpLevel branch) and draws the number as the level badge;
	//   * In battle, HUD::enterGame (0x2158ea) draws the same field next to
	//     the "War Factory" title.
	// 0x54 is also what the client's own updateNodeLevel rewrites after each
	// battle, so the next OwnHomeData simply re-states the server's value.
	private static void EncodeActiveGearheartNode(List<byte> list, int regionIndex, int nodeIndex, int gearheartStage)
	{
		list.AddInt(regionIndex);
		list.AddInt(nodeIndex);
		list.AddString(GearheartNodeName);
		for (int i = 0; i < ResourceBundleCount; i++)
		{
			list.AddInt(0);
		}
		list.AddInt((int)MapNodeType.UniqueNpc);
		list.AddInt(GetNodeSubtype(null, nodeIndex, GearheartNodeName));
		list.AddBool(false);
		list.AddInt(gearheartStage);
		list.AddInt(regionIndex);
		list.AddInt(0);
		list.AddString(null);
		list.AddInt(0);
	}

	private static int GetNodeSubtype(Regions region, int nodeIndex, string nodeName)
	{
		// For unique_npc nodes the subtype is the boss kind, exactly what
		// libg LogicRegionData::getNodeNpcTypeFromString (0x2d2d20) derives
		// from the name suffix: hammerman=1, drt=2, gearheart=3.
		if (nodeName != null && nodeName.StartsWith("unique_npc_", StringComparison.Ordinal))
		{
			if (nodeName.EndsWith("drt", StringComparison.Ordinal))
			{
				return 2;
			}
			if (nodeName.EndsWith("gearheart", StringComparison.Ordinal))
			{
				return 3;
			}
			if (nodeName.EndsWith("hammerman", StringComparison.Ordinal))
			{
				return 1;
			}
			return 0;
		}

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
		// libg LogicRegionData::getNodeTypeFromString (0x2d2c44) types every
		// name with the "unique_npc" prefix as 8 — the Dr. T / Hammerman /
		// Gearheart boss bases. The old Node0B fallback sent 11 for them, a
		// value the client's own parser can never produce (it aborts on
		// unknown names), and the map screen crashed on it — region 23
		// ("unique_npc_drt") is the first unique_npc a player explores.
		if (nodeName != null && nodeName.StartsWith("unique_npc", StringComparison.Ordinal))
		{
			return MapNodeType.UniqueNpc;
		}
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
			"treasure_empty" => MapNodeType.TreasureEmpty,
			"deepsea" => MapNodeType.Deepsea,
			"defence_event" => MapNodeType.DefenseEvent,
			"megabase_event" => MapNodeType.MegabaseEvent,
			_ => MapNodeType.Node0B,
		};
	}

	private static int NextMutationCounter(int currentValue)
	{
		if (currentValue >= 999)
		{
			return 0;
		}
		return currentValue + 1;
	}
}
