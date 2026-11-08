using UCS.Core.Distribution.Native;
using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Database;
using UCS.Helpers.List;

namespace UCS.Logic.Clan;

public class AllianceMember
{
	public long AvatarId;
	public string Name = "";
	public int Role = 1;   // 1 MEMBER, 2 LEADER, 3 OFFICER, 4 COLEADER
	public int Score;
	public int Level;
	public int CollectedIntel;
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
	public int Intel;
	public int IntelCapacity = 1000; // configurable; preserves this server's existing capacity
	public List<AllianceMember> Members = new List<AllianceMember>();
	public List<long> PendingRequests = new List<long>();
	public CoopMissionState CoopMission { get; set; } = new CoopMissionState();

	[JsonIgnore]
	public int NumberOfMembers => Members.Count;

	public AllianceMember GetMember(long avatarId) => Members.FirstOrDefault((AllianceMember m) => m.AvatarId == avatarId);

	public AllianceMember Leader => Members.FirstOrDefault((AllianceMember m) => m.Role == 2) ?? Members.FirstOrDefault();

	// Refresh Level and Score for all members from in-memory player data.
	// Call before encoding to ensure fresh stats.
	public void RefreshMemberStats()
	{
		foreach (AllianceMember m in Members.ToList())
		{
			bool refreshed = false;
            bool ownMemory = true;
#if HBS_NATIVE
            ownMemory = NativeFrameContext.Current != null && NativeFrameContext.Current.PlayerId == m.AvatarId;
#endif
			if (ownMemory && ResourcesManager.m_vInMemoryLevels.TryGetValue(m.AvatarId, out Level lvl))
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
		string savePath = $"Saves/pp/{member.AvatarId}.json";
		if (!GameStateStore.TryReadAllText(savePath, out string json))
		{
			return false;
		}
		try
		{
			var jObject = JObject.Parse(json);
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
		catch (JsonException ex)
		{
			Logger.Write($"[Alliance] Invalid MongoDB avatar data for member {member.AvatarId}: {ex.Message}");
			return false;
		}
	}
}

// In-memory registry over the MongoDB Clans collection (one document per task force,
// via MongoClan) so Task Forces survive server restarts. Authoritative store for all
// alliance ops. A legacy GameState blob (Config/alliances.json) is imported once, then
// never touched again.
public static class AllianceManager
{
	private const string StorePath = "Config/alliances.json";

	private static readonly object _lock = new object();
	private static Dictionary<long, Alliance> _alliances;
	private static long _seed = 1L;

	private static void EnsureLoaded()
	{
		if (_alliances != null)
		{
			return;
		}
		var loaded = new Dictionary<long, Alliance>();
		long seed = 1;

		// Primary store: one Clans document per task force. A single unparseable
		// document is skipped, not fatal — this runs on every login.
		foreach (string data in MongoClan.LoadAllData())
		{
			Alliance a;
			try
			{
				a = JsonConvert.DeserializeObject<Alliance>(data);
			}
			catch (JsonException ex)
			{
				Logger.WriteError($"[Alliance] skipping unparseable Clans document: {ex.Message}");
				continue;
			}
			if (a == null || a.AllianceId <= 0)
			{
				continue;
			}
			loaded[a.AllianceId] = a;
			if (a.AllianceId >= seed)
			{
				seed = a.AllianceId + 1;
			}
		}

		// One-time import from the legacy GameState blob, if a pre-Clans server left one.
		if (loaded.Count == 0 && GameStateStore.TryReadAllText(StorePath, out string legacyJson)
			&& !string.IsNullOrWhiteSpace(legacyJson))
		{
			List<Alliance> legacy = JsonConvert.DeserializeObject<List<Alliance>>(legacyJson);
			if (legacy == null)
			{
				throw new JsonSerializationException("Alliance state must contain an array.");
			}
			foreach (Alliance a in legacy)
			{
				if (a == null || a.AllianceId <= 0)
				{
					continue;
				}
				loaded[a.AllianceId] = a;
				if (a.AllianceId >= seed)
				{
					seed = a.AllianceId + 1;
				}
			}
			foreach (Alliance a in loaded.Values)
			{
				Persist(a);
			}
			Logger.Write($"[Alliance] imported {loaded.Count} task force(s) from the legacy blob into MongoDB Clans.");
		}

		_seed = seed;
		_alliances = loaded;
	}

	private static void Persist(Alliance a)
	{
		MongoClan.SaveClan(a.AllianceId, JsonConvert.SerializeObject(a));
	}

	// Persists one mutated alliance; on failure the cache is dropped so the next
	// load re-reads the last acknowledged MongoDB state.
	private static void Save(Alliance alliance)
	{
		try
		{
			Persist(alliance);
		}
		catch
		{
			_alliances = null; // Reload acknowledged state after an unsuccessful mutation.
			throw;
		}
	}

#if HBS_NATIVE
    internal static bool SetNativeCoopAttacker(long allianceId, int baseIndex, string attackerName, string marker, string expectedMarker = null)
    {
        lock (_lock)
        {
            EnsureLoaded();
            if (!_alliances.TryGetValue(allianceId, out Alliance alliance) || alliance.CoopMission?.Bases == null) return false;
            int resolved = CoopMissionCatalog.ResolveBaseIndex(alliance.CoopMission.Bases, baseIndex);
            if (resolved < 0 || resolved >= alliance.CoopMission.Bases.Count) return false;
            CoopBase target = alliance.CoopMission.Bases[resolved];
            if (expectedMarker != null && target.NativeLiveSession != expectedMarker) return false;
            target.AttackerName = attackerName;
            target.NativeLiveSession = marker;
            Save(alliance);
            return true;
        }
    }
#endif

	public static Alliance Create(string name, string description, int type, int badge, int requiredScore, bool chatFilterOn, AllianceMember founder)
	{
        if (NativeSharedRpc.IsRemote)
        {
            object[] remoteArguments = new object[] { name, description, type, badge, requiredScore, chatFilterOn, founder };
            Alliance remoteResult = NativeSharedRpc.Invoke<Alliance>("AllianceManager", "Create", remoteArguments);
            return remoteResult;
        }

		lock (_lock)
		{
			EnsureLoaded();
			Alliance a = new Alliance
			{
				AllianceId = GameStateStore.NextId("alliance", _seed - 1),
				AllianceName = name ?? "",
				AllianceCode = name ?? "",
				AllianceDescription = description ?? "",
				AllianceType = type,
				AllianceBadge = badge,
				RequiredScore = requiredScore,
				ChatFilterOn = chatFilterOn
			};
			_seed = checked(a.AllianceId + 1);
			founder.Role = 2; // LEADER
			a.Members.Add(founder);
			_alliances[a.AllianceId] = a;
			Save(a);
			return a;
		}
	}

	public static Alliance Get(long id)
	{
        if (NativeSharedRpc.IsRemote)
        {
            object[] remoteArguments = new object[] { id };
            Alliance remoteResult = NativeSharedRpc.Invoke<Alliance>("AllianceManager", "Get", remoteArguments);
            return remoteResult;
        }

		lock (_lock)
		{
			EnsureLoaded();
			return _alliances.TryGetValue(id, out Alliance a) ? a : null;
		}
	}

	public static List<Alliance> All()
	{
        if (NativeSharedRpc.IsRemote)
        {
            object[] remoteArguments = new object[] {  };
            List<Alliance> remoteResult = NativeSharedRpc.Invoke<List<Alliance>>("AllianceManager", "All", remoteArguments);
            return remoteResult;
        }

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
        if (NativeSharedRpc.IsRemote)
        {
            object[] remoteArguments = new object[] { avatarId };
            Alliance remoteResult = NativeSharedRpc.Invoke<Alliance>("AllianceManager", "FindByMember", remoteArguments);
            return remoteResult;
        }

		lock (_lock)
		{
			EnsureLoaded();
			return _alliances.Values.FirstOrDefault((Alliance a) => a.GetMember(avatarId) != null);
		}
	}

	public static List<Alliance> Search(string nameFilter)
	{
        if (NativeSharedRpc.IsRemote)
        {
            object[] remoteArguments = new object[] { nameFilter };
            List<Alliance> remoteResult = NativeSharedRpc.Invoke<List<Alliance>>("AllianceManager", "Search", remoteArguments);
            return remoteResult;
        }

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
        if (NativeSharedRpc.IsRemote)
        {
            object[] remoteArguments = new object[] { a, m };
            NativeSharedRpc.Invoke("AllianceManager", "Join", remoteArguments);
            return;
        }

		lock (_lock)
		{
			EnsureLoaded();
			if (a.GetMember(m.AvatarId) == null)
			{
				m.Role = 1; // MEMBER
				a.Members.Add(m);
				Save(a);
			}
		}
	}

	// Removes a member; if the alliance becomes empty it is disbanded; if the leader
	// left, the next member is promoted. Returns true if removed.
	public static bool RemoveMember(Alliance a, long avatarId)
	{
        if (NativeSharedRpc.IsRemote)
        {
            object[] remoteArguments = new object[] { a, avatarId };
            bool remoteResult = NativeSharedRpc.Invoke<bool>("AllianceManager", "RemoveMember", remoteArguments);
            return remoteResult;
        }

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
				try
				{
					MongoClan.DeleteClan(a.AllianceId);
				}
				catch
				{
					_alliances = null; // Reload acknowledged state after an unsuccessful mutation.
					throw;
				}
			}
			else if (wasLeader)
			{
				a.Members[0].Role = 2;
			}
			Save(a);
			return true;
		}
	}

