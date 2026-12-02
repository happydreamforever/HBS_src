using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MongoDB.Bson;
using MongoDB.Driver;
using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Database;
using UCS.Logic;
using UCS.Logic.Manager;
using UCS.Logic.DataSlots;

namespace MongoPersistence.Tests;

// Checks for the login-scalability work: per-player PvP documents (no global
// blob/lock/scan), the cached player-id catalog, projection reads, the ranking
// snapshot cache and change-only autosave.
internal static class LoginScalabilityChecks
{
    private static long Commands => MongoMetrics.Snapshot()["commands_started"];

    private static (JObject Avatar, JObject Home) ReadPair(long id)
    {
        GameStateStore.TryReadPlayer(id, out string a, out string h);
        return (JObject.Parse(a), JObject.Parse(h));
    }

    private static string Avatar(long id, int level = 5, int vp = 120, string name = null) =>
        new JObject { ["PlayerID"] = id, ["PlayerName"] = name ?? ("scale" + id), ["Level"] = level, ["VictoryPoint"] = vp }.ToString();

    internal static void Run(Action<bool, string> check)
    {
        // ---- player id catalog ------------------------------------------------
        const long baseId = 410000;
        for (int i = 0; i < 40; i++) GameStateStore.WritePlayer(baseId + i, Avatar(baseId + i), "{}");
        var rng = new Random(7);
        long any = GameStateStore.PickRandomPlayerId(id => id >= baseId && id < baseId + 40, rng);
        check(any >= baseId && any < baseId + 40, "Catalog picks a random saved player without scanning per call");
        long before = Commands;
        for (int i = 0; i < 200; i++) GameStateStore.PickRandomPlayerId(id => id >= baseId, rng);
        check(Commands == before, "200 opponent picks issue no Mongo commands");
        GameStateStore.WritePlayer(baseId + 900, Avatar(baseId + 900), "{}");
        check(GameStateStore.PickRandomPlayerId(id => id == baseId + 900, rng) == baseId + 900,
            "A player created after the catalog was built is pickable immediately");

        // ---- PvP: per-player documents -----------------------------------------
        PvpTargetStore.ResetCachesForTests();
        long victim = baseId + 100;
        GameStateStore.WritePlayer(victim, Avatar(victim), "{}");
        before = Commands;
        PvpTargetStore.EnsurePlayer(victim);
        long ensureCommands = Commands - before;
        check(ensureCommands <= 3, "Seeding a PvP entry costs at most a read and one small write (" + ensureCommands + " commands)");
        check(Mongo.Database.GetCollection<BsonDocument>("PvpTargets").CountDocuments(new BsonDocument("_id", victim)) == 1,
            "The placement is stored as its own PvpTargets document");
        check(!GameStateStore.TryReadAllText("Saves/pvp_targets.json", out _), "No global pvp_targets blob is written");
        before = Commands;
        for (int i = 0; i < 50; i++) { PvpTargetStore.TileFor(victim); PvpTargetStore.OpponentFor(victim, PvpTargetStore.DefaultTile); }
        check(Commands == before, "Repeated tile/opponent reads are served from the per-player cache");

        // Many players seeded concurrently: each ends with its own valid entry.
        long[] crowd = Enumerable.Range(0, 200).Select(i => baseId + 200 + i).ToArray();
        foreach (long id in crowd) GameStateStore.WritePlayer(id, Avatar(id), "{}");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Parallel.ForEach(crowd, new ParallelOptions { MaxDegreeOfParallelism = 32 }, id => PvpTargetStore.EnsurePlayer(id));
        bool all = crowd.All(id => PvpTargetStore.TileFor(id) == PvpTargetStore.DefaultTile
            && PvpTargetStore.OpponentFor(id, PvpTargetStore.DefaultTile) >= 100000);
        check(all, "200 concurrent first logins each get a seeded placement (" + sw.ElapsedMilliseconds + " ms)");
        PvpTargetStore.ResetCachesForTests();
        check(crowd.All(id => PvpTargetStore.TileFor(id) == PvpTargetStore.DefaultTile), "Placements are durable: a cold cache reads them back from Mongo");

        // Legacy blob entries migrate on first touch.
        long legacyPlayer = baseId + 500;
        GameStateStore.WritePlayer(legacyPlayer, Avatar(legacyPlayer), "{}");
        GameStateStore.WriteAllText("Saves/pvp_targets.json", new JObject
        {
            ["players"] = new JObject
            {
                [legacyPlayer.ToString()] = new JObject { ["tile"] = 512, ["tiles"] = new JObject { ["512"] = new JObject { ["opponent"] = baseId + 3, ["destroyed"] = true } } }
            }
        }.ToString());
        PvpTargetStore.ResetCachesForTests();
        check(PvpTargetStore.OpponentFor(legacyPlayer, 512) == baseId + 3 && PvpTargetStore.IsDestroyed(legacyPlayer, 512),
            "A placement from the legacy global blob is read and migrated");
        GameStateStore.Delete("Saves/pvp_targets.json");
        PvpTargetStore.ResetCachesForTests();
        check(PvpTargetStore.OpponentFor(legacyPlayer, 512) == baseId + 3,
            "The migrated placement now lives in its own document (legacy blob no longer needed)");

        // ---- opponent profile: projection read ---------------------------------
        long target = baseId + 700;
        GameStateStore.WritePlayer(target, Avatar(target, level: 17, vp: 345, name: "Projected"), "{\"buildings\":[]}");
        PvpTargetStore.ResetCachesForTests();
        before = Commands;
        PvpTargetStore.OpponentProfile(target, out int level, out int vp);
        string name = PvpTargetStore.OpponentName(target);
        check(level == 17 && vp == 345 && name == "Projected", "Opponent profile reads level, victory points and name");
        check(Commands - before == 1, "Profile + name cost one projection read (" + (Commands - before) + " commands)");
        long legacyAvatar = baseId + 701;
        Mongo.Players.InsertOne(new BsonDocument { ["_id"] = legacyAvatar, ["PlayerId"] = legacyAvatar,
            ["AvatarJson"] = Avatar(legacyAvatar, 9, 77, "LegacyString"), ["HomeJson"] = "{}" });
        PvpTargetStore.ResetCachesForTests();
        PvpTargetStore.OpponentProfile(legacyAvatar, out level, out vp);
        check(level == 9 && vp == 77 && PvpTargetStore.OpponentName(legacyAvatar) == "LegacyString",
            "Profile falls back to a full read for legacy JSON-string avatars");
        check(PvpTargetStore.OpponentName(baseId + 799) == "Player " + (baseId + 799), "Unknown opponent keeps the default display name");

        // ---- ranking snapshot cache ---------------------------------------------
        RankingListManager.BuildEntries(RankingListManager.RankingTypeVp, 0, null);
        before = Commands;
        for (int i = 0; i < 25; i++) RankingListManager.BuildEntries(RankingListManager.RankingTypeVp, 0, null);
        check(Commands == before, "25 ranking requests inside the cache window issue no Mongo commands");

        // ---- change-only autosave ------------------------------------------------
        long saver = baseId + 800;
        string home = new JObject { ["hbLastSave"] = 100, ["obstacles"] = new JArray(), ["buildings"] = new JArray(new JObject { ["id"] = 1, ["lvl"] = 1, ["x"] = 3, ["y"] = 4 }) }.ToString();
        GameStateStore.WritePlayer(saver, Avatar(saver), home);
        var manager = new HomeBaseManager(saver, "autosave");
        var avatar = new ClientAvatar
        {
            UserID = saver, AvatarName = "autosave", homeBaseManager = manager, PlayerMap = new PlayerMapState(),
            BoatsInfo = new List<DataSlot>(), BoatLevel = new List<DataSlot>(), MissionCompleted = new List<DataSlot>(),
            CharacterLevel = new List<DataSlot>(), SpellLevel = new List<DataSlot>(), HeroAbilityLevel = new List<DataSlot>(),
            TrapLevel = new List<DataSlot>(), ArtifactBoosts = new List<DataSlot>(), HeroSelectedAbilities = new List<DataSlot>()
        };
        manager.Avatar = avatar;
        var online = new Level { Avatar = avatar, homeBaseManager = manager };
        manager.ProcessHomeBase();
        check(PlayerSaveMysqlMirror.SaveIfChanged(online), "The first autosave of a session writes the player");
        System.Threading.Thread.Sleep(1100); // let hbLastSave advance
        manager.ProcessHomeBase();
        before = Commands;
        check(!PlayerSaveMysqlMirror.SaveIfChanged(online) && Commands == before,
            "An unchanged player is skipped by autosave (only hbLastSave moved): no Mongo write");
        ((JObject)((JArray)manager.jsonObject["buildings"])[0])["lvl"] = 2;
        manager.ProcessHomeBase();
        check(PlayerSaveMysqlMirror.SaveIfChanged(online), "A changed building is written by the next autosave");
        check(ReadPair(saver).Home["buildings"][0].Value<int>("lvl") == 2, "The autosaved change is what Mongo holds");
        PlayerSaveMysqlMirror.Save(online);
        check(PlayerSaveMysqlMirror.SaveIfChanged(online), "After an explicit/logout save the next autosave rewrites once (fingerprint reset)");
    }
}
