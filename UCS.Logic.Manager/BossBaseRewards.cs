using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Files.CSV_Logic;
using UCS.Logic.Enums;
using UCS.Packets;

namespace UCS.Logic.Manager;

// Native 30.125: takeLootSnapShot (0x2f68b9), EventData::getDrTerrorLootMultiplier
// (0x2c7b59), setLootForAttacker (0x2f7165). Boss rewards come from CSV Loot,
// not the server-designed ordinary-NPC bundle. See docs/BOSS_BASE_REWARDS.md.
internal static class BossBaseRewards
{
    internal sealed class Definition
    {
        internal int Tile, Stage;
        internal bool DrTEvent;
        internal Npcs Npc;
        internal int[] Loot;
    }

    internal sealed class Battle
    {
        internal int Tile, Stage;
        internal bool DrTEvent;
        internal int[] Loot;
    }

    internal static Definition ForTile(long playerId, int tile, int drTStage)
    {
        if (tile < 0 || CSVManager.Tables?.DataTables.TryGetValue(38, out var regions) != true) return null;
        int regionIndex = tile >> 8, nodeIndex = tile & 255;
        if (regionIndex >= regions.Datas.Count || regions.Datas[regionIndex] is not Regions region ||
            nodeIndex >= (region.Nodes?.Length ?? 0) ||
            (string.IsNullOrEmpty(region.Nodes[nodeIndex]) || !region.Nodes[nodeIndex].StartsWith("unique_npc_", StringComparison.Ordinal))) return null;

        // Keep this predicate identical to PlayerMapState's event-node activation.
        // Other accounts/islands retain the stock type-8 fixed boss node.
        bool activeDrT = playerId == ClientAvatar.HammermanTestPlayerId && tile == ClientAvatar.DrTTropicalTile;
        Npcs npc = activeDrT ? FindNpc("dummy_small_b") : FindNpcForFile(
            region.LevelFile != null && nodeIndex < region.LevelFile.Length ? region.LevelFile[nodeIndex] : null);
        if (npc == null) return null;
        int stage = activeDrT ? Math.Max(ClientAvatar.DrTFirstStage, Math.Min(ClientAvatar.DrTMaxStage, drTStage)) : 0;
        return new Definition { Tile = tile, Stage = stage, DrTEvent = activeDrT, Npc = npc,
            Loot = activeDrT ? EventLoot(npc, "DR_T_0", stage) : ParseLoot(npc.Loot) };
    }

    private static Npcs FindNpc(string name)
    {
        foreach (var row in CSVManager.Tables.DataTables[17].Datas)
            if (row is Npcs npc && npc.Name == name) return npc;
        return null;
    }

    private static Npcs FindNpcForFile(string file)
    {
        if (string.IsNullOrEmpty(file)) return null;
        foreach (var row in CSVManager.Tables.DataTables[17].Datas)
            if (row is Npcs npc && npc.LevelFile == file && !npc.IsEvent && !npc.IsCoop) return npc;
        return null;
    }

    internal static int[] ParseLoot(string text)
    {
        var loot = new int[5];
        string[] cells = (text ?? "").Split(',');
        if (cells.Length != loot.Length) return loot;
        for (int r = 1; r < loot.Length; r++)
            if (!int.TryParse(cells[r], NumberStyles.Integer, CultureInfo.InvariantCulture, out loot[r]) || loot[r] < 0)
                return new int[5];
        return loot; // never mint diamonds from normal battle resources
    }