	public static void SetRole(Alliance a, long avatarId, int role)
	{
        if (NativeSharedRpc.IsRemote)
        {
            object[] remoteArguments = new object[] { a, avatarId, role };
            NativeSharedRpc.Invoke("AllianceManager", "SetRole", remoteArguments);
            return;
        }

		lock (_lock)
		{
			EnsureLoaded();
			AllianceMember m = a.GetMember(avatarId);
			if (m != null)
			{
				m.Role = role;
				Save(a);
			}
		}
	}

	public static void AddRequest(Alliance a, long avatarId)
	{
        if (NativeSharedRpc.IsRemote)
        {
            object[] remoteArguments = new object[] { a, avatarId };
            NativeSharedRpc.Invoke("AllianceManager", "AddRequest", remoteArguments);
            return;
        }

		lock (_lock)
		{
			EnsureLoaded();
			if (a.GetMember(avatarId) == null && !a.PendingRequests.Contains(avatarId))
			{
				a.PendingRequests.Add(avatarId);
				Save(a);
			}
		}
	}

	// Returns true if avatarId had a pending request (now removed). Caller adds the member.
	public static bool TakeRequest(Alliance a, long avatarId)
	{
        if (NativeSharedRpc.IsRemote)
        {
            object[] remoteArguments = new object[] { a, avatarId };
            bool remoteResult = NativeSharedRpc.Invoke<bool>("AllianceManager", "TakeRequest", remoteArguments);
            return remoteResult;
        }

		lock (_lock)
		{
			EnsureLoaded();
			bool had = a.PendingRequests.Remove(avatarId);
			if (had)
			{
				Save(a);
			}
			return had;
		}
	}

