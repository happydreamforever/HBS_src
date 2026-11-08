using System;
using System.Threading.Tasks;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Events;
using UCS.Core;
using UCS.Helpers;

namespace UCS.Database;

internal class Mongo
{
    internal static IMongoDatabase Database;
    internal static MongoClient Client;

    static Mongo()
    {
        var connectionString = Utils.ParseConfigString("MongoConnectionString", "mongodb://localhost:27017");
        var databaseName = Utils.ParseConfigString("MongoDatabaseName", "ubsdb");
        var settings = CreateSettings(connectionString);
        Client = new MongoClient(settings);
        Database = Client.GetDatabase(databaseName).WithWriteConcern(WriteConcern.WMajority)
            .WithReadPreference(ReadPreference.Primary);
#if HBS_NATIVE
        Database = UCS.Core.Distribution.Native.NativeMongoProxy.Wrap(Database);
#endif
        Logger.Say("MongoDB Database has been succesfully loaded.");
    }

    // One pool per server endpoint, shared by game, web and background work.
    // Explicit URI options take precedence over the deployment defaults.
    internal static MongoClientSettings CreateSettings(string connectionString)
    {
        var settings = MongoClientSettings.FromConnectionString(connectionString);
        bool Missing(string option) => connectionString.IndexOf(option + "=", StringComparison.OrdinalIgnoreCase) < 0;
        int Number(string key, int fallback, bool allowZero = false)
        {
            if (!int.TryParse(Utils.ParseConfigString(key, fallback.ToString()), out int number)
                || number < (allowZero ? 0 : 1)) throw new InvalidOperationException(key + " has an invalid value.");
            return number;
        }
        if (Missing("maxPoolSize")) settings.MaxConnectionPoolSize = Number("MongoMaxPoolSize", 100);
        if (Missing("minPoolSize")) settings.MinConnectionPoolSize = Number("MongoMinPoolSize", 0, true);
        if (Missing("maxConnecting")) settings.MaxConnecting = Number("MongoMaxConnecting", 4);
        if (Missing("waitQueueTimeoutMS")) settings.WaitQueueTimeout = TimeSpan.FromMilliseconds(Number("MongoWaitQueueTimeoutMs", 2000));
        if (Missing("connectTimeoutMS")) settings.ConnectTimeout = TimeSpan.FromMilliseconds(Number("MongoConnectTimeoutMs", 5000));
        if (Missing("socketTimeoutMS")) settings.SocketTimeout = TimeSpan.FromMilliseconds(Number("MongoSocketTimeoutMs", 20000));
        if (Missing("serverSelectionTimeoutMS")) settings.ServerSelectionTimeout = TimeSpan.FromMilliseconds(Number("MongoServerSelectionTimeoutMs", 10000));
        if (settings.MinConnectionPoolSize > settings.MaxConnectionPoolSize)
            throw new InvalidOperationException("MongoMinPoolSize cannot exceed MongoMaxPoolSize.");
        settings.ClusterConfigurator = builder =>
        {
            builder.Subscribe<CommandStartedEvent>(_ => MongoMetrics.CommandStarted());
            builder.Subscribe<CommandSucceededEvent>(e => MongoMetrics.CommandCompleted(e.Duration, false));
            builder.Subscribe<CommandFailedEvent>(e => MongoMetrics.CommandCompleted(e.Duration, true));
            builder.Subscribe<ConnectionPoolCheckedOutConnectionEvent>(e => MongoMetrics.CheckedOut(e.Duration));
            builder.Subscribe<ConnectionPoolCheckedInConnectionEvent>(_ => MongoMetrics.CheckedIn());
            builder.Subscribe<ConnectionPoolCheckingOutConnectionFailedEvent>(_ => MongoMetrics.CheckoutFailed());
        };
        return settings;
    }

    internal static IMongoCollection<BsonDocument> Players => Database.GetCollection<BsonDocument>("Players");

    internal static IMongoCollection<BsonDocument> Clans => Database.GetCollection<BsonDocument>("Clans");

    internal static IMongoCollection<BsonDocument> CoopMissionConfigs => Database.GetCollection<BsonDocument>("CoopMissionConfigs");

    internal static IMongoCollection<BsonDocument> Users => Database.GetCollection<BsonDocument>("Users");

    internal static IMongoCollection<BsonDocument> PlayerSaves => Database.GetCollection<BsonDocument>("PlayerSaves");

    internal static BsonDocument FindPlayer(long playerId)
    {
        try
        {
            var filter = Builders<BsonDocument>.Filter.Eq("PlayerId", playerId);
            return Players.Find(filter).FirstOrDefault();
        }
        catch (Exception ex)
        {
            Logger.WriteError($"Mongo.FindPlayer failed for PlayerID {playerId}: {ex.Message}");
            return null;
        }
    }

    internal static IMongoCollection<BsonDocument> ActivityLogs => Database.GetCollection<BsonDocument>("ActivityLogs");
    internal static IMongoCollection<BsonDocument> ActivityStreams => Database.GetCollection<BsonDocument>("ActivityStreams");
    internal static IMongoCollection<BsonDocument> ActivityMeta => Database.GetCollection<BsonDocument>("ActivityMeta");

    internal static async Task EnsureActivityLogIndexesAsync()
    {
        try
        {
            var collection = ActivityLogs;

            var avatarIndex = new CreateIndexModel<BsonDocument>(
                Builders<BsonDocument>.IndexKeys.Ascending("AvatarId").Descending("Timestamp").Descending("_id"),
                new CreateIndexOptions { Name = "idx_avatar_timestamp_id", Background = true }
            );

            var timestampIndex = new CreateIndexModel<BsonDocument>(
                Builders<BsonDocument>.IndexKeys.Descending("Timestamp"),
                new CreateIndexOptions { Name = "idx_timestamp", Background = true }
            );

            var streamIndex = new CreateIndexModel<BsonDocument>(
                Builders<BsonDocument>.IndexKeys.Ascending("StreamType"),
                new CreateIndexOptions { Name = "idx_streamtype", Background = true }
            );

            await collection.Indexes.CreateManyAsync(new[] { avatarIndex, timestampIndex, streamIndex });
            Logger.Say("Activity log indexes created successfully");
        }
        catch (Exception ex)
        {
            Logger.WriteError($"Mongo failed to create ActivityLog indexes: {ex.Message}");
        }
    }
}
