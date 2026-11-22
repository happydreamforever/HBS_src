using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using MongoDB.Bson;
using MongoDB.Driver;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Database;
using UCS.Helpers;
using UCS.Logic;
using UCS.Logic.Clan;
using UCS.Logic.DataSlots;
using UCS.Logic.Manager;
using UCS.Packets;
using UCS.WebAPI;

namespace MongoPersistence.Tests;

internal static class Program
{
    private const long Player = 10001;
    private const long Friend = 10002;
    private const int Outpost = 777;
    private const long TraderPlayer = 13001;
    private const string Password = "integration-password-27";
    private const string MetaKey = "Saves/integration/meta.json";
    private const string LargeKey = "Saves/integration/large-array.json";
    private static int _assertions;
    private static string _stage;

    private static async Task<int> Main(string[] args)
    {
        try
        {
            _stage = args.Length == 0 ? "write" : args[0];
            ConfigureIsolatedDatabase(_stage != "startup-outage");
            string before = SaveFingerprint();
            if (_stage == "write" && Mongo.Database.ListCollectionNames().ToList().Count != 0)
                throw new InvalidOperationException("Write stage requires a completely empty disposable hbs_test_* database.");
            if (_stage == "startup-outage") await StartupUnavailableScenario();
            else
            {
                GameStateStore.Initialize();
                if (_stage == "write") await WriteScenario();
                else if (_stage == "read") RestartReadScenario();
                else if (_stage == "outage") await OutageScenario(args.Length > 1 ? args[1] : null);
                else throw new ArgumentException("Use write, read, outage <signal-file>, or startup-outage.");
            }
            Check(SaveFingerprint() == before, "No local Saves file was created, changed, or deleted");
            Console.WriteLine(JsonConvert.SerializeObject(new { stage = _stage, pass = true, assertions = _assertions }));
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"FAIL {_stage}: {error.GetType().Name}: {error.Message}");
            Console.Error.WriteLine(error.StackTrace);
            return 1;
        }
    }

    private static void ConfigureIsolatedDatabase(bool requireLiveMongo)
    {
        string uri = Environment.GetEnvironmentVariable("HBS_TEST_MONGO_URI");
        string database = Environment.GetEnvironmentVariable("HBS_TEST_MONGO_DATABASE");
        if (string.IsNullOrEmpty(uri) || string.IsNullOrEmpty(database)
            || !database.StartsWith("hbs_test_", StringComparison.Ordinal))
            throw new ArgumentException("Set HBS_TEST_MONGO_URI to a private loopback mongod and HBS_TEST_MONGO_DATABASE to a disposable hbs_test_* database.");
        MongoUrl url = MongoUrl.Create(uri);
        if (url.Servers.Any(server => server.Host != "127.0.0.1" && server.Host != "localhost" && server.Host != "::1"))
            throw new ArgumentException("Integration tests refuse non-loopback Mongo endpoints.");
        ConfigurationManager.AppSettings = new Dictionary<string, string>
        {
            ["MongoConnectionString"] = uri, ["MongoDatabaseName"] = database, ["LogLevel"] = "0",
            ["CacheServer"] = "false", ["startingLevel"] = "1", ["startingExp"] = "0",
            ["startingGems"] = "0", ["startingTrophies"] = "0", ["startingName"] = "integration"
        };
        // The production Mongo initializer reads the test-only settings above.
        if (requireLiveMongo) Mongo.Database.RunCommand<BsonDocument>(new BsonDocument("ping", 1));
    }

    private static void Check(bool condition, string reason)
    {
        if (!condition) throw new InvalidOperationException(reason);
        Interlocked.Increment(ref _assertions);
    }

    private static void Throws<T>(Action action, string reason) where T : Exception
    {
        try { action(); }
        catch (T) { Check(true, reason); return; }
        throw new InvalidOperationException(reason + " (no expected exception)");
    }

    private static void StorageFailure(Action action, string reason)
    {
        try { action(); }
        catch (Exception error) when (error is MongoException || error is TimeoutException)
        { Check(true, reason); return; }
        throw new InvalidOperationException(reason + " (Mongo failure was swallowed or a fallback was used)");
    }

    private static JObject Avatar(long id, int revision) => new JObject
    {
        ["PlayerID"] = id, ["PlayerName"] = "integration_" + id, ["Level"] = 5,
        ["VictoryPoint"] = 123, ["revision"] = revision,
        ["longValue"] = 9007199254740993L, ["Resources"] = new JObject { ["Gold"] = 200 },
        ["items"] = new JArray(1, "two", true, JValue.CreateNull())
    };

    private static JObject Home(int revision) => new JObject
    {
        ["revision"] = revision, ["seed"] = 12345, ["buildings"] = new JArray(),
        ["obstacles"] = new JArray(), ["traps"] = new JArray(), ["resource_ships"] = new JArray()
    };

    private static void Pair(long id, int revision) =>
        GameStateStore.WritePlayer(id, Avatar(id, revision).ToString(Formatting.None), Home(revision).ToString(Formatting.None));

    private static (JObject Avatar, JObject Home) ReadPair(long id)
    {
        Check(GameStateStore.TryReadPlayer(id, out string avatar, out string home), "Player pair exists");
        return (JObject.Parse(avatar), JObject.Parse(home));
    }

    private static async Task WriteScenario()
    {
        HttpLoginAndExpiry();
        Check(GameStateStore.NextId("player") >= 100000,
            "A fresh Mongo database allocates game accounts above the reserved system-shell range");
        ScalingChecks.Run(Check);
        GenericStateRoundTrips();
        PlayerPairSemantics();
        await AtomicPairAndEnsureConcurrency();
        CorruptAndLegacyPlayerDocuments();
        long maximumAllocated = await AuthAndSharedIds();
        long sparseOpponent = SparsePvpOpponentCatalog();
        TraderAcknowledgedPurchase();
        JObject meta = DomainState();
        meta["pvpOpponentId"] = sparseOpponent;
        meta["activityMaximumId"] = await ActivityAndAdminChatWrites();
        LegacyReadOnlyMigration();
        meta["lastAllocatedId"] = Math.Max(maximumAllocated, sparseOpponent);
        GameStateStore.WriteAllText(MetaKey, meta.ToString(Formatting.None));
        Console.WriteLine("PASS production BSON state, paired saves, concurrent allocation, auth, outposts, alliance and replay writes");
    }

    private static void HttpLoginAndExpiry()
    {
        PendingLoginCache.Record("fixture-expired-ip", 10001, "fixture-token");
        PendingLoginCache.PruneExpired(DateTime.UtcNow.AddMinutes(3));
        Check(!PendingLoginCache.TryConsume("fixture-expired-ip", out _, out _),
            "Expired pending logins are removed without a game connection");

        ConfigurationManager.AppSettings["WebApiAuthRequestsPerMinute"] = "2";
        try
        {
            var service = new AuthService(null);
            for (int i = 0; i < 30; i++)
            {
                int status;
                if ((i & 1) == 0) service.HandleLogin("{}", "fixture-shared-ip", out status);
                else service.HandleRegister("{}", "fixture-shared-ip", out status);
                Check(status == 400, "Login and registration remain available for repeated requests from the same IP");
            }
        }
        finally { ConfigurationManager.AppSettings.Remove("WebApiAuthRequestsPerMinute"); }
    }

    private static void GenericStateRoundTrips()
    {
        JToken expected = new JObject
        {
            ["integer"] = 17, ["long"] = long.MaxValue - 9,
            ["negative"] = long.MinValue + 9, ["decimal"] = 3.125,
            ["array"] = new JArray(1, "水", true, JValue.CreateNull(), new JObject { ["nested"] = new JArray(2, 3) })
        };
        GameStateStore.WriteAllText("Saves/integration/object.json", expected.ToString(Formatting.None));
        Check(JToken.DeepEquals(expected, JToken.Parse(GameStateStore.ReadAllText("Saves\\integration\\object.json"))), "BSON object, arrays, booleans, null and signed 64-bit values round trip");
        foreach (string json in new[] { "[]", "[1,2,{\"a\":9007199254740993}]", "null", "true", "123", "\"scalar\"" })
        {
            GameStateStore.WriteAllText("Config/integration/scalar.json", json);
            Check(JToken.DeepEquals(JToken.Parse(json), JToken.Parse(GameStateStore.ReadAllText("Config/integration/scalar.json"))), "Root arrays/scalars retain shape");
        }
        Check(!GameStateStore.TryReadAllText("Saves/local-only.json", out _), "Existing local Saves JSON is ignored");
        Throws<FileNotFoundException>(() => GameStateStore.ReadAllText("Saves/local-only.json"), "Missing Mongo state never reads local Saves JSON");
        Throws<FileNotFoundException>(() => GameStateStore.ReadAssetOrState("Saves/local-only.json"), "Asset fallback never applies to Saves");
        Throws<ArgumentException>(() => GameStateStore.WriteAllText("Saves/../escape.json", "{}"), "Parent traversal is rejected");
        Check(JObject.Parse(GameStateStore.ReadAssetOrState("Gamefiles/integration-seed.json")).Value<string>("source") == "immutable", "Immutable asset is a seed when Mongo key is absent");
        GameStateStore.WriteAllText("Gamefiles/integration-seed.json", "{\"source\":\"mongo\"}");
        Check(JObject.Parse(GameStateStore.ReadAssetOrState("Gamefiles/integration-seed.json")).Value<string>("source") == "mongo", "Mongo asset override takes precedence");
        GameStateStore.CreateAllText("Saves/integration/create-only.json", "{\"value\":1}");
        Throws<IOException>(() => GameStateStore.CreateAllText("Saves/integration/create-only.json", "{\"value\":2}"), "Create never overwrites existing state");
        Check(JObject.Parse(GameStateStore.ReadAllText("Saves/integration/create-only.json")).Value<int>("value") == 1, "Failed create preserves acknowledged value");
        GameStateStore.WriteAllText("Saves/integration/nested/child.json", "{}");
        Check(!GameStateStore.GetFiles("Saves/integration").Any(key => key.EndsWith("child.json")), "Directory listing excludes grandchildren");
        Check(GameStateStore.GetFiles("Saves/integration", "object.*").Length == 1, "Directory listing honors patterns");

        // Exceeds MongoDB's 16 MiB single-document limit, including a root array.
        string large = new JArray(new JObject { ["payload"] = new string('x', 18 * 1024 * 1024), ["long"] = 9007199254740993L }).ToString(Formatting.None);
        GameStateStore.WriteAllText(LargeKey, large);
        Check(GameStateStore.ReadAllText(LargeKey) == large, "Greater-than-16-MiB root array round trips through chunks");
        var chunks = Mongo.Database.GetCollection<BsonDocument>("GameStateChunks");
        Check(chunks.CountDocuments(new BsonDocument("Key", LargeKey)) >= 18, "Large payload is stored in multiple BSON-safe chunks");
        GameStateStore.WriteAllText("Saves/integration/chunk-cleanup.json", large);
        Check(chunks.CountDocuments(new BsonDocument("Key", "Saves/integration/chunk-cleanup.json")) > 0, "Replacement fixture created chunks");
        GameStateStore.WriteAllText("Saves/integration/chunk-cleanup.json", "{\"small\":true}");
        Check(chunks.CountDocuments(new BsonDocument("Key", "Saves/integration/chunk-cleanup.json")) == 0, "Committed inline replacement removes obsolete chunks");
        GameStateStore.Delete("Saves/integration/chunk-cleanup.json");
        Check(!GameStateStore.Exists("Saves/integration/chunk-cleanup.json"), "Generic state deletion persists");
        // JSON is under 4 MiB, but BSON's indexed array elements are much larger.
        string compact = "[" + string.Join(",", Enumerable.Repeat("0", 450000)) + "]";
        GameStateStore.WriteAllText("Saves/integration/compact-array.json", compact);
        Check(chunks.CountDocuments(new BsonDocument("Key", "Saves/integration/compact-array.json")) > 0,
            "Inline versus chunks uses actual BSON size for compact numeric arrays");
        Check(JArray.Parse(GameStateStore.ReadAllText("Saves/integration/compact-array.json")).Count == 450000,
            "Compact numeric array retains all elements after BSON-size based chunking");
    }

    private static void PlayerPairSemantics()
    {
        Pair(Player, 1);
        var pair = ReadPair(Player);
        Check(pair.Avatar.Value<int>("revision") == 1 && pair.Home.Value<int>("revision") == 1, "Initial pair is intact");
        Check(pair.Avatar.Value<long>("longValue") == 9007199254740993L, "Player 64-bit field is exact");
        GameStateStore.EnsurePlayer(Player, Avatar(Player, 999).ToString(), Home(999).ToString());
        pair = ReadPair(Player);
        Check(pair.Avatar.Value<int>("revision") == 1 && pair.Home.Value<int>("revision") == 1, "EnsurePlayer does not overwrite an existing pair");
        GameStateStore.SaveAvatar(Player, Avatar(Player, 2).ToString());
        pair = ReadPair(Player);
        Check(pair.Avatar.Value<int>("revision") == 2 && pair.Home.Value<int>("revision") == 1, "Avatar-only update preserves home");
        GameStateStore.SaveHome(Player, Home(3).ToString());
        pair = ReadPair(Player);
        Check(pair.Avatar.Value<int>("revision") == 2 && pair.Home.Value<int>("revision") == 3, "Home-only update preserves avatar");
        Check(JObject.Parse(GameStateStore.ReadAllText($"Saves/pp/{Player}.json")).Value<int>("revision") == 2, "Virtual avatar path resolves the paired document");
        Check(JObject.Parse(GameStateStore.ReadAllText($"Saves/level/{Player}.json")).Value<int>("revision") == 3, "Virtual home path resolves the same document");
        Throws<InvalidOperationException>(() => GameStateStore.SaveAvatar(11999, Avatar(11999, 1).ToString()), "Component writes cannot create partial players");
        Throws<InvalidOperationException>(() => GameStateStore.Delete($"Saves/level/{Player}.json"), "Single player component cannot be deleted");
        Throws<InvalidDataException>(() => GameStateStore.WritePlayer(Player, Avatar(Player + 1, 1).ToString(), Home(1).ToString()), "Mismatched avatar ID cannot overwrite a player");
        pair = ReadPair(Player);
        Check(pair.Avatar.Value<int>("revision") == 2 && pair.Home.Value<int>("revision") == 3, "Rejected write preserves both acknowledged components");
    }

    private static async Task AtomicPairAndEnsureConcurrency()
    {
        Pair(Player, 0);
        var jobs = new List<Task>();
        for (int writer = 1; writer <= 2; writer++)
        {
            int worker = writer;
            jobs.Add(Task.Run(() => { for (int i = 0; i < 40; i++) Pair(Player, worker * 1000 + i); }));
        }
        for (int reader = 0; reader < 2; reader++)
            jobs.Add(Task.Run(() =>
            {
                for (int i = 0; i < 120; i++)
                {
                    var pair = ReadPair(Player);
                    Check(pair.Avatar.Value<int>("revision") == pair.Home.Value<int>("revision"), "Concurrent readers never observe a torn avatar/home pair");
                }
            }));
        await Task.WhenAll(jobs);
        await Task.WhenAll(Enumerable.Range(0, 16).Select(revision => Task.Run(() =>
            GameStateStore.EnsurePlayer(Friend, Avatar(Friend, revision).ToString(), Home(revision).ToString()))));
        var ensured = ReadPair(Friend);
        Check(ensured.Avatar.Value<int>("revision") == ensured.Home.Value<int>("revision"), "Concurrent first creation commits one complete winning pair");
        Check(Mongo.Players.CountDocuments(new BsonDocument("PlayerId", Friend)) == 1, "Concurrent Ensure creates one player document");
        await Task.WhenAll(
            Task.Run(() => { for (int i = 0; i < 30; i++) GameStateStore.SaveAvatar(Friend, Avatar(Friend, i).ToString()); }),
            Task.Run(() => { for (int i = 0; i < 30; i++) GameStateStore.SaveHome(Friend, Home(i + 100).ToString()); }));
        ensured = ReadPair(Friend);
        Check(ensured.Avatar.Value<int>("revision") == 29 && ensured.Home.Value<int>("revision") == 129, "Concurrent component writers preserve each other's final update");
    }

    private static void CorruptAndLegacyPlayerDocuments()
    {
        Mongo.Players.InsertOne(new BsonDocument { ["_id"] = 11601L, ["PlayerId"] = 11601L, ["Avatar"] = BsonDocument.Parse(Avatar(11601, 1).ToString()) });
        Throws<InvalidDataException>(() => GameStateStore.TryReadPlayer(11601, out _, out _), "Existing incomplete pair is rejected");
        Throws<InvalidDataException>(() => GameStateStore.HasValidPlayer(11601), "Login validation rejects an incomplete pair");
        Throws<InvalidDataException>(() => new HomeBaseManager(11601, "synthetic"), "Home constructor does not replace an incomplete Mongo player with a default");
        GameStateStore.EnsurePlayer(11601, Avatar(11601, 2).ToString(), Home(2).ToString());
        Check(!Mongo.Players.Find(new BsonDocument("PlayerId", 11601L)).First().Contains("Home"), "Ensure does not overwrite corrupt existing data");
        Mongo.Players.DeleteOne(new BsonDocument("PlayerId", 11601L));
        Mongo.Players.InsertOne(new BsonDocument { ["_id"] = 11602L, ["PlayerId"] = 11602L, ["AvatarJson"] = "{broken", ["HomeJson"] = Home(1).ToString() });
        Throws<InvalidDataException>(() => GameStateStore.TryReadPlayer(11602, out _, out _), "Malformed legacy component JSON is rejected");
        Throws<InvalidDataException>(() => GameStateStore.HasValidPlayer(11602), "Login validation rejects malformed legacy components");
        Mongo.Players.DeleteOne(new BsonDocument("PlayerId", 11602L));
        Mongo.Players.InsertOne(new BsonDocument { ["_id"] = 11604L, ["PlayerId"] = 11604L,
            ["Avatar"] = BsonDocument.Parse(Avatar(99999, 1).ToString()), ["Home"] = BsonDocument.Parse(Home(1).ToString()) });
        Throws<InvalidDataException>(() => GameStateStore.HasValidPlayer(11604), "Login validation rejects a mismatched inline player ID");
        Mongo.Players.DeleteOne(new BsonDocument("PlayerId", 11604L));
        Mongo.Players.InsertOne(new BsonDocument { ["_id"] = 11603L, ["PlayerId"] = 11603L, ["AvatarJson"] = Avatar(11603, 7).ToString(), ["GameObjects"] = Home(7).ToString() });
        var pair = ReadPair(11603);
        Check(GameStateStore.HasValidPlayer(11603), "Login validation accepts valid legacy JSON components");
        Check(pair.Avatar.Value<int>("revision") == 7 && pair.Home.Value<int>("revision") == 7, "Existing Mongo JSON-string components remain readable");
        Check(GameStateStore.GetPlayerIds().Contains(11603L), "Player enumeration comes from Mongo records");
        Check(GameStateStore.GetFiles("Saves/pp").Contains("Saves/pp/11603.json"), "Legacy virtual save listing comes from Mongo records");
        Mongo.Players.InsertOne(new BsonDocument
        {
            ["_id"] = 12201L, ["PlayerId"] = 12202L,
            ["Avatar"] = BsonDocument.Parse(Avatar(12202, 8).ToString()), ["Home"] = BsonDocument.Parse(Home(8).ToString())
        });
        Check(!GameStateStore.TryReadPlayer(12201, out _, out _) && ReadPair(12202).Avatar.Value<long>("PlayerID") == 12202,
            "Explicit PlayerId takes precedence over a different numeric Mongo _id");
    }

    private static async Task<long> AuthAndSharedIds()
    {
        var auth = new AuthRepository("ignored-sql-connection");
        Check(auth.Register("Mixed_User", Password, out var first) == AuthRepository.RegisterResult.Ok, "Mongo register succeeds without SQL");
        Check(first != null && auth.Login("mixed_user", Password)?.Id == first.Id, "Username login is case insensitive");
        Check(auth.Login("Mixed_User", "wrong-password") == null, "Wrong password is rejected");
        Check(auth.VerifyToken(first.Id, first.PassToken), "Persisted token verifies");
        Check(!auth.VerifyToken(first.Id, "wrong-token"), "Wrong token is rejected");
        Check(auth.GetLastLoginById(first.Id).HasValue, "Login timestamp is persisted");
        Check(auth.Register("MIXED_USER", Password, out _) == AuthRepository.RegisterResult.UsernameTaken, "Case-only duplicate username is rejected");
        var attempts = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(() =>
            new AuthRepository(null).Register(i % 2 == 0 ? "Race_User" : "race_user", Password, out _))));
        Check(attempts.Count(value => value == AuthRepository.RegisterResult.Ok) == 1, "Concurrent case-insensitive registrations have exactly one winner");
        Check(attempts.Count(value => value == AuthRepository.RegisterResult.UsernameTaken) == 7, "Other concurrent registrations report UsernameTaken");

        const long importedId = 5000000123L;
        string hash = PasswordHasher.Hash(Password);
        Check(auth.ImportCredentialsJson(new JArray(new JObject { ["id"] = importedId, ["username"] = "Imported_User", ["password_hash"] = hash, ["pass_token"] = "synthetic-import-token" })) == 1, "Explicit credentials import succeeds");
        Check(auth.Login("IMPORTED_USER", Password)?.Id == importedId, "Imported 64-bit account ID is preserved on login");
        Check(auth.VerifyToken(importedId, "synthetic-import-token"), "Imported token is preserved");
        auth.ImportCredentialsJson(new JArray(new JObject { ["id"] = importedId, ["username"] = "Imported_User", ["password_hash"] = hash, ["pass_token"] = "synthetic-import-token" }));
        Check(auth.Login("Imported_User", Password)?.Id == importedId, "Repeating the same credential import is idempotent");
        try
        {
            auth.ImportCredentialsJson(new JArray(new JObject
            {
                ["id"] = importedId, ["username"] = "Imported_User",
                ["password_hash"] = PasswordHasher.Hash("superseded-legacy-password"),
                ["pass_token"] = "superseded-legacy-token"
            }));
        }
        catch (InvalidDataException) { /* A refused conflicting import is also a safe outcome. */ }
        Check(auth.Login("Imported_User", Password)?.Id == importedId
            && auth.VerifyToken(importedId, "synthetic-import-token"), "Legacy credential import cannot overwrite an existing password or token");
        Check(auth.Login("Imported_User", "superseded-legacy-password") == null
            && !auth.VerifyToken(importedId, "superseded-legacy-token"), "Rejected legacy credentials are never activated");
        Check(GameStateStore.NextId("player") > importedId, "Imported credential ID advances the shared allocator");
        Throws<InvalidDataException>(() => auth.ImportCredentialsJson(new JArray(new JObject { ["id"] = importedId + 1, ["username"] = "Imported_User", ["password_hash"] = hash, ["pass_token"] = "synthetic-import-token" })), "Import cannot remap an existing numeric account ID");
        ObjectId legacyObjectId = ObjectId.GenerateNewId();
        Mongo.Users.InsertOne(new BsonDocument { ["_id"] = legacyObjectId, ["Username"] = "Legacy_User", ["PasswordHash"] = hash, ["PassToken"] = "synthetic-legacy-token" });
        Throws<InvalidDataException>(() => auth.Login("Legacy_User", Password), "Legacy credentials without a numeric player ID require an explicit mapping");
        const long legacyMapped = importedId + 100;
        auth.ImportCredentialsJson(new JArray(new JObject { ["id"] = legacyMapped, ["username"] = "Legacy_User", ["password_hash"] = hash, ["pass_token"] = "synthetic-legacy-token" }));
        Check(auth.Login("Legacy_User", Password)?.Id == legacyMapped, "Explicit legacy mapping preserves its assigned player ID");
        Check(Mongo.Users.Find(new BsonDocument("PlayerId", legacyMapped)).First()["_id"] == legacyObjectId, "Credential migration does not silently recreate an ObjectId account");
        Mongo.Users.InsertOne(new BsonDocument
        {
            ["_id"] = 12203L, ["PlayerId"] = 12204L, ["Username"] = "Explicit_Mapping",
            ["UsernameKey"] = "explicit_mapping", ["PasswordHash"] = hash, ["PassToken"] = "synthetic-mapping-token"
        });
        Check(auth.Login("Explicit_Mapping", Password)?.Id == 12204
            && auth.VerifyToken(12204, "synthetic-mapping-token") && !auth.VerifyToken(12203, "synthetic-mapping-token"),
            "Explicit credential PlayerId never authorizes a different numeric Mongo _id");

        var ids = new ConcurrentBag<long>();
        var workers = Enumerable.Range(0, 32).Select(i => Task.Run(() =>
        {
            if ((i & 1) == 0) ids.Add(GameStateStore.NextId("player"));
            else
            {
                var repo = new AuthRepository(null);
                Check(repo.Register("Parallel_User_" + i, Password, out var user) == AuthRepository.RegisterResult.Ok, "Parallel web registration succeeds");
                ids.Add(user.Id);
            }
        }));
        await Task.WhenAll(workers);
        Check(ids.Count == 32 && ids.Distinct().Count() == 32, "Web registration and game allocation share globally unique IDs");
        Check(ids.Min() > legacyMapped, "Concurrent allocations exceed imported IDs");
        var service = new AuthService(null);
        JObject response = service.HandleRegister("{\"username\":\"Web_First\",\"password\":\"integration-password-27\"}", "integration-register", out int status);
        Check(status == 200, "HTTP auth service creates Mongo credentials and initial player pair");
        long webId = response.Value<long>("playerId");
        var pair = ReadPair(webId);
        Check(pair.Avatar.Value<string>("PlayerName") == "Web_First" && pair.Home["buildings"] is JArray, "First HTTP registration seeds complete avatar/home JSON in Mongo");
        long loginCommandsBefore = MongoMetrics.Snapshot()["commands_started"];
        service.HandleLogin("{\"username\":\"web_first\",\"password\":\"integration-password-27\"}", "integration-login", out status);
        Check(status == 200, "HTTP login reuses Mongo state");
        Check(MongoMetrics.Snapshot()["commands_started"] - loginCommandsBefore == 3,
            "An established login uses one credential read, one last-login write and one player-pair read");
        Check(!auth.CanProvisionPlayer(webId), "Completed HTTP registration clears its initial provisioning marker");
        service.HandleLogin("{\"username\":\"Imported_User\",\"password\":\"integration-password-27\"}", "import-awaiting-data", out status);
        Check(status == 503 && !GameStateStore.TryReadPlayer(importedId, out _, out _)
            && !auth.CanProvisionPlayer(importedId), "Imported credentials missing their real player data never receive a default island");
        Check(auth.Register("Pending_Recovery", Password, out var pending) == AuthRepository.RegisterResult.Ok
            && auth.CanProvisionPlayer(pending.Id) && !GameStateStore.TryReadPlayer(pending.Id, out _, out _),
            "A newly registered credential explicitly records pending initial player provisioning");
        service.HandleLogin("{\"username\":\"Pending_Recovery\",\"password\":\"integration-password-27\"}", "recover-initial-save", out status);
        Check(status == 200 && ReadPair(pending.Id).Avatar.Value<string>("PlayerName") == "Pending_Recovery"
            && !auth.CanProvisionPlayer(pending.Id), "First login recovers an unfinished new registration and then clears its marker");
        Mongo.Players.DeleteOne(new BsonDocument("PlayerId", pending.Id));
        service.HandleLogin("{\"username\":\"Pending_Recovery\",\"password\":\"integration-password-27\"}", "missing-completed-save", out status);
        Check(status == 503 && !GameStateStore.TryReadPlayer(pending.Id, out _, out _)
            && !auth.CanProvisionPlayer(pending.Id), "A completed account with missing state is rejected instead of reset to defaults");
        Check(auth.ExportCredentialsJson().Any(row => row.Value<long>("id") == importedId), "Explicit credential export retains imported numeric IDs");
        return ids.Append(webId).Append(pending.Id).Max();
    }

    private static long SparsePvpOpponentCatalog()
    {
        var alreadyUsed = new HashSet<long>(GameStateStore.GetPlayerIds());
        long first = GameStateStore.NextId("player", 8000000000L);
        Pair(first, 1);
        Check(first > ObjectManager.MaxPlayerID && PvpTargetStore.PickOpponent(Player, alreadyUsed) == first,
            "PvP matching discovers a sparse 64-bit account created after the process startup snapshot");
        alreadyUsed.Add(first);
        long second = GameStateStore.NextId("player", first + 99);
        Pair(second, 2);
        Check(PvpTargetStore.PickOpponent(Player, alreadyUsed) == second,
            "PvP matching reads the current Mongo catalog when another opponent is created later");
        List<long> ids = GameStateStore.GetPlayerIds();
        Check(ids.Contains(first) && ids.Contains(second) && !ids.Contains(first + 1),
            "Sparse opponent catalog contains actual saved players rather than numeric gaps or stale local fixtures");
        PvpTargetStore.ReplaceOpponent(Player, PvpTargetStore.DefaultTile, second);
        Check(PvpTargetStore.OpponentFor(Player, PvpTargetStore.DefaultTile) == second
            && !PvpTargetStore.IsDestroyed(Player, PvpTargetStore.DefaultTile), "A replacement opponent is acknowledged as a live saved placement");
        long raider = GameStateStore.NextId("player", second + 7);
        Pair(raider, 3);
        PvpTargetStore.MarkDestroyed(Player, PvpTargetStore.DefaultTile);
        int revengeTile = PvpTargetStore.PlaceRevengeTarget(Player, raider);
        Check(revengeTile == PvpTargetStore.DefaultTile
            && PvpTargetStore.OpponentFor(Player, revengeTile) == raider
            && !PvpTargetStore.IsDestroyed(Player, revengeTile),
            "Retaliation places the attacker on the destroyed primary slot, alive");
        Check(PvpTargetStore.PlaceRevengeTarget(Player, Player) == -1,
            "Retaliation refuses the victim's own id as the placed target");
        // Seed a different live rival explicitly. A random initial pick could
        // already equal `second`, in which case returning its tile is correct.
        PvpTargetStore.ReplaceOpponent(raider, PvpTargetStore.DefaultTile, first);
        Check(PvpTargetStore.PlaceRevengeTarget(raider, second) == -1
            && PvpTargetStore.OpponentFor(raider, PvpTargetStore.DefaultTile) == first,
            "Retaliation never overwrites a live untouched matchmaking target");
        Check(PvpTargetStore.PlaceRevengeTarget(raider, second, allowLiveFallback: true) == PvpTargetStore.DefaultTile
            && PvpTargetStore.OpponentFor(raider, PvpTargetStore.DefaultTile) == second,
            "Retaliate live fallback replaces the primary's opponent when no destroyed slot exists");
        // The opponent actually left on the primary is raider (the retaliate
        // placement overwrote the `second` replacement above) — report THAT id,
        // so the restart stage verifies the state that really persisted.
        return raider;
    }

    private static Device TraderDevice(Socket socket)
    {
        if (CSVManager.Tables == null)
        {
            CSVManager.Tables = new UCS.Files.Gamefiles();
            CSVManager.Tables.Initialize(new UCS.Files.Table("Gamefiles/csv/resources.csv"), 3);
        }
        var home = new HomeBaseManager(TraderPlayer, "synthetic-trader");
        var avatar = new ClientAvatar
        {
            UserID = TraderPlayer, AvatarName = "integration-trader", HQLevel = 21,
            homeBaseManager = home, PlayerMap = new PlayerMapState(),
            BoatsInfo = new List<DataSlot>(), BoatLevel = new List<DataSlot>(),
            MissionCompleted = new List<DataSlot>(), CharacterLevel = new List<DataSlot>(),
            SpellLevel = new List<DataSlot>(), HeroAbilityLevel = new List<DataSlot>(),
            TrapLevel = new List<DataSlot>(), ArtifactBoosts = new List<DataSlot>(),
            HeroSelectedAbilities = new List<DataSlot>(),
            Trader = new TraderVisit
            {
                Start = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 30,
                End = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 3600,
                OfferSet = 0, HqLevel = 21, FreeRolls = 1
            }
        };
        home.Avatar = avatar;
        var device = new Device(socket)
        {
            Player = new Level { Avatar = avatar, homeBaseManager = home }
        };
        return device;
    }

    private static void TraderAcknowledgedPurchase()
    {
        Pair(TraderPlayer, 0);
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        Device device = TraderDevice(socket);
        TraderOfferRow row = TraderOfferCatalog.ResolveForSlot(0, 0, 21);
        Check(row != null && row.CostResourceGlobalId != row.OfferResourceGlobalId,
            "Actual Trader CSV fixture resolves a payable offer");
        TraderService.SetResource(device.Player.Avatar, row.CostResourceGlobalId, row.CostAmount + 100);
        TraderService.SetResource(device.Player.Avatar, row.OfferResourceGlobalId, 0);
        Check(TraderService.BuyOffer(device, 0), "Trader purchase reports success after an acknowledged paired player write");
        var saved = ReadPair(TraderPlayer);
        string resourceKey = row.CostResourceGlobalId switch
        {
            3000000 => "Diamond", 3000001 => "Gold", 3000002 => "Wood",
            3000003 => "Stone", 3000004 => "Iron", _ => row.CostResourceName
        };
        Check(saved.Avatar["Resources"].Value<int>(resourceKey) == 100
            && saved.Avatar["Trader"]["purchases"][0].Value<int>() == 1,
            "Trader cost and purchase counter commit together in the same player document");
        Check(saved.Home.Value<int>("revision") == 0, "Trader purchase preserves its paired home");
    }

    private static JObject DomainState()
    {
        OutpostManager.Capture(Outpost, "Integration outpost", "level/test.json", 2, 345, Player);
        Check(OutpostManager.GetOwner(Outpost) == Player, "Outpost capture is readable");
        Check(OutpostManager.GetOutpostProduction(Outpost) == 345, "Outpost production is persisted");
        GameStateStore.WriteAllText(OutpostManager.GetSavePath(Player, Outpost), Home(45).ToString());
        Alliance alliance = AllianceManager.Create("Mongo integration", "persisted across process restart", 0, 7, 0, true,
            new AllianceMember { AvatarId = Player, Name = "leader", Level = 5, Score = 123 });
        AllianceManager.Join(alliance, new AllianceMember { AvatarId = Friend, Name = "friend", Level = 5 });
        Check(AllianceManager.Get(alliance.AllianceId)?.Members.Count == 2, "Alliance roster mutation succeeds");
        BsonDocument savedAlliance = MongoClan.FindClan(alliance.AllianceId);
        Check(savedAlliance != null
            && JsonConvert.DeserializeObject<Alliance>(savedAlliance["Data"].AsString)?.Members.Count == 2,
            "Alliance roster is durable in its current per-alliance Clans document");
        long replayId = WriteReplay(alliance.AllianceId);
        Check(CoopReplayManager.TryLoadReplay(replayId, out string replay), "Stored coop replay can be loaded");
        Check(JObject.Parse(replay).Value<int>("end_tick") == 460, "Replay command timeline survives persistence");
        JObject store = JObject.Parse(GameStateStore.ReadAllText("Saves/coop_replays.json"));
        Check(store["pending"]?[Player.ToString()] is JArray pending && pending.Count == 1, "Offline replay notification is persisted with the replay");
        return new JObject { ["allianceId"] = alliance.AllianceId, ["replayId"] = replayId, ["playerId"] = Player };
    }

    private static async Task<long> ActivityAndAdminChatWrites()
    {
        await ActivityLogInitializer.InitializeAsync();
        var indexes = Mongo.ActivityLogs.Indexes.List().ToList().Select(index => index["name"].AsString).ToArray();
        Check(new[] { "idx_avatar_timestamp_id", "idx_timestamp", "idx_streamtype" }.All(indexes.Contains),
            "Production activity initializer creates its Mongo indexes");
        Check(Mongo.ActivityLogs.Indexes.List().ToList()
            .Single(index => index["name"] == "idx_avatar_timestamp_id")["key"].AsBsonDocument
            .Equals(new BsonDocument { ["AvatarId"] = 1, ["Timestamp"] = -1, ["_id"] = -1 }),
            "Activity index matches avatar equality and both recent-history sort keys");
        var repository = new ActivityLogRepository();
        var existing = new AuthMongoRepository.ActivityLogEntry(7000, Player, 0,
            "{\"existing\":true}", DateTime.UtcNow, 4242, true);
        await repository.StoreActivityAsync(existing);
        await ActivityLogManager.InitializeAsync();
        Check(ActivityLogManager.IsInitialized, "Activity manager initializes against acknowledged Mongo state");
        string replayReport = "{\"BattleReport\":{\"ReplayId\":77701},\"kind\":\"integration\"}";
        await ActivityLogManager.StoreActivityAsync(Player, 0, replayReport, 77701, true);
        ActivityLogManager.StoreActivityForActivityLog(Player, 1, "{\"synchronous\":true}", 77702, false);
        await Task.WhenAll(Enumerable.Range(0, 8).Select(i => ActivityLogManager.StoreActivityAsync(Player, 2,
            new JObject { ["parallel"] = i, ["ReplayId"] = 77800 + i }.ToString(Formatting.None), 77800 + i)));
        await ActivityLogManager.StoreActivityAsync(Friend, 0, "{\"different-avatar\":true}");
        List<AuthMongoRepository.ActivityLogEntry> entries = ActivityLogManager.GetRecentActivity(Player);
        Check(entries.Count == 11 && entries.Select(entry => entry.Id).Distinct().Count() == 11,
            "Synchronous, async and concurrent activity writes have unique durable IDs");
        Check(entries.Where(entry => entry.Id != existing.Id).All(entry => entry.Id > existing.Id),
            "Activity initialization reserves IDs above existing durable entries");
        Check(entries.Any(entry => entry.EntryData == replayReport && entry.SequenceId == 77701 && entry.IsImportant),
            "Activity storage preserves replay ID, sequence metadata and importance without rewriting report JSON");
        Check(entries.All(entry => entry.AvatarId == Player) && ActivityLogManager.GetRecentActivity(Friend).Count == 1,
            "Activity queries isolate each avatar");
        Check(ActivityLogManager.GetRecentActivity(Player, 3).Count == 3
            && ActivityLogManager.GetRecentActivity(Player, 0).Count == 0, "Activity query bounds include an empty zero-limit request");
        Throws<ArgumentOutOfRangeException>(() => ActivityLogManager.GetRecentActivity(Player, -1), "Activity query rejects negative limits");
        Throws<MongoWriteException>(() => repository.StoreActivityAsync(new AuthMongoRepository.ActivityLogEntry(7000,
            Player, 0, "{\"uncommitted-replacement\":true}")).GetAwaiter().GetResult(),
            "Duplicate activity ID fails rather than overwriting a durable event");
        Check(ActivityLogManager.GetRecentActivity(Player).Single(entry => entry.Id == existing.Id).EntryData == existing.EntryData,
            "Rejected duplicate preserves the acknowledged original activity");
        Check(ActivityLogManager.GetAllActivity().Count == 12, "Activity administration reads the acknowledged records");

        var chat = new AdminChatRepository();
        chat.Initialize();
        for (int i = 0; i < 55; i++) chat.Store(Player, "integration_水", "message-" + i.ToString("D3"));
        List<AdminChatRepository.ChatMessage> recent = chat.GetRecent();
        Check(recent.Count == 50 && recent.First().Message == "message-005" && recent.Last().Message == "message-054",
            "Admin chat returns the latest fifty messages in chronological display order");
        Check(recent.All(message => message.PlayerName == "integration_水" && message.CreatedAtUtc.Kind == DateTimeKind.Utc),
            "Admin chat preserves names and UTC timestamps");
        Check(Mongo.Database.GetCollection<BsonDocument>("AdminChatMessages").CountDocuments(new BsonDocument("PlayerId", Player)) == 55,
            "Admin chat display limit does not discard older durable history");
        Check(Mongo.Database.GetCollection<BsonDocument>("AdminChatMessages").Indexes.List().ToList()
            .Any(index => index["name"] == "idx_admin_chat_recent"), "Admin chat initializes its recent-history index");
        return await repository.GetMaximumIdAsync();
    }

    private static Device ReplayDevice(Socket socket, long allianceId)
    {
        return new Device(socket)
        {
            ClientMajorVersion = 30, ClientBuild = 125,
            PendingCoopRecording = new CoopReplayManager.Recording
            {
                AllianceId = allianceId, MissionId = 17, BaseId = 1, TileIndex = 512,
                BaseName = "Integration replay", LevelJson = Home(1).ToString(),
                BaseLevelFile = "layout/harbor.level", AttackerJson = new JObject { ["hid"] = Player, ["name"] = "leader" },
                AttackerScore = 123, AttackerTownHall = 5, LastSubTick = 60,
                Commands = new List<JObject> { new JObject { ["ct"] = 1, ["t"] = 60 } }
            }
        };
    }

    private static void LegacyReadOnlyMigration()
    {
        // Current servers persist individual Clans documents. Seed an explicit
        // old-format Mongo blob solely to test protection against a stale import.
        GameStateStore.WriteAllText("Config/alliances.json", JsonConvert.SerializeObject(AllianceManager.All()));
        string input = Path.Combine(Directory.GetCurrentDirectory(), "legacy-input");
        string before = DirectoryFingerprint(input);
        var previous = ReadPair(Player);
        string liveObject = GameStateStore.ReadAllText("Saves/integration/object.json");
        string liveAlliances = GameStateStore.ReadAllText("Config/alliances.json");
        LegacyJsonMigration.Report first = LegacyJsonMigration.Import(input);
        Check(first.Players == 2 && first.States == 4, "Explicit import creates only missing complete player pairs and valid state documents");
        Check(first.Errors.Count == 3, "Malformed avatar, malformed state and orphan home are reported without a partial import");
        var imported = ReadPair(12001);
        Check(imported.Avatar.Value<int>("revision") == 11 && imported.Home.Value<int>("revision") == 11, "Explicit import preserves the original avatar/home pair");
        imported = ReadPair(12002);
        Check(imported.Avatar.Value<int>("revision") == 12 && imported.Home.Value<int>("revision") == 91, "Missing legacy home uses the explicitly supplied immutable legacy template");
        Check(!GameStateStore.TryReadPlayer(12003, out _, out _) && !GameStateStore.TryReadPlayer(12004, out _, out _), "Malformed or orphan legacy input does not create a partial player");
        var retained = ReadPair(Player);
        Check(JToken.DeepEquals(retained.Avatar, previous.Avatar) && JToken.DeepEquals(retained.Home, previous.Home), "Explicit import never overwrites a preexisting Mongo player pair");
        Check(GameStateStore.ReadAllText("Saves/integration/object.json") == liveObject
            && GameStateStore.ReadAllText("Config/alliances.json") == liveAlliances, "Explicit import never overwrites newer Mongo state");
        Check(JArray.Parse(GameStateStore.ReadAllText("Saves/migration-extra.json"))[0].Value<long>() == 9007199254740993L, "Explicit state import preserves root arrays and 64-bit values");
        LegacyJsonMigration.Report repeated = LegacyJsonMigration.Import(input);
        Check(repeated.Players == 0 && repeated.States == 0 && repeated.Skipped >= 8, "Repeated explicit import is idempotent");
        Check(repeated.Errors.Count == 3, "Repeated malformed input remains an explicit reportable failure");
        Check(DirectoryFingerprint(input) == before, "Migration reads the legacy input without modifying any source file");

        // Older experimental Mongo mirrors also require an explicit, paired import.
        Mongo.PlayerSaves.InsertMany(new[]
        {
            new BsonDocument { ["PlayerId"] = 12101L, ["AvatarJson"] = Avatar(12101, 21).ToString(), ["HomeJson"] = Home(21).ToString() },
            new BsonDocument { ["PlayerId"] = Player, ["AvatarJson"] = Avatar(Player, 999).ToString(), ["HomeJson"] = Home(999).ToString() },
            new BsonDocument { ["PlayerId"] = 12103L, ["AvatarJson"] = "{malformed", ["HomeJson"] = Home(1).ToString() }
        });
        LegacyJsonMigration.Report mirror = LegacyJsonMigration.ImportMongoMirrors();
        Check(mirror.Players == 1 && mirror.Skipped == 1 && mirror.Errors.Count == 1, "Explicit old Mongo mirror import reports imported, existing and malformed pairs separately");
        Check(ReadPair(12101).Home.Value<int>("revision") == 21, "Old Mongo mirror imports both components");
        Check(JToken.DeepEquals(ReadPair(Player).Avatar, previous.Avatar), "Old Mongo mirror never overwrites a newer player");
    }

    private static long WriteReplay(long allianceId)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        Device device = ReplayDevice(socket, allianceId);
        var entry = CoopReplayManager.Finish(device, true);
        Check(entry != null && device.PendingCoopRecording == null, "Replay recording clears only after acknowledged write");
        return entry.EntryID;
    }

    private static void RestartReadScenario()
    {
        JObject meta = JObject.Parse(GameStateStore.ReadAllText(MetaKey));
        var pair = ReadPair(Player);
        Check(pair.Avatar.Value<int>("revision") == pair.Home.Value<int>("revision"), "Player pair remains coherent in a fresh process");
        Check(pair.Avatar.Value<long>("longValue") == 9007199254740993L, "64-bit player values persist across process restart");
        Check(OutpostManager.GetOwner(Outpost) == Player && OutpostManager.GetOutpostProduction(Outpost) == 345, "Outpost lazy cache reloads from Mongo in a fresh process");
        Check(JObject.Parse(GameStateStore.ReadAllText(OutpostManager.GetSavePath(Player, Outpost))).Value<int>("revision") == 45, "Customized outpost layout survives process restart");
        Alliance alliance = AllianceManager.Get(meta.Value<long>("allianceId"));
        Check(alliance != null && alliance.Members.Count == 2 && alliance.Leader.AvatarId == Player, "Alliance roster/roles reload from Mongo after process restart");
        Check(CoopReplayManager.TryLoadReplay(meta.Value<long>("replayId"), out string replay) && JObject.Parse(replay)["cmd"] is JArray commands && commands.Count == 1, "Replay and command data survive process restart");
        JArray large = JArray.Parse(GameStateStore.ReadAllText(LargeKey));
        Check(large[0].Value<string>("payload").Length == 18 * 1024 * 1024 && large[0].Value<long>("long") == 9007199254740993L, "Greater-than-16-MiB chunked array survives process restart");
        var auth = new AuthRepository(null);
        Check(auth.Login("IMPORTED_USER", Password)?.Id == 5000000123L, "Imported credentials retain stable IDs after restart");
        Check(auth.Login("WEB_FIRST", Password) != null, "HTTP-created credentials survive restart");
        Check(PvpTargetStore.OpponentFor(Player, PvpTargetStore.DefaultTile) == meta.Value<long>("pvpOpponentId")
            && !PvpTargetStore.IsDestroyed(Player, PvpTargetStore.DefaultTile), "Sparse PvP opponent replacement survives process restart");
        Check(ReadPair(TraderPlayer).Avatar["Trader"]["purchases"][0].Value<int>() == 1,
            "Acknowledged Trader purchase survives process restart");
        ActivityLogInitializer.InitializeAsync().GetAwaiter().GetResult();
        ActivityLogManager.InitializeAsync().GetAwaiter().GetResult();
        Check(ActivityLogManager.GetRecentActivity(Player).Count == 11
            && ActivityLogManager.GetRecentActivity(Friend).Count == 1, "Activity records reload in a fresh process");
        Check(ActivityLogManager.GetRecentActivity(Player).Any(entry => entry.SequenceId == 77701
            && JObject.Parse(entry.EntryData)["BattleReport"]?.Value<long>("ReplayId") == 77701),
            "Embedded replay and sequence IDs survive process restart");
        ActivityLogManager.StoreActivityForActivityLog(Player, 0, "{\"after-restart\":true}");
        Check(ActivityLogManager.GetRecentActivity(Player).Max(entry => entry.Id) > meta.Value<long>("activityMaximumId"),
            "Activity counter survives process restart without replacing an old event");
        var chat = new AdminChatRepository();
        chat.Initialize();
        Check(chat.GetRecent().Count == 50 && chat.GetRecent().Last().Message == "message-054",
            "Admin chat history reloads in a fresh process");
        Check(ReadPair(12001).Home.Value<int>("revision") == 11 && ReadPair(12002).Home.Value<int>("revision") == 91
            && ReadPair(12101).Home.Value<int>("revision") == 21, "Explicitly migrated players survive process restart");
        Check(GameStateStore.NextId("player") > meta.Value<long>("lastAllocatedId"), "Shared ID counter persists across process restart");
        Console.WriteLine("PASS fresh-process reads of player pairs, credentials, counters, domain state and chunked blobs");
    }

    private static async Task OutageScenario(string signalFile)
    {
        if (string.IsNullOrEmpty(signalFile)) throw new ArgumentException("outage stage requires a signal-file path");
        JObject meta = JObject.Parse(GameStateStore.ReadAllText(MetaKey));
        var auth = new AuthRepository(null);
        Check(auth.Login("Web_First", Password) != null, "Outage probe warms a live credential lookup");
        Check(OutpostManager.GetOwner(Outpost) == Player, "Outage probe warms outpost cache");
        Alliance alliance = AllianceManager.Get(meta.Value<long>("allianceId"));
        Check(alliance != null, "Outage probe warms alliance cache");
        await ActivityLogInitializer.InitializeAsync();
        await ActivityLogManager.InitializeAsync();
        Check(ActivityLogManager.GetRecentActivity(Player).Count == 12, "Outage probe warms persisted activity history");
        var chat = new AdminChatRepository();
        chat.Initialize();
        Check(chat.GetRecent().Count == 50, "Outage probe warms admin chat history");
        using var traderSocket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        Device trader = TraderDevice(traderSocket);
        TraderOfferRow traderRow = TraderOfferCatalog.ResolveForSlot(0, 0, 21);
        TraderService.SetResource(trader.Player.Avatar, traderRow.CostResourceGlobalId, traderRow.CostAmount + 100);
        Console.WriteLine("OUTAGE_READY");
        Console.Out.Flush();
        var watch = Stopwatch.StartNew();
        while (!File.Exists(signalFile))
        {
            if (watch.Elapsed > TimeSpan.FromSeconds(60)) throw new TimeoutException("Runner did not stop its isolated mongod in time");
            await Task.Delay(50);
        }
        StorageFailure(() => GameStateStore.ReadAllText("Saves/local-only.json"), "Mongo outage does not read stale local Saves JSON");
        StorageFailure(() => GameStateStore.ReadAllText(MetaKey), "Runtime Mongo outage throws for acknowledged state reads");
        StorageFailure(() => GameStateStore.WriteAllText("Saves/integration/outage.json", "{}"), "Runtime Mongo outage throws for state writes");
        StorageFailure(() => GameStateStore.ReadAssetOrState("Gamefiles/integration-seed.json"), "Mongo outage does not silently select an older immutable asset");
        StorageFailure(() => GameStateStore.TryReadPlayer(Player, out _, out _), "Runtime Mongo outage is not reported as a missing player");
        StorageFailure(() => GameStateStore.WritePlayer(Player, Avatar(Player, 999).ToString(), Home(999).ToString()), "Player writes fail closed during outage");
        StorageFailure(() => GameStateStore.NextId("player"), "IDs do not fall back to a process-local counter");
        StorageFailure(() => auth.Login("Web_First", Password), "Credential outage differs from wrong password");
        Check(auth.Register("Outage_User", Password, out _) == AuthRepository.RegisterResult.Failure, "Unavailable Mongo cannot register a fallback account");
        var service = new AuthService(null);
        service.HandleLogin("{\"username\":\"Web_First\",\"password\":\"integration-password-27\"}", "integration-outage", out int status);
        Check(status == 503, "HTTP auth reports storage outage as 503");
        StorageFailure(() => OutpostManager.Capture(Outpost, "uncommitted", "none", 1, 0, Friend), "Outpost mutation does not claim success after failed save");
        StorageFailure(() => OutpostManager.GetOwner(Outpost), "Failed outpost mutation invalidates its uncommitted cache");
        StorageFailure(() => AllianceManager.UpdateSettings(alliance, "uncommitted", 1, 0, 0, true), "Alliance save failure propagates");
        StorageFailure(() => AllianceManager.Get(alliance.AllianceId), "Failed alliance mutation invalidates its uncommitted cache");
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        Device device = ReplayDevice(socket, alliance.AllianceId);
        StorageFailure(() => CoopReplayManager.Finish(device, true), "Replay commit failure propagates");
        Check(device.PendingCoopRecording != null, "Replay recording is retained when the database is unavailable");
        StorageFailure(() => ActivityLogInitializer.InitializeAsync().GetAwaiter().GetResult(), "Activity index initialization propagates Mongo unavailability");
        StorageFailure(() => ActivityLogManager.StoreActivityAsync(Player, 0, "{\"uncommitted\":true}").GetAwaiter().GetResult(),
            "Asynchronous activity write propagates Mongo unavailability");
        StorageFailure(() => ActivityLogManager.StoreActivityForActivityLog(Player, 0, "{\"uncommitted-sync\":true}"),
            "Legacy synchronous activity write propagates Mongo unavailability");
        StorageFailure(() => ActivityLogManager.GetRecentActivity(Player), "Activity outage is not reported as an empty history");
        StorageFailure(() => chat.Store(Player, "integration", "uncommitted"), "Admin chat does not broadcast success after a failed persistence operation");
        StorageFailure(() => chat.GetRecent(), "Admin chat outage is not reported as an empty history");
        StorageFailure(() => TraderService.BuyOffer(trader, 0), "Trader purchase propagates persistence failure instead of reporting success");
        StorageFailure(() => TraderService.OpenCrate(trader), "Trader crate propagates persistence failure before returning its reward");
        Check(trader.Player.Avatar.Trader.HasPendingReward,
            "Uncommitted Trader crate remains represented in the dirty player state after Mongo failure");
        Console.WriteLine("PASS Mongo outage is explicit; no SQL, local Saves, asset, or process-local ID fallback");
    }

    private static async Task StartupUnavailableScenario()
    {
        var watch = Stopwatch.StartNew();
        Check(UCS.Program.Main(Array.Empty<string>()) == 1,
            "Production server startup returns failure when its authoritative Mongo database is unavailable");
        Check(!ActivityLogManager.IsInitialized, "Unavailable startup never claims activity initialization succeeded");
        StorageFailure(() => GameStateStore.Initialize(), "Cold GameStateStore initialization fails closed without Mongo");
        StorageFailure(() => ActivityLogInitializer.InitializeAsync().GetAwaiter().GetResult(),
            "Cold activity index initialization fails without Mongo");
        StorageFailure(() => ActivityLogManager.InitializeAsync().GetAwaiter().GetResult(),
            "Cold activity manager initialization fails without Mongo");
        Check(!ActivityLogManager.IsInitialized, "Failed activity initialization preserves its uninitialized state");
        int port = int.Parse(Environment.GetEnvironmentVariable("HBS_TEST_GAME_PORT"));
        using var client = new TcpClient();
        bool accepted = false;
        try
        {
            Task connecting = client.ConnectAsync("127.0.0.1", port);
            if (await Task.WhenAny(connecting, Task.Delay(TimeSpan.FromSeconds(2))) != connecting)
                throw new TimeoutException("Startup listener probe exceeded its connection deadline");
            await connecting;
            accepted = true;
        }
        catch (SocketException) { }
        Check(!accepted, "Failed production startup never opens the configured game listener");
        Check(watch.Elapsed < TimeSpan.FromSeconds(15), "Unavailable startup checks honor a bounded connection deadline");
        Console.WriteLine("PASS unavailable Mongo prevents production startup and listener activation");
    }

    private static string SaveFingerprint()
    {
        string root = Path.Combine(Directory.GetCurrentDirectory(), "Saves");
        if (!Directory.Exists(root)) return "<no-saves-directory>";
        return DirectoryFingerprint(root);
    }

    private static string DirectoryFingerprint(string root)
    {
        using var sha = SHA256.Create();
        return string.Join("\n", Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .OrderBy(path => path, StringComparer.Ordinal)
            .Select(path => Path.GetRelativePath(root, path) + ":" + BitConverter.ToString(sha.ComputeHash(File.ReadAllBytes(path))).Replace("-", string.Empty)));
    }
}
