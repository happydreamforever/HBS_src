using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MongoDB.Bson;
using MongoDB.Driver;
using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Core.Distribution.Native;
using NativeStore = UCS.Core.Distribution.Native.NativePersistence;
using UCS.Database;
using UCS.Helpers;
using UCS.Helpers.Binary;
using UCS.Packets;
using UCS.Logic.Enums;
using UCS.Utilities.Sodium;

namespace NativePersistence.Tests;

internal static class Program
{
    private static int checks;
    private static void Check(bool value, string label) { if (!value) throw new Exception(label); checks++; }
    private static async Task Reject<T>(Func<Task> action, string label) where T : Exception
    { try { await action(); } catch (T) { checks++; return; } throw new Exception("Expected " + typeof(T).Name + ": " + label); }
    private static byte[] Int(int value) => new[] { (byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value };
    private static byte[] Frame(int id, byte[] body) => new[] { (byte)(id >> 8), (byte)id, (byte)(body.Length >> 16), (byte)(body.Length >> 8), (byte)body.Length, (byte)0, (byte)0 }.Concat(body).ToArray();
    private static byte[] Hello() => Frame(10100, new[] { 1, 5, 30, 0, 125, 0, 2, 2 }.SelectMany(Int).ToArray());
    private static async Task Main()
    {
        string uri = Environment.GetEnvironmentVariable("HBS_TEST_MONGO_URI") ?? throw new ArgumentException("Set disposable loopback replica URI");
        if (MongoUrl.Create(uri).Servers.Any(server => server.Host is not ("127.0.0.1" or "localhost" or "::1"))) throw new ArgumentException("Loopback only");
        string database = "hbs_test_native_store_" + Guid.NewGuid().ToString("N");
        ConfigurationManager.Initialize();
        ConfigurationManager.AppSettings["MongoConnectionString"] = uri;
        ConfigurationManager.AppSettings["MongoDatabaseName"] = database;
        ConfigurationManager.AppSettings["LogLevel"] = "0";
        NativeSharedRpc.SetAuthoritativeWorker();
        NativeWorkerBootstrap.Initialize();
        var repository = new AuthRepository("");
        Check(repository.Register("native_store_test", "integration-password-2026", out var user) == AuthRepository.RegisterResult.Ok, "native credential provisioning");
        JObject avatar = JObject.Parse(File.ReadAllText("Gamefiles/starting_pp.json"));
        avatar["PlayerID"] = user.Id; avatar["PlayerName"] = "Native store";
        string home = File.ReadAllText("Gamefiles/level/starting_home.json");
        GameStateStore.EnsurePlayer(user.Id, avatar.ToString(), home);
        var raw = Mongo.Client.GetDatabase(database); // Deliberately bypass ambient proxy for external observations.
        var settings = new NativeSettings { Role = "worker", Secret = "native-store-test-secret-over-thirty-two-bytes", WorkerId = Guid.NewGuid().ToString("N") };
        using var engine = new NativeSessionEngine();
        var store = new NativeStore(settings, engine); store.Initialize();
        var names = (await raw.ListCollectionNamesAsync()).ToList();
        Check(new[] { "NativeReceipts", "NativeSessions", "NativeIntents", "NativeOutbox", "NativeCoordinator", "Clans", "CoopMissionConfigs" }.All(names.Contains),
            "all transaction namespaces exist before first native frame");
        using (var session = await Mongo.Client.StartSessionAsync())
        {
            session.StartTransaction();
            using (var context = new NativeFrameContext(session, user.Id, "rollback-original-repositories"))
            {
                JObject changed = (JObject)avatar.DeepClone(); changed["PlayerName"] = "Must roll back";
                GameStateStore.WritePlayer(user.Id, changed.ToString(), home);
                Check(GameStateStore.TryReadPlayer(user.Id, out string pendingAvatar, out _) && JObject.Parse(pendingAvatar).Value<string>("PlayerName") == "Must roll back",
                    "original player repository reads its own ambient transaction write");
                MongoClan.SaveClan(99999, "{\"AllianceId\":99999}");
                Check(await raw.GetCollection<BsonDocument>("Clans").CountDocumentsAsync(new BsonDocument("ClanId", 99999L)) == 0,
                    "original clan DAO mutation stays invisible before native transaction commits");
                try { Mongo.Players.InsertOne(new BsonDocument { ["_id"] = user.Id, ["PlayerId"] = user.Id }); }
                catch (MongoWriteException) { }
                Check(context.Failure != null, "swallowed original Mongo error marks native frame failed");
            }
            await session.AbortTransactionAsync();
        }
        Check(GameStateStore.TryReadPlayer(user.Id, out string restoredAvatar, out _) && JObject.Parse(restoredAvatar).Value<string>("PlayerName") == "Native store",
            "original player mutation rolls back");
        Check(await raw.GetCollection<BsonDocument>("Clans").CountDocumentsAsync(new BsonDocument("ClanId", 99999L)) == 0, "original clan mutation rolls back");
        var open = new NativeRequest { Kind = "open", PlayerId = user.Id, PassToken = user.PassToken, SessionId = "native-session-one", GatewayId = "gateway-test", IPAddress = "127.0.0.1" };
        Check(repository.Register("native_store_second", "integration-password-2026", out var userTwo) == AuthRepository.RegisterResult.Ok, "second native credential provisioning");
        var secondAvatar = (JObject)avatar.DeepClone(); secondAvatar["PlayerID"] = userTwo.Id;
        GameStateStore.EnsurePlayer(userTwo.Id, secondAvatar.ToString(), home);
        using var secondEngine = new NativeSessionEngine();
        var secondStore = new NativeStore(new NativeSettings { Role = "worker", Secret = settings.Secret, WorkerId = Guid.NewGuid().ToString("N") }, secondEngine);
        secondStore.Initialize();
        var secondOpen = new NativeRequest { Kind = "open", PlayerId = userTwo.Id, PassToken = userTwo.PassToken, SessionId = "native-session-two", GatewayId = "gateway-test", IPAddress = "127.0.0.1" };
        NativeReply[] firstOpens = await Task.WhenAll(store.HandleAsync(open, "open-one", CancellationToken.None), secondStore.HandleAsync(secondOpen, "open-two", CancellationToken.None));
        NativeReply opened = firstOpens[0];
        Check(opened.Success && opened.OutputSequence == 1 && opened.Packets.Length == 0, "open commits empty delivery batch");
        Check(firstOpens[1].Success, "two first native transactions commit concurrently across worker owners");
        var hello = new NativeRequest { Kind = "frame", PlayerId = user.Id, SessionId = open.SessionId, GatewayId = open.GatewayId, Sequence = 1, Frame = Convert.ToBase64String(Hello()) };
        NativeReply response = await store.HandleAsync(hello, "hello-one", CancellationToken.None);
        Check(response.Success && response.OutputSequence == 2 && response.Packets.Length == 1, "real 10100 frame atomically commits with session snapshot");
        NativeReply duplicate = await store.HandleAsync(hello, "hello-one", CancellationToken.None);
        Check(duplicate.OutputSequence == response.OutputSequence && duplicate.Packets.SequenceEqual(response.Packets), "native receipt replay returns exact encrypted bytes/sequence");
        await raw.GetCollection<BsonDocument>("NativeReceipts").DeleteOneAsync(new BsonDocument("_id", NativeStore.OperationKey(user.Id, "hello-one")));
        await raw.GetCollection<BsonDocument>("NativeIntents").DeleteOneAsync(new BsonDocument("_id", NativeStore.OperationKey(user.Id, "hello-one")));
        NativeReply expiredReplay = await store.HandleAsync(hello, "hello-one", CancellationToken.None);
        Check(!expiredReplay.Success && expiredReplay.Error == "stale_frame_closed", "expired old frame receipt cannot create a new pending operation");
        engine.Forget(open.SessionId);
        var keepalive = new NativeRequest { Kind = "frame", PlayerId = user.Id, SessionId = open.SessionId, GatewayId = open.GatewayId, Sequence = 2, Frame = Convert.ToBase64String(Frame(10108, Array.Empty<byte>())) };
        NativeReply restored = await store.HandleAsync(keepalive, "keepalive-two", CancellationToken.None);
        Check(restored.Success && restored.OutputSequence == 3 && restored.Packets.Length == 1, "new local session restores committed native parser state");
        var effect = new NativeRequest { Kind = "effect", PlayerId = user.Id, EffectType = "score.delta", Payload = new JObject { ["delta"] = 5 } };
        NativeReply affected = await store.HandleAsync(effect, "owner-effect-prelogin", CancellationToken.None);
        Check(affected.OutputSequence == 4, "effect before native login preserves live session sequence");
        var pushes = await raw.GetCollection<BsonDocument>("NativeOutbox").Find(new BsonDocument("Kind", "push")).ToListAsync();
        Check(pushes.Count == 1 && pushes[0]["Push"]["OutputSequence"].ToInt64() == 4, "effect emits durable sequenced empty batch");
        Check(pushes[0]["Sequence"].ToInt64() > 0, "native outbox delivery has a monotonic transactional sequence");
        var effectReceipt = await raw.GetCollection<BsonDocument>("NativeReceipts").Find(new BsonDocument("_id", NativeStore.OperationKey(user.Id, "owner-effect-prelogin"))).FirstAsync();
        Check(!effectReceipt.Contains("ExpiresAtUtc"), "effect deduplication survives command-log retention");
        var frameReceipt = await raw.GetCollection<BsonDocument>("NativeReceipts").Find(new BsonDocument("_id", NativeStore.OperationKey(user.Id, "keepalive-two"))).FirstAsync();
        Check(frameReceipt.Contains("ExpiresAtUtc"), "native frame receipts have bounded retention");
        MessageFactory.Messages[15198] = typeof(TransientMessage);
        TransientMessage.Player = user.Id; TransientMessage.Calls = 0;
        var transientFrame = new NativeRequest { Kind = "frame", PlayerId = user.Id, SessionId = open.SessionId, GatewayId = open.GatewayId, Sequence = 3,
            Frame = Convert.ToBase64String(Frame(15198, Array.Empty<byte>())) };
        NativeReply transientReply = await store.HandleAsync(transientFrame, "transient-frame", CancellationToken.None);
        Check(transientReply.Success && transientReply.OutputSequence == 5 && TransientMessage.Calls == 2, "transient Mongo failure retries native frame from durable snapshot");
        GameStateStore.TryReadPlayer(user.Id, out string retryAvatar, out _);
        Check(JObject.Parse(retryAvatar).Value<int>("NativeRetryProbe") == 1, "aborted native attempt cannot apply a mutation twice");
        MessageFactory.Messages[15199] = typeof(FenceMessage);
        FenceMessage.Player = user.Id;
        FenceMessage.BeforeWrite = new ManualResetEventSlim(false); FenceMessage.ContinueWrite = new ManualResetEventSlim(false);
        var slow = new NativeRequest { Kind = "frame", PlayerId = user.Id, SessionId = open.SessionId, GatewayId = open.GatewayId, Sequence = 4, Frame = Convert.ToBase64String(Frame(15199, Array.Empty<byte>())) };
        Task<NativeReply> inFlight = Task.Run(() => store.HandleAsync(slow, "fenced-frame", CancellationToken.None));
        Check(FenceMessage.BeforeWrite.Wait(TimeSpan.FromSeconds(10)), "test handler enters native frame");
        await raw.GetCollection<BsonDocument>("Players").UpdateOneAsync(new BsonDocument("PlayerId", user.Id), Builders<BsonDocument>.Update
            .Set("NativeOwnerId", "replacement-owner").Inc("NativeOwnerEpoch", 1).Set("NativeLeaseUntil", DateTime.UtcNow.AddSeconds(30)));
        FenceMessage.ContinueWrite.Set();
        await Reject<Exception>(async () => await inFlight, "in-flight old owner cannot persist after takeover");
        var pendingFence = await raw.GetCollection<BsonDocument>("NativeIntents").Find(new BsonDocument("_id", NativeStore.OperationKey(user.Id, "fenced-frame"))).FirstAsync();
        Check(!pendingFence.Contains("ExpiresAtUtc") && !pendingFence["Completed"].ToBoolean(), "uncommitted native intents never expire");
        Check(GameStateStore.TryReadPlayer(user.Id, out string afterFence, out _) && JObject.Parse(afterFence).Value<string>("PlayerName") == "Transient committed", "stale native write is rolled back");
        using var replacementEngine = new NativeSessionEngine();
        var replacementStore = new NativeStore(new NativeSettings { Role = "worker", Secret = settings.Secret, WorkerId = "replacement-owner" }, replacementEngine);
        NativeReply replayed = await replacementStore.HandleAsync(slow, "fenced-frame", CancellationToken.None);
        Check(replayed.Success && replayed.OutputSequence == 6, "replacement processes uncommitted frame from durable pre-image");
        Check(GameStateStore.TryReadPlayer(user.Id, out string committedAvatar, out _) && JObject.Parse(committedAvatar).Value<string>("PlayerName") == "Fenced committed", "only replacement commits native mutation");
        long incomplete = await raw.GetCollection<BsonDocument>("NativeIntents").CountDocumentsAsync(new BsonDocument("Completed", false));
        Check(incomplete == 0, "completed native commands leave no pending intents");
        var close = new NativeRequest { Kind = "close", PlayerId = user.Id, SessionId = open.SessionId, GatewayId = open.GatewayId, Sequence = 5 };
        Check((await replacementStore.HandleAsync(close, "close-four", CancellationToken.None)).Close, "native close commits session teardown");
        var closedRow = await raw.GetCollection<BsonDocument>("NativeSessions").Find(new BsonDocument("_id", open.SessionId)).FirstAsync();
        Check(closedRow["ExpiresAtUtc"].ToUniversalTime() > DateTime.UtcNow.AddDays(6), "closed native sessions retain bounded recovery history");
        var beforeOffline = await raw.GetCollection<BsonDocument>("Players").Find(new BsonDocument("PlayerId", user.Id)).FirstAsync();
        var offlinePacket = new NativeRequest { Kind = "effect", PlayerId = user.Id, EffectType = "packet", Payload = new JObject { ["identifier"] = 20108, ["body"] = "" } };
        Check((await replacementStore.HandleAsync(offlinePacket, "offline-pure-packet", CancellationToken.None)).Success, "offline pure packet is acknowledged without gameplay work");
        var afterOffline = await raw.GetCollection<BsonDocument>("Players").Find(new BsonDocument("PlayerId", user.Id)).FirstAsync();
        Check(afterOffline["Revision"] == beforeOffline["Revision"], "offline pure output never rewrites avatar/home");
        var reopened = new NativeRequest { Kind = "open", PlayerId = user.Id, PassToken = user.PassToken, SessionId = "native-authenticated-fixture", GatewayId = "gateway-test", IPAddress = "127.0.0.1" };
        Check((await replacementStore.HandleAsync(reopened, "fixture-open", CancellationToken.None)).Success, "new session opens after prior close");
        // Seed a trusted durable post-10101 fixture to exercise real SecretBox
        // input validation. Public clients never control this protected snapshot.
        JObject authSnapshot = JObject.Parse(replacementEngine.Capture(reopened.SessionId));
        byte[] key = Enumerable.Range(1, 32).Select(value => (byte)value).ToArray();
        authSnapshot["hasPlayer"] = true; authSnapshot["fields"]["PlayerState"] = (int)State.LOGGED;
        authSnapshot["keys"]["publicKey"] = Convert.ToBase64String(key);
        await raw.GetCollection<BsonDocument>("NativeSessions").UpdateOneAsync(new BsonDocument("_id", reopened.SessionId),
            Builders<BsonDocument>.Update.Set("Snapshot", NativeWire.Seal(authSnapshot.ToString(), settings.Secret, "snapshot:" + reopened.SessionId)));
        await raw.GetCollection<BsonDocument>("Players").UpdateOneAsync(new BsonDocument("PlayerId", user.Id), Builders<BsonDocument>.Update.Inc("NativeOwnerEpoch", 1));
        var beforeEcho = await raw.GetCollection<BsonDocument>("Players").Find(new BsonDocument("PlayerId", user.Id)).FirstAsync();
        var nonce = new byte[24]; nonce[0] = 2;
        var echo = new NativeRequest { Kind = "frame", PlayerId = user.Id, SessionId = reopened.SessionId, GatewayId = reopened.GatewayId, Sequence = 1,
            Frame = Convert.ToBase64String(Frame(10108, Sodium.Encrypt(Array.Empty<byte>(), nonce, key).Skip(16).ToArray())) };
        Check((await replacementStore.HandleAsync(echo, "logged-echo", CancellationToken.None)).Success, "restored logged session decrypts real keepalive");
        var afterEcho = await raw.GetCollection<BsonDocument>("Players").Find(new BsonDocument("PlayerId", user.Id)).FirstAsync();
        Check(afterEcho["Revision"] == beforeEcho["Revision"], "logged keepalive checkpoints crypto without rewriting avatar/home");
        var onlinePacket = new NativeRequest { Kind = "effect", PlayerId = user.Id, EffectType = "packet", Payload = new JObject { ["identifier"] = 20108, ["body"] = "" } };
        NativeReply packetPush = await replacementStore.HandleAsync(onlinePacket, "online-pure-packet", CancellationToken.None);
        Check(packetPush.Packets.Length == 1 && packetPush.OutputSequence == 3, "online pure packet still checkpoints crypto and emits ordered push");
        var afterPacket = await raw.GetCollection<BsonDocument>("Players").Find(new BsonDocument("PlayerId", user.Id)).FirstAsync();
        Check(afterPacket["Revision"] == afterEcho["Revision"], "online pure packet cannot rewrite gameplay state");
        var badMac = new NativeRequest { Kind = "frame", PlayerId = user.Id, SessionId = reopened.SessionId, GatewayId = reopened.GatewayId, Sequence = 2,
            Frame = Convert.ToBase64String(Frame(10108, new byte[16])) };
        NativeReply rejected = await replacementStore.HandleAsync(badMac, "malformed-mac", CancellationToken.None);
        Check(!rejected.Success && rejected.Close && rejected.Error == "invalid_native_frame", "malformed native crypto closes only its session");
        var badIntent = await raw.GetCollection<BsonDocument>("NativeIntents").Find(new BsonDocument("_id", NativeStore.OperationKey(user.Id, "malformed-mac"))).FirstAsync();
        Check(badIntent["Completed"].ToBoolean() && badIntent["Rejected"].ToBoolean(), "safe native parse rejection cannot brick the account with a pending intent");
        var afterReject = await raw.GetCollection<BsonDocument>("Players").Find(new BsonDocument("PlayerId", user.Id)).FirstAsync();
        Check(afterReject["Revision"] == afterEcho["Revision"], "malformed frame cannot change gameplay state");
        reopened.SessionId = "native-after-malformed";
        Check((await replacementStore.HandleAsync(reopened, "after-malformed-open", CancellationToken.None)).Success, "fresh native connection is allowed after malformed input");
        var sharedRpc = new JObject { ["operationId"] = "keepalive-two:effect:0", ["originPlayerId"] = user.Id,
            ["parentOperationId"] = "keepalive-two", ["manager"] = "AllianceManager", ["method"] = "All", ["arguments"] = new JArray() };
        // The actual legacy manager is already warm, then another durable writer
        // adds an alliance before this process acquires its first shared epoch.
        UCS.Logic.Clan.AllianceManager.All();
        var externalAlliance = new JObject { ["AllianceId"] = 99901L, ["AllianceName"] = "Before first epoch" };
        await raw.GetCollection<BsonDocument>("Clans").InsertOneAsync(new BsonDocument { ["ClanId"] = 99901L, ["Data"] = externalAlliance.ToString() });
        string sharedResponse = await replacementStore.HandleSharedAsync(sharedRpc.ToString(), "keepalive-two:effect:0", CancellationToken.None);
        Check(((JArray)JObject.Parse(sharedResponse)["result"]).Any(item => item.Value<long>("AllianceId") == 99901L),
            "first shared lease invalidates previously loaded legacy manager caches");
        // Simulate a different process committing while this owner is paused.
        // It leaves durable state ahead of the old process's loaded aggregate.
        externalAlliance["AllianceName"] = "Written by intervening owner";
        await raw.GetCollection<BsonDocument>("Clans").UpdateOneAsync(new BsonDocument("ClanId", 99901L),
            Builders<BsonDocument>.Update.Set("Data", externalAlliance.ToString()));
        await raw.GetCollection<BsonDocument>("NativeCoordinator").UpdateOneAsync(new BsonDocument("_id", "shared"),
            Builders<BsonDocument>.Update.Set("NativeOwnerId", "intervening-shared-owner").Inc("NativeOwnerEpoch", 1).Set("NativeLeaseUntil", DateTime.UnixEpoch));
        var takeoverRpc = new JObject { ["operationId"] = "logged-echo:cache-takeover", ["originPlayerId"] = user.Id,
            ["parentOperationId"] = "logged-echo", ["manager"] = "AllianceManager", ["method"] = "Get", ["arguments"] = new JArray(99901L) };
        string takeoverResponse = await replacementStore.HandleSharedAsync(takeoverRpc.ToString(), "logged-echo:cache-takeover", CancellationToken.None);
        Check(JObject.Parse(takeoverResponse)["result"].Value<string>("AllianceName") == "Written by intervening owner",
            "reacquired shared epoch reloads aggregates committed by the intervening owner");
        var permanentShared = await raw.GetCollection<BsonDocument>("NativeReceipts").Find(new BsonDocument("EnvelopeBinding", new BsonDocument("$exists", true))).FirstAsync();
        Check(!permanentShared.Contains("ExpiresAtUtc"), "shared mutation deduplication receipts remain outside frame TTL");
        await raw.GetCollection<BsonDocument>("NativeIntents").DeleteOneAsync(new BsonDocument("_id", NativeStore.OperationKey(user.Id, "keepalive-two")));
        Check(await replacementStore.HandleSharedAsync(sharedRpc.ToString(), "keepalive-two:effect:0", CancellationToken.None) == sharedResponse,
            "retained shared receipt replays safely after completed parent-intent retention");
        Console.WriteLine("Native persistence assertions: " + checks);
    }
}

internal sealed class FenceMessage : Message
{
    internal static long Player;
    internal static ManualResetEventSlim BeforeWrite, ContinueWrite;
    public FenceMessage(Device device, Reader reader) : base(device, reader) { }
    internal override void Process()
    {
        BeforeWrite.Set();
        if (!ContinueWrite.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("fencing fixture did not release");
        if (!GameStateStore.TryReadPlayer(Player, out string avatar, out string home)) throw new Exception("missing fixture player");
        JObject value = JObject.Parse(avatar); value["PlayerName"] = "Fenced committed";
        GameStateStore.WritePlayer(Player, value.ToString(), home);
    }
}

internal sealed class TransientMessage : Message
{
    internal static long Player;
    internal static int Calls;
    public TransientMessage(Device device, Reader reader) : base(device, reader) { }
    internal override void Process()
    {
        int call = Interlocked.Increment(ref Calls);
        if (!GameStateStore.TryReadPlayer(Player, out string avatar, out string home)) throw new Exception("missing retry fixture");
        JObject value = JObject.Parse(avatar); value["NativeRetryProbe"] = (value.Value<int?>("NativeRetryProbe") ?? 0) + 1;
        value["PlayerName"] = "Transient committed";
        GameStateStore.WritePlayer(Player, value.ToString(), home);
        if (call == 1)
        {
            var error = new MongoException("injected native transaction failure"); error.AddErrorLabel("TransientTransactionError"); throw error;
        }
    }
}
