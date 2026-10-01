using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Core.Network;
using UCS.Helpers.List;
using UCS.Packets;

namespace UCS.Logic.Clan;

public class AllianceMember
{
	public long AvatarId;
	public string Name = "";
	public int Role = 1;   // 1 MEMBER, 2 LEADER, 3 OFFICER, 4 COLEADER
	public int Score;
	public int Level;

	// AllianceMemberEntry+0x44 (coopAttackStatus). Filled before 24301 encode.
	[JsonIgnore]
	public int CoopAttackStatus;
}

public class Alliance
{
	public long AllianceId;
	public string AllianceName = "";
	public string AllianceCode = "";
	public string AllianceDescription = "";
	public int AllianceType;        // 0 = open (anyone can join)
	public int AllianceBadge;
	public int RequiredScore;
	public bool ChatFilterOn;
	public int Score;
	public int MaxMembers = 50;

	// Task Force intel pool — the number 24352 IntelMessage shows top-right and
	// the one the client's sabotage gate compares against the cost cached at
	// MessageManager+0x90 (HUDButton case 0x13 @0x24af98: intel >= cost).
	// Sabotage spends from here; operations cost intel on start too, once
	// StartCoopMission charges it. 250 keeps every pre-existing save at the
	// value Authentication used to hardcode.
	public int Intel = 250;
	public List<AllianceMember> Members = new List<AllianceMember>();
	public List<long> PendingRequests = new List<long>();
	public CoopMissionState CoopMission { get; set; } = new CoopMissionState();

	[JsonIgnore]
	public int NumberOfMembers => Members.Count;

	public AllianceMember GetMember(long avatarId) => Members.FirstOrDefault((AllianceMember m) => m.AvatarId == avatarId);

	public AllianceMember Leader => Members.FirstOrDefault((AllianceMember m) => m.Role == 2) ?? Members.FirstOrDefault();

	// 1 = attacks left, 0 = already attacked this operation (AllianceMemberEntry+0x44).
	public void RefreshCoopAttackStatus()
	{
		foreach (AllianceMember m in Members)
		{
			m.CoopAttackStatus = AllianceManager.GetRemainingCoopAttacks(AllianceId, m.AvatarId);
		}
	}

	// Refresh Level and Score for all members from in-memory player data.
	// Call before encoding to ensure fresh stats.
	public void RefreshMemberStats()
	{
		foreach (AllianceMember m in Members.ToList())
		{
			bool refreshed = false;
			if (ResourcesManager.m_vInMemoryLevels.TryGetValue(m.AvatarId, out Level lvl))
			{
				m.Name = lvl.Avatar.AvatarName ?? m.Name;
				m.Level = lvl.Avatar.AvatarLevel < 1 ? 1 : lvl.Avatar.AvatarLevel;
				m.Score = lvl.Avatar.m_vScore;
				refreshed = true;
			}
			else
			{
				refreshed = TryHydrateFromSave(m);
			}

			if (!refreshed)
			{
				m.Name = m.Name ?? "";
				if (m.Level < 1)
				{
					m.Level = 1;
				}
			}
		}
	}

	private static bool TryHydrateFromSave(AllianceMember member)
	{
		try
		{
			string savePath = Path.Combine("Saves", "pp", $"{member.AvatarId}.json");
			if (!File.Exists(savePath))
			{
				string exeSavePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Saves", "pp", $"{member.AvatarId}.json");
				if (File.Exists(exeSavePath))
				{
					savePath = exeSavePath;
				}
			}
			if (!File.Exists(savePath))
			{
				return false;
			}

			var jObject = JObject.Parse(File.ReadAllText(savePath));
			if (string.IsNullOrWhiteSpace(member.Name))
			{
				string name = jObject.Value<string>("PlayerName") ?? jObject.Value<string>("avatar_name");
				if (!string.IsNullOrWhiteSpace(name))
				{
					member.Name = name;
				}
			}

			int? level = jObject.Value<int?>("Level") ?? jObject.Value<int?>("avatar_level");
			if (level.HasValue && level.Value > 0)
			{
				member.Level = level.Value;
			}

			int? score = jObject.Value<int?>("VictoryPoint") ?? jObject.Value<int?>("avatar_trophies");
			if (score.HasValue)
			{
				member.Score = score.Value;
			}

			return true;
		}
		catch (Exception ex)
		{
			Logger.Write($"[Alliance] Failed to hydrate member {member.AvatarId} from Saves/pp: {ex.Message}");
			return false;
		}
	}
}

