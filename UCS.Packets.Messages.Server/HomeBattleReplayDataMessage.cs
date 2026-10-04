using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Helpers.List;
using UCS.Logic;
using UCS.Logic.Combat;
using UCS.Logic.Enums;
using UCS.Logic.Manager;

namespace UCS.Packets.Messages.Server;

// P1: HomeBattleReplayDataMessage (24114) now records against the real target
// whose PlayerID was captured by VisitedHomeDataMessage (for PvP) or
// NpcDataMessage (for NPC). The static replay.json + test_values.json is still
// used as the replay body, but it's patched with the target's real PlayerID,
// name, level, and alliance so the post-battle stats reflect the actual fight.
internal class HomeBattleReplayDataMessage : Message
{
    internal long TargetPlayerId = 0L;
    internal bool IsNpc = false;
    internal bool IsHammermanDefence = false;

    public HomeBattleReplayDataMessage(Device client)
        : base(client)
    {
        Identifier = 24114;
    }

    internal override void Encode()
    {
        long attackerId = Device.Player.Avatar.UserID;
        long targetId = TargetPlayerId != 0L ? TargetPlayerId : attackerId;

        if (IsHammermanDefence)
        {
            EncodeHammermanDefence(attackerId);
            return;
        }

        // P3: if this is a Task Force attack, ensure the war target is marked as
        // attacked by the attacker. The actual stars/destruction are patched into
        // the replay below; the per-war record happens here so the count is
        // incremented even though the battle sim is still stubbed.
        if (!IsNpc && targetId != attackerId)
        {
            long attackerAlliance = Device.Player.Avatar.AllianceId;
            long defenderAlliance = ReadAllianceIdFromSave(targetId);
            if (attackerAlliance != 0L && defenderAlliance != 0L && attackerAlliance != defenderAlliance)
            {
                WarState war = WarManager.FindWarBetween(attackerAlliance, defenderAlliance);
                if (war != null && war.Phase == WarPhase.WarDay)
                {
                    // 1 star, 0% destruction — will be overridden by the actual
                    // battle result if/when the client reports it back.
                    WarManager.RecordTaskForceAttack(war, attackerId, targetId, stars: 1, destructionPct: 0);
                }
            }
        }

        string input = File.ReadAllText("Config/replay.json");
        Regex regex = new Regex("\\s");
        string text = regex.Replace(input, "");

        // P1: patch the replay with real attacker / target ids so the client shows
        // the correct names and scores in the post-battle screen. The original
        // replay.json is the only source of replay commands (the actual battle
        // simulation is still stubbed).
        try
        {
            JObject replay = JObject.Parse(text);
            // Replay avatars are complete LogicClientAvatar JSON objects. Keep
            // their unit/building/boat arrays intact and only patch display
            // fields; replacing the objects with a few identity fields leaves
            // null lists in the native replay loader.
            PatchReplayAvatar(replay["attacker"] as JObject,
                Device.Player.Avatar.AvatarName, Device.Player.Avatar.HQLevel);
            JObject targetInfo = BuildTargetInfo(targetId);
            PatchReplayAvatar(replay["defender"] as JObject,
                targetInfo.Value<string>("name"), targetInfo.Value<int>("townhall_level"));
            text = replay.ToString(Newtonsoft.Json.Formatting.None);
        }
        catch (Exception ex)
        {
            Logger.WriteDebug($"HomeBattleReplayDataMessage: patch failed ({ex.Message}), using raw replay");
        }

        Logger.WriteDebug(text);
        Data.AddOptionalCompressed(text);
        JObject jObject = JObject.Parse(File.ReadAllText("Config/test_values.json"));
        Data.AddRange(TestValueManager.ReadJToken(jObject["HomeBattleReplayDataMessage_end"]));
    }

