using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Files.CSV_Logic;
using UCS.Logic;
using UCS.Logic.Enums;
using UCS.Packets;

namespace UCS.Logic.Manager;

// 30.125: 502 execute 0x2b6ffb, 504 -> speedUpConstruction 0x2db03b,
// 594 execute 0x2ad15d. Command tails are subticks, never prices or durations.
internal static class BuildingConstruction
{
    internal sealed class Clock
    {
        internal int Data, Level, Total;
        internal long End;
    }

    internal static void ResetClock(Device device)
    {
        device.ConstructionClocks = new Dictionary<int, Clock>();
        device.AppliedConstructionCommands = new Dictionary<string, int>();
        if (device.Player.homeBaseManager.jsonObject["buildings"] is not JArray buildings) return;
        for (int i = 0; i < buildings.Count; i++)
            if (buildings[i] is JObject b && b.Value<int?>("const_t") > 0 && Definition(b.Value<int>("data")) is Buildings data)
                Track(device, 500000000 + i, b, b.Value<int>("const_t"), 0, data);
    }

    internal static Buildings Definition(int id)
    {
        if (id / 1000000 != 1 || CSVManager.Tables?.DataTables.TryGetValue(1, out var table) != true) return null;
        int index = id % 1000000;
        return index < table.Datas.Count ? table.Datas[index] as Buildings : null;
    }

    private static bool Ready(Device device, int tick, string key)
    {
        if (device.PlayerState != State.LOGGED || tick < 0) return false;
        device.AppliedConstructionCommands ??= new Dictionary<string, int>();
        return !device.AppliedConstructionCommands.TryGetValue(key, out int last) || tick > last;
    }

    private static void Record(Device device, string key, int tick) => device.AppliedConstructionCommands[key] = tick;

    internal static bool TryBuilding(Device device, int objectId, out JObject building, out Buildings definition)
    {
        building = null; definition = null;
        if (device.Player.homeBaseManager.jsonObject["buildings"] is not JArray buildings) return false;
        long index = (long)objectId - 500000000;
        if (index < 0 || index >= buildings.Count || buildings[(int)index] is not JObject b || b.Value<bool?>("hb_del") == true) return false;
        definition = Definition(b.Value<int>("data"));
        building = b;
        int level = b.Value<int?>("lvl") ?? -1;
        return definition != null && level >= 0 && level < definition.LevelCount;
    }

    private static int[] Cost(Buildings data, int target)
    {
        if (target < 0 || target >= data.LevelCount || data.BuildCost == null || target >= data.BuildCost.Length) return null;
        string[] cells = (data.BuildCost[target] ?? "").Split(',');
        // Native ResourceBundle strings: one cell is gold; three are wood/
        // stone/iron; five start with diamonds (e.g. a worker building).
        if (cells.Length != 1 && cells.Length != 3 && cells.Length != 5) return null;
        int[] result = new int[5];
        int start = cells.Length == 1 ? 1 : cells.Length == 3 ? 2 : 0;
        for (int i = 0; i < cells.Length; i++)
            if (!int.TryParse(cells[i], out result[start + i]) || result[start + i] < 0) return null;
        return result;
    }

    // Price missing amounts against the full REQUIRED amount, not against the
    // missing amount again. Native quantizes the ratio to 1/200 before pricing.
    private static long BundlePrice(int[] amounts, int[] required)
    {
        long result = amounts[0];
        for (int r = 1; r < amounts.Length; r++)
            if (amounts[r] > 0) result += GamePlayUtil.getResourceDiamondCost(3000000 + r, amounts[r], required[r], 0);
        return result;
    }

    private static bool Pay(Device device, Buildings data, int target, bool instant, bool buyMissing, int seconds)
    {
        int[] required = Cost(data, target);
        if (required == null) return false;
        var avatar = device.Player.Avatar;
        int[] wallet = { avatar.Resource_Diamonds, avatar.Resource_Resource1, avatar.Resource_Resource2,
            avatar.Resource_Resource3, avatar.Resource_Resource4 };
        int[] missing = new int[5];
        for (int r = 0; r < wallet.Length; r++)
        {
            if (wallet[r] < 0) return false;
            missing[r] = Math.Max(0, required[r] - wallet[r]);
        }
        if (buyMissing && required[0] > 0) return false; // native refuses buying premium currency
        long topup = buyMissing ? BundlePrice(missing, required) : 0;
        long materials = instant ? BundlePrice(required, required) : required[0];
        int speed = instant ? GamePlayUtil.getSpeedUpCostUpgradeBuildings(seconds, seconds) : 0;
        long diamonds = topup + materials + speed;
        if (diamonds > wallet[0]) return Reject(device, $"{data.Name}: needs {diamonds} diamonds, has {wallet[0]}");
        if (!instant && !buyMissing)
            for (int r = 1; r < wallet.Length; r++)
                if (wallet[r] < required[r]) return Reject(device, $"{data.Name}: insufficient resource {3000000 + r}; use 594 to buy the shortage");

        // Validate the whole operation before changing any wallet. Instant 502
        // buys the FULL bundle and leaves stored materials alone, even at zero.
        avatar.Resource_Diamonds = (int)(wallet[0] - diamonds);
        for (int r = 1; r < wallet.Length; r++)
        {
            long next = (long)wallet[r] + (buyMissing ? missing[r] : 0) - (instant ? 0 : required[r]);
            TraderService.SetResource(avatar, 3000000 + r, (int)next);
        }
        Logger.Write($"[Cost] player {avatar.UserID} {data.Name} target level {target + 1}: " +
            $"{(instant ? "instant purchase" : "resource payment")}; bundle gold {required[1]}, wood {required[2]}, stone {required[3]}, iron {required[4]}; " +
            $"diamonds -{diamonds} (instant bundle {(instant ? materials : 0)}, shortage {topup}, premium {(!instant ? required[0] : 0)}, construction {speed}); balance {avatar.Resource_Diamonds}");
        return true;
    }