// In-memory registry with simple JSON persistence (Config/alliances.json) so Task
// Forces survive server restarts. Authoritative store for all alliance ops.
public static class AllianceManager
{
	private static readonly string StorePath;

	static AllianceManager()
	{
		string exeDirPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Config", "alliances.json");
		string cwdPath = Path.Combine(Directory.GetCurrentDirectory(), "Config", "alliances.json");
		StorePath = File.Exists(exeDirPath) ? exeDirPath : cwdPath;
		Logger.Write($"[Alliance] resolved store path: {StorePath}");
	}

	private static readonly object _lock = new object();
	private static Dictionary<long, Alliance> _alliances;
	private static long _seed = 1L;

	private static void EnsureLoaded()
	{
		if (_alliances != null)
		{
			return;
		}
		_alliances = new Dictionary<long, Alliance>();
		try
		{
			if (File.Exists(StorePath))
			{
				List<Alliance> list = JsonConvert.DeserializeObject<List<Alliance>>(File.ReadAllText(StorePath));
				if (list != null)
				{
					foreach (Alliance a in list)
					{
						_alliances[a.AllianceId] = a;
						if (a.AllianceId >= _seed)
						{
							_seed = a.AllianceId + 1;
						}
					}
				}
			}
		}
		catch (Exception ex)
		{
			Logger.Write($"[Alliance] failed to load '{StorePath}': {ex}");
		}
	}

	private static void Save()
	{
		try
		{
			string directory = Path.GetDirectoryName(StorePath);
			if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
			{
				Directory.CreateDirectory(directory);
			}
			File.WriteAllText(StorePath, JsonConvert.SerializeObject(_alliances.Values.ToList(), Formatting.Indented));
		}
		catch (Exception ex)
		{
			Logger.Write($"[Alliance] failed to save '{StorePath}': {ex}");
		}
	}

	public static Alliance Create(string name, string description, int type, int badge, int requiredScore, bool chatFilterOn, AllianceMember founder)
	{
		lock (_lock)
		{
			EnsureLoaded();
			Alliance a = new Alliance
			{
				AllianceId = _seed++,
				AllianceName = name ?? "",
				AllianceCode = name ?? "",
				AllianceDescription = description ?? "",
				AllianceType = type,
				AllianceBadge = badge,
				RequiredScore = requiredScore,
				ChatFilterOn = chatFilterOn
			};
			founder.Role = 2; // LEADER
			a.Members.Add(founder);
			_alliances[a.AllianceId] = a;
			Save();
			return a;
		}
	}

	public static Alliance Get(long id)
	{
		lock (_lock)
		{
			EnsureLoaded();
			return _alliances.TryGetValue(id, out Alliance a) ? a : null;
		}
	}

	public static List<Alliance> All()
	{
		lock (_lock)
		{
			EnsureLoaded();
			return _alliances.Values.ToList();
		}
	}

	// The alliance the avatar currently belongs to per the authoritative roster, or
	// null. Used to restore membership on login: the avatar save can go stale (kicked,
	// promoted, or disbanded while offline) and historically didn't persist AllianceId.
	public static Alliance FindByMember(long avatarId)
	{
		lock (_lock)
		{
			EnsureLoaded();
			return _alliances.Values.FirstOrDefault((Alliance a) => a.GetMember(avatarId) != null);
		}
	}

