using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MongoDB.Bson;
using MongoDB.Driver;
using Newtonsoft.Json;
using UCS.Core;
using UCS.Database;
using UCS.Files;
using UCS.Files.CSV_Logic;
using UCS.Helpers.List;

namespace UCS.Logic.Clan;

public class CoopMissionConfiguration
{
	public int MissionId { get; set; }

	public int Difficulty { get; set; }

	public int RequiredBuildingCount { get; set; }

	public CoopMissionConfiguration()
	{
	}

	public CoopMissionConfiguration(int missionId, int difficulty, int requiredBuildingCount)
	{
		MissionId = missionId;
		Difficulty = difficulty;
		RequiredBuildingCount = requiredBuildingCount;
	}

	public byte[] Encode
	{
		get
		{
			List<byte> list = new List<byte>();
			list.AddInt(MissionId);
			list.AddInt(Difficulty);
			list.AddInt(RequiredBuildingCount);
			return list.ToArray();
		}
	}
}

public class CoopBase
{
    // Internal owner token is persisted but is never included in native Encode.
    [Newtonsoft.Json.JsonProperty("native_live_session")]
    internal string NativeLiveSession;

	public int BaseId { get; set; }

	public int TileIndex { get; set; }

	public int NpcGlobalId { get; set; }

	public string Name { get; set; } = "";

	[JsonIgnore]
	public string LevelJson { get; set; } = "";

	// Runtime-only, like LevelJson: the LIVE attacker's display name while a
	// coop battle on this base is in flight (CoopSpectateManager sets/clears
	// it). Persisting it would revive a stale "under attack" after a restart.
	[JsonIgnore]
	public string AttackerName;

	public string LevelFile { get; set; } = "";

	public int State { get; set; }

	public int RemainingHpPercent { get; set; }

	public int SabotageCount { get; set; }

	public string Note { get; set; } = "";

	public string NoteEditorName { get; set; } = "";

	public int RemainingHp { get; set; }

	public int RemainingDefenses { get; set; }

	public int AttackCount { get; set; }

	public byte[] Encode
	{
		get
		{
			// Matches libg CoopBase::decode: 6 int32, attacker name, optional
			// attacker reference, display name, then CoopBaseNote (string,
			// string, int32).
			// The attacker name doubles as the "under attack" flag:
			// CoopBase::getUnderAttackBy returns the decoded string POINTER,
			// and an empty string still allocates, which made every tile
			// toast "Base under attack!" on tap. Null (wire length -1)
			// decodes to a null pointer = no attacker.
			List<byte> list = new List<byte>();
			list.AddInt(BaseId);
			list.AddInt(TileIndex);
			list.AddInt(State);
			list.AddInt(RemainingHpPercent);
			list.AddInt(SabotageCount);
			list.AddInt(AttackCount);
			// Null (wire length -1) decodes to a null pointer = no attacker;
			// a live attack fills the name via CoopSpectateManager and every
			// 24165/24166 encode then reads "under attack" (tap-lock + the
			// op map's Spectate button both gate on this string).
			list.AddString(AttackerName);
			list.AddBool(false);
			list.AddString(Name ?? "");
			list.AddRange(new CoopBaseNote(Note ?? "", NoteEditorName ?? "", 0).Encode);
			return list.ToArray();
		}
	}

	public CoopBase Clone()
	{
		return new CoopBase
		{
			BaseId = BaseId,
			TileIndex = TileIndex,
			NpcGlobalId = NpcGlobalId,
			Name = Name,
			AttackerName = AttackerName,
			LevelJson = LevelJson,
			LevelFile = LevelFile,
			State = State,
			RemainingHpPercent = RemainingHpPercent,
			SabotageCount = SabotageCount,
			Note = Note,
			NoteEditorName = NoteEditorName,
			RemainingHp = RemainingHp,
			RemainingDefenses = RemainingDefenses,
			AttackCount = AttackCount
		};
	}

	public CoopBaseRealTime ToRealTime()
	{
		return new CoopBaseRealTime
		{
			BaseId = BaseId,
			RemainingHp = RemainingHp,
			RemainingDefenses = RemainingDefenses,
			AttackCount = AttackCount
		};
	}
}

public class CoopBaseRealTime
{
	public int BaseId { get; set; }

	public int RemainingHp { get; set; }

