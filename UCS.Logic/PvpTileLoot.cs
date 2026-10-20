using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Logic.Enums;
using UCS.Logic.Manager;
using UCS.Packets;

namespace UCS.Logic;

internal static class PvpTileLoot
{
    private static readonly string[] Names = { "", "Gold", "Wood", "Stone", "Iron" };
    // Display fallback only while the holder is being modified. Never settle a
    // cached quote: collection/spending/other attacks can all change the pool.
    private static readonly ConcurrentDictionary<long, int[]> Quotes = new ConcurrentDictionary<long, int[]>();

    private sealed class Holder
    {
        internal long Id;
        internal ClientAvatar Avatar;
        internal JObject Pp, Home;
        internal int Get(int resource) => Avatar != null ? Math.Max(0, TraderService.GetResource(Avatar, 3000000 + resource)) :
            (int)Math.Max(0, Math.Min(int.MaxValue, ResourceProduction.Number(Pp["Resources"] as JObject, Names[resource])));
        internal void Set(int resource, int amount)
        {
            if (Avatar != null) TraderService.SetResource(Avatar, 3000000 + resource, amount);
            else ((JObject)Pp["Resources"])[Names[resource]] = amount;
        }
        internal void Save()
        {
            // As with VictoryPointManager, disk saves are authoritative. Update
            // both the live objects and the files; logout then preserves losses.
            Directory.CreateDirectory("Saves/pp");
            Directory.CreateDirectory("Saves/level");
            File.WriteAllText($"Saves/level/{Id}.json", Home.ToString());
            File.WriteAllText($"Saves/pp/{Id}.json", Avatar != null ? Avatar.SaveTOJSONHBVer : Pp.ToString());
        }
    }

    private static Holder Load(long id)
    {
        if (ResourcesManager.m_vInMemoryLevels.TryGetValue(id, out Level live))
            return new Holder { Id = id, Avatar = live.Avatar, Home = live.homeBaseManager.jsonObject };
        string ppPath = $"Saves/pp/{id}.json", homePath = $"Saves/level/{id}.json";
        if (!File.Exists(ppPath) || !File.Exists(homePath)) return null;
        var holder = new Holder { Id = id, Pp = JObject.Parse(File.ReadAllText(ppPath)), Home = JObject.Parse(File.ReadAllText(homePath)) };
        return holder.Pp["Resources"] is JObject ? holder : null;
    }

    private static int[] Quote(Holder holder, long now)
    {
        long[] available = new long[5];
        for (int r = 1; r <= 4; r++) available[r] = holder.Get(r);
        foreach (var stock in ResourceProduction.Read(holder.Home, now)) available[stock.Resource] += stock.Count;
        var result = new int[5];
        // The server's existing 20% policy applies to every owned normal
        // resource, including producers. Diamonds never enter this pool.
        for (int r = 1; r <= 4; r++) result[r] = (int)Math.Min(int.MaxValue, available[r] / 5);
        return result;
    }

    internal static int[] ForOpponent(long viewerId, long opponentId, bool destroyed)
    {
        if (destroyed || opponentId <= 0 || viewerId == opponentId) return new int[5];
        object sync = ResourcesManager.GetPlayerLock(opponentId);
        if (!Monitor.TryEnter(sync))
            return Quotes.TryGetValue(opponentId, out int[] old) ? (int[])old.Clone() : new int[5];
        try
        {
            Holder holder = Load(opponentId);
            int[] result = holder == null ? new int[5] : Quote(holder, TimeManager.getLocalTimeStamp());
            Quotes[opponentId] = result;
            return (int[])result.Clone();
        }
        catch (Exception ex) when (ex is IOException || ex is Newtonsoft.Json.JsonException)
        {
            Logger.WriteWarning($"[PvpTileLoot] cannot quote holder {opponentId}: {ex.Message}");
            return new int[5];
        }
        finally { Monitor.Exit(sync); }
    }

