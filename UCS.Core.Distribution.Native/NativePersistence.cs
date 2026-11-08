#if HBS_NATIVE
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MongoDB.Bson;
using MongoDB.Driver;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UCS.Database;
using UCS.Logic;

namespace UCS.Core.Distribution.Native;

// Existing Players/Clans/GameState repositories execute in the same Mongo
// transaction via NativeMongoProxy. No alternate game-state schema is used.
internal sealed class NativePersistence
{
    private const long LeaseMs = 30000;
    private readonly NativeSettings settings;
    private readonly NativeSessionEngine engine;
    private readonly IMongoCollection<BsonDocument> players;
    private readonly IMongoCollection<BsonDocument> sessions;
    private readonly IMongoCollection<BsonDocument> receipts;
    private readonly IMongoCollection<BsonDocument> intents;
    private readonly IMongoCollection<BsonDocument> outbox;
    private readonly IMongoCollection<BsonDocument> coordinator;
    private readonly IMongoCollection<BsonDocument> outboxCounters;
    // Only serialize local execution; Mongo fencing and the broker retain
    // ownership/order. Fixed stripes keep historical player IDs from retaining locks.
    private readonly SemaphoreSlim[] playerLocks = Enumerable.Range(0, 4096).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private readonly ConcurrentDictionary<string, CommittedSession> committed = new ConcurrentDictionary<string, CommittedSession>(StringComparer.Ordinal);
    private readonly SemaphoreSlim sharedLock = new SemaphoreSlim(1, 1);
    private long sharedCacheEpoch = long.MinValue; // Accessed only while sharedLock is held.
    private static readonly TransactionOptions Transaction = new TransactionOptions(ReadConcern.Snapshot, ReadPreference.Primary, WriteConcern.WMajority);

    internal NativePersistence(NativeSettings settings, NativeSessionEngine engine)
    {
        this.settings = settings ?? throw new ArgumentNullException(nameof(settings));
        this.engine = engine ?? throw new ArgumentNullException(nameof(engine));
        players = Mongo.Database.GetCollection<BsonDocument>("Players");
        sessions = Mongo.Database.GetCollection<BsonDocument>("NativeSessions");
        receipts = Mongo.Database.GetCollection<BsonDocument>("NativeReceipts");
        intents = Mongo.Database.GetCollection<BsonDocument>("NativeIntents");
        outbox = Mongo.Database.GetCollection<BsonDocument>("NativeOutbox");
        coordinator = Mongo.Database.GetCollection<BsonDocument>("NativeCoordinator");
        outboxCounters = Mongo.Database.GetCollection<BsonDocument>("NativeOutboxCounters");
    }

    internal void Initialize()
    {
        var hello = Mongo.Database.RunCommand<BsonDocument>(new BsonDocument("hello", 1));
        if (!hello.Contains("logicalSessionTimeoutMinutes") || (!hello.Contains("setName") && hello.GetValue("msg", "").AsString != "isdbgrid"))
            throw new InvalidOperationException("Native distributed runtime requires Mongo transactions on a replica set or mongos");
        // Collection creation inside a first transaction races another player's
        // first commit. Create namespaces before traffic; NamespaceExists is
        // expected when several roles initialize concurrently.
        EnsureCollection("distributed_metadata");
        var metadata = Mongo.Database.GetCollection<BsonDocument>("distributed_metadata");
        try { metadata.UpdateOne(new BsonDocument("_id", "runtime"), Builders<BsonDocument>.Update.SetOnInsert("Kind", "HBS.Native.v1"), new UpdateOptions { IsUpsert = true }); }
        catch (MongoWriteException error) when (error.WriteError.Category == ServerErrorCategory.DuplicateKey) { }
        if (metadata.Find(new BsonDocument("_id", "runtime")).First()["Kind"].AsString != "HBS.Native.v1")
            throw new InvalidOperationException("Stop the legacy writer and explicitly migrate its runtime marker before native startup");
        foreach (string name in new[] { "Players", "Users", "Counters", "GameState", "GameStateChunks", "Clans", "CoopMissionConfigs",
            "ActivityLogs", "ActivityStreams", "ActivityMeta", "AdminChatMessages", "NativeSessions", "NativeReceipts", "NativeIntents", "NativeOutbox", "NativeCoordinator", "NativeOutboxCounters" })
            EnsureCollection(name);
        try { outboxCounters.UpdateOne(new BsonDocument("_id", "outbox"), Builders<BsonDocument>.Update.SetOnInsert("Value", 0L), new UpdateOptions { IsUpsert = true }); }
        catch (MongoWriteException error) when (error.WriteError.Category == ServerErrorCategory.DuplicateKey) { }
        GameStateStore.Initialize();
        sessions.Indexes.CreateOne(new CreateIndexModel<BsonDocument>(Builders<BsonDocument>.IndexKeys.Ascending("PlayerId").Ascending("Closed")));
        intents.Indexes.CreateOne(new CreateIndexModel<BsonDocument>(Builders<BsonDocument>.IndexKeys.Ascending("Completed").Ascending("PlayerId")));
        outbox.Indexes.CreateOne(new CreateIndexModel<BsonDocument>(Builders<BsonDocument>.IndexKeys.Ascending("Published").Ascending("Sequence")));
        foreach (var collection in new[] { receipts, intents, sessions })
            collection.Indexes.CreateOne(new CreateIndexModel<BsonDocument>(Builders<BsonDocument>.IndexKeys.Ascending("ExpiresAtUtc"),
                new CreateIndexOptions { ExpireAfter = TimeSpan.Zero }));
    }