    private static readonly Lazy<Dictionary<string, int[]>> EventCoefficients = new(LoadEvents);
    private static Dictionary<string, int[]> LoadEvents()
    {
        var result = new Dictionary<string, int[]>(StringComparer.Ordinal);
        string[] lines = File.ReadAllLines("Gamefiles/csv/events.csv");
        string[] header = CsvLine.Split(lines[0]);
        int name = Array.IndexOf(header, "Name");
        int[] columns = { Array.IndexOf(header, "R0"), Array.IndexOf(header, "R1"), Array.IndexOf(header, "R2") };
        for (int i = 2; i < lines.Length; i++)
        {
            string[] row = CsvLine.Split(lines[i]);
            if (row.Length != header.Length || string.IsNullOrEmpty(row[name])) continue;
            var coefficients = new int[3];
            for (int j = 0; j < columns.Length; j++) coefficients[j] = int.Parse(row[columns[j]], CultureInfo.InvariantCulture);
            result[row[name]] = coefficients;
        }
        return result;
    }

    internal static int[] EventLoot(Npcs npc, string eventName, int progress)
    {
        int[] loot = ParseLoot(npc.Loot);
        int[] c = EventCoefficients.Value[eventName];
        // Native adds one to progress inside getDrTerrorLootMultiplier. Use
        // the actual encoded node progress, not an assumed display stage.
        long n = (long)progress + 1;
        long multiplier = c[0] + n * (c[1] + n * c[2]);
        int divisor = Math.Max(1, npc.DefenseValue);
        for (int r = 1; r < loot.Length; r++) loot[r] = Clamp((long)loot[r] * multiplier / divisor);
        return loot;
    }

    internal static int[] ApplyBoost(int[] loot, int boost)
    {
        var result = new int[5];
        for (int r = 1; r < result.Length; r++) result[r] = Clamp(loot[r] + (long)loot[r] * Math.Max(0, boost) / 100);
        return result;
    }

    internal static void Arm(Device device, Definition definition)
    {
        if (definition == null || device.PlayerState != State.IN_BATTLE || !device.PendingBattleIsNpc ||
            device.PendingBattleIsCoop || device.PendingBattleIsHammermanDefence ||
            device.PendingBattleTargetId != definition.Tile) return;
        int boost = 0;
        if (device.Player.homeBaseManager.jsonObject["buildings"] is JArray buildings)
            foreach (JToken b in buildings)
                if (b["artifact"] is JObject a && a.Value<int?>("a") == 9 && b.Value<bool?>("hb_del") != true)
                    boost = Clamp((long)boost + Math.Max(0, a.Value<int?>("b") ?? 0) * (a.Value<int?>("t") > 0 ? 2L : 1L));
        device.PendingBossBattle = new Battle { Tile = definition.Tile, Stage = definition.Stage,
            DrTEvent = definition.DrTEvent, Loot = ApplyBoost(definition.Loot, boost) };
    }

    // Called only after the normal 14101 report has matched this active battle.
    internal static void CreditVictory(Device device)
    {
        Battle battle = device.PendingBossBattle;
        if (battle == null || device.PlayerState != State.IN_BATTLE || !device.PendingBattleIsNpc ||
            device.PendingBattleIsCoop || device.PendingBattleIsHammermanDefence ||
            device.PendingBattleTargetId != battle.Tile) return;
        ClientAvatar avatar = device.Player.Avatar;
        int[] caps = { 0, avatar.Cap_Resource1, avatar.Cap_Resource2, avatar.Cap_Resource3, avatar.Cap_Resource4 };
        for (int r = 1; r < battle.Loot.Length; r++)
        {
            int current = TraderService.GetResource(avatar, 3000000 + r);
            long next = (long)current + battle.Loot[r];
            // Zero capacity is a locked/full resource in the native client.
            next = Math.Max(current, Math.Min(Math.Max(0, caps[r]), next));
            TraderService.SetResource(avatar, 3000000 + r, Clamp(next));
        }
        if (battle.DrTEvent && avatar.DrTStage == battle.Stage) avatar.AdvanceDrTStage();
        Logger.Write($"[BossReward] tile {battle.Tile}, stage {battle.Stage}: +{NpcTileLoot.Describe(battle.Loot)} (native CSV/event reward, storage caps applied).");
    }

    private static int Clamp(long value) => (int)Math.Max(0, Math.Min(int.MaxValue, value));
}
