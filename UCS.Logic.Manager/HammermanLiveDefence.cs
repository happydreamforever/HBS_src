using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Files.CSV_Logic;
using UCS.Packets;

namespace UCS.Logic.Manager;

internal static class HammermanLiveDefence
{
    internal const int Marker = 0x484D4400;

    internal static int DefendCost(ClientAvatar avatar)
    {
        avatar.CalculateAvatarExp();
        var row = CSVManager.Tables.GetWithGlobalID(11000000 + Math.Max(1, avatar.AvatarLevel) - 1) as ExperienceLevels;
        return row == null ? 0 : checked(row.AttackCost * 5);
    }

    internal static void Begin(Device device)
    {
        device.ClearPendingBattle();
        device.PendingOutpostLevelId = 0;
        device.PendingOutpostNpcName = null;
        device.PendingOutpostLevelFile = null;
        device.PendingOutpostRes = 0;
        device.PendingOutpostProduction = 0;
        device.PendingBattleIsHammermanDefence = true;
        device.PendingHammermanActions = new List<JObject>();
        device.Player.Avatar.HammermanPendingStage = device.Player.Avatar.HammermanStage;
        device.Player.Avatar.HammermanPendingWins = false;
    }

    internal static void Capture(Device device, int commandId, byte[] payload)
    {
        if (!device.PendingBattleIsHammermanDefence || payload.Length < 4) return;
        if (commandId != 603 && commandId != 604 && commandId != 605 && commandId != 606) return;
        int n = payload.Length;
        int tick = (payload[n - 4] << 24) | (payload[n - 3] << 16) | (payload[n - 2] << 8) | payload[n - 1];
        if (tick < 0 || tick > 20000) return;
        device.PendingHammermanLastTick = Math.Max(device.PendingHammermanLastTick, tick);
        if (commandId == 604 || commandId == 605) device.PendingHammermanActionCount++;
        device.PendingHammermanActions?.Add(new JObject
        {
            ["command"] = commandId, ["tick"] = tick,
            ["payload"] = BitConverter.ToString(payload).Replace("-", "")
        });
        Logger.Write($"[Hammerman] LIVE action {commandId} tick {tick}");
    }

    internal static bool Finish(Device device, int marker, int result, int endTick)
    {
        if (!device.PendingBattleIsHammermanDefence) return false;
        var avatar = device.Player.Avatar;
        int stage = avatar.HammermanPendingStage;
        bool reported = marker == (Marker | stage) && stage == avatar.HammermanStage &&
            stage >= 1 && stage <= 7 && (result == 0 || result == 1) &&
            endTick > 0 && endTick <= 20000 && endTick >= device.PendingHammermanLastTick &&
            device.PendingHammermanActionCount > 0;
        bool held = reported && result == 1;
        if (held)
        {
            GrantRewards(avatar, stage);
            avatar.AdvanceHammermanStage();
        }
        avatar.HammermanPendingStage = 0;
        avatar.HammermanPendingWins = false;
        Logger.Write($"[Hammerman] LIVE native report: marker=0x{marker:X8}, result={result}, " +
            $"endTick={endTick}, actions={device.PendingHammermanActionCount}, lastActionTick={device.PendingHammermanLastTick}");
        SaveRecording(device, stage, reported, held, marker, result, endTick);
        device.ClearPendingBattle();
        VictoryPointManager.PersistAvatar(avatar);
        Logger.Write($"[Hammerman] LIVE result: stage {stage}, " +
            $"{(reported ? (held ? "held" : "lost") : "unconfirmed/aborted")}, next {avatar.HammermanStage}, " +
            $"complete={avatar.HammermanEventCompleted}. VP and home layout preserved.");
        return true;
    }

    internal static int[] Rewards(int stage, int seed)
    {
        // LogicEventManager::getRewardsForHammermanEvent @2d8914: seed =
        // progress*7 + eventSeed*16; the inclusive loop draws 1+floor(stage*6/10).
        var random = new CoopClientLogicRandom(unchecked(stage * 7 + seed * 16));
        var parts = new int[4];
        for (int i = 0; i <= stage * 6 / 10; i++) parts[random.Rand(4)]++;
        return parts;
    }

    private static void GrantRewards(ClientAvatar avatar, int stage)
    {
        int[] parts = Rewards(stage, ClientAvatar.HammermanEventSeed);
        avatar.Resource_ProtoPart1 += parts[0];
        avatar.Resource_ProtoPart2 += parts[1];
        avatar.Resource_ProtoPart3 += parts[2];
        avatar.Resource_ProtoPart4 += parts[3];
        Logger.Write($"[Hammerman] stage {stage} prototype rewards: {string.Join("/", parts)}");
    }

    private static void SaveRecording(Device device, int stage, bool reported, bool held, int marker, int result, int tick)
    {
        try
        {
            Directory.CreateDirectory("Saves/hammerman");
            var audit = new JObject
            {
                ["stage"] = stage, ["reported"] = reported, ["held"] = held, ["end_tick"] = tick,
                ["native_marker"] = marker, ["native_result"] = result,
                ["actions"] = new JArray(device.PendingHammermanActions ?? new List<JObject>())
            };
            File.WriteAllText($"Saves/hammerman/{device.Player.Avatar.UserID}_stage{stage}_{DateTime.UtcNow.Ticks}.json",
                audit.ToString(Newtonsoft.Json.Formatting.Indented));
        }
        catch (Exception ex) { Logger.WriteWarning($"[Hammerman] action recording failed: {ex.Message}"); }
    }
}