	public static List<Alliance> Search(string nameFilter)
	{
		lock (_lock)
		{
			EnsureLoaded();
			if (string.IsNullOrEmpty(nameFilter))
			{
				return _alliances.Values.ToList();
			}
			return _alliances.Values.Where((Alliance a) => a.AllianceName != null && a.AllianceName.ToLower().Contains(nameFilter.ToLower())).ToList();
		}
	}

	public static void Join(Alliance a, AllianceMember m)
	{
		lock (_lock)
		{
			EnsureLoaded();
			if (a.GetMember(m.AvatarId) == null)
			{
				m.Role = 1; // MEMBER
				a.Members.Add(m);
				Save();
			}
		}
	}

	// Removes a member; if the alliance becomes empty it is disbanded; if the leader
	// left, the next member is promoted. Returns true if removed.
	public static bool RemoveMember(Alliance a, long avatarId)
	{
		lock (_lock)
		{
			EnsureLoaded();
			AllianceMember m = a.GetMember(avatarId);
			if (m == null)
			{
				return false;
			}
			bool wasLeader = m.Role == 2;
			a.Members.Remove(m);
			if (a.Members.Count == 0)
			{
				_alliances.Remove(a.AllianceId);
			}
			else if (wasLeader)
			{
				a.Members[0].Role = 2;
			}
			Save();
			return true;
		}
	}

	public static void SetRole(Alliance a, long avatarId, int role)
	{
		lock (_lock)
		{
			EnsureLoaded();
			AllianceMember m = a.GetMember(avatarId);
			if (m != null)
			{
				m.Role = role;
				Save();
			}
		}
	}

	public static void AddRequest(Alliance a, long avatarId)
	{
		lock (_lock)
		{
			EnsureLoaded();
			if (a.GetMember(avatarId) == null && !a.PendingRequests.Contains(avatarId))
			{
				a.PendingRequests.Add(avatarId);
				Save();
			}
		}
	}

	// Returns true if avatarId had a pending request (now removed). Caller adds the member.
	public static bool TakeRequest(Alliance a, long avatarId)
	{
		lock (_lock)
		{
			EnsureLoaded();
			bool had = a.PendingRequests.Remove(avatarId);
			if (had)
			{
				Save();
			}
			return had;
		}
	}

	public static void UpdateSettings(Alliance a, string description, int badge, int type, int requiredScore, bool chatFilterOn)
	{
		lock (_lock)
		{
			EnsureLoaded();
			a.AllianceDescription = description ?? "";
			a.AllianceBadge = badge;
			a.AllianceType = type;
			a.RequiredScore = requiredScore;
			a.ChatFilterOn = chatFilterOn;
			Save();
		}
	}

	public static List<CoopMissionConfiguration> GetCoopMissionConfigurations()
	{
		return CoopMissionCatalog.GetConfigurations();
	}

	public static void PrepareCoopMissionForWire(long allianceId)
	{
		lock (_lock)
		{
			EnsureLoaded();
			if (_alliances == null || !_alliances.TryGetValue(allianceId, out Alliance alliance))
			{
				return;
			}
			SanitizeCoopBaseStates(alliance.CoopMission);
			RefreshCoopMissionAggregateState(alliance.CoopMission);
			TryExpireCoopMission(alliance, save: true);
			// Belt-and-suspenders: never leave a completed shell on the wire.
			if (alliance.CoopMission != null && alliance.CoopMission.State == 2)
			{
				Logger.Write($"[Alliance] force-clearing completed coop mission alliance={alliance.AllianceId} mission={alliance.CoopMission.MissionId}");
				ResetCoopMissionToIdle(alliance.CoopMission);
				Save();
			}
			EnsureCoopAttackQuotaFresh(alliance, save: true);
		}
	}

