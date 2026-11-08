using UCS.Core.Distribution.Native;
using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Logic;
using UCS.Logic.StreamEntry;
using UCS.Database;

namespace UCS.Logic.Combat;

// P4: per-player combat state (shield / guard / revenge window / war participation).
// Persisted to MongoDB under Config/combat_state.json so timers survive restarts.
internal static class CombatStateManager
{
    private const string StorePath = "Config/combat_state.json";
    private static readonly object _lock = new object();
    private static Dictionary<long, CombatState> _states;

    internal static CombatState GetOrCreate(long playerId)
    {
        if (NativeSharedRpc.IsRemote)
        {
            object[] remoteArguments = new object[] { playerId };
            CombatState remoteResult = NativeSharedRpc.Invoke<CombatState>("CombatStateManager", "GetOrCreate", remoteArguments);
            return remoteResult;
        }

        lock (_lock)
        {
            EnsureLoaded();
            if (!_states.TryGetValue(playerId, out CombatState s))
            {
                s = new CombatState { PlayerId = playerId };
                _states[playerId] = s;
                Save();
            }
            return s;
        }
    }

    internal static void RecordAttack(long attackerId, long defenderId)
    {
        if (NativeSharedRpc.IsRemote)
        {
            object[] remoteArguments = new object[] { attackerId, defenderId };
            NativeSharedRpc.Invoke("CombatStateManager", "RecordAttack", remoteArguments);
            return;
        }

        lock (_lock)
        {
            EnsureLoaded();
            CombatState def = GetOrCreate(defenderId);
            // P4: attacker can revenge the defender for 16h (Boom Beach value)
            if (!_states.TryGetValue(attackerId, out CombatState att))
            {
                att = new CombatState { PlayerId = attackerId };
                _states[attackerId] = att;
            }
            att.RevengeTargets[defenderId] = DateTime.UtcNow.AddHours(16);
            Save();
        }
    }

    // P2: after a battle ends, the defender gets a guard timer (3 min) and a longer
    // shield (1-12h depending on destruction). For a private server with a stubbed
    // battle sim, we grant a short guard so the defender can't be immediately re-attacked.
    internal static void OnBattleEnd(long defenderId, int destructionPct, long attackerId = 0, int stars = 0, int attackerScoreChange = 0)
    {
        if (NativeSharedRpc.IsRemote)
        {
            object[] remoteArguments = new object[] { defenderId, destructionPct, attackerId, stars, attackerScoreChange };
            NativeSharedRpc.Invoke("CombatStateManager", "OnBattleEnd", remoteArguments);
            return;
        }

        lock (_lock)
        {
            EnsureLoaded();
            CombatState def = GetOrCreate(defenderId);
            def.GuardUntil = DateTime.UtcNow.AddMinutes(3);
            // shield: scale with destruction (simplified)
            int shieldMinutes = 30 + destructionPct * 4;
            def.ShieldUntil = DateTime.UtcNow.AddMinutes(shieldMinutes);

            // Add defense log entry for defender
            if (attackerId > 0)
            {
                ClientAvatar attackerAvatar = new ClientAvatar();
                attackerAvatar.LoadFromJSONHBSimple(attackerId, "testtesttoken");

                int defenderScoreChange = -attackerScoreChange;
                bool defenderWon = stars == 0;
                bool townHallDestroyed = stars >= 3;
                long entryId = DateTime.UtcNow.Ticks;

                var entry = new DefenseLogAvatarStreamEntry
                {
                    EntryID = entryId,
                    IsNew = true,
                    BattleReport = BattleReportData.CreateForDefense(
                        destructionPct,
                        !defenderWon,
                        townHallDestroyed,
                        entryId),
                    EnemyAttack = new EnemyAttackData
                    {
                        Stars = stars,
                        ScoreChange = defenderScoreChange,
                        AttackerLevel = attackerAvatar.AvatarLevel,
                        AttackerMedals = attackerAvatar.m_vScore,
                        AttackerId = attackerId,
                        AttackerName = attackerAvatar.AvatarName
                    }
                };

                string entryData = entry.SaveToJObject.ToString(Newtonsoft.Json.Formatting.None);
                ActivityLogManager.StoreActivityForActivityLog(defenderId, 1, entryData, entryId, true);
            }

            Save();
        }
    }