    // Device.Process already holds the attacker lock. Never block acquiring a
    // second player lock here: reciprocal attacks otherwise deadlock. Defer a
    // contended return, then take the pair in id order outside the packet lock.
    internal static void WithDefenderLock(Device device, Action settle)
    {
        ClientAvatar owner = device.Player.Avatar;
        long attacker = owner.UserID, defender = device.PendingBattleTargetId, version = device.PendingBattleVersion;
        object first = ResourcesManager.GetPlayerLock(attacker), second = ResourcesManager.GetPlayerLock(defender);
        lock (first)
        {
            if (Monitor.TryEnter(second))
            {
                try { settle(); } finally { Monitor.Exit(second); }
                return;
            }
        }
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                lock (attacker < defender ? first : second)
                lock (attacker < defender ? second : first)
                {
                    if (ReferenceEquals(device.Player?.Avatar, owner) && device.PendingBattleVersion == version &&
                        device.PlayerState == State.IN_BATTLE && device.PendingBattleTargetId == defender) settle();
                }
            }
            catch (Exception ex) { Logger.WriteError($"[PvpTileLoot] deferred return failed: {ex.Message}"); }
        });
    }

    // Called under BOTH player locks, and only for a confirmed PvP victory.
    internal static int[] Transfer(Device device)
    {
        ClientAvatar attacker = device.Player.Avatar;
        long defenderId = device.PendingBattleTargetId;
        if (device.PlayerState != State.IN_BATTLE || !device.PendingBattleBonusEligible ||
            device.PendingBattleIsNpc || device.PendingBattleIsCoop || device.PendingBattleIsHammermanDefence ||
            defenderId <= 0 || defenderId == attacker.UserID) return new int[5];
        Holder holder = Load(defenderId);
        if (holder == null) return new int[5];
        long now = TimeManager.getLocalTimeStamp();
        int[] loot = Quote(holder, now);
        var producers = ResourceProduction.Read(holder.Home, now);
        for (int r = 1; r <= 4; r++)
        {
            int stored = holder.Get(r);
            int fromWallet = Math.Min(loot[r], stored / 5);
            holder.Set(r, stored - fromWallet);
            int remaining = loot[r] - fromWallet;
            foreach (var stock in producers)
            {
                if (stock.Resource != r) continue;
                int taken = Math.Min(remaining, stock.Count);
                stock.Decrease(taken, now);
                remaining -= taken;
            }
        }
        holder.Save();
        Quotes.TryRemove(defenderId, out _);
        int[] caps = { 0, attacker.Cap_Resource1, attacker.Cap_Resource2, attacker.Cap_Resource3, attacker.Cap_Resource4 };
        for (int r = 1; r <= 4; r++)
        {
            int current = TraderService.GetResource(attacker, 3000000 + r);
            long total = (long)current + loot[r];
            // A raid cannot lower an already-over-cap wallet.
            if (caps[r] > 0) total = Math.Max(current, Math.Min(caps[r], total));
            TraderService.SetResource(attacker, 3000000 + r, (int)Math.Min(int.MaxValue, total));
        }
        Logger.Write($"[PvpTileLoot] player {attacker.UserID} raided {defenderId}: {NpcTileLoot.Describe(loot)} (wallet + uncollected production; caps applied).");
        return loot;
    }

    internal static int Collect(Device device, int buildingId)
    {
        if (device.PlayerState != State.LOGGED || buildingId < 500000000 || buildingId >= 501000000) return 0;
        ClientAvatar avatar = device.Player.Avatar;
        lock (ResourcesManager.GetPlayerLock(avatar.UserID))
        {
            JObject home = device.Player.homeBaseManager.jsonObject;
            long now = TimeManager.getLocalTimeStamp();
            var stock = ResourceProduction.Read(home, now).Find(s => s.Index == buildingId - 500000000);
            if (stock == null) return 0;
            int[] caps = { 0, avatar.Cap_Resource1, avatar.Cap_Resource2, avatar.Cap_Resource3, avatar.Cap_Resource4 };
            int current = TraderService.GetResource(avatar, 3000000 + stock.Resource);
            int amount = Math.Min(stock.Count, Math.Max(0, caps[stock.Resource] - current));
            stock.Decrease(amount, now);
            TraderService.SetResource(avatar, 3000000 + stock.Resource, current + amount);
            new Holder { Id = avatar.UserID, Avatar = avatar, Home = home }.Save();
            Quotes.TryRemove(avatar.UserID, out _);
            return amount;
        }
    }
}