	public int RemainingDefenses { get; set; }

	public int AttackCount { get; set; }

	public byte[] Encode
	{
		get
		{
			List<byte> list = new List<byte>();
			list.AddInt(BaseId);
			list.AddInt(RemainingHp);
			list.AddInt(RemainingDefenses);
			list.AddInt(AttackCount);
			return list.ToArray();
		}
	}
}

public class CoopMissionState
{
	public int MissionId = -1;

	public int StartTime;

	public int State;

	public int EndTime;

	public int Difficulty;

	public int IntelCost;

	public int StartedMissions;

	public int LastStartedMissionId = -1;

	public int MostStartedMissionId = -1;

	public int TotalAmountOfStartedMissions;

	public bool SummaryReported;

	public List<CoopBase> Bases = new List<CoopBase>();

	// The window a fresh operation runs for. Retail uses ~24h, but ops on
	// this server never really end (nothing enforces the timer server-side),
	// so the client-visible window must be long enough that the countdown
	// never reads 0 while the alliance is still fighting - see
	// EffectiveEndTime for what happens when it does.
	public const int OpWindowSecs = 7 * 86400;

	// The client counts the operation down from the 24166 end time
	// (CoopState::getSecondsLeft) and gates every coop feature on it reading
	// > 0 - "is the current mission". Together with the trailing 24166 int
	// (the current-mission id at MessageManager+0x94 - see
	// CoopMissionDataMessage) this feeds
	// BattleLogSideBarItem::getTileIndexForStreamEntry, which answers -1 for
	// a coop attack stream entry whose MissionId is not the current mission;
	// the sidebar then uses that -1 as a list index (engine logs
	// "LogicArrayList.get out of bounds -1" and SIGSEGVs the moment the
	// battle log is opened). Ops here never end, so the wire must never
	// report an expired one: a saved EndTime in the past (ops started before
	// this rule, or older than the window) is healed to a fresh window.
	[JsonIgnore]
	public int EffectiveEndTime
	{
		get
		{
			int now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
			return EndTime > now ? EndTime : now + OpWindowSecs;
		}
	}

	[JsonIgnore]
	public int RemainingSecs => Math.Max(0, EffectiveEndTime - (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds());

	// The client does NOT read the 24166 "difficulty" field as a difficulty:
	// libg CoopMapScreen::createMission stores it at MessageManager+0x8c and
	// uses it as the 0-BASED OPERATION INDEX selecting cluster "a<index+1>"
	// on the combined operation map (sc/map.sc export "coopbackground").
	// Sending the old 0..4 tier pointed an active mission at the wrong
	// cluster - mission 22 (6 bases) landed on a5 "Pencilneck" (3 tiles) and
	// the 4th tile lookup "a5_4" dereferenced null (the coop-button SIGSEGV).
	// Derived from MissionId so alliance saves written before the fix heal
	// on the wire without a migration.
	[JsonIgnore]
	public int AreaIndex => MissionId > 0 ? MissionId - 1 : 0;
}

// Result codes carried by 24314 SabotageResultMessage (single int32).
// 0..5 are the failure toasts the client renders (TID_REASON_NOT_ENOUGH_INTEL
// .. TID_SABOTAGE_FAILED_REASON_NOTHING_LEFT); ANY value >= 6 takes the
// success branch, which clears the sabotage-pending flag (HUD+0x20c) the
// confirm popup sets - the only code path that clears it. An empty or garbage
// body therefore reads as a failure AND jams the button after one click.
internal static class CoopSabotageResult
{
	public const int NotEnoughIntel = 0;
	public const int BaseUnderAttack = 1;
	public const int BaseTimeOver = 2;
	public const int NoPermission = 3;
	public const int NoLongerInAlliance = 4;
	public const int NothingLeft = 5;
	public const int Success = 6;
}

internal static class CoopMissionCatalog
{
	private static readonly object _lock = new object();