	public static void UpdateSettings(Alliance a, string description, int badge, int type, int requiredScore, bool chatFilterOn)
	{
        if (NativeSharedRpc.IsRemote)
        {
            object[] remoteArguments = new object[] { a, description, badge, type, requiredScore, chatFilterOn };
            NativeSharedRpc.Invoke("AllianceManager", "UpdateSettings", remoteArguments);
            return;
        }

		lock (_lock)
		{
			EnsureLoaded();
			a.AllianceDescription = description ?? "";
			a.AllianceBadge = badge;
			a.AllianceType = type;
			a.RequiredScore = requiredScore;
			a.ChatFilterOn = chatFilterOn;
			Save(a);
		}
	}

	public static void CollectIntel(long allianceId, long avatarId)
	{
        if (NativeSharedRpc.IsRemote)
        {
            object[] remoteArguments = new object[] { allianceId, avatarId };
            NativeSharedRpc.Invoke("AllianceManager", "CollectIntel", remoteArguments);
            return;
        }

		lock (_lock)
		{
			EnsureLoaded();
			if (!_alliances.TryGetValue(allianceId, out Alliance alliance)) return;
			AllianceMember member = alliance.GetMember(avatarId);
			if (member == null) return;
			alliance.Intel = (int)Math.Min(Math.Max(0, alliance.IntelCapacity), (long)Math.Max(0, alliance.Intel) + 1);
			member.CollectedIntel = (int)Math.Min(int.MaxValue, (long)Math.Max(0, member.CollectedIntel) + 1);
			Save(alliance);
		}
	}

