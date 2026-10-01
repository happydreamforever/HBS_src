using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using UCS.Core;
using UCS.Files;
using UCS.Files.CSV_Logic;
using UCS.Helpers.List;

namespace UCS.Logic.Clan;

// Wire = libg CoopMissionConfiguration (3 int32, decode @0x3184e1). Field meaning proven
// in CoopMapScreen::createMission (@0x23a141): the 'intel' label shows [+0], the 'points'
// label shows [+4], and [+8] is the DIFFICULTY switched over 0..3 — any other value
// (including >=4) falls into the default case and renders TID_OPERATION_DIFFICULTY_5
// "Impossible" on the card.
public class CoopMissionConfiguration
{
	public int MissionId { get; set; }

	public int IntelCost { get; set; }

	public int VpsReward { get; set; }

	public int Difficulty { get; set; }

	public CoopMissionConfiguration()
	{
	}

	public CoopMissionConfiguration(int missionId, int intelCost, int vpsReward, int difficulty)
	{
		MissionId = missionId;
		IntelCost = intelCost;
		VpsReward = vpsReward;
		Difficulty = difficulty;
	}

	public byte[] Encode
	{
		get
		{
			List<byte> list = new List<byte>();
			list.AddInt(IntelCost);
			list.AddInt(VpsReward);
			list.AddInt(Difficulty);
			return list.ToArray();
		}
	}
}

public class CoopBase
{
	public int BaseId { get; set; }

	public int TileIndex { get; set; }

	public int NpcGlobalId { get; set; }

	public string Name { get; set; } = "";

	// The LIVE level: sabotage deletes buildings from this copy, so it MUST
	// persist (alliances.json) — with [JsonIgnore] every restart blanked it and
	// GetLevelJson fell back to the pristine harbor_N.json, healing all
	// removals while the hp ints happily persisted. ~17 KB per base.
	public string LevelJson { get; set; } = "";

	public string LevelFile { get; set; } = "";

	public int State { get; set; }

	public int RemainingHpPercent { get; set; }

	// Hit points the base starts the operation with (defenses * 100). CoopBase int4
	// (max-hp display) needs it; fallback to RemainingHp keeps pre-MaxHp saves intact.
	public int MaxHp { get; set; }

	public int SabotageCount { get; set; }

	public string Note { get; set; } = "";

	public string NoteEditorName { get; set; } = "";

	public int RemainingHp { get; set; }

	public int RemainingDefenses { get; set; }

	public int AttackCount { get; set; }

	// Max hp as it goes on the wire. Fallbacks keep pre-MaxHp saves decodable.
	[JsonIgnore]
	public int WireMaxHp
	{
		get
		{
			if (MaxHp > 0)
			{
				return MaxHp;
			}
			if (RemainingHp > 0)
			{
				return RemainingHp;
			}
			return Math.Max(1, RemainingDefenses) * 100;
		}
	}

	// Damage already dealt (the part of WireMaxHp that is gone). State == 2 means the
	// battle flow already declared the base destroyed, so clamp it to the full pool
	// even if RemainingHp never reached exactly 0.
	[JsonIgnore]
	public int WireDestroyedHp => State == 2 ? WireMaxHp : Math.Max(0, WireMaxHp - RemainingHp);