	// Built-in operation table: the SEED for the MongoDB CoopMissionConfigs
	// collection (written the first time it is read) and the fallback when
	// MongoDB is unreachable. Afterwards the database rows are authoritative.
	//
	// Per-operation attackable tile counts = the tile count of the matching
	// "a<mission>" cluster on the client's combined operation map. The
	// client's CoopMapScreen enumerates areas 1..23 only (NUM_OPERATIONS =
	// 23), so the table holds 23 entries even though texts.csv carries 24
	// operation names. a5 (Pencilneck) has 3 tiles (proven by the crash the
	// old table caused) and a22 (Massive Attack) has 7 (counted on the
	// rendered operation); the live map's 2/3/4/5 ladder pins ops 1..16.
	// Over-counting CRASHES the client (each wire base resolves tile
	// "a<area+1>_<n>" and a miss dereferences null), under-counting only
	// leaves a decorative tile unrendered, so unverified tail operations
	// stay at the safe floor of 6.
	private static readonly int[] SeedBaseCounts =
	{
		2, 2, 2, 2,
		3, 3, 3, 3,
		4, 4, 4, 4,
		5, 5, 5, 5,
		6, 6, 6, 6, 6, 7, 6
	};

	// 5-player Task Force intel costs from the live operation table (the
	// 24th entry is unreachable: the client map has 23 clusters).
	private static readonly int[] SeedIntelCosts =
	{
		8, 11, 14, 18,
		23, 27, 32, 36,
		41, 47, 53, 60,
		68, 75, 84, 93,
		102, 114, 126, 138,
		153, 171, 186, 195
	};

	private static List<CoopMissionConfiguration> _configurations;

	private static int[] _baseCounts = Array.Empty<int>();

	private static int[] _intelCosts = Array.Empty<int>();

	private static List<Npcs> _coopNpcs;

	private static Dictionary<int, string> _levelJsonByNpcId;

	private static Dictionary<int, string> _baseLevelFileByNpcId;

	public static int MissionCount
	{
		get
		{
			lock (_lock)
			{
				EnsureLoaded();
				return _baseCounts.Length;
			}
		}
	}

	// Pure lookup on purpose: only read after MissionCount/EnsureLoaded, and
	// inside EnsureLoaded's own summary line while the fields are still null.
	public static int TotalTileCount => _baseCounts.Sum();

	public static List<CoopMissionConfiguration> GetConfigurations()
	{
		lock (_lock)
		{
			EnsureLoaded();
			return _configurations.Select((CoopMissionConfiguration c) => new CoopMissionConfiguration(c.MissionId, c.Difficulty, c.RequiredBuildingCount)).ToList();
		}
	}

	public static CoopMissionConfiguration GetConfiguration(int missionId)
	{
		lock (_lock)
		{
			EnsureLoaded();
			return _configurations.FirstOrDefault((CoopMissionConfiguration c) => c.MissionId == missionId);
		}
	}

	public static int GetIntelCost(int missionId)
	{
		lock (_lock)
		{
			EnsureLoaded();
			if (missionId < 1 || missionId > _intelCosts.Length)
			{
				return 0;
			}
			return _intelCosts[missionId - 1];
		}
	}

	// Intel price of the NEXT sabotage on this operation: 2 for the first,
	// +1 for every sabotage already performed during it (TID_POPUP_COOP_SABOTAGE:
	// "Consecutive sabotages during this operation will cost more Intel").
	// No globals.csv row drives this on the client - MessageManager+0x90, the
	// cost the button gate compares against intel, is fed solely by 24377 -
	// so the escalation is fully server-authoritative and lives here.
	public static int GetSabotageCost(CoopMissionState mission)
	{
		if (mission == null || mission.Bases == null || mission.Bases.Count == 0)
		{
			return SabotageBaseCost;
		}
		int sabotages = 0;
		foreach (CoopBase b in mission.Bases)
		{
			sabotages += Math.Max(0, b.SabotageCount);
		}
		return SabotageBaseCost + sabotages;
	}

	private const int SabotageBaseCost = 2;

	// Tile count of the operation's map cluster; 0 = unknown operation. The
	// 24166 encoder caps the wire base list with this and can be the FIRST
	// catalog caller on a fresh process (it precedes the 24353 config push on
	// login), so it triggers the lazy load; after the first load it stays a
	// plain array lookup.
	public static int GetBaseCount(int missionId)
	{
		lock (_lock)
		{
			EnsureLoaded();
			if (missionId < 1 || missionId > _baseCounts.Length)
			{
				return 0;
			}
			return _baseCounts[missionId - 1];
		}
	}

	public static List<CoopBase> CreateBases()
	{
		return CreateBases(1);
	}

