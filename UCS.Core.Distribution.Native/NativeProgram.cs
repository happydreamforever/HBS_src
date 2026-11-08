#if HBS_NATIVE
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HBS.Distributed.Messaging;
using MongoDB.Bson;
using MongoDB.Driver;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UCS.Database;
using UCS.Helpers;
using UCS.WebAPI;

namespace UCS.Core.Distribution.Native;

internal static class NativeProgram
{
    internal static async Task<int> Main(string[] arguments)
    {
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, args) => { args.Cancel = true; stop.Cancel(); };
        using var termination = OperatingSystem.IsWindows() ? null : System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGTERM,
            context => { context.Cancel = true; stop.Cancel(); });
        try
        {
            ConfigurationManager.Initialize();
            NativeSettings settings = NativeSettings.Load(arguments);
            if (settings.Role == "migrate") { Migrate(); return 0; }
            await using var bus = new RedisStreamBus(new MessagingOptions
            {
                RedisConfiguration = settings.Redis, Namespace = settings.Namespace, PartitionCount = settings.PartitionCount,
                QueueCapacity = 1024, MaxConcurrentEntities = 16, MaxInFlightPerPartition = 64, MaxPayloadBytes = 12 * 1024 * 1024
            });
            using var engine = new NativeSessionEngine(settings.MaxConnections, settings.MaxFrame);
            var persistence = new NativePersistence(settings, engine);
            persistence.Initialize();
            if (settings.Role == "gateway") { await new NativeGateway(settings, bus).RunAsync(stop.Token); return 0; }
            if (settings.Role == "auth")
            {
                string port = Environment.GetEnvironmentVariable("HBS_NATIVE_AUTH_PORT");
                if (port != null) ConfigurationManager.AppSettings["APIPort"] = port;
                ConfigurationManager.AppSettings["UseWebAPI"] = "true";
                new API();
                try { await Task.Delay(Timeout.Infinite, stop.Token); } finally { API.Stop(); }
                return 0;
            }
            NativeSharedRpc.ConfigureClient(rpc =>
            {
                JObject body = JObject.Parse(rpc);
                string operation = body.Value<string>("operationId");
                body["originPlayerId"] = NativeFrameContext.Current?.PlayerId ?? 0;
                body["parentOperationId"] = NativeFrameContext.Current?.OperationId;
                string manager = body.Value<string>("manager"), method = body.Value<string>("method");
                bool readOnly = manager == "AllianceManager" && new[] { "Get", "All", "FindByMember", "Search", "GetCoopMissionConfigurations", "TryGetCoopBase" }.Contains(method)
                    || manager == "ChatStore" && method == "Read"
                    || manager == "OutpostManager" && new[] { "GetOwner", "GetNpcName", "GetLevelFile", "GetOutpostRes", "GetOutpostProduction", "FindByOwner", "FindByOwnerAndId" }.Contains(method)
                    || manager == "AllianceMemberStatsStore" && method == "GetGrid";
                if (!readOnly && NativeFrameContext.Current != null) NativeFrameContext.Current.SharedMutationIssued = true;
                try
                {
                    string reply = bus.RequestAsync("native-shared", "shared", operation, NativeWire.Seal(body.ToString(Formatting.None), settings.Secret, operation), TimeSpan.FromSeconds(30), stop.Token).GetAwaiter().GetResult();
                    return NativeWire.Open<string>(reply, settings.Secret, operation);
                }
                catch (Exception error) { if (NativeFrameContext.Current != null) NativeFrameContext.Current.Failure = error; throw; }
            });
            if (settings.Role == "shared") NativeSharedRpc.DisableClient();
            NativeWorkerBootstrap.Initialize();
            Task commands;
            if (settings.Role == "shared")
                commands = bus.RunCommandsAsync("native-shared", new[] { bus.GetPartition("shared") }, settings.WorkerId,
                    async (delivery, token) => NativeWire.Seal(await persistence.HandleSharedAsync(NativeWire.Open<string>(delivery.Payload, settings.Secret, delivery.OperationId), delivery.OperationId, token), settings.Secret, delivery.OperationId), stop.Token);
            else
                commands = bus.RunCommandsAsync("native-player", settings.Partitions, settings.WorkerId, async (delivery, token) =>
                {
                    var request = NativeWire.Open<NativeRequest>(delivery.Payload, settings.Secret, delivery.OperationId);
                    if (request.PlayerId.ToString() != delivery.EntityId) throw new InvalidOperationException("Native player routing mismatch");
                    return NativeWire.Seal(await persistence.HandleAsync(request, delivery.OperationId, token), settings.Secret, delivery.OperationId);
                }, stop.Token);
            Task outbox = PublishOutbox(settings, bus, stop.Token);
            Task recovery = NativeRecovery.Run(settings, bus, stop.Token);
            Task first = await Task.WhenAny(commands, outbox, recovery);
            try { await first; } finally { stop.Cancel(); try { await Task.WhenAll(commands, outbox, recovery); } catch (OperationCanceledException) { } }
            return 0;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return 0; }
        catch (Exception error)
        {
            Console.Error.WriteLine("Native role failed: " + (Environment.GetEnvironmentVariable("HBS_NATIVE_DIAGNOSTICS") == "1" ? error.ToString() : error.GetType().Name));
            return 1;
        }
    }
    private static void Migrate()
    {
        var collection = Mongo.Database.GetCollection<BsonDocument>("distributed_metadata");
        var marker = collection.Find(new BsonDocument("_id", "runtime")).FirstOrDefault();
        if (marker != null && marker["Kind"].AsString != "HBS.Legacy.v1" && marker["Kind"].AsString != "HBS.Native.v1")
            throw new InvalidOperationException("Cannot convert an unrelated runtime database");
        collection.UpdateOne(new BsonDocument("_id", "runtime"), Builders<BsonDocument>.Update.Set("Kind", "HBS.Native.v1"), new UpdateOptions { IsUpsert = true });
        Console.WriteLine("Native runtime enabled; original Players, Users, Clans and gameplay state preserved. Keep the legacy writer stopped.");
    }
    private static async Task PublishOutbox(NativeSettings settings, RedisStreamBus bus, CancellationToken cancellation)
    {
        var outbox = Mongo.Database.GetCollection<BsonDocument>("NativeOutbox");
        using var broker = await StackExchange.Redis.ConnectionMultiplexer.ConnectAsync(settings.Redis);
        var presence = broker.GetDatabase();
        var coordinator = Mongo.Database.GetCollection<BsonDocument>("NativeCoordinator");
        try { await coordinator.UpdateOneAsync(new BsonDocument("_id", "outbox"), Builders<BsonDocument>.Update.SetOnInsert("Until", DateTime.UnixEpoch), new UpdateOptions { IsUpsert = true }, cancellation); }
        catch (MongoWriteException error) when (error.WriteError.Category == ServerErrorCategory.DuplicateKey) { }
        while (!cancellation.IsCancellationRequested)
        {
            try
            {
                var available = new BsonDocument { ["_id"] = "outbox", ["$or"] = new BsonArray
                {
                    new BsonDocument("Owner", settings.WorkerId),
                    new BsonDocument("$expr", new BsonDocument("$lte", new BsonArray { "$Until", "$$NOW" }))
                } };
                var renew = Builders<BsonDocument>.Update.Pipeline(new[] { new BsonDocument("$set", new BsonDocument
                    { ["Owner"] = settings.WorkerId, ["Until"] = new BsonDocument("$add", new BsonArray { "$$NOW", 10000L }) }) });
                var lease = await coordinator.FindOneAndUpdateAsync(available, renew, new FindOneAndUpdateOptions<BsonDocument> { ReturnDocument = ReturnDocument.After }, cancellation);
                if (lease == null) { await Task.Delay(250, cancellation); continue; }
                var rows = await outbox.Find(new BsonDocument("Published", false)).Sort(Builders<BsonDocument>.Sort.Ascending("Sequence").Ascending("_id")).Limit(100).ToListAsync(cancellation);
                foreach (BsonDocument row in rows)
                {
                    var fence = new BsonDocument { ["_id"] = "outbox", ["Owner"] = settings.WorkerId,
                        ["$expr"] = new BsonDocument("$gt", new BsonArray { "$Until", "$$NOW" }) };
                    if (await coordinator.FindOneAndUpdateAsync(fence, renew, new FindOneAndUpdateOptions<BsonDocument> { ReturnDocument = ReturnDocument.After }, cancellation) == null) break;
                    string id = row["_id"].AsString;
                    if (row["Kind"] == "effect")
                    {
                        NativeEffect effect = JsonConvert.DeserializeObject<NativeEffect>(row["Effect"].ToJson(new MongoDB.Bson.IO.JsonWriterSettings { OutputMode = MongoDB.Bson.IO.JsonOutputMode.RelaxedExtendedJson }));
                        var request = new NativeRequest { Kind = "effect", PlayerId = effect.PlayerId, EffectType = effect.Type, Payload = effect.Payload };
                        await bus.EnqueueAsync("native-player", effect.PlayerId.ToString(), id, NativeWire.Seal(request, settings.Secret, id), cancellation);
                    }
                    else if (row["Kind"] == "push")
                    {
                        var push = JsonConvert.DeserializeObject<NativePush>(row["Push"].ToJson(new MongoDB.Bson.IO.JsonWriterSettings { OutputMode = MongoDB.Bson.IO.JsonOutputMode.RelaxedExtendedJson }));
                        // Native pushes are transient; durable gameplay/activity state
                        // is already committed. A dead gateway cannot consume them.
                        if (await presence.KeyExistsAsync(NativeRecovery.PresenceKey(settings, row["GatewayId"].AsString)))
                            await bus.EnqueueAsync("native-push-" + row["GatewayId"].AsString, "gateway", id, NativeWire.Seal(push, settings.Secret, id), cancellation);
                    }
                    else throw new InvalidOperationException("Unknown native outbox kind");
                    await outbox.UpdateOneAsync(new BsonDocument("_id", id), Builders<BsonDocument>.Update.Set("Published", true), cancellationToken: cancellation);
                }
                if (rows.Count == 0) await Task.Delay(100, cancellation);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { break; }
            catch (Exception error)
            {
                Console.Error.WriteLine("Native outbox retry: " + error.GetType().Name);
                await Task.Delay(1000, cancellation);
            }
        }
    }
}
#endif