    internal static void AssertPlayerWrite(long playerId)
    {
        var context = NativeFrameContext.Current;
        if (context == null || context.Session == null || context.IsSharedService || context.PlayerId != playerId)
            throw new InvalidOperationException("Native player mutation must run in its owner's fenced transaction");
    }

    internal async Task<NativeReply> HandleAsync(NativeRequest request, string operationId, CancellationToken cancellation)
    {
        Validate(request, operationId);
        ulong playerHash = unchecked((ulong)request.PlayerId);
        SemaphoreSlim gate = playerLocks[(int)((playerHash ^ (playerHash >> 32)) & 4095)];
        await gate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            for (int attempt = 0; ; attempt++)
            {
                try { return await HandlePlayerAsync(request, operationId, cancellation).ConfigureAwait(false); }
                catch (Exception error) when (attempt < 7 && IsTransient(error) && !cancellation.IsCancellationRequested)
                { await Task.Delay(Math.Min(1000, 20 * (1 << attempt)), cancellation).ConfigureAwait(false); }
            }
        }
        finally { gate.Release(); }
    }

    private async Task<NativeReply> HandlePlayerAsync(NativeRequest request, string operationId, CancellationToken cancellation)
    {
        string id = OperationKey(request.PlayerId, operationId);
        string hash = RequestHash(request);
        BsonDocument receipt = await receipts.Find(new BsonDocument("_id", id)).FirstOrDefaultAsync(cancellation).ConfigureAwait(false);
        if (receipt != null) return ReadReply(receipt, id, hash);
        if (request.Kind == "frame")
        {
            var priorSession = await sessions.Find(new BsonDocument("_id", request.SessionId))
                .Project(new BsonDocument { ["PlayerId"] = 1, ["LastSequence"] = 1, ["OutputSequence"] = 1 }).FirstOrDefaultAsync(cancellation).ConfigureAwait(false);
            if (priorSession != null && priorSession["PlayerId"].ToInt64() == request.PlayerId)
            {
                if (priorSession["LastSequence"].ToInt64() >= request.Sequence)
                    return new NativeReply { Success = false, Error = "stale_frame_closed", SessionId = request.SessionId, Close = true,
                        OutputSequence = priorSession["OutputSequence"].ToInt64() };
                if (priorSession["LastSequence"].ToInt64() + 1 != request.Sequence)
                    return new NativeReply { Success = false, Error = "native_sequence_gap", SessionId = request.SessionId, Close = true,
                        OutputSequence = priorSession["OutputSequence"].ToInt64() };
            }
        }
        if (request.Kind == "open" && !new AuthRepository(string.Empty).VerifyToken(request.PlayerId, request.PassToken))
            return new NativeReply { Success = false, Error = "invalid_credentials", SessionId = request.SessionId, Close = true };
        if (request.Kind == "open")
        {
            var pending = Builders<BsonDocument>.Filter.Eq("PlayerId", request.PlayerId)
                & Builders<BsonDocument>.Filter.Eq("Completed", false) & Builders<BsonDocument>.Filter.Ne("_id", id);
            if (await intents.Find(pending).Limit(1).AnyAsync(cancellation).ConfigureAwait(false))
                return new NativeReply { Success = false, Error = "pending_native_operation", SessionId = request.SessionId, Close = true };
        }
        // This receipt-independent intent is durable before a shared-domain RPC
        // can commit. Retries are bound to the exact original native frame.
        await SaveIntentAsync(id, request, operationId, hash, cancellation).ConfigureAwait(false);
        BsonDocument owner = await AcquirePlayerAsync(request.PlayerId, cancellation).ConfigureAwait(false);
        long epoch = owner["NativeOwnerEpoch"].ToInt64();
        using var transaction = await Mongo.Client.StartSessionAsync(cancellationToken: cancellation).ConfigureAwait(false);
        transaction.StartTransaction(Transaction);
        string activeSession = request.SessionId;
        NativeFrameContext attemptedContext = null;
        try
        {
            var existing = await receipts.Find(transaction, new BsonDocument("_id", id)).FirstOrDefaultAsync(cancellation).ConfigureAwait(false);
            if (existing != null)
            {
                await transaction.AbortTransactionAsync(cancellation).ConfigureAwait(false);
                return ReadReply(existing, id, hash);
            }
            BsonDocument player = await players.Find(transaction, PlayerFilter(request.PlayerId)).FirstOrDefaultAsync(cancellation).ConfigureAwait(false)
                ?? throw new InvalidOperationException("Native player does not exist");
            string boundSession = String(player, "NativeSessionId");
            if (request.Kind == "effect") activeSession = boundSession;
            using var context = new NativeFrameContext(transaction, request.PlayerId, operationId, sessionId: activeSession);
            attemptedContext = context;
            NativeReply reply;
            if (request.Kind == "open") reply = Open(request, player, transaction, context);
            else
            {
                BsonDocument saved = string.IsNullOrEmpty(activeSession) ? null : sessions.Find(transaction, new BsonDocument("_id", activeSession)).Project(new BsonDocument("Snapshot", 0)).FirstOrDefault();
                bool live = saved != null && saved["PlayerId"].ToInt64() == request.PlayerId && !saved.GetValue("Closed", true).ToBoolean()
                    && String(player, "NativeSessionId") == activeSession;
                if (request.Kind != "effect" && !live)
                    reply = new NativeReply { Success = false, Error = "session_superseded", SessionId = request.SessionId, Close = true,
                        OutputSequence = saved?.GetValue("OutputSequence", 0L).ToInt64() ?? 0 };
                else
                {
                    bool pureOutput = request.Kind == "effect" && IsPureOutputEffect(request.EffectType);
                    Level level;
                    if (live)
                    {
                        Restore(saved, epoch);
                        level = engine.Player(activeSession);
                        if (request.Kind == "effect" && level == null && !pureOutput)
                            level = Resources.DatabaseManager.GetAccount(request.PlayerId);
                    }
                    else level = pureOutput ? null : Resources.DatabaseManager.GetAccount(request.PlayerId);
                    if (request.Kind == "effect")
                    {
                        if (!pureOutput && level == null) throw new InvalidOperationException("Native effect target is missing");
                        // Offline/pre-login pure output is disposable: history lives
                        // in the shared store. Never hydrate a home just to drop chat.
                        if (level != null) NativePlayerEffects.Apply(level, request.EffectType, request.Payload ?? new JObject());
                        if (!pureOutput) SaveLevel(level);
                        reply = new NativeReply { SessionId = activeSession };
                        if (live)
                        {
                            reply = StoreSession(saved, context, saved["LastSequence"].ToInt64(), transaction);
                            StorePush(saved, reply, transaction, operationId + ":push");
                        }
                    }
                    else if (request.Kind == "frame")
                    {
                        if (request.Sequence != saved["LastSequence"].ToInt64() + 1)
                            throw new InvalidOperationException("Native input sequence is not the next committed frame");
                        byte[] frame = Convert.FromBase64String(request.Frame ?? "");
                        engine.Receive(activeSession, frame);
                        int identifier = (frame[0] << 8) | frame[1];
                        // 10108 has no game-state mutation. It still checkpoints
                        // native crypto/sequence/receipt, but does not rewrite the home.
                        if (identifier != 10108) SaveLevel(engine.Player(activeSession));
                        reply = StoreSession(saved, context, request.Sequence, transaction);
                    }
                    else
                    {
                        if (request.Sequence != saved["LastSequence"].ToInt64() + 1)
                            throw new InvalidOperationException("Native close sequence is not the next committed frame");
                        engine.Close(activeSession);
                        reply = new NativeReply { SessionId = activeSession, Close = true, OutputSequence = saved["OutputSequence"].ToInt64() + 1,
                            Packets = context.Packets.Select(Convert.ToBase64String).ToArray() };
                        sessions.UpdateOne(transaction, new BsonDocument("_id", activeSession), Builders<BsonDocument>.Update
                            .Set("Closed", true).Set("OutputSequence", reply.OutputSequence).Set("LastSequence", request.Sequence)
                            .Set("ExpiresAtUtc", DateTime.UtcNow.AddDays(7)).CurrentDate("UpdatedAtUtc"));
                    }
                }
            }
            if (context.Failure != null) throw new InvalidOperationException("A native repository operation failed inside the frame", context.Failure);
            SaveEffects(context, transaction);
            SaveClosedSessions(context, transaction, operationId);
            string nextSession = request.Kind == "open" ? request.SessionId : request.Kind == "close" && boundSession == request.SessionId ? "" : boundSession;
            var guard = OwnerGuard(request.PlayerId, epoch);
            var finalWrite = players.UpdateOne(transaction, guard,
                Builders<BsonDocument>.Update.Set("NativeSessionId", nextSession).CurrentDate("NativeUpdatedAtUtc"));
            if (finalWrite.MatchedCount != 1) throw new InvalidOperationException("Native player ownership expired or was superseded");
            var committedReceipt = new BsonDocument
            {
                ["_id"] = id, ["PlayerId"] = request.PlayerId, ["OperationId"] = operationId, ["RequestHash"] = hash,
                ["Reply"] = NativeWire.Seal(reply, settings.Secret, "receipt:" + id), ["CreatedAtUtc"] = DateTime.UtcNow
            };
            // Internal effects and shared mutation receipts must survive command
            // log retention: their IDs are also used by retained outbox replay.
            if (request.Kind != "effect") committedReceipt["ExpiresAtUtc"] = DateTime.UtcNow.AddHours(24);
            receipts.InsertOne(transaction, committedReceipt);
            intents.UpdateOne(transaction, new BsonDocument("_id", id), Builders<BsonDocument>.Update.Set("Completed", true)
                .Set("ExpiresAtUtc", DateTime.UtcNow.AddHours(24)).CurrentDate("CompletedAtUtc"));
            await CommitAsync(transaction, cancellation).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(activeSession))
            {
                if (reply.Close || reply.OutputSequence <= 0 || !engine.Contains(activeSession)) ForgetSession(activeSession);
                else committed[activeSession] = new CommittedSession(reply.OutputSequence, epoch);
            }
            return reply;
        }
        catch (Exception error)
        {
            if (transaction.IsInTransaction) try { await transaction.AbortTransactionAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
            if (!string.IsNullOrEmpty(activeSession)) ForgetSession(activeSession);
            NativeSharedRpc.ResetCaches();
            // Parse/crypto failures with no committed shared mutation are safely
            // rejected after the personal transaction rolls back. Otherwise the
            // parent intent remains pending until forward recovery completes it.
            if (request.Kind == "frame" && attemptedContext != null && !attemptedContext.SharedMutationIssued
                && attemptedContext.Failure == null && IsClientFrameError(error))
                return await RejectFrameAsync(request, operationId, id, hash, epoch, cancellation).ConfigureAwait(false);
            throw;
        }
    }

    private async Task<NativeReply> RejectFrameAsync(NativeRequest request, string operationId, string id, string hash, long epoch, CancellationToken cancellation)
    {
        using var transaction = await Mongo.Client.StartSessionAsync(cancellationToken: cancellation).ConfigureAwait(false);
        transaction.StartTransaction(Transaction);
        try
        {
            var prior = await receipts.Find(transaction, new BsonDocument("_id", id)).FirstOrDefaultAsync(cancellation).ConfigureAwait(false);
            if (prior != null) { await transaction.AbortTransactionAsync(cancellation).ConfigureAwait(false); return ReadReply(prior, id, hash); }
            var saved = await sessions.Find(transaction, new BsonDocument("_id", request.SessionId)).FirstOrDefaultAsync(cancellation).ConfigureAwait(false)
                ?? throw new InvalidOperationException("Rejected native frame lost its session");
            if (saved["PlayerId"].ToInt64() != request.PlayerId) throw new InvalidOperationException("Rejected native frame has another owner");
            var guard = OwnerGuard(request.PlayerId, epoch) & Builders<BsonDocument>.Filter.Eq("NativeSessionId", request.SessionId);
            if ((await players.UpdateOneAsync(transaction, guard, Builders<BsonDocument>.Update.Set("NativeSessionId", "").CurrentDate("NativeUpdatedAtUtc"), cancellationToken: cancellation).ConfigureAwait(false)).MatchedCount != 1)
                throw new InvalidOperationException("Rejected native frame ownership expired or was superseded");
            var reply = new NativeReply { Success = false, Error = "invalid_native_frame", SessionId = request.SessionId, Close = true,
                OutputSequence = saved["OutputSequence"].ToInt64() + 1 };
            await sessions.UpdateOneAsync(transaction, new BsonDocument("_id", request.SessionId), Builders<BsonDocument>.Update.Set("Closed", true)
                .Set("OutputSequence", reply.OutputSequence).Set("LastSequence", Math.Max(request.Sequence, saved["LastSequence"].ToInt64()))
                .Set("ExpiresAtUtc", DateTime.UtcNow.AddDays(7)).CurrentDate("UpdatedAtUtc"), cancellationToken: cancellation).ConfigureAwait(false);
            await receipts.InsertOneAsync(transaction, new BsonDocument { ["_id"] = id, ["PlayerId"] = request.PlayerId, ["OperationId"] = operationId,
                ["RequestHash"] = hash, ["Reply"] = NativeWire.Seal(reply, settings.Secret, "receipt:" + id), ["CreatedAtUtc"] = DateTime.UtcNow,
                ["ExpiresAtUtc"] = DateTime.UtcNow.AddHours(24) }, cancellationToken: cancellation).ConfigureAwait(false);
            await intents.UpdateOneAsync(transaction, new BsonDocument("_id", id), Builders<BsonDocument>.Update.Set("Completed", true)
                .Set("Rejected", true).Set("ExpiresAtUtc", DateTime.UtcNow.AddHours(24)).CurrentDate("CompletedAtUtc"), cancellationToken: cancellation).ConfigureAwait(false);
            await CommitAsync(transaction, cancellation).ConfigureAwait(false);
            return reply;
        }
        catch
        {
            if (transaction.IsInTransaction) try { await transaction.AbortTransactionAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
            throw;
        }
    }

    private static bool IsClientFrameError(Exception error) => error is CryptographicException or System.IO.EndOfStreamException
        or ArgumentException or FormatException or IndexOutOfRangeException;

    private NativeReply Open(NativeRequest request, BsonDocument player, IClientSessionHandle transaction, NativeFrameContext context)
    {
        string oldId = String(player, "NativeSessionId");
        var existing = sessions.Find(transaction, new BsonDocument("_id", request.SessionId)).FirstOrDefault();
        if (existing != null) throw new InvalidOperationException("A native session ID cannot be reused for another open operation");
        if (!string.IsNullOrEmpty(oldId) && oldId != request.SessionId)
        {
            ForgetSession(oldId);
            var old = sessions.Find(transaction, new BsonDocument("_id", oldId)).FirstOrDefault();
            if (old != null && !old.GetValue("Closed", true).ToBoolean())
            {
                var close = new NativeReply { SessionId = oldId, OutputSequence = old["OutputSequence"].ToInt64() + 1, Close = true };
                sessions.UpdateOne(transaction, new BsonDocument("_id", oldId), Builders<BsonDocument>.Update.Set("Closed", true).Set("OutputSequence", close.OutputSequence).Set("ExpiresAtUtc", DateTime.UtcNow.AddDays(7)));
                StorePush(old, close, transaction, context.OperationId + ":replace");
            }
        }
        if (engine.Contains(request.SessionId)) ForgetSession(request.SessionId);
        engine.Open(request.SessionId, request.PlayerId, request.PassToken, request.IPAddress,
            bytes => NativeFrameContext.RecordPacket(request.SessionId, bytes), () => NativeFrameContext.RecordClose(request.SessionId));
        var reply = new NativeReply { SessionId = request.SessionId, OutputSequence = 1 };
        sessions.InsertOne(transaction, new BsonDocument
        {
            ["_id"] = request.SessionId, ["PlayerId"] = request.PlayerId, ["GatewayId"] = request.GatewayId,
            ["Snapshot"] = NativeWire.Seal(engine.Capture(request.SessionId), settings.Secret, "snapshot:" + request.SessionId),
            ["LastSequence"] = 0L, ["OutputSequence"] = 1L, ["Closed"] = false,
            ["CreatedAtUtc"] = DateTime.UtcNow, ["UpdatedAtUtc"] = DateTime.UtcNow
        });
        return reply;
    }

    private void Restore(BsonDocument saved, long epoch)
    {
        string id = saved["_id"].AsString;
        if (engine.Contains(id) && committed.TryGetValue(id, out CommittedSession version)
            && version.Epoch == epoch && version.OutputSequence == saved["OutputSequence"].ToInt64()) return;
        ForgetSession(id);
        if (!saved.Contains("Snapshot"))
        {
            var transaction = NativeFrameContext.Current?.Session ?? throw new InvalidOperationException("Native restore requires a transaction");
            var material = sessions.Find(transaction, new BsonDocument("_id", id)).Project(new BsonDocument("Snapshot", 1)).First();
            saved["Snapshot"] = material["Snapshot"];
        }
        string snapshot = NativeWire.Open<string>(saved["Snapshot"].AsString, settings.Secret, "snapshot:" + id);
        // Before 10101 logs in, a session only needs protocol/crypto state. Loading
        // Level here would perform alliance RPC reads for every handshake packet.
        bool hasPlayer = JObject.Parse(snapshot).Value<bool>("hasPlayer");
        Level current = hasPlayer ? Resources.DatabaseManager.GetAccount(saved["PlayerId"].ToInt64()) : null;
        engine.Restore(id, snapshot, current, bytes => NativeFrameContext.RecordPacket(id, bytes), () => NativeFrameContext.RecordClose(id));
    }

    private void ForgetSession(string sessionId)
    {
        committed.TryRemove(sessionId, out _);
        engine.Forget(sessionId);
    }
    private sealed class CommittedSession(long outputSequence, long epoch)
    {
        internal readonly long OutputSequence = outputSequence;
        internal readonly long Epoch = epoch;
    }

    private NativeReply StoreSession(BsonDocument saved, NativeFrameContext context, long sequence, IClientSessionHandle transaction)
    {
        string id = saved["_id"].AsString;
        var reply = new NativeReply { SessionId = id, OutputSequence = saved["OutputSequence"].ToInt64() + 1,
            Packets = context.Packets.Select(Convert.ToBase64String).ToArray(), Close = context.Close };
        var update = Builders<BsonDocument>.Update
            .Set("Snapshot", NativeWire.Seal(engine.Capture(id), settings.Secret, "snapshot:" + id))
            .Set("LastSequence", sequence).Set("OutputSequence", reply.OutputSequence).Set("Closed", reply.Close).CurrentDate("UpdatedAtUtc");
        if (reply.Close) update = update.Set("ExpiresAtUtc", DateTime.UtcNow.AddDays(7));
        sessions.UpdateOne(transaction, new BsonDocument("_id", id), update);
        return reply;
    }

    private static bool IsPureOutputEffect(string type) => type is "packet" or "spectate.header" or "spectate.data" or "spectate.failed";

    private static void SaveLevel(Level level)
    {
        if (level?.Avatar == null) return;
        level.homeBaseManager.ProcessHomeBase();
        PlayerSaveMysqlMirror.Save(level);
    }

    private void SaveEffects(NativeFrameContext context, IClientSessionHandle transaction)
    {
        foreach (NativeEffect effect in context.Effects)
        {
            string id = Scoped("effect", context.PlayerId.ToString(), effect.Id);
            outbox.InsertOne(transaction, new BsonDocument { ["_id"] = id, ["Kind"] = "effect",
                ["Effect"] = BsonDocument.Parse(JsonConvert.SerializeObject(effect)), ["GatewayId"] = "",
                ["Published"] = false, ["Sequence"] = NextOutboxSequence(transaction), ["CreatedAtUtc"] = DateTime.UtcNow });
        }
    }

    private long NextOutboxSequence(IClientSessionHandle transaction)
    {
        var value = outboxCounters.FindOneAndUpdate(transaction, new BsonDocument("_id", "outbox"),
            Builders<BsonDocument>.Update.Inc("Value", 1L), new FindOneAndUpdateOptions<BsonDocument> { ReturnDocument = ReturnDocument.After });
        return value?["Value"].ToInt64() ?? throw new InvalidOperationException("Native outbox sequence was not initialized");
    }

    private void SaveClosedSessions(NativeFrameContext context, IClientSessionHandle transaction, string operationId)
    {
        int index = 0;
        foreach (string id in context.ClosedSessions.Distinct(StringComparer.Ordinal))
        {
            var saved = sessions.Find(transaction, new BsonDocument("_id", id)).FirstOrDefault();
            if (saved == null || saved.GetValue("Closed", true).ToBoolean()) continue;
            if (saved["PlayerId"].ToInt64() != context.PlayerId) throw new InvalidOperationException("Cross-player native closes require an owner effect");
            var reply = new NativeReply { SessionId = id, OutputSequence = saved["OutputSequence"].ToInt64() + 1, Close = true };
            sessions.UpdateOne(transaction, new BsonDocument("_id", id), Builders<BsonDocument>.Update.Set("Closed", true).Set("OutputSequence", reply.OutputSequence).Set("ExpiresAtUtc", DateTime.UtcNow.AddDays(7)));
            StorePush(saved, reply, transaction, operationId + ":close:" + index++);
        }
    }

    private void StorePush(BsonDocument saved, NativeReply reply, IClientSessionHandle transaction, string operationId)
    {
        var push = new NativePush { SessionId = reply.SessionId, OutputSequence = reply.OutputSequence, Packets = reply.Packets, Close = reply.Close };
        outbox.InsertOne(transaction, new BsonDocument
        {
            ["_id"] = Scoped("push", saved["PlayerId"].ToString(), operationId), ["Kind"] = "push",
            ["Push"] = BsonDocument.Parse(JsonConvert.SerializeObject(push)), ["GatewayId"] = String(saved, "GatewayId"),
            ["Published"] = false, ["Sequence"] = NextOutboxSequence(transaction), ["CreatedAtUtc"] = DateTime.UtcNow
        });
    }

    private async Task SaveIntentAsync(string id, NativeRequest request, string operationId, string hash, CancellationToken cancellation)
    {
        try
        {
            await intents.UpdateOneAsync(new BsonDocument("_id", id), Builders<BsonDocument>.Update
                .SetOnInsert("PlayerId", request.PlayerId).SetOnInsert("OperationId", operationId).SetOnInsert("RequestHash", hash)
                .SetOnInsert("SessionId", request.SessionId ?? "").SetOnInsert("Sequence", request.Sequence).SetOnInsert("Kind", request.Kind)
                .SetOnInsert("Request", NativeWire.Seal(request, settings.Secret, "intent:" + id)).SetOnInsert("Completed", false)
                .SetOnInsert("CreatedAtUtc", DateTime.UtcNow), new UpdateOptions { IsUpsert = true }, cancellation).ConfigureAwait(false);
        }
        catch (MongoWriteException error) when (error.WriteError.Category == ServerErrorCategory.DuplicateKey) { }
        var existing = await intents.Find(new BsonDocument("_id", id)).FirstAsync(cancellation).ConfigureAwait(false);
        if (existing["RequestHash"].AsString != hash) throw new InvalidOperationException("Native operation ID was reused for another request");
    }

    private async Task<BsonDocument> AcquirePlayerAsync(long playerId, CancellationToken cancellation)
    {
        var available = PlayerFilter(playerId) & new BsonDocument("$or", new BsonArray
        {
            new BsonDocument { ["NativeOwnerId"] = settings.WorkerId, ["$expr"] = new BsonDocument("$gt", new BsonArray { Until("NativeLeaseUntil"), "$$NOW" }) },
            new BsonDocument("$expr", new BsonDocument("$lte", new BsonArray { Until("NativeLeaseUntil"), "$$NOW" }))
        });
        var owned = await players.FindOneAndUpdateAsync(available, LeaseUpdate("Native"),
            new FindOneAndUpdateOptions<BsonDocument> { ReturnDocument = ReturnDocument.After }, cancellation).ConfigureAwait(false);
        return owned ?? throw new InvalidOperationException("Native player is owned by another active worker or is missing");
    }

    private UpdateDefinition<BsonDocument> LeaseUpdate(string prefix)
    {
        string owner = prefix + "OwnerId", epoch = prefix + "OwnerEpoch", until = prefix + "LeaseUntil";
        var current = new BsonDocument("$and", new BsonArray
        { new BsonDocument("$eq", new BsonArray { "$" + owner, settings.WorkerId }), new BsonDocument("$gt", new BsonArray { Until(until), "$$NOW" }) });
        var stage = new BsonDocument("$set", new BsonDocument
        {
            [owner] = settings.WorkerId,
            [epoch] = new BsonDocument("$cond", new BsonArray { current, new BsonDocument("$ifNull", new BsonArray { "$" + epoch, 0L }),
                new BsonDocument("$add", new BsonArray { new BsonDocument("$ifNull", new BsonArray { "$" + epoch, 0L }), 1L }) }),
            [until] = new BsonDocument("$add", new BsonArray { "$$NOW", LeaseMs })
        });
        return Builders<BsonDocument>.Update.Pipeline(new[] { stage });
    }
    private static BsonValue Until(string field) => new BsonDocument("$ifNull", new BsonArray { "$" + field, DateTime.UnixEpoch });
    private FilterDefinition<BsonDocument> OwnerGuard(long playerId, long epoch) => PlayerFilter(playerId)
        & new BsonDocument { ["NativeOwnerId"] = settings.WorkerId, ["NativeOwnerEpoch"] = epoch,
            ["$expr"] = new BsonDocument("$gt", new BsonArray { "$NativeLeaseUntil", "$$NOW" }) };
    private static FilterDefinition<BsonDocument> PlayerFilter(long playerId) => Builders<BsonDocument>.Filter.Eq("PlayerId", playerId) | Builders<BsonDocument>.Filter.Eq("_id", playerId);
    private static string String(BsonDocument document, string field) => document.GetValue(field, BsonNull.Value).IsBsonNull ? "" : document[field].AsString;

    internal static string OperationKey(long playerId, string operationId) => Scoped("player", playerId.ToString(), operationId);
    internal static string RequestHash(NativeRequest request) => Scoped(JsonConvert.SerializeObject(request));
    private NativeReply ReadReply(BsonDocument receipt, string id, string hash)
    {
        if (receipt["RequestHash"].AsString != hash) throw new InvalidOperationException("Native operation ID conflicts with its durable receipt");
        return NativeWire.Open<NativeReply>(receipt["Reply"].AsString, settings.Secret, "receipt:" + id);
    }
    private static string Scoped(params string[] values) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(values))));
    private static void Validate(NativeRequest request, string operationId)
    {
        if (request == null || request.PlayerId <= 0 || string.IsNullOrWhiteSpace(operationId) || operationId.Length > 256
            || request.Kind is not ("open" or "frame" or "close" or "effect")) throw new ArgumentException("Invalid native request");
        if (request.Kind != "effect" && (string.IsNullOrWhiteSpace(request.SessionId) || request.SessionId.Length > 128)) throw new ArgumentException("Invalid native session");
        if (request.Kind == "open" && (string.IsNullOrEmpty(request.PassToken) || string.IsNullOrWhiteSpace(request.GatewayId))) throw new ArgumentException("Native binding is missing");
        if (request.Kind == "frame" && (request.Frame == null || request.Frame.Length > 6 * 1024 * 1024 || request.Sequence < 1)) throw new ArgumentException("Invalid native frame");
        if (request.Kind == "effect" && (string.IsNullOrEmpty(request.EffectType) || request.Payload == null)) throw new ArgumentException("Invalid native effect");
    }

    private static async Task CommitAsync(IClientSessionHandle transaction, CancellationToken cancellation)
    {
        while (true)
        {
            try { await transaction.CommitTransactionAsync(cancellation).ConfigureAwait(false); return; }
            catch (MongoException error) when (error.HasErrorLabel("UnknownTransactionCommitResult") && !cancellation.IsCancellationRequested)
            { await Task.Delay(100, cancellation).ConfigureAwait(false); }
        }
    }

    internal async Task<string> HandleSharedAsync(string rpc, string operationId, CancellationToken cancellation)
    {
        for (int attempt = 0; ; attempt++)
        {
            try { return await HandleSharedOnceAsync(rpc, operationId, cancellation).ConfigureAwait(false); }
            catch (Exception error) when (attempt < 7 && IsTransient(error) && !cancellation.IsCancellationRequested)
            { await Task.Delay(Math.Min(1000, 20 * (1 << attempt)), cancellation).ConfigureAwait(false); }
        }
    }

    private async Task<string> HandleSharedOnceAsync(string rpc, string operationId, CancellationToken cancellation)
    {
        if (string.IsNullOrWhiteSpace(operationId) || rpc == null || rpc.Length > 4 * 1024 * 1024) throw new ArgumentException("Invalid native shared operation");
        var payload = JObject.Parse(rpc);
        long origin = payload.Value<long>("originPlayerId");
        string parent = payload.Value<string>("parentOperationId");
        if (origin <= 0 || string.IsNullOrEmpty(parent) || payload.Value<string>("operationId") != operationId)
            throw new InvalidOperationException("Native shared request has no authenticated parent intent");
        string id = Scoped("shared", origin.ToString(), operationId);
        string envelopeBinding = Scoped(origin.ToString(), parent, payload.Value<string>("manager"), payload.Value<string>("method"));
        var completedShared = await receipts.Find(new BsonDocument("_id", id)).FirstOrDefaultAsync(cancellation).ConfigureAwait(false);
        if (completedShared != null)
        {
            if (completedShared.GetValue("EnvelopeBinding", "").AsString != envelopeBinding)
                throw new InvalidOperationException("Native shared operation reused outside its original intent");
            return NativeWire.Open<string>(completedShared["Reply"].AsString, settings.Secret, "shared-receipt:" + id);
        }
        var parentIntent = await intents.Find(new BsonDocument("_id", OperationKey(origin, parent))).FirstOrDefaultAsync(cancellation).ConfigureAwait(false);
        if (parentIntent == null || parentIntent.GetValue("PlayerId", 0L).ToInt64() != origin)
            throw new InvalidOperationException("Native shared parent intent is missing");
        string binding = Scoped(origin.ToString(), parent, parentIntent["RequestHash"].AsString,
            payload.Value<string>("manager"), payload.Value<string>("method"));
        await sharedLock.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            var prior = await receipts.Find(new BsonDocument("_id", id)).FirstOrDefaultAsync(cancellation).ConfigureAwait(false);
            if (prior != null) return ReadShared(prior, id, binding);
            try { await coordinator.UpdateOneAsync(new BsonDocument("_id", "shared"), Builders<BsonDocument>.Update.SetOnInsert("NativeOwnerEpoch", 0L)
                .SetOnInsert("NativeLeaseUntil", DateTime.UnixEpoch), new UpdateOptions { IsUpsert = true }, cancellation).ConfigureAwait(false); }
            catch (MongoWriteException error) when (error.WriteError.Category == ServerErrorCategory.DuplicateKey) { }
            FilterDefinition<BsonDocument> filter = Builders<BsonDocument>.Filter.Eq("_id", "shared") & new BsonDocument("$or", new BsonArray
            {
                new BsonDocument { ["NativeOwnerId"] = settings.WorkerId, ["$expr"] = new BsonDocument("$gt", new BsonArray { Until("NativeLeaseUntil"), "$$NOW" }) },
                new BsonDocument("$expr", new BsonDocument("$lte", new BsonArray { Until("NativeLeaseUntil"), "$$NOW" }))
            });
            var lease = await coordinator.FindOneAndUpdateAsync(filter, LeaseUpdate("Native"), new FindOneAndUpdateOptions<BsonDocument> { ReturnDocument = ReturnDocument.After }, cancellation).ConfigureAwait(false)
                ?? throw new InvalidOperationException("Native shared manager is owned by another active process");
            long epoch = lease["NativeOwnerEpoch"].ToInt64();
            if (sharedCacheEpoch != epoch)
            {
                // A different owner may have committed while this process was
                // paused. Never reuse aggregates across a lease incarnation.
                NativeSharedRpc.ResetCaches();
                sharedCacheEpoch = epoch;
            }
            using var transaction = await Mongo.Client.StartSessionAsync(cancellationToken: cancellation).ConfigureAwait(false);
            transaction.StartTransaction(Transaction);
            try
            {
                var duplicate = await receipts.Find(transaction, new BsonDocument("_id", id)).FirstOrDefaultAsync(cancellation).ConfigureAwait(false);
                if (duplicate != null) { await transaction.AbortTransactionAsync(cancellation).ConfigureAwait(false); return ReadShared(duplicate, id, binding); }
                using var context = new NativeFrameContext(transaction, origin, operationId, shared: true);
                string response = NativeSharedRpc.Dispatch(rpc);
                if (context.Failure != null) throw new InvalidOperationException("Native shared repository operation failed", context.Failure);
                SaveEffects(context, transaction);
                var guarded = new BsonDocument { ["_id"] = "shared", ["NativeOwnerId"] = settings.WorkerId, ["NativeOwnerEpoch"] = lease["NativeOwnerEpoch"],
                    ["$expr"] = new BsonDocument("$gt", new BsonArray { "$NativeLeaseUntil", "$$NOW" }) };
                if (coordinator.UpdateOne(transaction, guarded, Builders<BsonDocument>.Update.CurrentDate("UpdatedAtUtc")).MatchedCount != 1)
                    throw new InvalidOperationException("Native shared ownership expired or was superseded");
                receipts.InsertOne(transaction, new BsonDocument { ["_id"] = id, ["Binding"] = binding, ["EnvelopeBinding"] = envelopeBinding,
                    ["Reply"] = NativeWire.Seal(response, settings.Secret, "shared-receipt:" + id), ["CreatedAtUtc"] = DateTime.UtcNow });
                await CommitAsync(transaction, cancellation).ConfigureAwait(false);
                return response;
            }
            catch
            {
                if (transaction.IsInTransaction) try { await transaction.AbortTransactionAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
                NativeSharedRpc.ResetCaches(); throw;
            }
        }
        finally { sharedLock.Release(); }
    }
    private static void EnsureCollection(string name)
    {
        try { Mongo.Database.CreateCollection(name); }
        catch (MongoCommandException error) when (error.Code == 48) { }
    }

    private static bool IsTransient(Exception exception)
    {
        for (Exception error = exception; error != null; error = error.InnerException)
        {
            if (error is MongoException mongo && mongo.HasErrorLabel("TransientTransactionError")) return true;
            if (error is MongoCommandException command && command.Code is 112 or 244 or 246 or 251 or 48) return true;
            if (error is MongoWriteException write && write.WriteError.Code is 112 or 244 or 246 or 251) return true;
            if (error is AggregateException aggregate && aggregate.InnerExceptions.Any(IsTransient)) return true;
        }
        return false;
    }

    private string ReadShared(BsonDocument receipt, string id, string binding)
    {
        if (receipt["Binding"].AsString != binding) throw new InvalidOperationException("Native shared operation reused outside its parent intent");
        return NativeWire.Open<string>(receipt["Reply"].AsString, settings.Secret, "shared-receipt:" + id);
    }
}
#endif
