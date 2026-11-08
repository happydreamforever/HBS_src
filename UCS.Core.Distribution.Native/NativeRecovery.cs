#if HBS_NATIVE
using System;
using System.Threading;
using System.Threading.Tasks;
using HBS.Distributed.Messaging;
using MongoDB.Bson;
using MongoDB.Driver;
using StackExchange.Redis;
using UCS.Database;

namespace UCS.Core.Distribution.Native;

internal static class NativeRecovery
{
    internal static string PresenceKey(NativeSettings settings, string gateway) => "hbs:{" + settings.Namespace + "-native-gateway-" + gateway + "}:alive";
    internal static async Task KeepGatewayAlive(NativeSettings settings, CancellationToken cancellation, TaskCompletionSource<bool> ready = null)
    {
        using var redis = await ConnectionMultiplexer.ConnectAsync(settings.Redis);
        var database = redis.GetDatabase();
        try
        {
            while (!cancellation.IsCancellationRequested)
            {
                await database.StringSetAsync(PresenceKey(settings, settings.WorkerId), settings.WorkerId, TimeSpan.FromSeconds(15));
                ready?.TrySetResult(true);
                await Task.Delay(3000, cancellation);
            }
        }
        finally { await database.KeyDeleteAsync(PresenceKey(settings, settings.WorkerId)); }
    }
    internal static async Task Run(NativeSettings settings, RedisStreamBus bus, CancellationToken cancellation)
    {
        using var redis = await ConnectionMultiplexer.ConnectAsync(settings.Redis);
        var db = redis.GetDatabase();
        var intents = Mongo.Database.GetCollection<BsonDocument>("NativeIntents");
        var sessions = Mongo.Database.GetCollection<BsonDocument>("NativeSessions");
        while (!cancellation.IsCancellationRequested)
        {
            try
            {
                var pending = await intents.Find(Builders<BsonDocument>.Filter.Eq("Completed", false) & Builders<BsonDocument>.Filter.Lt("CreatedAtUtc", DateTime.UtcNow.AddSeconds(-10)))
                    .Sort(Builders<BsonDocument>.Sort.Ascending("PlayerId").Ascending("SessionId").Ascending("Sequence")).Limit(100).ToListAsync(cancellation);
                foreach (BsonDocument row in pending)
                {
                    string id = row["_id"].AsString;
                    if (!await db.StringSetAsync("hbs:{" + settings.Namespace + "-recovery}:" + id, settings.WorkerId, TimeSpan.FromSeconds(15), When.NotExists)) continue;
                    NativeRequest request = NativeWire.Open<NativeRequest>(row["Request"].AsString, settings.Secret, "intent:" + id);
                    string operation = row["OperationId"].AsString;
                    await bus.EnqueueAsync("native-player", request.PlayerId.ToString(), operation, NativeWire.Seal(request, settings.Secret, operation), cancellation);
                }
                var live = await sessions.Find(new BsonDocument("Closed", false)).Sort(Builders<BsonDocument>.Sort.Ascending("UpdatedAtUtc")).Limit(200).ToListAsync(cancellation);
                foreach (BsonDocument row in live)
                {
                    string gateway = row.GetValue("GatewayId", "").AsString;
                    if (string.IsNullOrEmpty(gateway) || await db.KeyExistsAsync(PresenceKey(settings, gateway))) continue;
                    string sessionId = row["_id"].AsString;
                    string operation = "disconnect:" + sessionId + ":" + row["LastSequence"].ToInt64();
                    if (!await db.StringSetAsync("hbs:{" + settings.Namespace + "-recovery}:" + operation, settings.WorkerId, TimeSpan.FromSeconds(15), When.NotExists)) continue;
                    var close = new NativeRequest { Kind = "close", PlayerId = row["PlayerId"].ToInt64(), GatewayId = gateway,
                        SessionId = sessionId, Sequence = row["LastSequence"].ToInt64() + 1 };
                    await bus.EnqueueAsync("native-player", close.PlayerId.ToString(), operation, NativeWire.Seal(close, settings.Secret, operation), cancellation);
                }
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { break; }
            catch (Exception error) { Console.Error.WriteLine("Native recovery retry: " + error.GetType().Name); }
            await Task.Delay(5000, cancellation);
        }
    }
}
#endif
