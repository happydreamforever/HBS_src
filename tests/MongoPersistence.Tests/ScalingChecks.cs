using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Sockets;
using MongoDB.Bson;
using MongoDB.Driver;
using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Database;
using UCS.Helpers;
using UCS.Logic;
using UCS.Logic.Clan;
using UCS.Logic.Manager;
using UCS.Packets;

namespace MongoPersistence.Tests;

internal static class ScalingChecks
{
    private static long Commands => MongoMetrics.Snapshot()["commands_started"];

    internal static void Run(Action<bool, string> check)
    {
        var explicitSettings = Mongo.CreateSettings("mongodb://127.0.0.1:27017/?maxPoolSize=7&minPoolSize=2&maxConnecting=3&waitQueueTimeoutMS=123&connectTimeoutMS=234&socketTimeoutMS=345&serverSelectionTimeoutMS=456");
        check(explicitSettings.MaxConnectionPoolSize == 7 && explicitSettings.MinConnectionPoolSize == 2
            && explicitSettings.MaxConnecting == 3 && explicitSettings.WaitQueueTimeout.TotalMilliseconds == 123
            && explicitSettings.ConnectTimeout.TotalMilliseconds == 234 && explicitSettings.SocketTimeout.TotalMilliseconds == 345
            && explicitSettings.ServerSelectionTimeout.TotalMilliseconds == 456, "Explicit URI pool/deadline settings are preserved");

        const long id = 17001;
        string avatar = new JObject { ["PlayerID"] = id, ["PlayerName"] = "scaling" }.ToString();
        long before = Commands;
        for (int i = 0; i < 20; i++) GameStateStore.WritePlayer(id, avatar, "{}");
        long saveCommands = Commands - before;
        check(saveCommands == 20, "20 existing-range saves issue 20 writes, without counter commands");
        GameStateStore.ReserveId("scaling-check", 500);
        before = Commands;
        for (int i = 0; i < 20; i++) GameStateStore.ReserveId("scaling-check", 500);
        check(Commands == before && GameStateStore.NextId("scaling-check") == 501,
            "Acknowledged counter floors suppress redundant reservations without changing allocation");

        // Both large player components must still be reclaimed when projected
        // old-image metadata is returned. Replacing just one preserves the other.
        var largeAvatar = JObject.Parse(avatar);
        largeAvatar["payload"] = new string('a', 5 * 1024 * 1024);
        string largeHome = new JObject { ["payload"] = new string('h', 5 * 1024 * 1024) }.ToString();
        GameStateStore.WritePlayer(id, largeAvatar.ToString(), largeHome);
        check(GameStateStore.HasValidPlayer(id), "Login validation verifies chunked player components");
        var chunks = Mongo.Database.GetCollection<BsonDocument>("GameStateChunks");
        var avatarKey = new BsonDocument("Key", $"Saves/pp/{id}.json");
        var homeKey = new BsonDocument("Key", $"Saves/level/{id}.json");
        check(chunks.CountDocuments(avatarKey) > 0 && chunks.CountDocuments(homeKey) > 0, "Both player components use chunks");
        GameStateStore.SaveAvatar(id, avatar);
        check(chunks.CountDocuments(avatarKey) == 0 && chunks.CountDocuments(homeKey) > 0, "Projected component update reclaims only the replaced avatar");
        GameStateStore.WritePlayer(id, avatar, "{}");
        check(chunks.CountDocuments(homeKey) == 0, "Projected paired update reclaims the previous home chunks");

        // One cursor for 1,000 avatars; a large home must not ride along.
        var rows = Enumerable.Range(20100, 1000).Select(player => new BsonDocument
        {
            ["_id"] = (long)player, ["PlayerId"] = (long)player,
            ["Avatar"] = new BsonDocument { ["PlayerID"] = (long)player, ["PlayerName"] = "rank", ["VictoryPoint"] = player },
            ["Home"] = new BsonDocument("payload", player == 20100 ? new string('x', 5 * 1024 * 1024) : "")
        }).ToList();
        Mongo.Players.InsertMany(rows);
        AllianceManager.All(); // Initialize unrelated domain metadata before measuring.
        before = Commands;
        var streamedIds = GameStateStore.ReadPlayerAvatars().Select(json => JObject.Parse(json).Value<long>("PlayerID"))
            .Where(player => player >= 20100 && player < 21100).OrderBy(player => player).ToArray();
        long streamingCommands = Commands - before;
        check(streamedIds.SequenceEqual(Enumerable.Range(20100, 1000).Select(player => (long)player)),
            "The streaming avatar cursor returns every benchmark player exactly once");
        check(streamingCommands <= 6, "A 1,000-avatar scan uses bounded cursor batches");
        before = Commands;
        var clock = Stopwatch.StartNew();
        var entries = RankingListManager.BuildEntries(RankingListManager.RankingTypeGlobalVp, 0, null);
        clock.Stop();
        long rankingCommands = Commands - before;
        var expectedTopIds = Enumerable.Range(20100, 1000).OrderByDescending(player => player)
            .Take(RankingListManager.MaxEntries).Select(player => (long)player).ToArray();
        check(entries.Count == RankingListManager.MaxEntries && entries.Select(entry => entry.PlayerID).SequenceEqual(expectedTopIds),
            "The leaderboard returns the configured top entries in descending victory-point order");
        check(entries.Select((entry, index) => entry.Score == entry.PlayerID && entry.Order == index + 1).All(value => value),
            "Leaderboard scores and one-based ranks match the highest-scoring benchmark players");
        check(rankingCommands <= 6, "A 1,000-player ranking uses cursor batches instead of one read per player");
        Mongo.Players.DeleteMany(new BsonDocument("PlayerId", new BsonDocument { ["$gte"] = 20100L, ["$lt"] = 21100L }));

        // Real hydrated players exercise bounded autosave and per-item failure
        // isolation; a stale snapshot cannot overwrite a replacement Level.
        if (CSVManager.Tables == null)
        {
            CSVManager.Tables = new UCS.Files.Gamefiles();
            CSVManager.Tables.Initialize(new UCS.Files.Table("Gamefiles/csv/resources.csv"), 3);
        }
        // This persistence fixture has no region catalog. The production
        // normalizer explicitly supports an empty table; map gameplay is not
        // under test here (the fixture still uses the actual resources CSV).
        CSVManager.Tables.DataTables[38] = null;
        Level Make(long player)
        {
            JObject seed = JObject.Parse(GameStateStore.ReadAssetOrState("Gamefiles/starting_pp.json"));
            seed["PlayerID"] = player;
            GameStateStore.WritePlayer(player, seed.ToString(), GameStateStore.ReadAssetOrState("Gamefiles/level/starting_home.json"));
            return new Level(player, "scaling-token");
        }
        Level first = Make(17002), second = Make(17003);
        var manager = new DatabaseManager();
        Level loaded = manager.GetAccount(17003);
        check(loaded.Avatar.UserID == 17003 && manager.GetAccount(17999) == null, "Snapshot account hydration and missing-account behavior are preserved");
        ResourcesManager.m_vInMemoryLevels[17002] = first;
        ResourcesManager.m_vInMemoryLevels[17003] = second;
        var oldWorkers = ConfigurationManager.AppSettings.TryGetValue("MongoAutosaveWorkers", out string workers) ? workers : null;
        try
        {
            ConfigurationManager.AppSettings["MongoAutosaveWorkers"] = "1";
            JObject originalHome = first.homeBaseManager.jsonObject;
            first.homeBaseManager.jsonObject = null; // Deliberate first-item failure.
            second.Avatar.Resource_Diamonds = 2345;
            try { manager.Save(new List<Level> { first, second }); throw new InvalidOperationException("Expected a failed batch"); }
            catch (AggregateException error) { check(error.InnerExceptions.Count == 1, "Failed autosave batches report the failing item"); }
            first.homeBaseManager.jsonObject = originalHome;
            GameStateStore.TryReadPlayer(17003, out string saved, out _);
            check(JObject.Parse(saved)["Resources"].Value<int>("Diamond") == 2345, "A bad first player does not starve later saves");
            Level replacement = new Level(17003, "replacement");
            ResourcesManager.m_vInMemoryLevels[17003] = replacement;
            second.Avatar.Resource_Diamonds = 9999;
            manager.Save(new List<Level> { second });
            GameStateStore.TryReadPlayer(17003, out saved, out _);
            check(JObject.Parse(saved)["Resources"].Value<int>("Diamond") == 2345, "Superseded autosave snapshots cannot overwrite the current session");
            ResourcesManager.m_vInMemoryLevels.TryRemove(17003, out _);
            manager.Save(new List<Level> { second });
            GameStateStore.TryReadPlayer(17003, out saved, out _);
            check(JObject.Parse(saved)["Resources"].Value<int>("Diamond") == 2345, "Logged-out snapshots are skipped by autosave");
        }
        finally
        {
            ResourcesManager.m_vInMemoryLevels.TryRemove(17002, out _);
            ResourcesManager.m_vInMemoryLevels.TryRemove(17003, out _);
            if (oldWorkers == null) ConfigurationManager.AppSettings.Remove("MongoAutosaveWorkers");
            else ConfigurationManager.AppSettings["MongoAutosaveWorkers"] = oldWorkers;
        }

        using (var oldSocket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
        using (var newSocket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
        {
            var oldDevice = new Device(oldSocket);
            var newDevice = new Device(newSocket);
            ResourcesManager.LogPlayerIn(first, oldDevice);
            var replacement = new Level(17002, "replacement");
            ResourcesManager.LogPlayerIn(replacement, newDevice);
            check(ResourcesManager.FindOnlinePlayer(17002) == replacement && ResourcesManager.GetOnlinePlayerCount() == 1
                && ResourcesManager.IsPlayerOnline(replacement) && !ResourcesManager.IsPlayerOnline(first),
                "Indexed online lookup replaces old sessions without retaining Level twins");
            ResourcesManager.LogPlayerOut(first);
            check(ResourcesManager.FindOnlinePlayer(17002) == replacement, "Stale logout cannot remove the replacement session");
            ResourcesManager.m_vOnlinePlayers.Clear();
            ResourcesManager.m_vInMemoryLevels.TryRemove(17002, out _);
        }
        Console.WriteLine($"SCALING: 20 saves={saveCommands} Mongo commands; 1000-avatar scan={streamingCommands} cursor commands; top-{RankingListManager.MaxEntries} ranking={rankingCommands} cursor commands, {clock.ElapsedMilliseconds}ms (local fixture, not a capacity result).");
    }
}