	// Clear only GENUINELY finished operations on login (aggregated State 2, summary
	// already reported, or every base destroyed). A freshly started operation is a
	// legal zero-progress state: with the relative remaining-seconds 24166 wire the
	// client now counts it down properly, so wiping it here just deleted a live
	// operation the player had paid intel to start (kkk's mission 8 disappeared
	// this way). /coop <uid> reset remains the manual escape hatch.
	public static void ResetStuckCoopMissionOnLogin(long allianceId)
	{
		lock (_lock)
		{
			EnsureLoaded();
			if (_alliances == null || !_alliances.TryGetValue(allianceId, out Alliance alliance))
			{
				return;
			}
			CoopMissionState mission = alliance.CoopMission;
			if (mission == null || mission.MissionId < 0)
			{
				return;
			}
			RefreshCoopMissionAggregateState(mission);
			bool allDestroyed = mission.Bases != null && mission.Bases.Count > 0
				&& mission.Bases.TrueForAll((CoopBase b) => b != null && b.State == 2);
			if (mission.State == 2 || mission.SummaryReported || allDestroyed)
			{
				Logger.Write($"[Alliance] login reset coop mission alliance={allianceId} mission={mission.MissionId} state={mission.State} summary={mission.SummaryReported} allDestroyed={allDestroyed}");
				ResetCoopMissionToIdle(mission);
				Save();
			}
		}
	}

	internal static void ResetCoopMissionToIdle(CoopMissionState mission)
	{
		if (mission == null)
		{
			return;
		}
		mission.MissionId = -1;
		mission.State = 0;
		mission.StartTime = 0;
		mission.EndTime = 0;
		mission.Bases = new List<CoopBase>();
		mission.AttackedPlayerIds = new List<long>();
		mission.SummaryReported = false;
	}

	internal static void SanitizeCoopBaseStates(CoopMissionState mission)
	{
		if (mission?.Bases == null)
		{
			return;
		}
		foreach (CoopBase baseState in mission.Bases)
		{
			if (baseState == null)
			{
				continue;
			}
			if (baseState.State == 2 && baseState.RemainingHpPercent > 0 && baseState.RemainingHp > 0)
			{
				baseState.State = 0;
			}
		}
	}

	internal static void RefreshCoopMissionAggregateState(CoopMissionState mission)
	{
		if (mission == null || mission.MissionId < 0 || mission.Bases == null || mission.Bases.Count == 0)
		{
			return;
		}
		bool allDestroyed = mission.Bases.TrueForAll((CoopBase b) => b != null && b.State == 2);
		if (allDestroyed)
		{
			mission.State = 2;
			return;
		}
		if (mission.State == 2)
		{
			mission.State = 1;
		}
	}

	// The attack quota is consumed when the raid is LAUNCHED; if the operation
	// then shows no progress at all (nobody damaged anything), refund the
	// marked players so a stray scout cannot lock them out for 24 h.
	internal static void EnsureCoopAttackQuotaFresh(Alliance alliance, bool save)
	{
		CoopMissionState mission = alliance?.CoopMission;
		if (mission == null || mission.MissionId < 0 || mission.State < 1)
		{
			return;
		}
		if (mission.Bases == null || mission.Bases.Count == 0)
		{
			return;
		}
		bool anyProgress = false;
		foreach (CoopBase baseState in mission.Bases)
		{
			if (baseState == null)
			{
				continue;
			}
			if (baseState.AttackCount > 0 || baseState.State != 0 || baseState.RemainingHpPercent < 100)
			{
				anyProgress = true;
				break;
			}
		}
		if (!anyProgress && mission.AttackedPlayerIds != null && mission.AttackedPlayerIds.Count > 0)
		{
			mission.AttackedPlayerIds.Clear();
			if (save)
			{
				Save();
			}
		}
	}

	internal static bool TryExpireCoopMission(Alliance alliance, bool save)
	{
		CoopMissionState mission = alliance?.CoopMission;
		if (mission == null || mission.MissionId < 0 || mission.State < 1)
		{
			return false;
		}
		int now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
		if (mission.EndTime > now)
		{
			return false;
		}
		mission.MissionId = -1;
		mission.State = 0;
		mission.StartTime = 0;
		mission.EndTime = 0;
		mission.Bases = new List<CoopBase>();
		mission.AttackedPlayerIds = new List<long>();
		if (save)
		{
			Save();
		}
		return true;
	}