	public static List<CoopBase> CreateBases(int missionId)
	{
		lock (_lock)
		{
			EnsureLoaded();
			List<CoopBase> bases = new List<CoopBase>();
			if (_coopNpcs == null || _coopNpcs.Count == 0 || missionId < 1 || missionId > _baseCounts.Length)
			{
				return bases;
			}
			int offset = 0;
			for (int i = 0; i < missionId - 1; i++)
			{
				offset += _baseCounts[i];
			}
			int count = _baseCounts[missionId - 1];
			for (int slot = 0; slot < count; slot++)
			{
				Npcs npc = _coopNpcs[(offset + slot) % _coopNpcs.Count];
				int defenses = Math.Max(1, npc.DefenseValue);
				bases.Add(new CoopBase
				{
					BaseId = slot + 1,
					TileIndex = slot + 1,
					NpcGlobalId = npc.Id,
					Name = string.IsNullOrEmpty(npc.TID) ? npc.Name : npc.TID,
					LevelJson = ReadLevelJson(npc.LevelFile),
					LevelFile = npc.LevelFile ?? "",
					State = 0,
					RemainingHpPercent = 100,
					SabotageCount = 0,
					Note = "",
					NoteEditorName = "",
					RemainingHp = defenses * 100,
					RemainingDefenses = defenses,
					AttackCount = 0
				});
			}
			return bases;
		}
	}

	public static int ResolveBaseIndex(List<CoopBase> bases, int baseIndex)
	{
		if (bases == null || bases.Count == 0)
		{
			return -1;
		}
		int byId = bases.FindIndex((CoopBase b) => b.BaseId == baseIndex);
		if (byId >= 0)
		{
			return byId;
		}
		int byTile = bases.FindIndex((CoopBase b) => b.TileIndex == baseIndex);
		if (byTile >= 0)
		{
			return byTile;
		}
		if (baseIndex >= 0 && baseIndex < bases.Count)
		{
			return baseIndex;
		}
		if (baseIndex > 0 && baseIndex - 1 < bases.Count)
		{
			return baseIndex - 1;
		}
		return -1;
	}

	public static string GetLevelJson(int baseId)
	{
		lock (_lock)
		{
			EnsureLoaded();
			if (_levelJsonByNpcId != null && _levelJsonByNpcId.TryGetValue(baseId, out string json))
			{
				return json;
			}
			return "";
		}
	}

	// Defense count of a coop npc row - the number CreateBases seeds
	// RemainingDefenses/RemainingHp from. The sabotage heal cheat uses it to
	// re-arm a drained base with the same counters a fresh operation would
	// carry. 0 = no such row (caller keeps a sane fallback).
	public static int GetDefenseValue(int npcGlobalId)
	{
		lock (_lock)
		{
			EnsureLoaded();
			Npcs npc = _coopNpcs?.FirstOrDefault((Npcs n) => n.Id == npcGlobalId);
			return npc != null ? Math.Max(1, npc.DefenseValue) : 0;
		}
	}

	public static string GetLevelJson(CoopBase coopBase)
	{
		if (coopBase == null)
		{
			return "";
		}
		if (!string.IsNullOrEmpty(coopBase.LevelJson))
		{
			return coopBase.LevelJson;
		}
		string byNpc = GetLevelJson(coopBase.NpcGlobalId);
		if (!string.IsNullOrEmpty(byNpc))
		{
			return byNpc;
		}
		return GetLevelJson(coopBase.BaseId);
	}

	// The island terrain asset (npcs.csv "BaseLevelFile") the coop base plays
	// on - what a replay must serve as base_level so the battle's coordinates
	// address real island tiles (see CoopReplayManager: LogicTileMap::getTile
	// nulls abort command playback).
	public static string GetBaseLevelFile(CoopBase coopBase)
	{
		if (coopBase == null)
		{
			return "";
		}
		lock (_lock)
		{
			EnsureLoaded();
			if (_baseLevelFileByNpcId != null
				&& (_baseLevelFileByNpcId.TryGetValue(coopBase.NpcGlobalId, out string byNpc) || _baseLevelFileByNpcId.TryGetValue(coopBase.BaseId, out byNpc))
				&& !string.IsNullOrEmpty(byNpc))
			{
				return byNpc;
			}
		}
		// Same-theme fallback for a base whose npc row is missing: the generate
		// json family (harbor_* / factory_*) names the terrain the same way the
		// catalog's own short-file fallback works.
		string levelFile = coopBase.LevelFile ?? "";
		return levelFile.IndexOf("factory", StringComparison.OrdinalIgnoreCase) >= 0
			? "layout/factory.level"
			: "layout/harbor.level";
	}