    private void EncodeHammermanDefence(long playerId)
    {
        const string templatePath = "Config/hammerman_replay.json";
        ClientAvatar player = Device.Player.Avatar;
        player.homeBaseManager.ProcessHomeBase();

        JObject replay = JObject.Parse(File.ReadAllText(templatePath));
        // Swap in the current wave's command list / end tick. The wave is fixed
        // per stage, so this is also where the difficulty ladder is applied --
        // wave 1 is a single landing boat, wave 7 is the full captured fleet.
        // The army the wave lands is rebuilt from the fleet the client's own
        // Defend panel draws (HammermanArmyPredictor), so the replay lands what
        // the panel promised.
        int stage = player.HammermanStage;
        bool playerWins = HammermanEventManager.ApplyStage(replay, stage);

        // A LIVE defence recorded on an earlier press (HammermanDefenceRecording)
        // is the real fight for this stage: serve its commands instead of the
        // synthetic ladder. The recorded 605s know which boats actually landed,
        // so boats the recording never deploys are re-marked empty ({id 4000000,
        // cnt 0} — how the captured replay marks its own undeployed boats); a
        // declared-but-never-landed unit would leave the battle unable to end.
        // The units array is one slot per boat index in order (ApplyFleet), so
        // slot i is boat i.
        if (HammermanDefenceRecording.TryLoad(playerId, stage, out JArray recorded, out int recordedEndTick))
        {
            replay["cmd"] = recorded;
            replay["end_tick"] = recordedEndTick;

            HashSet<int> deployed = new HashSet<int>();
            foreach (JToken command in recorded)
            {
                if (command.Value<int?>("ct") == 605 && command["c"]?["i"] is JToken boat)
                {
                    deployed.Add(boat.Value<int>());
                }
            }
            if (replay["attacker"]?["units"] is JArray units)
            {
                for (int i = 0; i < units.Count; i++)
                {
                    if (!deployed.Contains(i) && units[i] is JObject slot)
                    {
                        slot["id"] = 4000000;
                        slot["cnt"] = 0;
                    }
                }
            }
            Logger.Write($"[Hammerman] serving RECORDED live defence for player {playerId} stage {stage}: " +
                $"{recorded.Count} command(s), end_tick {recordedEndTick} replaces the ladder.");
        }

        replay["base_level"] = string.IsNullOrEmpty(player.Layout)
            ? "layout/playerbase.level"
            : player.Layout;
        replay["level"] = BuildReplayHome(player.homeBaseManager.jsonObject, replay);
        replay["vp"] = player.m_vScore;
        replay["er"] = false;
        replay["gear"] = false;
        replay["merc"] = false;
        replay["ham"] = true;
        replay["hid"] = playerId;

        JObject hammerman = replay["attacker"] as JObject;
        PatchReplayAvatar(hammerman, "Lt. Hammerman", hammerman?.Value<int?>("townhall_level") ?? 21);

        JObject defender = replay["defender"] as JObject;
        PatchReplayAvatar(defender, player.AvatarName, player.HQLevel);
        if (defender != null)
        {
            defender["badge_id"] = player.AllianceBadge;
            defender["trap_upgrades"] = BuildDataSlots(player.TrapLevel);
            defender["artifact_bonuses"] = BuildDataSlots(player.ArtifactBoosts);
            defender["building_level"] = BuildBuildingLevels(
                player.homeBaseManager.jsonObject["buildings"] as JArray);
            defender["resources"] = new JArray
            {
                ReplayDataSlot(3000001, player.Resource_Resource1),
                ReplayDataSlot(3000002, player.Resource_Resource2),
                ReplayDataSlot(3000003, player.Resource_Resource3),
                ReplayDataSlot(3000004, player.Resource_Resource4)
            };
        }

        Device.PlayerState = State.IN_BATTLE;
        Device.PendingBattleTargetId = playerId;
        Device.PendingBattleIsNpc = false;
        // The defence is not an npc raid and not a coop raid: clear the markers
        // a previous battle may have left, so GoHomeMessage settles it through
        // HammermanDefence.SettleIfArmed and nothing else.
        Device.PendingBattleIsCoop = false;
        Device.PendingNpcBuildingCount = 0;

        string text = replay.ToString(Newtonsoft.Json.Formatting.None);
        Data.AddOptionalCompressed(text);
        // HomeBattleReplayDataMessage trailer. The client stores these two ints as
        // GameMode::setReplayToLoad(String, i1, i2):
        //   i1 -> GameMode+0x10c -> LogicGameMode+0x28 (replay data / start tick)
        //   i2 -> GameMode+0xb0  -> LogicGameMode+0x30 (replay type)
        // 30.125 reads the replay type in two places:
        //   LogicGameMode::loadReplay (0x2f61c0): type == 2 stops the pre-simulation
        //     loop, so the battle is played out in real time instead of being
        //     fast-forwarded up to 180 sub-ticks before the first frame.
        //   CombatHUD::update (0x20d398): state == 5 (replay) && type == 2 fades the
        //     combat HUD out and then constructs BattleEndScreen(isWin, mode, true),
        //     i.e. the victory/defeat + loot screen.
        // The captured value 3 belongs to the generic attack-replay viewer (stop /
        // speed-up controls, no result screen). For the Hammerman defence we want
        // the real-time playback that ends in the battle result screen.
        Data.AddInt(ReplayStartTickOrData);
        Data.AddInt(ReplayTypeRealtimeWithResult);
        Logger.WriteDebug($"Hammerman Strikes Back: sent replay 24114 for player {playerId} " +
            $"(wave={stage}, declared={(playerWins ? "held" : "lost")}, " +
            $"home objects={(replay["level"]?["buildings"] as JArray)?.Count ?? 0}, " +
            $"commands={(replay["cmd"] as JArray)?.Count ?? 0}, ham={replay.Value<bool>("ham")}, " +
            $"type={ReplayTypeRealtimeWithResult}).");
    }