    // P4: read-only access for the wire layer. Returns the shield/guard expiry as
    // unix seconds (0 if no active timer).
    internal static long ShieldExpiryUnix(long playerId)
    {
        if (NativeSharedRpc.IsRemote)
        {
            object[] remoteArguments = new object[] { playerId };
            long remoteResult = NativeSharedRpc.Invoke<long>("CombatStateManager", "ShieldExpiryUnix", remoteArguments);
            return remoteResult;
        }

        lock (_lock)
        {
            EnsureLoaded();
            if (_states.TryGetValue(playerId, out CombatState s) && s.ShieldUntil > DateTime.UtcNow)
                return (long)(s.ShieldUntil - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
            return 0L;
        }
    }

    internal static long GuardExpiryUnix(long playerId)
    {
        if (NativeSharedRpc.IsRemote)
        {
            object[] remoteArguments = new object[] { playerId };
            long remoteResult = NativeSharedRpc.Invoke<long>("CombatStateManager", "GuardExpiryUnix", remoteArguments);
            return remoteResult;
        }

        lock (_lock)
        {
            EnsureLoaded();
            if (_states.TryGetValue(playerId, out CombatState s) && s.GuardUntil > DateTime.UtcNow)
                return (long)(s.GuardUntil - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
            return 0L;
        }
    }

    // P4: remove expired entries to keep the JSON file small. Called periodically.
    internal static void Cleanup()
    {
        if (NativeSharedRpc.IsRemote)
        {
            object[] remoteArguments = new object[] {  };
            NativeSharedRpc.Invoke("CombatStateManager", "Cleanup", remoteArguments);
            return;
        }

        lock (_lock)
        {
            EnsureLoaded();
            DateTime now = DateTime.UtcNow;
            List<long> toRemove = new List<long>();
            foreach (var kv in _states)
            {
                CombatState s = kv.Value;
                bool shieldExpired = s.ShieldUntil < now;
                bool guardExpired = s.GuardUntil < now;
                bool noRevenge = s.RevengeTargets.Count == 0 ||
                    s.RevengeTargets.Values.All(d => d < now);
                if (shieldExpired && guardExpired && noRevenge)
                    toRemove.Add(kv.Key);
            }
            foreach (long id in toRemove) _states.Remove(id);
            if (toRemove.Count > 0) Save();
        }
    }

    internal static bool CanAttack(long attackerId, long defenderId)
    {
        if (NativeSharedRpc.IsRemote)
        {
            object[] remoteArguments = new object[] { attackerId, defenderId };
            bool remoteResult = NativeSharedRpc.Invoke<bool>("CombatStateManager", "CanAttack", remoteArguments);
            return remoteResult;
        }

        lock (_lock)
        {
            EnsureLoaded();
            if (!_states.TryGetValue(defenderId, out CombatState def)) return true;
            // Shield check: 1h..24h after being attacked (simplified)
            if (def.ShieldUntil > DateTime.UtcNow) return false;
            // Guard check: 30s..3min after a defense log
            if (def.GuardUntil > DateTime.UtcNow) return false;
            return true;
        }
    }

    private static void EnsureLoaded()
    {
        if (_states != null) return;
        var loaded = new Dictionary<long, CombatState>();
        if (GameStateStore.TryReadAllText(StorePath, out string json))
        {
            List<CombatState> list = JsonConvert.DeserializeObject<List<CombatState>>(json)
                ?? throw new JsonSerializationException("Combat state must contain an array.");
            foreach (CombatState s in list)
            {
                loaded[s.PlayerId] = s;
            }
        }
        _states = loaded;
    }

    private static void Save()
    {
        try
        {
            GameStateStore.WriteAllText(StorePath, JsonConvert.SerializeObject(_states.Values, Formatting.None));
        }
        catch
        {
            _states = null;
            throw;
        }
    }
}

internal class CombatState
{
    [JsonProperty("player_id")] public long PlayerId;
    [JsonProperty("shield_until")] public DateTime ShieldUntil = DateTime.MinValue;
    [JsonProperty("guard_until")] public DateTime GuardUntil = DateTime.MinValue;
    [JsonProperty("revenge_targets")] public Dictionary<long, DateTime> RevengeTargets = new Dictionary<long, DateTime>();
    [JsonProperty("war_attacks_used")] public int WarAttacksUsed = 0;
    [JsonProperty("last_war_reset")] public DateTime LastWarReset = DateTime.MinValue;
    [JsonProperty("war_id")] public long CurrentWarId = 0L;
}

// P3: Task Force battle state. A war pairs two alliances. During the war day,
// each member of alliance A can attack up to MAX_ATTACKS_PER_PLAYER members of
// alliance B (and vice versa). Each attack must be on a DIFFERENT opponent.
// Victory points are awarded based on stars earned per attack.
internal static class WarManager
{
    public const int MAX_ATTACKS_PER_PLAYER = 6;
    private const string StorePath = "Config/war_state.json";
    private static readonly object _lock = new object();
    private static Dictionary<long, WarState> _wars;
    private static long _nextWarId = 1L;

    internal static WarState GetOrCreate(long warId)
    {
        if (NativeSharedRpc.IsRemote)
        {
            object[] remoteArguments = new object[] { warId };
            WarState remoteResult = NativeSharedRpc.Invoke<WarState>("WarManager", "GetOrCreate", remoteArguments);
            return remoteResult;
        }

        lock (_lock)
        {
            EnsureLoaded();
            if (!_wars.TryGetValue(warId, out WarState w))
            {
                w = new WarState { WarId = warId };
                _wars[warId] = w;
                Save();
            }
            return w;
        }
    }

    internal static WarState CreateWar(long allianceA, long allianceB, int prepHours, int warHours)
    {
        if (NativeSharedRpc.IsRemote)
        {
            object[] remoteArguments = new object[] { allianceA, allianceB, prepHours, warHours };
            WarState remoteResult = NativeSharedRpc.Invoke<WarState>("WarManager", "CreateWar", remoteArguments);
            return remoteResult;
        }

        lock (_lock)
        {
            EnsureLoaded();
            long id = GameStateStore.NextId("war", _nextWarId - 1);
            _nextWarId = checked(id + 1);
            WarState w = new WarState
            {
                WarId = id,
                AllianceA = allianceA,
                AllianceB = allianceB,
                PreparationStart = DateTime.UtcNow,
                PreparationEnd = DateTime.UtcNow.AddHours(prepHours),
                WarStart = DateTime.UtcNow.AddHours(prepHours),
                WarEnd = DateTime.UtcNow.AddHours(prepHours + warHours),
                Phase = WarPhase.Preparation
            };
            _wars[id] = w;
            Save();
            Logger.Write($"[War] created war {id} allianceA={allianceA} allianceB={allianceB} prep={prepHours}h war={warHours}h");
            return w;
        }
    }

    // P3: find the active Task Force war that the given alliance is participating in.
    // Advances phase as time passes.
    internal static WarState FindActiveWarForAlliance(long allianceId)
    {
        if (NativeSharedRpc.IsRemote)
        {
            object[] remoteArguments = new object[] { allianceId };
            WarState remoteResult = NativeSharedRpc.Invoke<WarState>("WarManager", "FindActiveWarForAlliance", remoteArguments);
            return remoteResult;
        }

        lock (_lock)
        {
            EnsureLoaded();
            DateTime now = DateTime.UtcNow;
            foreach (WarState w in _wars.Values)
            {
                if ((w.AllianceA == allianceId || w.AllianceB == allianceId) &&
                    w.WarEnd > now && w.Phase != WarPhase.Ended)
                {
                    if (w.Phase == WarPhase.Preparation && now >= w.WarStart)
                    {
                        w.Phase = WarPhase.WarDay;
                        Logger.Write($"[War] war {w.WarId} entered war day");
                    }
                    if (w.Phase == WarPhase.WarDay && now >= w.WarEnd)
                    {
                        w.Phase = WarPhase.Ended;
                        Logger.Write($"[War] war {w.WarId} ended — scores: A={w.AllianceScores.GetOrZero(w.AllianceA)} B={w.AllianceScores.GetOrZero(w.AllianceB)}");
                    }
                    if (w.Phase != WarPhase.Ended) return w;
                }
            }
            return null;
        }
    }

    // P3: find the war between two alliances. Returns null if not at war.
    internal static WarState FindWarBetween(long allianceA, long allianceB)
    {
        if (NativeSharedRpc.IsRemote)
        {
            object[] remoteArguments = new object[] { allianceA, allianceB };
            WarState remoteResult = NativeSharedRpc.Invoke<WarState>("WarManager", "FindWarBetween", remoteArguments);
            return remoteResult;
        }

        lock (_lock)
        {
            EnsureLoaded();
            DateTime now = DateTime.UtcNow;
            foreach (WarState w in _wars.Values)
            {
                if (((w.AllianceA == allianceA && w.AllianceB == allianceB) ||
                     (w.AllianceA == allianceB && w.AllianceB == allianceA)) &&
                    w.WarEnd > now && w.Phase != WarPhase.Ended)
                {
                    if (w.Phase == WarPhase.Preparation && now >= w.WarStart) w.Phase = WarPhase.WarDay;
                    if (w.Phase == WarPhase.WarDay && now >= w.WarEnd) w.Phase = WarPhase.Ended;
                    return w.Phase == WarPhase.Ended ? null : w;
                }
            }
            return null;
        }
    }

    // P3: validate a Task Force attack. Returns null if valid, error reason string otherwise.
    // Checks: war exists between alliances, war is in war day phase, attacker has
    // remaining attacks, attacker hasn't already attacked this defender.
    internal static string ValidateTaskForceAttack(long attackerAlliance, long defenderAlliance, long attackerId, long defenderId)
    {
        if (NativeSharedRpc.IsRemote)
        {
            object[] remoteArguments = new object[] { attackerAlliance, defenderAlliance, attackerId, defenderId };
            string remoteResult = NativeSharedRpc.Invoke<string>("WarManager", "ValidateTaskForceAttack", remoteArguments);
            return remoteResult;
        }

        WarState war = FindWarBetween(attackerAlliance, defenderAlliance);
        if (war == null) return "not_at_war";
        if (war.Phase == WarPhase.Preparation) return "war_not_started";
        if (war.Phase == WarPhase.Ended) return "war_ended";
        // attacker side is AllianceA or AllianceB; defender is the other
        if (attackerAlliance != war.AllianceA && attackerAlliance != war.AllianceB) return "attacker_not_in_war";
        if (defenderAlliance != war.AllianceA && defenderAlliance != war.AllianceB) return "defender_not_in_war";
        if (attackerAlliance == defenderAlliance) return "same_alliance";
        // check per-player attack cap
        int used = war.PlayerAttacks.ContainsKey(attackerId) ? war.PlayerAttacks[attackerId] : 0;
        if (used >= MAX_ATTACKS_PER_PLAYER) return "no_attacks_left";
        // check that this defender hasn't been attacked yet by this player
        if (war.PlayerAttackTargets.ContainsKey(attackerId) &&
            war.PlayerAttackTargets[attackerId].Contains(defenderId)) return "already_attacked";
        return null; // valid
    }

    // P3: record a Task Force attack. Awards victory points based on stars.
    internal static bool RecordTaskForceAttack(WarState war, long attackerId, long defenderId, int stars, int destructionPct)
    {
        if (NativeSharedRpc.IsRemote)
        {
            object[] remoteArguments = new object[] { war, attackerId, defenderId, stars, destructionPct };
            bool remoteResult = NativeSharedRpc.Invoke<bool>("WarManager", "RecordTaskForceAttack", remoteArguments);
            return remoteResult;
        }

        lock (_lock)
        {
            EnsureLoaded();
            int used = war.PlayerAttacks.ContainsKey(attackerId) ? war.PlayerAttacks[attackerId] : 0;
            if (used >= MAX_ATTACKS_PER_PLAYER) return false;
            war.PlayerAttacks[attackerId] = used + 1;
            if (!war.PlayerAttackTargets.ContainsKey(attackerId))
                war.PlayerAttackTargets[attackerId] = new HashSet<long>();
            war.PlayerAttackTargets[attackerId].Add(defenderId);
            // score: 5 VP per star + 1 VP per 5% destruction (capped at 20)
            int score = stars * 5 + Math.Min(20, destructionPct / 5);
            war.TotalScore += score;
            long allyId = war.GetAttackerAlliance(attackerId);
            if (war.AllianceScores.ContainsKey(allyId)) war.AllianceScores[allyId] += score;
            else war.AllianceScores[allyId] = score;
            Save();
            Logger.Write($"[War] task-force attack recorded war={war.WarId} attacker={attackerId} defender={defenderId} stars={stars} vp={score}");
            return true;
        }
    }

    internal static int RemainingAttacks(WarState war, long playerId)
    {
        if (NativeSharedRpc.IsRemote)
        {
            object[] remoteArguments = new object[] { war, playerId };
            int remoteResult = NativeSharedRpc.Invoke<int>("WarManager", "RemainingAttacks", remoteArguments);
            return remoteResult;
        }

        return Math.Max(0, MAX_ATTACKS_PER_PLAYER - (war.PlayerAttacks.ContainsKey(playerId) ? war.PlayerAttacks[playerId] : 0));
    }

    private static void EnsureLoaded()
    {
        if (_wars != null) return;
        var loaded = new Dictionary<long, WarState>();
        long nextWarId = 1;
        if (GameStateStore.TryReadAllText(StorePath, out string json))
        {
            JObject obj = JObject.Parse(json);
            JToken next = obj["next_war_id"];
            if (next != null) nextWarId = next.Value<long>();
            if (obj["wars"] is JArray arr)
            {
                foreach (JToken t in arr)
                {
                    WarState w = t.ToObject<WarState>();
                    loaded[w.WarId] = w;
                    nextWarId = Math.Max(nextWarId, checked(w.WarId + 1));
                }
            }
        }
        _nextWarId = nextWarId;
        _wars = loaded;
    }

    private static void Save()
    {
        JObject obj = new JObject
        {
            { "next_war_id", _nextWarId },
            { "wars", JArray.FromObject(_wars.Values) }
        };
        try
        {
            GameStateStore.WriteAllText(StorePath, obj.ToString(Formatting.None));
        }
        catch
        {
            _wars = null;
            throw;
        }
    }
}

internal enum WarPhase { Preparation, WarDay, Ended }

internal class WarState
{
    [JsonProperty("war_id")] public long WarId;
    [JsonProperty("alliance_a")] public long AllianceA;
    [JsonProperty("alliance_b")] public long AllianceB;
    [JsonProperty("prep_start")] public DateTime PreparationStart;
    [JsonProperty("prep_end")] public DateTime PreparationEnd;
    [JsonProperty("war_start")] public DateTime WarStart;
    [JsonProperty("war_end")] public DateTime WarEnd;
    [JsonProperty("phase")] public WarPhase Phase = WarPhase.Preparation;
    [JsonProperty("scores")] public Dictionary<long, int> AllianceScores = new Dictionary<long, int>();
    [JsonProperty("attacks")] public Dictionary<long, int> PlayerAttacks = new Dictionary<long, int>();
    // P3: each player can attack each opponent at most once per war
    [JsonProperty("attack_targets")] public Dictionary<long, HashSet<long>> PlayerAttackTargets = new Dictionary<long, HashSet<long>>();
    [JsonProperty("total_score")] public int TotalScore = 0;

    public long GetAttackerAlliance(long playerId)
    {
        // Without a per-player alliance lookup, the caller must supply the attacker's
        // alliance id (see ValidateTaskForceAttack). This helper is kept for legacy
        // callers that only know the player id.
        return 0L;
    }
}

internal static class DictionaryExtensions
{
    internal static int GetOrZero(this Dictionary<long, int> d, long key)
    {
        return d.TryGetValue(key, out int v) ? v : 0;
    }
}