	// Builds the operation configuration list (and the base-count / intel-cost
	// tables behind GetBaseCount/GetIntelCost) from the MongoDB
	// CoopMissionConfigs collection, seeding it from the built-in table the
	// first time. Falls back to the built-in table when MongoDB is
	// unreachable so the server still boots and logins still work.
	private static void BuildConfigurationsInto(List<CoopMissionConfiguration> configs)
	{
		var rows = new List<(int MissionId, int Difficulty, int Required, int BaseCount, int IntelCost)>();
		bool fromMongo = false;
		try
		{
			List<BsonDocument> docs = MongoCoopMission.LoadAll();
			if (docs.Count == 0)
			{
				MongoCoopMission.InsertSeed(BuildSeedDocs());
				docs = MongoCoopMission.LoadAll();
				Logger.Write($"[Alliance] seeded {docs.Count} coop mission configs into MongoDB CoopMissionConfigs.");
			}
			foreach (BsonDocument doc in docs)
			{
				rows.Add((doc["MissionId"].ToInt32(), doc["Difficulty"].ToInt32(),
					doc["RequiredBuildingCount"].ToInt32(), doc["BaseCount"].ToInt32(),
					doc["IntelCost"].ToInt32()));
			}
			rows.Sort((x, y) => x.MissionId.CompareTo(y.MissionId));
			fromMongo = rows.Count > 0;
		}
		catch (Exception ex)
		{
			Logger.WriteError("[Alliance] CoopMissionConfigs unavailable, using built-in operation table: " + ex.Message);
		}
		if (!fromMongo)
		{
			for (int missionId = 1; missionId <= SeedBaseCounts.Length; missionId++)
			{
				rows.Add((missionId, Math.Min(4, (missionId - 1) / 4),
					Math.Max(1, SeedBaseCounts[missionId - 1] * 10),
					SeedBaseCounts[missionId - 1], SeedIntelCosts[missionId - 1]));
			}
		}
		foreach (var row in rows)
		{
			configs.Add(new CoopMissionConfiguration(row.MissionId, row.Difficulty, row.Required));
		}
		_baseCounts = rows.Select((r) => r.BaseCount).ToArray();
		_intelCosts = rows.Select((r) => r.IntelCost).ToArray();
	}

	private static List<BsonDocument> BuildSeedDocs()
	{
		var seed = new List<BsonDocument>();
		for (int missionId = 1; missionId <= SeedBaseCounts.Length; missionId++)
		{
			// 24353 config difficulty is a different field from the 24166
			// one: the operation-select screen attaches it to each button
			// as a plain UI value (libg reads config+4 separately from the
			// map area index), so it keeps the 0..4 tier ladder.
			int difficulty = Math.Min(4, (missionId - 1) / 4);
			seed.Add(new BsonDocument
			{
				{ "MissionId", missionId },
				{ "Difficulty", difficulty },
				{ "RequiredBuildingCount", Math.Max(1, SeedBaseCounts[missionId - 1] * 10) },
				{ "BaseCount", SeedBaseCounts[missionId - 1] },
				{ "IntelCost", SeedIntelCosts[missionId - 1] }
			});
		}
		return seed;
	}