	public static bool TryStartCoopMission(long allianceId, int missionId, out Alliance alliance, out string failureReason)
	{
		lock (_lock)
		{
			EnsureLoaded();
			alliance = null;
			failureReason = null;
			if (_alliances == null || !_alliances.TryGetValue(allianceId, out alliance))
			{
				failureReason = "alliance_not_found";
				return false;
			}
			TryExpireCoopMission(alliance, save: true);
			CoopMissionConfiguration config = CoopMissionCatalog.GetConfiguration(missionId);
			if (config == null)
			{
				failureReason = "mission_not_found";
				return false;
			}
			int now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
			if (alliance.CoopMission != null && alliance.CoopMission.State == 1 && alliance.CoopMission.EndTime > now)
			{
				failureReason = "mission_active";
				return false;
			}
			alliance.CoopMission ??= new CoopMissionState();
			alliance.CoopMission.MissionId = config.MissionId;
			alliance.CoopMission.StartTime = now;
			alliance.CoopMission.State = 1;
			alliance.CoopMission.EndTime = now + 86400;
			alliance.CoopMission.Difficulty = config.Difficulty;
			alliance.CoopMission.IntelCost = CoopMissionCatalog.GetIntelCost(config.MissionId);
			alliance.CoopMission.StartedMissions = 1;
			alliance.CoopMission.LastStartedMissionId = config.MissionId;
			alliance.CoopMission.MostStartedMissionId = config.MissionId;
			alliance.CoopMission.TotalAmountOfStartedMissions++;
			alliance.CoopMission.SummaryReported = false;
			alliance.CoopMission.AttackedPlayerIds = new List<long>();
			alliance.CoopMission.Bases = CoopMissionCatalog.CreateBases(config.MissionId);
			Save();
			return true;
		}
	}

	public static int GetRemainingCoopAttacks(long allianceId, long playerId)
	{
		lock (_lock)
		{
			EnsureLoaded();
			if (_alliances == null || !_alliances.TryGetValue(allianceId, out Alliance alliance))
			{
				return 0;
			}
			CoopMissionState mission = alliance.CoopMission;
			if (mission == null || mission.MissionId < 0 || mission.State < 1)
			{
				return 0;
			}
			int now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
			if (mission.EndTime > 0 && mission.EndTime <= now)
			{
				return 0;
			}
			if (mission.AttackedPlayerIds != null && mission.AttackedPlayerIds.Contains(playerId))
			{
				return 0;
			}
			return 1;
		}
	}

	public static bool TryMarkCoopAttackUsed(long allianceId, long playerId, out Alliance alliance)
	{
		lock (_lock)
		{
			EnsureLoaded();
			alliance = null;
			if (_alliances == null || !_alliances.TryGetValue(allianceId, out alliance))
			{
				return false;
			}
			alliance.CoopMission ??= new CoopMissionState();
			alliance.CoopMission.AttackedPlayerIds ??= new List<long>();
			if (!alliance.CoopMission.AttackedPlayerIds.Contains(playerId))
			{
				alliance.CoopMission.AttackedPlayerIds.Add(playerId);
				Save();
			}
			return true;
		}
	}

	internal static void SendCoopOwnAttacks(Device device)
	{
		if (device?.Player?.Avatar == null)
		{
			return;
		}
		long allianceId = device.Player.Avatar.AllianceId;
		long playerId = device.Player.Avatar.UserID;
		int remaining = GetRemainingCoopAttacks(allianceId, playerId);
		new UCS.Packets.Messages.Server.CoopOwnAttacksMessage(device)
		{
			RemainingAttacks = remaining
		}.Send();
	}