    // Replay trailer values. See EncodeHammermanDefence for what the client does
    // with each one.
    private const int ReplayStartTickOrData = 3;
    private const int ReplayTypeRealtimeWithResult = 2;

    private static JObject BuildReplayHome(JObject home, JObject template)
    {
        return new JObject
        {
            { "buildings", home?["buildings"]?.DeepClone() ?? new JArray() },
            { "obstacles", home?["obstacles"]?.DeepClone() ?? new JArray() },
            { "traps", home?["traps"]?.DeepClone() ?? new JArray() },
            { "decos", home?["decos"]?.DeepClone() ?? new JArray() },
            { "seed", home?.Value<int?>("seed") ?? 0 },
            { "match_type", 1 },
            { "extraSpell", template["level"]?.Value<int?>("extraSpell") ?? 26000016 }
        };
    }

    private static void PatchReplayAvatar(JObject avatar, string name, int townHallLevel)
    {
        if (avatar == null) return;
        avatar["name"] = name ?? "";
        avatar["townhall_level"] = townHallLevel;
    }

    private static JArray BuildDataSlots(IEnumerable<DataSlot> slots)
    {
        JArray result = new JArray();
        if (slots == null) return result;
        foreach (DataSlot slot in slots)
            result.Add(ReplayDataSlot(slot.Data, slot.Value));
        return result;
    }

    private static JArray BuildBuildingLevels(JArray buildings)
    {
        Dictionary<int, int> levels = new Dictionary<int, int>();
        if (buildings != null)
        {
            foreach (JToken building in buildings)
            {
                int id = building.Value<int?>("data") ?? 0;
                int level = (building.Value<int?>("lvl") ?? 0) + 1;
                if (id > 0 && (!levels.TryGetValue(id, out int current) || level > current))
                    levels[id] = level;
            }
        }

        JArray result = new JArray();
        foreach (KeyValuePair<int, int> level in levels)
            result.Add(ReplayDataSlot(level.Key, level.Value));
        return result;
    }

    private static JObject ReplayDataSlot(int id, int count)
    {
        return new JObject
        {
            { "id", id },
            { "cnt", count }
        };
    }

    private JObject BuildTargetInfo(long targetId)
    {
        JObject info = new JObject
        {
            { "id", targetId },
            { "name", "NPC" },
            { "level", 1 },
            { "townhall_level", 1 },
            { "score", 0 },
            { "alliance_id", 0L }
        };

        if (IsNpc) return info;

        try
        {
            string path = $"Saves/pp/{targetId}.json";
            if (File.Exists(path))
            {
                JObject save = JObject.Parse(File.ReadAllText(path));
                info["name"] = save.Value<string>("PlayerName")
                    ?? save.Value<string>("AvatarName")
                    ?? "Unknown";
                info["level"] = save.Value<int?>("Level") ?? 1;
                info["townhall_level"] = save.Value<int?>("HQLevel") ?? 1;
                info["score"] = save.Value<int?>("VictoryPoint")
                    ?? save.Value<int?>("Score")
                    ?? 0;
                JToken alliance = save["AllianceId"];
                if (alliance != null && alliance.Type != JTokenType.Null)
                    info["alliance_id"] = alliance.Value<long>();
            }
        }
        catch { }
        return info;
    }

    private static long ReadAllianceIdFromSave(long playerId)
    {
        try
        {
            string path = $"Saves/pp/{playerId}.json";
            if (File.Exists(path))
            {
                JObject save = JObject.Parse(File.ReadAllText(path));
                JToken t = save["AllianceId"];
                if (t != null && t.Type != JTokenType.Null) return t.Value<long>();
            }
        }
        catch { }
        return 0L;
    }
}