	private static void EnsureLoaded()
	{
		if (_configurations != null && _coopNpcs != null)
		{
			return;
		}
		List<CoopMissionConfiguration> configs = new List<CoopMissionConfiguration>();
		List<Npcs> coopNpcs = new List<Npcs>();
		Dictionary<int, string> jsonById = new Dictionary<int, string>();
		Dictionary<int, string> baseLevelById = new Dictionary<int, string>();
		try
		{
			var table = CSVManager.Tables?.Get(17);
			if (table != null)
			{
				foreach (Data data in table.Datas)
				{
					if (data is not Npcs npc || !npc.IsCoop)
					{
						continue;
					}
					coopNpcs.Add(npc);
					jsonById[npc.Id] = ReadLevelJson(npc.LevelFile);
					baseLevelById[npc.Id] = npc.BaseLevelFile ?? "";
				}
			}
			// Operation table: MongoDB CoopMissionConfigs is authoritative —
			// seeded from the built-in table on first read, so edits land
			// between restarts without a rebuild.
			BuildConfigurationsInto(configs);
			// Name the bases whose layout file is absent so a short gamefiles
			// set is visible at startup instead of as blank tiles in-game.
			List<string> missing = new List<string>();
			foreach (Npcs npc in coopNpcs)
			{
				string levelFile = npc.LevelFile ?? "";
				if (levelFile.Length > 0 && !File.Exists(Path.Combine("Gamefiles", levelFile)))
				{
					missing.Add(Path.GetFileName(levelFile));
				}
			}
			string missingNote = missing.Count > 0
				? $"; {missing.Count} layout file(s) absent, same-theme fallbacks serve them: {string.Join(", ", missing)}"
				: "";
			Logger.Write($"[Alliance] coop catalog: {configs.Count} operations, {coopNpcs.Count} unique power bases, {TotalTileCount} map tiles{missingNote}");
		}
		catch (Exception ex)
		{
			Logger.WriteError("[Alliance] failed to build coop catalog: " + ex.Message);
		}
		_configurations = configs;
		_coopNpcs = coopNpcs;
		_levelJsonByNpcId = jsonById;
		_baseLevelFileByNpcId = baseLevelById;
	}

	private static string ReadLevelJson(string levelFile)
	{
		if (string.IsNullOrWhiteSpace(levelFile))
		{
			return "";
		}
		try
		{
			string path = Path.Combine("Gamefiles", levelFile);
			if (File.Exists(path))
			{
				return File.ReadAllText(path);
			}
			// The gamefiles set has no harbor_23..harbor_37, so the coop bases
			// of operations 15-20 used to reach the client with an EMPTY level
			// (invisible/unattackable tile on the operation map). Serve an
			// existing layout of the same theme instead; when the real file is
			// added later it wins automatically because the existence check
			// above runs first.
			string fallback = SameThemeFallback(levelFile);
			if (string.IsNullOrEmpty(fallback))
			{
				Logger.Write("[Alliance] coop base has no level file and no same-theme fallback: " + levelFile);
				return "";
			}
			Logger.WriteDebug("[Alliance] coop level file missing, serving same-theme fallback: " + levelFile + " -> " + fallback);
			return File.ReadAllText(fallback);
		}
		catch (Exception ex)
		{
			Logger.WriteDebug("[Alliance] failed to read coop level file " + levelFile + ": " + ex.Message);
			return "";
		}
	}

	// Deterministic stand-in for a missing coop layout: an existing
	// harbor_*.json / factory_*.json from the same folder, hashed from the
	// requested name so the same base always serves the same stand-in (stable
	// across restarts, like the rest of the catalog). Placeholder files
	// (*_empty, *_dummy) are never picked.
	private static string SameThemeFallback(string levelFile)
	{
		try
		{
			string dir = Path.Combine("Gamefiles", Path.GetDirectoryName(levelFile)?.Replace('\\', '/') ?? "");
			if (!Directory.Exists(dir))
			{
				return "";
			}
			List<string> candidates = Directory.GetFiles(dir, "*.json").OrderBy((string f) => f, StringComparer.Ordinal).ToList();
			string name = Path.GetFileName(levelFile);
			int cut = name.IndexOf('_');
			if (cut > 0)
			{
				string theme = name.Substring(0, cut + 1);
				candidates.RemoveAll((string f) =>
				{
					string candidate = Path.GetFileName(f);
					return !candidate.StartsWith(theme, StringComparison.Ordinal) ||
						candidate.EndsWith("empty.json", StringComparison.Ordinal) ||
						candidate.EndsWith("dummy.json", StringComparison.Ordinal);
				});
			}
			if (candidates.Count == 0)
			{
				return "";
			}
			int hash = 0;
			foreach (char c in name)
			{
				hash = hash * 31 + c;
			}
			return candidates[(int)((uint)hash % (uint)candidates.Count)];
		}
		catch (Exception ex)
		{
			Logger.WriteDebug("[Alliance] coop fallback lookup failed for " + levelFile + ": " + ex.Message);
			return "";
		}
	}
}