	public static bool TryGetCoopBase(long allianceId, int baseIndex, out Alliance alliance, out CoopBase coopBase)
	{
		lock (_lock)
		{
			EnsureLoaded();
			alliance = null;
			coopBase = null;
			if (_alliances == null || !_alliances.TryGetValue(allianceId, out alliance))
			{
				return false;
			}
			if (alliance.CoopMission == null || alliance.CoopMission.Bases == null || alliance.CoopMission.Bases.Count == 0)
			{
				return false;
			}
			int resolved = CoopMissionCatalog.ResolveBaseIndex(alliance.CoopMission.Bases, baseIndex);
			if (resolved < 0 || resolved >= alliance.CoopMission.Bases.Count)
			{
				return false;
			}
			coopBase = alliance.CoopMission.Bases[resolved];
			if (coopBase != null && string.IsNullOrEmpty(coopBase.LevelJson))
			{
				coopBase.LevelJson = CoopMissionCatalog.GetLevelJson(coopBase);
			}
			return coopBase != null;
		}
	}

	public static bool TryUpdateCoopBaseNote(long allianceId, int baseIndex, string note, string editorName, out Alliance alliance, out CoopBase coopBase)
	{
		lock (_lock)
		{
			if (!TryGetCoopBase(allianceId, baseIndex, out alliance, out coopBase))
			{
				return false;
			}
			coopBase.Note = note ?? "";
			coopBase.NoteEditorName = editorName ?? "";
			if (coopBase.State < 0)
			{
				coopBase.State = 0;
			}
			Save();
			return true;
		}
	}

	public static bool TryRegisterCoopAttack(long allianceId, int baseIndex, out Alliance alliance, out CoopBase coopBase)
	{
		lock (_lock)
		{
			if (!TryGetCoopBase(allianceId, baseIndex, out alliance, out coopBase))
			{
				return false;
			}
			coopBase.AttackCount++;
			coopBase.State = 1;
			coopBase.RemainingDefenses = Math.Max(0, coopBase.RemainingDefenses - 1);
			coopBase.RemainingHpPercent = Math.Max(0, coopBase.RemainingHpPercent - 10);
			// Keep the hp pool in step with the percent (the pool is now the real
			// sum of the defenses' hitpoints — see SabotageLogic).
			coopBase.RemainingHp = Math.Max(0, coopBase.WireMaxHp * coopBase.RemainingHpPercent / 100);
			if (coopBase.RemainingHpPercent == 0 || coopBase.RemainingHp == 0)
			{
				coopBase.State = 2;
			}
			alliance.CoopMission.StartedMissions = Math.Max(alliance.CoopMission.StartedMissions, 1);
			alliance.CoopMission.State = coopBase.State == 2 ? 2 : 1;
			Save();
			return true;
		}
	}

	// The real sabotage: charge intel, mirror the client's random pick, delete the
	// picked building from the stored level. The seed must be the SAME one the
	// caller puts on the 24111 SabotageCommand wire — the client re-runs the pick
	// in its running level (LogicSabotageCommand::makeSabotage @0x3001d1), and any
	// disagreement would remove a different building server-side than the one the
	// player watches blow up.
	public static int TryExecuteCoopSabotage(long allianceId, int baseIndex, int seed, out Alliance alliance, out CoopBase coopBase, out SabotagePick pick, out int cost)
	{
		lock (_lock)
		{
			alliance = null;
			coopBase = null;
			pick = null;
			cost = 0;
			if (!TryGetCoopBase(allianceId, baseIndex, out alliance, out coopBase))
			{
				return SabotageLogic.ResultNoMission;
			}
			CoopMissionState mission = alliance.CoopMission;
			if (mission == null || mission.MissionId < 0 || mission.Bases == null || mission.Bases.Count == 0)
			{
				return SabotageLogic.ResultNoMission;
			}
			if (coopBase.State == 2)
			{
				return SabotageLogic.ResultNothingLeft;
			}
			cost = SabotageLogic.GetSabotageCost(mission);
			if (alliance.Intel < cost)
			{
				return SabotageLogic.ResultNotEnoughIntel;
			}
			pick = SabotageLogic.PickBuilding(coopBase, seed);
			if (pick == null)
			{
				return SabotageLogic.ResultNothingLeft;
			}
			alliance.Intel -= cost;
			coopBase.SabotageCount++;
			coopBase.State = 1;
			SabotageLogic.RemovePicked(coopBase, pick);
			mission.StartedMissions = Math.Max(mission.StartedMissions, 1);
			mission.State = coopBase.State == 2 ? 2 : 1;
			Save();
			Logger.Write($"[Alliance] Sabotage executed alliance={allianceId} base={coopBase.TileIndex} building={pick.BuildingName}({pick.DataId}) idx={pick.Index} seed={seed} cost={cost} intelLeft={alliance.Intel} defensesLeft={coopBase.RemainingDefenses}");
			return SabotageLogic.ResultOk;
		}
	}