	public static List<CoopMissionConfiguration> GetCoopMissionConfigurations()
	{
        if (NativeSharedRpc.IsRemote)
        {
            object[] remoteArguments = new object[] {  };
            List<CoopMissionConfiguration> remoteResult = NativeSharedRpc.Invoke<List<CoopMissionConfiguration>>("AllianceManager", "GetCoopMissionConfigurations", remoteArguments);
            return remoteResult;
        }

		return CoopMissionCatalog.GetConfigurations();
	}

	public static bool TryStartCoopMission(long allianceId, int missionId, out Alliance alliance, out string failureReason)
	{
        if (NativeSharedRpc.IsRemote)
        {
            object[] remoteArguments = new object[] { allianceId, missionId, null, null };
            bool remoteResult = NativeSharedRpc.Invoke<bool>("AllianceManager", "TryStartCoopMission", remoteArguments);
            alliance = NativeSharedRpc.Argument<Alliance>(remoteArguments[2]);
            failureReason = NativeSharedRpc.Argument<string>(remoteArguments[3]);
            return remoteResult;
        }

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
			alliance.CoopMission.EndTime = now + CoopMissionState.OpWindowSecs;
			// Stored so the summary stream entry matches the wire; the client
			// reads this as the 0-based operation/cluster index, not as a
			// tier - see CoopMissionState.AreaIndex.
			alliance.CoopMission.Difficulty = config.MissionId - 1;
			alliance.CoopMission.IntelCost = CoopMissionCatalog.GetIntelCost(config.MissionId);
			alliance.CoopMission.StartedMissions = 1;
			alliance.CoopMission.LastStartedMissionId = config.MissionId;
			alliance.CoopMission.MostStartedMissionId = config.MissionId;
			alliance.CoopMission.TotalAmountOfStartedMissions++;
			alliance.CoopMission.SummaryReported = false;
			alliance.CoopMission.Bases = CoopMissionCatalog.CreateBases(config.MissionId);
			Save(alliance);
			return true;
		}
	}

	public static bool TryGetCoopBase(long allianceId, int baseIndex, out Alliance alliance, out CoopBase coopBase)
	{
        if (NativeSharedRpc.IsRemote)
        {
            object[] remoteArguments = new object[] { allianceId, baseIndex, null, null };
            bool remoteResult = NativeSharedRpc.Invoke<bool>("AllianceManager", "TryGetCoopBase", remoteArguments);
            alliance = NativeSharedRpc.Argument<Alliance>(remoteArguments[2]);
            coopBase = NativeSharedRpc.Argument<CoopBase>(remoteArguments[3]);
            return remoteResult;
        }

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
        if (NativeSharedRpc.IsRemote)
        {
            object[] remoteArguments = new object[] { allianceId, baseIndex, note, editorName, null, null };
            bool remoteResult = NativeSharedRpc.Invoke<bool>("AllianceManager", "TryUpdateCoopBaseNote", remoteArguments);
            alliance = NativeSharedRpc.Argument<Alliance>(remoteArguments[4]);
            coopBase = NativeSharedRpc.Argument<CoopBase>(remoteArguments[5]);
            return remoteResult;
        }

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
			Save(alliance);
			return true;
		}
	}

	public static bool TryRegisterCoopAttack(long allianceId, int baseIndex, out Alliance alliance, out CoopBase coopBase)
	{
        if (NativeSharedRpc.IsRemote)
        {
            object[] remoteArguments = new object[] { allianceId, baseIndex, null, null };
            bool remoteResult = NativeSharedRpc.Invoke<bool>("AllianceManager", "TryRegisterCoopAttack", remoteArguments);
            alliance = NativeSharedRpc.Argument<Alliance>(remoteArguments[2]);
            coopBase = NativeSharedRpc.Argument<CoopBase>(remoteArguments[3]);
            return remoteResult;
        }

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
			coopBase.RemainingHp = Math.Max(0, coopBase.RemainingHp - 100);
			if (coopBase.RemainingHpPercent == 0 || coopBase.RemainingHp == 0)
			{
				coopBase.State = 2;
			}
			alliance.CoopMission.StartedMissions = Math.Max(alliance.CoopMission.StartedMissions, 1);
			alliance.CoopMission.State = coopBase.State == 2 ? 2 : 1;
			Save(alliance);
			return true;
		}
	}

	// Validates and applies one sabotage against the authoritative roster and
	// mission state, returning a CoopSabotageResult for 24314. The old
	// bool version applied damage unconditionally with no role/intel check,
	// so the client's own gates (leader/co-leader/officer, intel >= cost)
	// were the only enforcement - and they run against values this server
	// feeds, which must agree with the checks below.
	public static int TryRegisterCoopSabotage(long allianceId, long avatarId, int baseIndex, out Alliance alliance, out CoopBase coopBase)
	{
        if (NativeSharedRpc.IsRemote)
        {
            object[] remoteArguments = new object[] { allianceId, avatarId, baseIndex, null, null };
            int remoteResult = NativeSharedRpc.Invoke<int>("AllianceManager", "TryRegisterCoopSabotage", remoteArguments);
            alliance = NativeSharedRpc.Argument<Alliance>(remoteArguments[3]);
            coopBase = NativeSharedRpc.Argument<CoopBase>(remoteArguments[4]);
            return remoteResult;
        }

		lock (_lock)
		{
			EnsureLoaded();
			alliance = null;
			coopBase = null;
			if (_alliances == null || !_alliances.TryGetValue(allianceId, out alliance))
			{
				return CoopSabotageResult.NoLongerInAlliance;
			}
			AllianceMember member = alliance.GetMember(avatarId);
			if (member == null)
			{
				return CoopSabotageResult.NoLongerInAlliance;
			}
			// Mirrors the client gate (AllianceManager::
			// isPlayerAllianceLeaderCoLeaderOrOfficer): roles 2/3/4 only.
			if (member.Role < 2)
			{
				return CoopSabotageResult.NoPermission;
			}
			// NOTE: no EndTime check on purpose. Nothing else in this server
			// enforces the 24h op window (attacks, notes and scout all work on
			// an expired op, and the client enters the battlefield with 0
			// remaining), so enforcing it here made sabotage the one button
			// that toasts "time over" on a stale op - the dead-button bug
			// this fixes. TimeOver stays reserved for "no op exists at all".
			CoopMissionState mission = alliance.CoopMission;
			if (mission == null || mission.Bases == null || mission.Bases.Count == 0)
			{
				return CoopSabotageResult.BaseTimeOver;
			}
			int resolved = CoopMissionCatalog.ResolveBaseIndex(mission.Bases, baseIndex);
			if (resolved < 0)
			{
				return CoopSabotageResult.NothingLeft;
			}
			coopBase = mission.Bases[resolved];
			if (string.IsNullOrEmpty(coopBase.LevelJson))
			{
				coopBase.LevelJson = CoopMissionCatalog.GetLevelJson(coopBase);
			}
			if (coopBase.State == 2 || coopBase.RemainingDefenses <= 0)
			{
				return CoopSabotageResult.NothingLeft;
			}
			int cost = CoopMissionCatalog.GetSabotageCost(mission);
			if (alliance.Intel < cost)
			{
				return CoopSabotageResult.NotEnoughIntel;
			}
			alliance.Intel = Math.Max(0, alliance.Intel - cost);
			coopBase.SabotageCount++;
			coopBase.State = 1;
			coopBase.RemainingDefenses = Math.Max(0, coopBase.RemainingDefenses - 1);
			coopBase.RemainingHpPercent = Math.Max(0, coopBase.RemainingHpPercent - 20);
			coopBase.RemainingHp = Math.Max(0, coopBase.RemainingHp - 200);
			if (coopBase.RemainingHpPercent == 0 || coopBase.RemainingHp == 0)
			{
				coopBase.State = 2;
			}
			mission.StartedMissions = Math.Max(mission.StartedMissions, 1);
			mission.State = coopBase.State == 2 ? 2 : 1;
			Save(alliance);
			return CoopSabotageResult.Success;
		}
	}

	// TEST HOOK (sabotage cheat): re-arms a coop base drained by earlier
	// sabotages. State 2 ("destroyed") is what TryRegisterCoopSabotage
	// answers NothingLeft on - the client's "No more defensive buildings
	// left to sabotage" toast - even with intel to spend. Resets the HP and
	// defense counters to what a fresh operation would seed (via the npc
	// row's DefenseValue) and keeps SabotageCount, so the escalating intel
	// cost keeps climbing like a real operation would.
	public static bool HealCoopBase(long allianceId, int baseIndex, out Alliance alliance, out CoopBase coopBase)
	{
        if (NativeSharedRpc.IsRemote)
        {
            object[] remoteArguments = new object[] { allianceId, baseIndex, null, null };
            bool remoteResult = NativeSharedRpc.Invoke<bool>("AllianceManager", "HealCoopBase", remoteArguments);
            alliance = NativeSharedRpc.Argument<Alliance>(remoteArguments[2]);
            coopBase = NativeSharedRpc.Argument<CoopBase>(remoteArguments[3]);
            return remoteResult;
        }

		lock (_lock)
		{
			EnsureLoaded();
			alliance = null;
			coopBase = null;
			if (_alliances == null || !_alliances.TryGetValue(allianceId, out alliance))
			{
				return false;
			}
			CoopMissionState mission = alliance.CoopMission;
			if (mission?.Bases == null || mission.Bases.Count == 0)
			{
				return false;
			}
			int resolved = CoopMissionCatalog.ResolveBaseIndex(mission.Bases, baseIndex);
			if (resolved < 0)
			{
				return false;
			}
			coopBase = mission.Bases[resolved];
			int defenses = CoopMissionCatalog.GetDefenseValue(coopBase.NpcGlobalId);
			if (defenses <= 0)
			{
				defenses = Math.Max(1, coopBase.RemainingDefenses);
			}
			coopBase.State = 0;
			coopBase.RemainingDefenses = defenses;
			coopBase.RemainingHp = defenses * 100;
			coopBase.RemainingHpPercent = 100;
			mission.State = 1;
			Save(alliance);
			return true;
		}
	}

	public static bool TryMarkCoopSummaryReported(long allianceId, out Alliance alliance)
	{
        if (NativeSharedRpc.IsRemote)
        {
            object[] remoteArguments = new object[] { allianceId, null };
            bool remoteResult = NativeSharedRpc.Invoke<bool>("AllianceManager", "TryMarkCoopSummaryReported", remoteArguments);
            alliance = NativeSharedRpc.Argument<Alliance>(remoteArguments[1]);
            return remoteResult;
        }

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
			Save(alliance);
			return true;
		}
	}
}