    internal static bool Reject(Device device, string reason)
    {
        Logger.Write($"[Cost] player {device.Player.Avatar.UserID}: construction rejected: {reason}");
        return false;
    }

    internal static bool Purchase(Device device, Buildings data, int x, int y, bool instant, bool buyMissing, int tick)
    {
        string key = $"500/{data.Id}/{x}/{y}";
        if (!Ready(device, tick, key)) return false;
        int seconds = GamePlayUtil.BuildTimeToSeconds(data.Id, 0);
        if (!Pay(device, data, 0, instant, buyMissing, seconds)) return false;
        Record(device, key, tick);
        return true;
    }

    internal static void Track(Device device, int id, JObject b, int seconds, int tick, Buildings data)
    {
        device.ConstructionClocks ??= new Dictionary<int, Clock>();
        device.ConstructionClocks[id] = new Clock { Data = data.Id, Level = b.Value<int>("lvl"),
            Total = GamePlayUtil.BuildTimeToSeconds(data.Id, b.Value<int>("lvl")), End = (long)tick + (long)seconds * 60 };
    }

    private static int Remaining(Device device, int id, JObject b, int tick, out int total)
    {
        total = GamePlayUtil.BuildTimeToSeconds(b.Value<int>("data"), b.Value<int>("lvl"));
        if (device.ConstructionClocks?.TryGetValue(id, out Clock clock) == true &&
            clock.Data == b.Value<int>("data") && clock.Level == b.Value<int>("lvl"))
        {
            total = clock.Total;
            long left = Math.Max(0, clock.End - tick);
            return (int)Math.Min(int.MaxValue, (left + 59) / 60);
        }
        return Math.Max(0, b.Value<int?>("const_t") ?? 0);
    }

    private static void Finish(Device device, int id, JObject b, Buildings data)
    {
        b.Remove("const_t");
        device.ConstructionClocks?.Remove(id);
        int target = b.Value<int>("lvl");
        if (data.XpGain != null && target >= 0 && target < data.XpGain.Length)
            device.Player.Avatar.AvatarExp += data.XpGain[target];
    }

    internal static bool Upgrade(Device device, int id, bool instant, bool buyMissing, int tick)
    {
        string key = $"502/{id}";
        if (!Ready(device, tick, key) || !TryBuilding(device, id, out JObject b, out Buildings data)) return false;
        if (b["const_t"] != null && Remaining(device, id, b, tick, out _) > 0)
            return Reject(device, "building is still under construction");
        int current = b.Value<int>("lvl"), target = current + 1;
        if (current < 0 || target >= data.LevelCount) return Reject(device, "invalid or maximum building level");
        int seconds = GamePlayUtil.BuildTimeToSeconds(data.Id, target);
        if (!Pay(device, data, target, instant, buyMissing, seconds)) return false;
        if (b["const_t"] != null) Finish(device, id, b, data);
        b["lvl"] = target;
        b.Remove("prot_t");
        if (instant || seconds <= 0) Finish(device, id, b, data);
        else
        {
            b["const_t"] = seconds;
            Track(device, id, b, seconds, tick, data);
        }
        Record(device, key, tick);
        Save(device, tick);
        return true;
    }

    internal static bool SpeedUp(Device device, int id, int tick)
    {
        string key = $"504/{id}";
        if (!Ready(device, tick, key) || !TryBuilding(device, id, out JObject b, out Buildings data) || b["const_t"] == null) return false;
        int remaining = Remaining(device, id, b, tick, out int total);
        int diamonds = GamePlayUtil.getSpeedUpCostUpgradeBuildings(remaining, total);
        if (device.Player.Avatar.Resource_Diamonds < diamonds) return Reject(device, "insufficient speedup diamonds");
        device.Player.Avatar.Resource_Diamonds -= diamonds;
        Finish(device, id, b, data);
        Record(device, key, tick);
        Logger.Write($"[Cost] SpeedUpConstruction player {device.Player.Avatar.UserID} {data.Name} ({id}): " +
            $"{remaining}/{total}s -> -{diamonds} diamonds; balance {device.Player.Avatar.Resource_Diamonds}; subtick {tick}");
        Save(device, tick);
        return true;
    }

    internal static void Save(Device device, int tick)
    {
        // Bring older countdowns forward before saving; only constructors with
        // a pinned clock use subticks. Other production timers retain wall time.
        var home = device.Player.homeBaseManager;
        home.AdvanceNonConstructionTimers();
        if (device.ConstructionClocks != null)
            foreach (var pair in new List<KeyValuePair<int, Clock>>(device.ConstructionClocks))
                if (TryBuilding(device, pair.Key, out JObject b, out Buildings data) && b["const_t"] != null)
                {
                    int left = Remaining(device, pair.Key, b, tick, out _);
                    if (left == 0) Finish(device, pair.Key, b, data);
                    else b["const_t"] = left;
                }
        home.jsonObject["hbLastSave"] = TimeManager.getLocalTimeStamp();
        home.SaveHomeBase();
        PlayerSaveMysqlMirror.Save(device.Player);
    }
}