	public static bool TryMarkCoopSummaryReported(long allianceId, out Alliance alliance)
	{
		lock (_lock)
		{
			EnsureLoaded();
			alliance = null;
			if (_alliances == null || !_alliances.TryGetValue(allianceId, out alliance))
			{
				return false;
			}
			alliance.CoopMission ??= new CoopMissionState();
			if (alliance.CoopMission.SummaryReported)
			{
				return false;
			}
			alliance.CoopMission.SummaryReported = true;
			Save();
			return true;
		}
	}

	// Console entry point, wired to ParserThread's "/coop" case:
	//   /coop <userId> status   - dump the member's alliance + live operation
	//   /coop <userId> reset    - clear the operation to idle NOW (the manual
	//                             equivalent of waiting out the 24 h window),
	//                             so operation cards/START come back on relogin.
	internal static void HandleCoopConsole(string[] args)
	{
		// ParserThread splits on single spaces (empty entries for doubles);
		// normalize before parsing.
		string[] parts = string.Join(" ", args ?? new string[0]).Split(new char[]
		{
			' '
		}, StringSplitOptions.RemoveEmptyEntries);
		const string usage = "usage: /coop <userId> status | /coop <userId> reset";
		if (parts.Length < 2 || !long.TryParse(parts[1], out long userId))
		{
			Logger.Say(usage);
			return;
		}
		lock (_lock)
		{
			EnsureLoaded();
			Alliance alliance = _alliances?.Values.FirstOrDefault((Alliance a) => a.GetMember(userId) != null);
			if (alliance == null)
			{
				Logger.Say($"[Coop][console] player {userId} is not in any alliance");
				return;
			}
			CoopMissionState mission = alliance.CoopMission;
			if (parts.Length >= 3 && parts[2].Equals("reset", StringComparison.OrdinalIgnoreCase))
			{
				Logger.Say($"[Coop][console] reset alliance={alliance.AllianceId} '{alliance.AllianceName}' mission {mission?.MissionId ?? -1} state={mission?.State ?? 0} -> idle");
				if (mission != null)
				{
					ResetCoopMissionToIdle(mission);
				}
				Save();
				return;
			}
			int now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
			int remaining = mission != null && mission.MissionId >= 0 && mission.EndTime > now ? mission.EndTime - now : 0;
			string attackedBy = mission?.AttackedPlayerIds == null ? "-" : string.Join(",", mission.AttackedPlayerIds);
			Logger.Say($"[Coop][console] alliance={alliance.AllianceId} '{alliance.AllianceName}' mission={mission?.MissionId ?? -1} state={mission?.State ?? 0} endTime={mission?.EndTime ?? 0} remaining={remaining}s player={userId} attacksLeft={GetRemainingCoopAttacks(alliance.AllianceId, userId)} attackedBy=[{attackedBy}]");
			if (mission?.Bases != null)
			{
				for (int i = 0; i < mission.Bases.Count; i++)
				{
					CoopBase b = mission.Bases[i];
					Logger.Say($"[Coop][console]   base[{i}] id={b?.BaseId} state={b?.State} hp%={b?.RemainingHpPercent} atk={b?.AttackCount} sab={b?.SabotageCount} file={b?.LevelFile}");
				}
			}
		}
	}
}