	public byte[] Encode
	{
		get
		{
			// Matches libg CoopBase::encode: 6 int32, attacker name string, optional
			// LogicLong, display name string, then CoopBaseNote (string, string, int32).
			// Int semantics proven in CoopMapScreen::update (@0x23b5f0-0x23bf60) and
			// CoopMapItem::update (@0x23995c):
			//   int1 = tile index — CoopState::getCoopBase (@0x284b50) finds the tapped
			//          base by comparing [+0] against the tile index;
			//   int2 = hp percent — decreasing values trigger the damage animation
			//          (@0x2399e4), 0 = destroyed;
			//   int3 = hp already destroyed, int4 = max hp. The map/banner code sums
			//          both over all bases and treats the PAIR AS EQUAL as "base fully
			//          destroyed" (banner picks TID_COOP_ALL_BASES_DESTROYED, the tile
			//          frame flips to the destroyed artwork). Sending remaining/max —
			//          equal on every fresh base — made the client declare the whole
			//          operation over the moment it started.
			//   int5 = attacks made against this base: CoopMapScreen::update computes
			//          24166int3 − Σ(int5) and keeps the LIVE banner only while ≥ 1,
			//          so with 24166 int3 = the task force's total attacks this delta
			//          is the attacks still unused — the banner flips to "operation
			//          over" the moment every attack is spent (1 attack/member), which
			//          also feeds the on-screen "Task Force attacks remaining".
			//   int6 = free counter.
			// Strings: the first string (+0x18) is the "under attack by" attacker name
			// (CoopBase::getUnderAttackBy @0x31d856 reads +0x18), the LogicLong (+0x1c)
			// the attacker id (getUnderAttackByID), the second string (+0x20) the display
			// name (getName @0x31d85e). We never mark a base under attack ourselves —
			// and the attacker name MUST go out as NULL (-1), not "": readString
			// (@0x39e9bc) returns NULL only for length -1, and openContextMenu
			// (@0x23c6d0) treats any non-null String in +0x18 as "someone is attacking
			// this base", which blocked every ATTACK with "Base is under attack!".
			List<byte> list = new List<byte>();
			list.AddInt(TileIndex);
			list.AddInt(RemainingHpPercent);
			list.AddInt(WireDestroyedHp);
			list.AddInt(WireMaxHp);
			list.AddInt(AttackCount);
			list.AddInt(AttackCount);
			list.AddString(null);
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
			LevelJson = LevelJson,
			LevelFile = LevelFile,
			State = State,
			RemainingHpPercent = RemainingHpPercent,
			MaxHp = MaxHp,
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
			// libg CoopBaseRealTime::encode/decode (@0x31d99c/0x31d9c6) = exactly 3 int32;
			// the old fourth int was never read by the client.
			List<byte> list = new List<byte>();
			list.AddInt(BaseId);
			list.AddInt(RemainingHp);
			list.AddInt(RemainingDefenses);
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

	// Players who have already spent their one attack on this operation.
	public List<long> AttackedPlayerIds = new List<long>();

	[JsonIgnore]
	public int RemainingSecs => Math.Max(0, EndTime - (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds());
}

internal static class CoopMissionCatalog
{
	private static readonly object _lock = new object();

	// Per-operation attackable tile counts. Groups follow the live map (2/3/4/5/6)
	// and the last four ops are 6 each so all 24 operations total 104 tiles.
	private static readonly int[] BaseCountByMission =
	{
		2, 2, 2, 2,
		3, 3, 3, 3,
		4, 4, 4, 4,
		5, 5, 5, 5,
		6, 6, 6, 6,
		6, 6, 6, 6
	};

	// 5-player Task Force intel costs from the live operation table.
	private static readonly int[] IntelCostByMission =
	{
		8, 11, 14, 18,
		23, 27, 32, 36,
		41, 47, 53, 60,
		68, 75, 84, 93,
		102, 114, 126, 138,
		153, 171, 186, 195
	};

	private static List<CoopMissionConfiguration> _configurations;

	private static List<Npcs> _coopNpcs;

	private static Dictionary<int, string> _levelJsonByNpcId;

	public static int MissionCount => BaseCountByMission.Length;

	public static int TotalTileCount
	{
		get
		{
			int total = 0;
			for (int i = 0; i < BaseCountByMission.Length; i++)
			{
				total += BaseCountByMission[i];
			}
			return total;
		}
	}

	public static List<CoopMissionConfiguration> GetConfigurations()
	{
		lock (_lock)
		{
			EnsureLoaded();
			return _configurations.Select((CoopMissionConfiguration c) => new CoopMissionConfiguration(c.MissionId, c.IntelCost, c.VpsReward, c.Difficulty)).ToList();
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
		if (missionId < 1 || missionId > IntelCostByMission.Length)
		{
			return 0;
		}
		return IntelCostByMission[missionId - 1];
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
			if (_coopNpcs == null || _coopNpcs.Count == 0 || missionId < 1 || missionId > BaseCountByMission.Length)
			{
				return bases;
			}
			int offset = 0;
			for (int i = 0; i < missionId - 1; i++)
			{
				offset += BaseCountByMission[i];
			}
			int count = BaseCountByMission[missionId - 1];
			for (int slot = 0; slot < count; slot++)
			{
				Npcs npc = _coopNpcs[(offset + slot) % _coopNpcs.Count];
				string levelJson = ReadLevelJson(npc.LevelFile);
				// The REAL sabotage pool from the level we are about to ship: how
				// many defensive buildings exist and their total hitpoints — the
				// values CoopBase int3/int4 ("/{maxHp}" label) display. The old
				// npc.DefenseValue * 100 fake said 1000 for a base that has 139
				// defenses in harbor_1.json.
				SabotageLogic.SummarizeDefenses(levelJson, out int defenses, out int maxHp);
				if (defenses < 1)
				{
					defenses = Math.Max(1, npc.DefenseValue);
				}
				if (maxHp < defenses)
				{
					maxHp = defenses * 100;
				}
				bases.Add(new CoopBase
				{
					BaseId = slot + 1,
					TileIndex = slot + 1,
					NpcGlobalId = npc.Id,
					Name = string.IsNullOrEmpty(npc.TID) ? npc.Name : npc.TID,
					LevelJson = levelJson,
					LevelFile = npc.LevelFile ?? "",
					State = 0,
					RemainingHpPercent = 100,
					MaxHp = maxHp,
					SabotageCount = 0,
					Note = "",
					NoteEditorName = "",
					RemainingHp = maxHp,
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

	private static void EnsureLoaded()
	{
		if (_configurations != null && _coopNpcs != null)
		{
			return;
		}
		List<CoopMissionConfiguration> configs = new List<CoopMissionConfiguration>();
		List<Npcs> coopNpcs = new List<Npcs>();
		Dictionary<int, string> jsonById = new Dictionary<int, string>();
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
				}
			}
			for (int missionId = 1; missionId <= BaseCountByMission.Length; missionId++)
			{
				// The client renders the difficulty label only for 0..3 (too easy / easy /
				// normal / hard); >=4 hits the switch default = "Impossible".
				int difficulty = Math.Min(3, (missionId - 1) / 6);
				int intelCost = IntelCostByMission[missionId - 1];
				int vpsReward = 40 + missionId * 20;
				configs.Add(new CoopMissionConfiguration(missionId, intelCost, vpsReward, difficulty));
			}
			Logger.Write($"[Alliance] coop catalog: {configs.Count} operations, {coopNpcs.Count} unique power bases, {TotalTileCount} map tiles");
		}
		catch (Exception ex)
		{
			Logger.WriteError("[Alliance] failed to build coop catalog: " + ex.Message);
		}
		_configurations = configs;
		_coopNpcs = coopNpcs;
		_levelJsonByNpcId = jsonById;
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
			return File.Exists(path) ? File.ReadAllText(path) : "";
		}
		catch (Exception ex)
		{
			Logger.WriteDebug("[Alliance] failed to read coop level file " + levelFile + ": " + ex.Message);
			return "";
		}
	}
}
