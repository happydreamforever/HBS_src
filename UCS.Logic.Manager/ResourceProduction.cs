using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Files.CSV_Logic;

namespace UCS.Logic.Manager;

// The client stores a countdown to FULL, not a count of available resources.
// A missing timer starts empty; res_time == 0 means full (libg 30.125,
// LogicResourceProductionComponent::load/getResourceCount/decreaseResources).
internal static class ResourceProduction
{
    internal sealed class Stock
    {
        internal JObject Building;
        internal int Index, Resource, Rate, Capacity, Remaining;
        internal int FillTime => (int)Math.Min(int.MaxValue, (long)Capacity * 3600 / Rate);
        internal int Count => CountAt(Remaining);

        private int CountAt(int remaining)
        {
            if (remaining == 0) return Capacity;
            int elapsed = Math.Max(0, FillTime - remaining);
            // Match the client's separate integer hour/minute/second terms.
            return (int)Math.Min(Capacity, (long)(elapsed / 3600) * Rate +
                (long)(elapsed % 3600 / 60) * Rate / 60 + (long)(elapsed % 60) * Rate / 3600);
        }

        internal void Decrease(int amount, long now)
        {
            if (amount > 0)
            {
                int left = Math.Max(0, Count - amount);
                int hours = left / Rate, rest = left % Rate;
                int minutes = (int)((long)rest * 60 / Rate);
                int seconds = (int)((rest - (long)minutes * Rate / 60) * 3600 / Rate);
                Remaining = Math.Max(0, FillTime - hours * 3600 - minutes * 60 - seconds);
            }
            Stamp(now);
        }

        internal void Stamp(long now)
        {
            Building["res_time"] = Remaining;
            // These pins are used by existing saves/tools. Keep them consistent
            // with the new timer so a later save cannot resurrect the old stock.
            Building["res_stamp_ms"] = now * 1000;
            Building["res_pin"] = (long)Remaining * 60;
            Building["res_pin_sub"] = 0;
        }
    }

    internal static List<Stock> Read(JObject home, long now)
    {
        var result = new List<Stock>();
        if (home?["buildings"] is not JArray buildings) return result;
        long lastSave = Number(home, "hbLastSave");
        for (int index = 0; index < buildings.Count; index++)
        {
            if (buildings[index] is not JObject building || building.Value<bool?>("hb_del") == true) continue;
            int gid = (int)Number(building, "data"), level = (int)Number(building, "lvl");
            if (!SaveSanitizer.Resolves(gid, 1) || CSVManager.Tables.GetWithGlobalID(gid) is not Buildings data ||
                level < 0 || level >= (data.ResourcePerHour?.Length ?? 0) || level >= (data.ResourceMax?.Length ?? 0)) continue;
            int resource = Array.IndexOf(new[] { "Resource1", "Resource2", "Resource3", "Resource4" }, data.ProducesResource) + 1;
            if (resource == 0 || data.ResourcePerHour[level] <= 0 || data.ResourceMax[level] <= 0) continue;
            int boost = ProductionBoost(buildings, resource);
            var stock = new Stock { Building = building, Index = index, Resource = resource,
                Rate = Boost(data.ResourcePerHour[level], boost), Capacity = Boost(data.ResourceMax[level], boost) };
            long stamp = Number(building, "res_stamp_ms") / 1000;
            if (stamp <= 0) stamp = lastSave > 0 ? lastSave : now;
            long elapsed = Math.Max(0, now - stamp);
            // New buildings have no timer: start empty rather than awarding
            // production from before they existed. Construction pauses production.
            long remaining = building["res_time"] == null ? stock.FillTime : Number(building, "res_time");
            remaining = Math.Max(0, Math.Min(stock.FillTime, remaining));
            if (Number(building, "const_t") > 0) continue;
            stock.Remaining = (int)Math.Max(0, remaining - (building["res_time"] == null ? 0 : elapsed));
            result.Add(stock);
        }
        return result;
    }

    internal static void Advance(JObject home, long now)
    {
        foreach (Stock stock in Read(home, now)) stock.Stamp(now);
    }

    private static int Boost(int value, int percentage) => (int)Math.Min(int.MaxValue, (long)value * (100L + percentage) / 100);

    private static int ProductionBoost(JArray buildings, int resource)
    {
        long boost = 0;
        foreach (JToken b in buildings)
        {
            if (b is not JObject placed || placed.Value<bool?>("hb_del") == true || placed["artifact"] is not JObject artifact) continue;
            long effect = Number(artifact, "a");
            // Native refreshArtifactBoosts: a=0..3 resource-specific, a=11 all resources.
            if (effect == resource - 1 || effect == 11)
                boost += Math.Max(0, Number(artifact, "b")) * (Number(artifact, "t") > 0 ? 2 : 1);
        }
        return (int)Math.Min(10000, boost);
    }

    internal static long Number(JObject value, string key)
    {
        JToken token = value?[key];
        return token?.Type == JTokenType.Integer && long.TryParse(token.ToString(), out long number) ? number : 0;
    }
}
