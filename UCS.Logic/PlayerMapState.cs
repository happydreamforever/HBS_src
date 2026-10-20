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

	// Session mirror of the client's npc-seen table (LogicAvatar+0x24,
	// isNpcSeen/setNpcSeen): the client's table holds what the avatar encode
	// fed it at login (this server sends no seen slots anymore) plus the rows
	// its own reveals mark. The mirror therefore starts EMPTY with the
	// session and grows by the same setNpcSeen rule, so the mirrored
	// getNpcForPlayer pass-2 pool tracks the client's for this session.
	// Deliberately NOT persisted — the server no longer replays npc history
	// (NpcSeenRows/TileNpcBindings are gone from the save by design).
	private readonly HashSet<int> clientNpcSeen = new HashSet<int>();

	// This session's reveal picks (tile -> npcs row), mirroring the client's
	// own session map: makeExplore binds the row at reveal time and keeps it
	// until the next login. Battle resolution (NpcDataMessage) and the tile
	// log read it so they name the row the reveal rolled; tiles from earlier
	// sessions re-derive statelessly with the current skill. NOT persisted.
	private readonly Dictionary<int, int> sessionNpcPicks = new Dictionary<int, int>();

	// The megabase_event node's intro-tutorial phase key (tile -> key). The
	// client mirrors every phase step to us as SetMegabaseIntroPhaseCommand
	// (586: UV1 = tile 2563, UV2 = key) and reads the key back from node+0x48
	// on every map rebuild — PlayerMapItem::getMegabaseTutorialPhase (0x258655)
	// takes key/100 as the language index and key%100 as the phase, and any
	// value that does not match reads as phase 0 (intro not seen). Keys are
	// persisted VERBATIM (observed 0 -> 100 -> 101 -> 102; the language index
	// is baked in), so the login blob re-arms the tutorial exactly where the
	// player left it. EncodeNode writes this into node+0x48.
	private readonly Dictionary<int, int> eventNodePhaseKeys = new Dictionary<int, int>();

	internal void SetEventNodePhase(int tileIndex, int phaseKey)
	{
		eventNodePhaseKeys[tileIndex] = phaseKey;
	}

	internal int EventNodePhase(int tileIndex)
	{
		return eventNodePhaseKeys.TryGetValue(tileIndex, out int phaseKey) ? phaseKey : 0;
	}

	internal static PlayerMapState LoadOrCreate(JObject avatarJson, HomeBaseManager homeBaseManager, long playerId, ClientAvatar avatar = null)
	{
		// The placed PvP target is per-player state in its own save file, not in
		// the avatar JSON: first login seeds the nearest attackable island with a
		// real saved opponent (see PvpTargetStore).
		PvpTargetStore.EnsurePlayer(playerId);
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
			if (jObject["EventNodePhaseKeys"] is JObject eventPhases)
			{
				foreach (JProperty property in eventPhases.Properties())
				{
					if (int.TryParse(property.Name, out int tileIndex) && property.Value.Type == JTokenType.Integer)
					{
						playerMapState.eventNodePhaseKeys[tileIndex] = property.Value.Value<int>();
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
		JObject eventNodePhases = new JObject();
		foreach (KeyValuePair<int, int> entry in eventNodePhaseKeys)
		{
			if (entry.Value != 0)
			{
				eventNodePhases[entry.Key.ToString()] = entry.Value;
			}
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
			{ "DeepseaUpgrading", DeepseaUpgrading },
			{ "EventNodePhaseKeys", eventNodePhases }
		};
	}

	// The avatar encode's npc-seen slot list: count, then (gid, value) pairs
	// with gid = 17000000 + npcs row. The client decodes it into its +0x24
	// slot vector (libg 0x2a7926) — the exact membership isNpcSeen tests.
	// The encode runs at login, where the session mirror is still empty
	// (count 0), which is the point: the server no longer replays npc
	// history, so the client's table starts empty exactly like the mirror
	// and the two grow together through this session's reveals.
	internal List<byte> EncodeNpcSeenSlots()
	{
		List<byte> list = new List<byte>();
		list.AddInt(clientNpcSeen.Count);
		foreach (int row in clientNpcSeen)
		{
			list.AddInt(17000000 + row);
			list.AddInt(1);
		}
		return list;
	}

	// Whether any EXPLORED region carries a 'megabase_event' node. The client
	// only survives an active megabase event (24351 state 2) when the spawn
	// target node exists on its map: LogicEventManager::spawnEventNpc resolves
	// region<<8|node and LogicPlayerMap::getNode (libg 0x2f00a0) bounds-throws
	// on a region with zero nodes — an unexplored region decodes with none.
	// Live 10/15: fresh account qqww (100031) SIGSEGV'd in spawnEventNpc at
	// login while kkk (100026, region 22 explored) loaded fine.
	internal bool HasMegabaseEventNode()
	{
		DataTable dataTable = CSVManager.Tables.Get(38);
		if (dataTable == null)
		{
			return false;
		}
		foreach (int regionIndex in exploredRegions)
		{
			if (dataTable.Datas[regionIndex] is Regions region && region.Nodes != null)
			{
				for (int j = 0; j < region.Nodes.Length; j++)
				{
					if (string.Equals(region.Nodes[j], "megabase_event", StringComparison.Ordinal))
					{
						return true;
					}
				}
			}
		}
		return false;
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
			// The tile whose regions.csv node is re-encoded as the placed enemy
			// player base (-1 = no target; fetched once, not per node).
			int pvpTile = PvpTargetStore.TileFor(avatar?.UserID ?? 0L);
			for (int j = 0; j < region.Nodes.Length; j++)
			{
				EncodeNode(list, i, j, region, avatar?.UserID ?? 0L, pvpTile, avatar?.UserID == HammermanTestPlayerId, avatar?.HammermanStage ?? HammermanEventProgress,
					avatar?.UserID == HammermanTestPlayerId, avatar?.DrTStage ?? DrTFirstStage,
					avatar?.UserID == HammermanTestPlayerId, avatar?.GearheartStage ?? GearheartFirstStage, avatar?.NpcSkill ?? 0);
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

	internal bool TryExploreRegion(int regionId, HomeBaseManager homeBaseManager, long playerId, ref int npcSkill, out bool revealsPlayerBases)
	{
		revealsPlayerBases = false;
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
		// Player tiles have no local fallback: npc/treasure/megabase nodes
		// resolve from the client's own tables during the reveal, but a
		// player_base/player_outpost tile is the server's to fill (the
		// opponent rides the home data). The caller refreshes the client's
		// map only when this is true.
		for (int j = 0; j < (region.Nodes?.Length ?? 0); j++)
		{
			if (!IsPlayerTileNode(region.Nodes[j] ?? string.Empty))
			{
				continue;
			}
			revealsPlayerBases = true;
			// Assign the attack-resolvable owner now — a random REAL saved
			// avatar per tile, no duplicates while the pool allows; the caller
			// answers the reveal with one AddMapTileCommand per tile (see
			// ExploreTileCommand). EncodeNode's EnsureTile is the lazy safety
			// net for regions explored before this rule existed.
			PvpTargetStore.EnsureTile(playerId, (csvRow << 8) | j);
		}
		// Mirror the client's own reveal (makeExplore) for every npc node of
		// the region, in regions.csv node order: the exact getNpcForPlayer
		// pick, the setNpcSeen marking and the +NPC_WIN_SKILL_INCREASE bump —
		// traced to the console so each pick can be diffed against the reveal
		// flash on the screen.
		BindRegionTiles(region, csvRow, ref npcSkill);
		Logger.WriteDebug($"TryExploreRegion: SUCCESS - region {regionName} explored, npcSkill={npcSkill}, exploredRegions=[{string.Join(",", exploredRegions)}]");
		LogExploredRegionTiles(region, csvRow, playerId, npcSkill);
		return true;
	}

	// Reveal-time mirror of the client's makeExplore npc tail (libg 0x2b18a9,
	// node types 3 = npc_base and 5 = npc_outpost share the same block,
	// executed for every npc node of the freshly explored region in csv node
	// order):
	//   row = getNpcForPlayer(NPC_MATCHMAKING_RANDOM = 12, tile, useLevelFile = 1)
	//   addElement(tile, row)                          — registers the node
	//   if (!isNpcSeen(row)) setNpcSeen(row)           — table mark ONLY
	//   skill = getCustomCommodity(npc 0) + NPC_WIN_SKILL_INCREASE (= 1)
	//        — setCustomCommodity(npc 0, skill): the bump is UNCONDITIONAL
	// (0x2b1a12); the seen test only guards the table insert. Every npc node
	// revealed costs +1 skill, deterministic LevelFile picks included, and
	// the evolved skill feeds the NEXT tile's band window. Each mirrored
	// computation is printed to the console for diffing against the reveal
	// flash the client shows.
	private void BindRegionTiles(Regions region, int csvRow, ref int npcSkill)
	{
		int npcNodes = 0;
		for (int j = 0; j < (region?.Nodes?.Length ?? 0); j++)
		{
			string nodeName = region.Nodes[j] ?? string.Empty;
			if (!string.Equals(nodeName, "npc_base", StringComparison.Ordinal) &&
				!string.Equals(nodeName, "npc_outpost", StringComparison.Ordinal))
			{
				continue;
			}
			int tileIndex = (csvRow << 8) | j;
			if (IsEventOverriddenTile(tileIndex))
			{
				continue;
			}
			int row = NpcRowForTile(region, csvRow, j, nodeName, npcSkill, clientNpcSeen,
				out Npcs npc, out bool familyPick, out int clientPass, out string trace);
			if (row < 0 || npc == null)
			{
				Console.WriteLine($"[Explore] tile {tileIndex} ({nodeName}): getNpcForPlayer -> NULL ({trace})");
				Logger.Write($"[Explore] tile {tileIndex}: no mirrored npc pick (client getNpcForPlayer returned NULL)");
				continue;
			}
			sessionNpcPicks[tileIndex] = row;
			// The exact reveal tail: mark when newly seen, bump ALWAYS.
			bool wasSeen = clientNpcSeen.Contains(row);
			if (!wasSeen)
			{
				clientNpcSeen.Add(row);
			}
			int bumped = npcSkill + GlobalsNumber("NPC_WIN_SKILL_INCREASE", 1);
			string passNote = clientPass == 0 ? "deterministic LevelFile match" : $"RNG pass {clientPass}";
			Console.WriteLine($"[Explore] tile {tileIndex} ({nodeName}): {trace} -> npcs row {row} '{npc.Name}' [{passNote}] " +
				$"{(wasSeen ? "already seen" : $"newly seen (table now {clientNpcSeen.Count})")}, " +
				$"npcSkill {npcSkill} -> {bumped} (+NPC_WIN_SKILL_INCREASE)");
			npcSkill = bumped;
			npcNodes++;
		}
		if (npcNodes > 0)
		{
			Console.WriteLine($"[Explore] region {region?.Name} (csv row {csvRow}): {npcNodes} npc node(s) revealed, " +
				$"npcSkill now {npcSkill}, session seen rows {clientNpcSeen.Count}.");
		}
	}

	// The npcs row this session's reveal picked for the tile, or -1. Tiles
	// revealed in earlier sessions (or before this mirror shipped) have no
	// session pick — callers re-derive through NpcRowForTile.
	internal int GetBoundNpcRow(int tileIndex)
	{
		return sessionNpcPicks.TryGetValue(tileIndex, out int row) ? row : -1;
	}

	// Logs every tile of a freshly explored region with the name the client UI
	// shows for it, in a "client_ui_name:" field so it can be compared with
	// the screen at a glance. The client draws an island's name with
	// StringTable::getString(TID of the npcs.csv row the tile loads):
	//   * TID is a texts.csv key -> the localized English string
	//     (TID_RESOURCE_BASE "Resource base", TID_MED_A_63 "Unsustainable",
	//     TID_TREASURE_AREA "Treasure found!");
	//   * TID is not a texts.csv key -> getString returns the key unchanged, so
	//     the screen shows the RAW TID — live-tested: tutorial16's TID
	//     'ArtifactType_3' and tutorial17's TID 'playerbase' render literally;
	//   * no npcs.csv row for the tile (or a player base) -> the wire node
	//     string / owner name is what the map label shows ("npc_base").
	// WHICH row an npc tile is bound to: the client binds it itself while the
	// explore reveal plays (LogicPlayerMap::getNpcForPlayer, libg 0x2f03b9) —
	// deterministically by the node's LevelFile cell when it is set (the
	// tutorials and outposts), else a family row chosen by the skill band +
	// not-yet-seen set + the fixed LogicRandom roll (see NpcRowForTile). That
	// binding lives only in the client's session: live-tested, after
	// logout+login every npc tile reads back as the RAW "npc_base" — the login
	// label comes from the WIRE NODE STRING via getString. EncodeNode
	// therefore sends the server-derived row's TID as the node string, and
	// NpcDataMessage resolves battles through the same derivation, so label
	// and battle always agree. Nothing is persisted per tile anymore: within
	// a session the reveal pick (sessionNpcPicks) is reused verbatim, and at
	// the next login the row re-derives from the current npc skill.
	// Read-only — TryExploreRegion has already committed the explore when this
	// runs.
	private void LogExploredRegionTiles(Regions region, int csvRow, long playerId, int npcSkill)
	{
		int nodeCount = region.Nodes?.Length ?? 0;
		Logger.Write($"[Explore] region {region.Name} (csv row {csvRow}) explored: {nodeCount} tile(s):");
		int pvpTile = playerId > 0 ? PvpTargetStore.TileFor(playerId) : -1;
		for (int j = 0; j < nodeCount; j++)
		{
			string nodeName = region.Nodes[j] ?? string.Empty;
			int tileIndex = (csvRow << 8) | j;
			string levelFile = region.LevelFile != null && j < region.LevelFile.Length ? region.LevelFile[j] : null;
			if (tileIndex == pvpTile && string.Equals(nodeName, "npc_base", StringComparison.Ordinal))
			{
				long opponentId = PvpTargetStore.OpponentFor(playerId, tileIndex);
				Logger.Write($"[Explore]   tile {tileIndex} (node {j}): {nodeName} -> client_ui_name: '{PvpTargetStore.OpponentName(opponentId)}' " +
					$"(placed PvP base of {opponentId}; map label and battle name are both the owner name)");
				continue;
			}
			if (IsPlayerTileNode(nodeName))
			{
				long tileOwner = PvpTargetStore.EnsureTile(playerId, tileIndex);
				Logger.Write($"[Explore]   tile {tileIndex} (node {j}): {nodeName} -> client_ui_name: '{PvpTargetStore.OpponentName(tileOwner)}' " +
					$"(player tile of random real owner {tileOwner}; the reveal is answered with an AddMapTileCommand carrying the owner's name)");
				continue;
			}
			if (string.Equals(nodeName, "treasure", StringComparison.Ordinal))
			{
				Logger.Write($"[Explore]   tile {tileIndex} (node {j}): {nodeName} -> client_ui_name: '{ClientTexts.Get("TID_TREASURE_AREA")}' (TID_TREASURE_AREA)");
				continue;
			}
			bool isNpcOutpost = string.Equals(nodeName, "npc_outpost", StringComparison.Ordinal);
			if ((string.Equals(nodeName, "npc_base", StringComparison.Ordinal) || isNpcOutpost) && !IsEventOverriddenTile(tileIndex))
			{
				int assignedRow = sessionNpcPicks.TryGetValue(tileIndex, out int boundRow)
					? boundRow
					: NpcRowForTile(region, csvRow, j, nodeName, npcSkill, null, out _, out _);
				Npcs tileNpc = assignedRow >= 0 ? (Npcs)CSVManager.Tables.DataTables[17].Datas[assignedRow] : null;
				if (tileNpc != null)
				{
					// The outpost's resource is drawn as the tile's icon
					// (LogicMapNode+0x44 subtype: 1 wood, 2 stone, 3 metal).
					string resource = isNpcOutpost ? OutpostResourceLabel(GetNodeSubtype(region, j, nodeName)) + "; " : string.Empty;
					string pickNote = boundRow >= 0
						? "; this session's reveal pick (mirrored makeExplore)"
						: "; stateless re-derive with current skill";
					Logger.Write($"[Explore]   tile {tileIndex} (node {j}): {nodeName} -> client_ui_name: '{ClientNameFor(tileNpc)}' " +
						$"({resource}{TidSourceNote(tileNpc)}, npcs row {assignedRow} '{tileNpc.Name}', gid {17000000 + assignedRow}{pickNote})");
					continue;
				}
			}
			if (string.IsNullOrEmpty(levelFile))
			{
				Logger.Write($"[Explore]   tile {tileIndex} (node {j}): {nodeName} -> client_ui_name: '{nodeName}' " +
					$"(no npcs.csv row - the client labels the tile with the node name it was sent)");
				continue;
			}
			int npcRow = NpcRowForLevelFile(levelFile, out Npcs npc);
			if (npc != null)
			{
				Logger.Write($"[Explore]   tile {tileIndex} (node {j}): {nodeName} -> client_ui_name: '{ClientNameFor(npc)}' " +
					$"({TidSourceNote(npc)}, npcs row {npcRow} '{npc.Name}', gid {17000000 + npcRow}){EventOverrideNote(tileIndex)}");
			}
			else
			{
				Logger.Write($"[Explore]   tile {tileIndex} (node {j}): {nodeName} -> client_ui_name: '{nodeName}' ({levelFile}: no npcs.csv row)");
			}
		}
	}

	// The npcs.csv row an npc tile is bound to — the server-authoritative
	// binding EncodeNode puts on the wire (node string = row TID) and
	// NpcDataMessage resolves battles through, so map label and battle always
	// name the same row. An exact mirror of the client's own
	// LogicPlayerMap::getNpcForPlayer (libg 0x2f03b8, fully decoded), which
	// makeExplore calls per revealed npc node with percent =
	// globals[NPC_MATCHMAKING_RANDOM] and useFamily = 1 (libg 0x2b1978):
	//
	//   PASS 1 — deterministic, ONLY for nodes whose regions.csv LevelFile
	//   cell is non-empty (every tutorial npc_base r0-r10, every
	//   npc_outpost/unique_npc — the csv carries level/outpost|bossfight JSONs
	//   there; makeExplore passes useLevelFile = 1, libg 0x2b1978): the FIRST
	//   npcs row (csv order) whose LevelFile equals the node's LevelFile cell
	//   wins — 0x2f0570-0x2f0620 applies NO other filter on this path (no
	//   family, outpost, piece or event gate). No match -> the client logs an
	//   error and returns NULL — the RNG passes NEVER run for these nodes.
	//
	//   RNG passes — only when the node's LevelFile cell is empty (the
	//   post-tutorial npc_base islands, r12+): candidates are the family's
	//   rows (BaseLevelFile == RequiredBaseLevelFile cell) with the outpost,
	//   piece and event gates, in csv row order:
	//     pass 2 (0x2f0664): full band [W-band, W+band] inclusive AND NOT
	//        isNpcSeen — the only pass the seen set narrows;
	//     pass 3 (0x2f07e4): STRICT lower band (W-band, W) exclusive, seen
	//        filter dropped — this, not "full band minus seen", is the
	//        client's pool-exhaustion fallback;
	//     pass 4 (0x2f095c): full band inclusive, no seen filter;
	//     all empty: recurse with percent*2 (0x2f0aea) — the band widens
	//     until a row fits or percent exceeds NPC_MATCHMAKING_RANDOM << 7
	//     (0x2f03f0), which returns NULL.
	//   Each pass picks candidates[AbsNext(count)] with the SAME first RNG
	//   draw: getNpcForPlayer saves the LogicLevel+0xd4 cursor at entry and
	//   restores it before every return, so no pick ever advances it and the
	//   first draw is always the fixed xorshift of the home JSON's "seed" —
	//   NpcRandomRoll below (live-validated against every observed reveal
	//   flash: mainland_a_01, small_a_61, mainland_b_34, med_a_63).
	//   W = min(globals[0x234] + npcSkill, NPC_MAX_MATCHMAKING_SKILL) — the
	//   [0x234] addend live-dumped 0, the skill is the row-0 commodity
	//   (17000000), NOT the XP level.
	//
	// `seen` is the player's npc-seen row set (null = ignore it — pass 2 then
	// equals pass 4): reveal-time picks pass the session mirror so the server
	// tracks the client's pool for this session. familyPick reports whether
	// an RNG pass fired (pass 1 picks are deterministic). clientPass mirrors
	// the client's notify
	// reason: 0 = pass 1, 1/2/3 = the RNG pass that hit. Returns -1 when
	// nothing binds (client NULL).
	internal static int NpcRowForTile(Regions region, int csvRow, int nodeIndex, string nodeName, int npcSkill, HashSet<int> seen, out Npcs npc, out bool familyPick)
	{
		return NpcRowForTile(region, csvRow, nodeIndex, nodeName, npcSkill, seen, out npc, out familyPick, out _, out _);
	}

	internal static int NpcRowForTile(Regions region, int csvRow, int nodeIndex, string nodeName, int npcSkill, HashSet<int> seen, out Npcs npc, out bool familyPick, out int clientPass)
	{
		return NpcRowForTile(region, csvRow, nodeIndex, nodeName, npcSkill, seen, out npc, out familyPick, out clientPass, out _);
	}

	// Full mirror with the computation trace (console diff line).
	internal static int NpcRowForTile(Regions region, int csvRow, int nodeIndex, string nodeName, int npcSkill, HashSet<int> seen, out Npcs npc, out bool familyPick, out int clientPass, out string trace)
	{
		npc = null;
		familyPick = false;
		clientPass = -1;
		trace = string.Empty;
		if (region?.Nodes == null || nodeIndex < 0 || nodeIndex >= region.Nodes.Length)
		{
			trace = "node index out of range";
			return -1;
		}
		bool expectOutpost = string.Equals(nodeName, "npc_outpost", StringComparison.Ordinal);
		// Type-8 nodes flip the artifact-piece gate; BindRegionTiles only ever
		// binds npc_base/npc_outpost (the boss islands live in the event
		// system), but keep the mirror complete.
		bool isUniqueNode = nodeName != null && nodeName.StartsWith("unique_npc", StringComparison.Ordinal);
		string familyFile = RegionCell(region.RequiredBaseLevelFile, nodeIndex);
		string levelFile = RegionCell(region.LevelFile, nodeIndex);
		DataTable npcs = CSVManager.Tables.DataTables[17];

		// PASS 1 — deterministic, only for nodes that carry a LevelFile: the
		// FIRST npcs row whose LevelFile equals the cell — no other filter
		// applies on this path (libg 0x2f0570-0x2f0620).
		if (levelFile.Length > 0)
		{
			for (int i = 0; i < npcs.Datas.Count; i++)
			{
				Npcs candidate = (Npcs)npcs.Datas[i];
				if (RegionCellEquals(candidate.LevelFile, levelFile))
				{
					npc = candidate;
					clientPass = 0;
					trace = $"LevelFile '{levelFile}' csv row {i}";
					return i;
				}
			}
			// The client logs "no npc for <levelFile>" and returns NULL here —
			// it does NOT fall through to the RNG passes.
			trace = $"LevelFile '{levelFile}': no npcs row matches";
			return -1;
		}

		// RNG passes — the node's LevelFile cell is empty.
		return NpcRowForTileRng(npcs, familyFile, expectOutpost, isUniqueNode, npcSkill, seen,
			GlobalsNumber("NPC_MATCHMAKING_RANDOM", 12), out npc, out familyPick, out clientPass, out trace);
	}

	// The RNG half of the client mirror, one recursion level per call
	// (percent doubles per level, exactly like the client's tail call).
	private static int NpcRowForTileRng(DataTable npcs, string familyFile, bool expectOutpost, bool isUniqueNode, int npcSkill, HashSet<int> seen, int percent,
		out Npcs npc, out bool familyPick, out int clientPass, out string trace)
	{
		npc = null;
		familyPick = false;
		clientPass = -1;
		trace = string.Empty;
		int baseRandom = GlobalsNumber("NPC_MATCHMAKING_RANDOM", 12);
		// Client entry guard (libg 0x2f03f0): percent > NPC_MATCHMAKING_RANDOM
		// << 7 aborts the recursion with NULL.
		if (percent > (baseRandom << 7))
		{
			trace = $"percent {percent} past cap {baseRandom << 7} — family '{familyFile}' empty at every band";
			return -1;
		}
		int w = NpcSkillW(npcSkill);
		NpcBand(npcSkill, percent, out int lo, out int hi);
		string bandNote = $"W={w} band@{percent}% [{lo},{hi}]";
		// Pass 2: full band, not seen — the only pass the seen set narrows.
		List<int> pass2 = FamilyCandidates(npcs, familyFile, expectOutpost, isUniqueNode, seen, lo, hi, strictLowerBand: false);
		if (pass2.Count > 0)
		{
			clientPass = 1;
			return PickRngRow(pass2, npcs, out npc, ref familyPick, bandNote + " pass2", out trace);
		}
		// Pass 3: strict lower band (lo, W) exclusive, no seen filter.
		List<int> pass3 = FamilyCandidates(npcs, familyFile, expectOutpost, isUniqueNode, null, lo, w, strictLowerBand: true);
		if (pass3.Count > 0)
		{
			clientPass = 2;
			return PickRngRow(pass3, npcs, out npc, ref familyPick, bandNote + $" pass3 (strict ({lo},{w}))", out trace);
		}
		// Pass 4: full band inclusive, no seen filter.
		List<int> pass4 = FamilyCandidates(npcs, familyFile, expectOutpost, isUniqueNode, null, lo, hi, strictLowerBand: false);
		if (pass4.Count > 0)
		{
			clientPass = 3;
			return PickRngRow(pass4, npcs, out npc, ref familyPick, bandNote + " pass4", out trace);
		}
		// All three empty: the client recurses with percent*2, widening the
		// band (0x2f0aea). No draw happened on this level, so the next level's
		// first AbsNext is the same fixed roll.
		return NpcRowForTileRng(npcs, familyFile, expectOutpost, isUniqueNode, npcSkill, seen, checked(percent * 2), out npc, out familyPick, out clientPass, out trace);
	}

	private static int PickRngRow(List<int> rows, DataTable npcs, out Npcs npc, ref bool familyPick, string pickNote, out string trace)
	{
		int index = (int)(NpcRandomRoll % (uint)rows.Count);
		int pick = rows[index];
		npc = (Npcs)npcs.Datas[pick];
		familyPick = true;
		trace = $"{pickNote} pool={rows.Count} roll=|Next| {NpcRandomRoll}%{rows.Count}={index}";
		return pick;
	}

	// regions.csv cells come through as null or "" indifferently; the client
	// compares LogicString contents, where empty equals empty.
	private static string RegionCell(string[] cells, int nodeIndex)
	{
		return cells != null && nodeIndex >= 0 && nodeIndex < cells.Length ? cells[nodeIndex] ?? string.Empty : string.Empty;
	}

	private static bool RegionCellEquals(string cell, string value)
	{
		return string.Equals(cell ?? string.Empty, value, StringComparison.Ordinal);
	}

	// The artifact-piece gate (libg 0x2f05a4, identical in every pass): a row
	// carrying Common or Rare pieces is only drawable for a type-8
	// (unique_npc) node; a pieceless row only for a NON-type-8 node, and off
	// type-8 the row's Epic pieces must also be zero (on type-8 a pieceless
	// row needs Epic pieces — boss rows all carry them).
	private static bool PieceGate(Npcs candidate, bool isType8)
	{
		bool hasCommonOrRare = candidate.CommonArtifactPiecesFromTownHall > 0 || candidate.RareArtifactPiecesFromTownHall > 0;
		if (hasCommonOrRare)
		{
			return isType8;
		}
		return (candidate.EpicArtifactPiecesFromTownHall > 0) == isType8;
	}

	// Next("seed") for the home JSON's constant seed 1298056622 — the roll the
	// client's restored-every-call LogicRandom cursor produces at each reveal.
	// Verified against the ARM disassembly of LogicRandom::Next (0x3a3ac0:
	// eor r0,r0,r0,lsl#13 / asr#17 / lsl#5) = 680338491 (0x288D243B, positive)
	// and re-verified by compiling NpcXorshift standalone. Live-validated:
	// reproduces mainland_a_01, small_a_61, mainland_b_34 and med_a_63 (the
	// four observed reveal flashes) from the skill-band pools.
	private static readonly uint NpcRandomRoll = NpcXorshift(1298056622u);

	private static uint NpcXorshift(uint x)
	{
		// LogicRandom::Next (libg 0x3a3ac0): x==0 -> -1; x ^= x<<13;
		// x ^= x>>17 (arithmetic); x ^= x<<5. Returned as the signed int the
		// client's Rand uses (state >= 0 ? state % bound : -state % bound);
		// this value is positive, so the modulo needs no sign fixup.
		unchecked
		{
			int s = x == 0 ? -1 : (int)x;
			s ^= s << 13;
			s ^= s >> 17;
			s ^= s << 5;
			return (uint)s;
		}
	}

	// The RNG candidate list in csv row order — the exact filter chain of the
	// client's getNpcForPlayer candidate loops (pass 2 libg 0x2f0684, pass 3
	// 0x2f07ec, pass 4 0x2f095c): BaseLevelFile == the node's
	// RequiredBaseLevelFile cell, IsOutpost gate against the node kind, the
	// band (pass 2/4 inclusive [lo, hi]; pass 3 strict (lo, W) exclusive —
	// the caller passes W as hi and strictLowerBand drops both endpoints,
	// libg 0x2f0800 bge-skip / 0x2f080a ble-skip), the artifact piece gate,
	// IsEvent == 0 (the client tests the u16[0xc8] low byte) and — pass 2
	// only — not in `seen`. The ~300 TID_PLACEHOLDER rows carry skill ~2000+
	// and stay unreachable until the skill itself climbs that high.
	private static List<int> FamilyCandidates(DataTable npcs, string familyFile, bool expectOutpost, bool isUniqueNode, HashSet<int> seen, int lo, int hi, bool strictLowerBand)
	{
		List<int> rows = new List<int>();
		for (int i = 0; i < npcs.Datas.Count; i++)
		{
			Npcs candidate = (Npcs)npcs.Datas[i];
			if (candidate.IsOutpost != expectOutpost)
			{
				continue;
			}
			if (strictLowerBand)
			{
				if (candidate.MatchmakingSkill <= lo || candidate.MatchmakingSkill >= hi)
				{
					continue;
				}
			}
			else if (candidate.MatchmakingSkill < lo || candidate.MatchmakingSkill > hi)
			{
				continue;
			}
			if (!PieceGate(candidate, isUniqueNode))
			{
				continue;
			}
			if (candidate.IsEvent)
			{
				continue;
			}
			if (seen != null && seen.Contains(i))
			{
				continue;
			}
			if (!RegionCellEquals(candidate.BaseLevelFile, familyFile))
			{
				continue;
			}
			rows.Add(i);
		}
		return rows;
	}

	// The client's npc matchmaking band for one recursion level (libg
	// 0x2f0418-0x2f047c, decoded from the ARM disassembly): W =
	// min(globals[0x234] + skill, NPC_MAX_MATCHMAKING_SKILL) — the [0x234]
	// addend live-dumped as 0, so W is the player's npc skill capped — and
	// band = max(W * percent / 100, percent) with percent starting at
	// NPC_MATCHMAKING_RANDOM (makeExplore passes that global itself, libg
	// 0x2b1978) and doubling per recursion; a row is a candidate iff
	// W-band <= MatchmakingSkill <= W+band. For the skill start value 0
	// (NPC_SKILL_START_VALUE) this collapses to skill <= 12 — the pool all
	// four observed reveal flashes (mainland_a_01, small_a_61, mainland_b_34,
	// med_a_63 "Unsustainable") rolled from; the XP level never enters the
	// pick, which is why binding with AvatarLevel (46) flashed the wrong row
	// (255 "Woodshed War" instead of 274) on r20.
	private static void NpcBand(int npcSkill, int percent, out int skillLo, out int skillHi)
	{
		int w = NpcSkillW(npcSkill);
		int band = Math.Max(w * percent / 100, percent);
		skillLo = w - band;
		skillHi = w + band;
	}

	// W itself — pass 3's strict upper bound: W = min(NPC_LOOSE_SKILL_DECREASE
	// + skill, NPC_MAX_MATCHMAKING_SKILL) (libg 0x2f0418; globals [0x234] and
	// [0x418]). The live dump has the decrease global at 0, so W is the
	// player's npc skill (the row-0 commodity, 17000000) capped.
	private static int NpcSkillW(int npcSkill)
	{
		return Math.Min(GlobalsNumber("NPC_LOOSE_SKILL_DECREASE", 0) + npcSkill,
			GlobalsNumber("NPC_MAX_MATCHMAKING_SKILL", 3100));
	}

	private static int GlobalsNumber(string name, int fallback)
	{
		try
		{
			Globals global = CSVManager.Tables.GetGlobalsWithName(name);
			return global != null && global.NumberValue != 0 ? global.NumberValue : fallback;
		}
		catch
		{
			return fallback;
		}
	}

	// NpcDataMessage's four hardcoded event tiles keep their event battles and
	// boss labels — never rebind them to a family row.
	private static bool IsEventOverriddenTile(int tileIndex)
	{
		return tileIndex == ClientAvatar.DrTTropicalTile || tileIndex == ClientAvatar.DrTVolcanoTile ||
			tileIndex == 14848 || tileIndex == ClientAvatar.GearheartTile;
	}

	// Exactly what the client renders for the row: the texts.csv English of
	// its TID, or — live-verified — the RAW TID when the key is not in
	// texts.csv (getString returns the key). Only a missing TID column falls
	// back to the csv name.
	private static string ClientNameFor(Npcs npc)
	{
		if (!string.IsNullOrEmpty(npc?.TID))
		{
			string text = ClientTexts.Get(npc.TID);
			return text.Length > 0 ? text : npc.TID;
		}
		return npc?.Name ?? "?";
	}

	// Whether client_ui_name came from a real texts.csv row or is the raw TID.
	private static string TidSourceNote(Npcs npc)
	{
		if (string.IsNullOrEmpty(npc?.TID))
		{
			return "no TID";
		}
		return ClientTexts.Get(npc.TID).Length > 0 ? npc.TID : $"raw TID {npc.TID} (no texts.csv row)";
	}

	private static string OutpostResourceLabel(int subtype)
	{
		switch (subtype)
		{
			case 2:
				return "stone";
			case 3:
				return "metal";
			default:
				return "wood";
		}
	}

	// The npcs.csv row whose LevelFile equals the node's — the same match
	// NpcDataMessage uses to pick the NpcData row a battle on the tile loads.
	private static int NpcRowForLevelFile(string levelFile, out Npcs npc)
	{
		DataTable npcs = CSVManager.Tables.DataTables[17];
		for (int i = 0; i < npcs.Datas.Count; i++)
		{
			if (((Npcs)npcs.Datas[i]).LevelFile == levelFile)
			{
				npc = (Npcs)npcs.Datas[i];
				return i;
			}
		}
		npc = null;
		return -1;
	}

	// NpcDataMessage's hardcoded event-tile overrides: four boss tiles load an
	// event NpcData row instead of the one their LevelFile points at.
	private static string EventOverrideNote(int tileIndex)
	{
		int gid = tileIndex == ClientAvatar.DrTTropicalTile ? 17000336
			: tileIndex == ClientAvatar.DrTVolcanoTile ? 17000387
			: tileIndex == 14848 ? 17000693
			: tileIndex == 28416 ? 17000594
			: 0;
		if (gid == 0)
		{
			return string.Empty;
		}
		DataTable npcs = CSVManager.Tables.DataTables[17];
		int row = gid - 17000000;
		if (row >= 0 && row < npcs.Datas.Count)
		{
			Npcs npc = (Npcs)npcs.Datas[row];
			return $" [battle override -> gid {gid} '{ClientNameFor(npc)}' ({npc.TID})]";
		}
		return $" [battle override -> gid {gid}]";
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

	// Internal so ClientAvatar.ResolveSafeCurrentEventIndex can validate the
	// current-event commodity against this account's map before it is encoded.
	internal bool IsRegionExplored(int regionIndex)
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

	private void EncodeNode(List<byte> list, int regionIndex, int nodeIndex, Regions region, long playerId, int pvpTile, bool activateHammerman, int hammermanStage,
		bool activateDrTEvent, int drtStage, bool activateGearheart, int gearheartStage, int npcSkill)
	{
		string nodeName = region?.Nodes?[nodeIndex] ?? string.Empty;
		int tileIndex = (regionIndex << 8) | nodeIndex;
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
		// The placed PvP target: an ordinary npc_base tile whose owner is a REAL
		// saved avatar (PvpTargetStore). Type 1 with the try_23 marker law in
		// node+0x44 (nodeIndex alive, -2 destroyed) is exactly what the client's
		// map/replay code expects from a player base; the owner id in node+0x60
		// is what an attack on the tile targets (AttackPlayerCommand 14106), and
		// the enemy home itself is served by EnemyHomeDataMessage from the
		// opponent's pp save.
		if (tileIndex == pvpTile && string.Equals(nodeName, "npc_base", StringComparison.Ordinal))
		{
			long opponentId = PvpTargetStore.OpponentFor(playerId, tileIndex);
			bool destroyed = PvpTargetStore.IsDestroyed(playerId, tileIndex);
			EncodePvpTargetNode(list, regionIndex, nodeIndex, opponentId, destroyed, MapNodeType.PlayerBase);
			return;
		}
		// regions.csv player tiles (r11/r13/r17… are full of them): the
		// client's own reveal can never fill these — getNpcForPlayer's
		// expectedOutpost gate empties their "layout/playerbase.level" family
		// (no IsOutpost rows), and makeExplore's type-1/2 cases only register
		// the node locally (libg 0x2b1ad0) — the owner is the SERVER's to
		// place. Every player_base/player_outpost node of an explored region
		// therefore encodes exactly like the placed PvP target above: a random
		// REAL saved avatar as the owner id (+0x60 — what AttackTileMessage and
		// the 24113 scout resolve to that avatar's base) and the marker law in
		// +0x44 (nodeIndex alive, -2 destroyed = the client's "Find new
		// opponent" arming). The label is the owner's display name — the same
		// string the reveal's AddMapTileCommand sends, so the mid-session
		// label and this login-blob label always agree.
		// No 24101 is sent when the reveal happens — the client's makeExplore
		// type-1 case registers the node locally (libg 0x2b1ab6) and the label
		// first rides the reveal's AddMapTileCommand.
		// Bisect verdict (10/15): this encode is NOT the map-open crash — the
		// crash reproduced with it compiled out, and the same build ran clean
		// with a login blob of [0..8]. The blob-content crash family traced to
		// the megabase event arming (24351), since re-armed safely behind the
		// spawn guard (MegabaseEventInfoMessage).
		if (IsPlayerTileNode(nodeName))
		{
			long tileOwner = PvpTargetStore.EnsureTile(playerId, tileIndex);
			bool tileDestroyed = PvpTargetStore.IsDestroyed(playerId, tileIndex);
			EncodePvpTargetNode(list, regionIndex, nodeIndex, tileOwner, tileDestroyed,
				string.Equals(nodeName, "player_outpost", StringComparison.Ordinal) ? MapNodeType.PlayerOutpost : MapNodeType.PlayerBase);
			return;
		}
		// npc tiles carry their bound npcs row's TID as the node string:
		// PlayerMapItem::setName (type 3/4) labels the island with
		// getString(node string), so after relogin — when the client's own
		// explore-reveal binding is gone — this string IS the island name
		// ('TID_NPC_BASE' -> "Empire Base", raw TIDs like 'playerbase'
		// verbatim). Live-tested with the csv name sent instead: every npc
		// tile read back as "npc_base" after logout+login. The event-overridden
		// boss tiles keep their csv node name.
		bool isNpcTile = (string.Equals(nodeName, "npc_base", StringComparison.Ordinal) ||
			string.Equals(nodeName, "npc_outpost", StringComparison.Ordinal)) && !IsEventOverriddenTile(tileIndex);
		Npcs boundNpc = null;
		int boundRow;
		if (isNpcTile)
		{
			// Session reveal pick first (the client's own map holds its reveal
			// binding for the session); otherwise the stateless derive with the
			// current skill, seen ignored — stable for this skill value. This
			// encode runs at login, where the session pick map is empty.
			if (!sessionNpcPicks.TryGetValue(tileIndex, out boundRow))
			{
				boundRow = NpcRowForTile(region, regionIndex, nodeIndex, nodeName, npcSkill, null, out boundNpc, out _);
			}
			if (boundRow >= 0 && boundNpc == null)
			{
				boundNpc = (Npcs)CSVManager.Tables.DataTables[17].Datas[boundRow];
			}
		}
		else
		{
			boundRow = -1;
		}
		list.AddInt(regionIndex);
		list.AddInt(nodeIndex);
		list.AddString(boundRow >= 0 && !string.IsNullOrEmpty(boundNpc.TID) ? boundNpc.TID : nodeName ?? string.Empty);
		// The five bundle ints ARE the tile's loot: LogicMapNode::decode
		// (0x2eea8a) reads them into the node's embedded LogicResourceBundle and
		// LogicGameMode::setLootForAttacker (0x2f7164) uses that bundle as the
		// battle's normal resource loot; bonus-drop icons use separate native rolls. Order
		// is resources.csv row order: Diamonds, gold, wood, stone, iron. Boss
		// tiles use their native CSV/event bundle; ordinary npc_base tiles use NpcTileLoot.
		bool isNpcBase = string.Equals(nodeName, "npc_base", StringComparison.Ordinal);
		int[] tileLoot = BossBaseRewards.ForTile(playerId, tileIndex, drtStage)?.Loot
			?? (isNpcBase ? NpcTileLoot.ForTile(tileIndex) : null);
		for (int i = 0; i < ResourceBundleCount; i++)
		{
			list.AddInt(tileLoot != null && i < tileLoot.Length ? tileLoot[i] : 0);
		}
		if (tileLoot != null && tileLoot[1] + tileLoot[2] + tileLoot[3] + tileLoot[4] > 0)
		{
			Logger.WriteDebug($"[NpcTileLoot] tile {tileIndex} loot g/w/s/i = {NpcTileLoot.Describe(tileLoot)}.");
		}
		bool isDeepsea = string.Equals(nodeName, "deepsea", StringComparison.Ordinal);
		MapNodeType nodeType = isDeepsea && IsDeepseaTileExhausted(tileIndex)
			? MapNodeType.Node0D
			: MapNodeTypeFromName(nodeName);
		list.AddInt((int)nodeType);
		list.AddInt(GetNodeSubtype(region, nodeIndex, nodeName));
		list.AddBool(false);
		list.AddInt(0);
		// node+0x48 is a per-type aux slot, not "the region": deepsea keeps its
		// completed-mission mask here, and the megabase_event node carries its
		// INTRO TUTORIAL PHASE KEY (PlayerMapItem::getMegabaseTutorialPhase
		// 0x258655: key/100 = language index, key%100 = phase 0..5, anything
		// else reads as phase 0). Sending regionIndex (10 for r10's tile 2563)
		// made 10 % 100 = 10 > 5 read as phase 0 on EVERY login, so the intro
		// cinematic re-armed on every map open — the 586(2563,100)x2 clusters
		// bracketing the scout/explore freezes all over the 10/17 logs. Echo
		// the persisted phase key instead (0 = never seen = plays once, then
		// SetMegabaseIntroPhaseCommand persists the client's progress).
		list.AddInt(nodeType == MapNodeType.MegabaseEvent
			? EventNodePhase(tileIndex)
			: (isDeepsea ? GetDeepseaCompletedMissionMask(tileIndex) : regionIndex));
		// Native node+0x58 is the per-building bonus-roll seed. A constant zero
		// repeated identical drops on every base. Keep the encounter's existing
		// procedural seed stable across scouting/retries and change it on a win.
		list.AddInt(isNpcBase ? NpcBaseGenerationManager.SeedFor(tileIndex) : 0);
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
		int[] loot = BossBaseRewards.ForTile(ClientAvatar.HammermanTestPlayerId, ClientAvatar.DrTTropicalTile, drtStage).Loot;
		for (int i = 0; i < ResourceBundleCount; i++)
		{
			list.AddInt(loot[i]);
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
		int[] loot = BossBaseRewards.ForTile(ClientAvatar.HammermanTestPlayerId, ClientAvatar.GearheartTile, 0).Loot;
		for (int i = 0; i < ResourceBundleCount; i++)
		{
			list.AddInt(loot[i]);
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

	// The login-blob face of a placed player tile — the designated PvP target
	// AND every regions.csv player_base/player_outpost node. Field order is
	// LogicMapNode::decode (0x2eea8a), the same list the normal node path
	// writes, with the player-tile overrides:
	//   * node type 1 (PlayerBase) / 2 (PlayerOutpost) — the patched client
	//     renders the tile as an enemy player base and offers scout/attack;
	//   * node+0x44 = the try_23 marker law: the node's position inside its
	//     region while alive, -2 once destroyed. -2 is exactly what arms the
	//     map popup's "Find new opponent" button (LogicRematchMakePlayerCommand,
	//     client command 598);
	//   * node+0x60 = the owner's real user id — the id AttackTileMessage and
	//     the 24113 scout resolve through PvpTargetStore to the owner's pp
	//     save;
	//   * node+0x0c = the owner's display name — the same string the reveal's
	//     and the rematch's AddMapTileCommand send as TileName, so the map
	//     label and the mid-session replacement label agree.
	// The bundle stays zeroed (PvP loot display is the defender's business, not
	// the tile's) and the bonus-roll seed +0x58 stays 0 (no npc generation).
	private static void EncodePvpTargetNode(List<byte> list, int regionIndex, int nodeIndex, long opponentId, bool destroyed, MapNodeType nodeType)
	{
		string ownerName = PvpTargetStore.OpponentName(opponentId);
		list.AddInt(regionIndex);
		list.AddInt(nodeIndex);
		list.AddString(ownerName ?? string.Empty);
		for (int i = 0; i < ResourceBundleCount; i++)
		{
			list.AddInt(0);
		}
		list.AddInt((int)nodeType);
		list.AddInt(destroyed ? -2 : nodeIndex);
		list.AddBool(false);
		list.AddInt(0);
		list.AddInt(regionIndex);
		list.AddInt(0);
		list.AddString(null);
		list.AddInt((int)opponentId);
		Logger.WriteDebug($"[PvpTarget] login blob: tile {(regionIndex << 8) | nodeIndex} encoded as a " +
			$"{(destroyed ? "DESTROYED (marker -2, Find-new-opponent armed)" : "live")} player tile of " +
			$"{opponentId} '{ownerName}'.");
	}

	// The tile indices of a region's player_base/player_outpost nodes — the
	// tiles whose client-side reveal stays pending (makeExplore's type-1/2
	// cases register locally with no owner, libg 0x2b1ab6) until the server
	// delivers the owner via AddMapTileCommand.
	internal List<int> RegionPlayerTiles(int regionId)
	{
		List<int> tiles = new List<int>();
		int[] validIndices = GetOrBuildValidRegionRowIndices();
		if (regionId < 0 || regionId >= validIndices.Length)
		{
			return tiles;
		}
		int csvRow = validIndices[regionId];
		if (!(CSVManager.Tables.Get(38)?.Datas[csvRow] is Regions region))
		{
			return tiles;
		}
		for (int j = 0; j < (region.Nodes?.Length ?? 0); j++)
		{
			if (IsPlayerTileNode(region.Nodes[j] ?? string.Empty))
			{
				tiles.Add((csvRow << 8) | j);
			}
		}
		return tiles;
	}

	// The AddMapTile NodeType for a player tile: 2 for player_outpost nodes,
	// 1 for everything else the reveal places.
	internal static MapNodeType PlayerNodeTypeOf(int tileIndex)
	{
		if (CSVManager.Tables.Get(38)?.Datas[tileIndex >> 8] is Regions region)
		{
			string nodeName = region.Nodes != null && (tileIndex & 255) < region.Nodes.Length ? region.Nodes[tileIndex & 255] : null;
			if (string.Equals(nodeName, "player_outpost", StringComparison.Ordinal))
			{
				return MapNodeType.PlayerOutpost;
			}
		}
		return MapNodeType.PlayerBase;
	}

	// The regions.csv node names that are a PLAYER's to own: type 1 player
	// bases (player_base/playerbase) and type 2 player outposts — the same two
	// types the client's rematch validation accepts (libg 0x2b393d).
	private static bool IsPlayerTileNode(string nodeName)
	{
		return string.Equals(nodeName, "player_base", StringComparison.Ordinal) ||
			string.Equals(nodeName, "playerbase", StringComparison.Ordinal) ||
			string.Equals(nodeName, "player_outpost", StringComparison.Ordinal);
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
