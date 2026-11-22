#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using MongoDB.Bson;
using MongoDB.Driver;
using UCS.Core;
using UCS.Helpers;

namespace UCS.Database;

internal sealed class AuthMongoRepository
{
    private readonly IMongoCollection<BsonDocument> _users;

    private static readonly object IndexLock = new object();
    private static IMongoDatabase? _indexedDatabase;

    // Keep the legacy constructor; all persistence uses the shared database.
    public AuthMongoRepository(string? databaseName)
    {
        _users = Mongo.Database.GetCollection<BsonDocument>("Users");
    }

    public sealed class User
    {
        public User(long id, string username, string passToken, bool provisioningPending)
        {
            Id = id;
            Username = username;
            PassToken = passToken;
            ProvisioningPending = provisioningPending;
        }

        public long Id { get; }

        public string Username { get; }

        public string PassToken { get; }

        public bool ProvisioningPending { get; }
    }

    public sealed class ActivityLogEntry
    {
        public ActivityLogEntry(
            long id,
            long avatarId,
            long streamType,
            string entryData,
            DateTime? timestamp = null,
            long? sequenceId = null,
            bool isImportant = false)
        {
            Id = id;
            AvatarId = avatarId;
            StreamType = streamType;
            EntryData = entryData;
            Timestamp = timestamp ?? DateTime.UtcNow;
            SequenceId = sequenceId;
            IsImportant = isImportant;
        }

        public long Id { get; }
        public long AvatarId { get; }
        public long StreamType { get; }
        public string EntryData { get; }
        public DateTime Timestamp { get; }
        public long? SequenceId { get; }
        public bool IsImportant { get; }
    }

    public enum RegisterResult { Ok, UsernameTaken, Failure }

    private void EnsureIndexes()
    {
        if (ReferenceEquals(_indexedDatabase, Mongo.Database)) return;
        lock (IndexLock)
        {
            if (ReferenceEquals(_indexedDatabase, Mongo.Database)) return;
            _users.Indexes.CreateMany(new[]
            {
                new CreateIndexModel<BsonDocument>(Builders<BsonDocument>.IndexKeys.Ascending("UsernameKey"),
                    new CreateIndexOptions { Name = "ux_auth_username_key", Unique = true, Sparse = true }),
                new CreateIndexModel<BsonDocument>(Builders<BsonDocument>.IndexKeys.Ascending("PlayerId"),
                    new CreateIndexOptions { Name = "ux_auth_player_id", Unique = true, Sparse = true })
            });
            _indexedDatabase = Mongo.Database;
        }
    }

    private static string UsernameKey(string username) => username.ToUpperInvariant();
    private BsonDocument? FindUsername(string username)
    {
        var current = _users.Find(Builders<BsonDocument>.Filter.Eq("UsernameKey", UsernameKey(username)))
            .FirstOrDefault();
        if (current != null) return current;
        // Prefer the canonical indexed record after explicit legacy migration.
        return _users.Find(Builders<BsonDocument>.Filter.Regex("Username",
            new BsonRegularExpression("^" + Regex.Escape(username) + "$", "i"))).FirstOrDefault();
    }
    private static FilterDefinition<BsonDocument> PlayerFilter(long playerId) =>
        Builders<BsonDocument>.Filter.Eq("PlayerId", playerId)
        | (Builders<BsonDocument>.Filter.Exists("PlayerId", false)
            & Builders<BsonDocument>.Filter.Eq("_id", playerId));
    private static long PlayerId(BsonDocument user)
    {
        foreach (string field in new[] { "PlayerId", "_id" })
            if (user.TryGetValue(field, out var value) && (value.IsInt64 || value.IsInt32) && value.ToInt64() > 0)
                return value.ToInt64();
        throw new InvalidDataException("Legacy Mongo credentials have no numeric PlayerId; import the ID mapping explicitly.");
    }

    public RegisterResult Register(string username, string password, out User? user)
    {
        user = null;
        try
        {
            EnsureIndexes();
            if (FindUsername(username) != null) return RegisterResult.UsernameTaken;
            long id = GameStateStore.NextId("player");
            string token = PasswordHasher.GenerateToken();
            _users.InsertOne(new BsonDocument
            {
                { "_id", id }, { "PlayerId", id }, { "Username", username }, { "UsernameKey", UsernameKey(username) },
                { "PasswordHash", PasswordHasher.Hash(password) }, { "PassToken", token },
                { "CreatedAt", DateTime.UtcNow }, { "LastLoginAt", BsonNull.Value },
                { "PlayerProvisioningPending", true }
            });
            user = new User(id, username, token, true);
            return RegisterResult.Ok;
        }
        catch (MongoWriteException ex) when (ex.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            // Only username conflicts mean UsernameTaken; allocator conflicts fail.
            if (FindUsername(username) != null) return RegisterResult.UsernameTaken;
            Logger.WriteError("Mongo auth registration encountered a duplicate player ID.");
            return RegisterResult.Failure;
        }
        catch (Exception ex)
        {
            Logger.WriteError("Mongo auth registration failed: " + ex.Message);
            return RegisterResult.Failure;
        }
    }

    // Database failures are distinct from an absent user/bad password.
    public User? Login(string username, string password)
    {
        EnsureIndexes();
        var doc = FindUsername(username);
        if (doc == null) return null;
        if (!PasswordHasher.Verify(password, doc.GetValue("PasswordHash", "").AsString)) return null;
        long id = PlayerId(doc);
        string token = doc.GetValue("PassToken", "").AsString;
        if (string.IsNullOrEmpty(token)) throw new InvalidDataException("Mongo credentials have no game token.");
        _users.UpdateOne(Builders<BsonDocument>.Filter.Eq("_id", doc["_id"]),
            Builders<BsonDocument>.Update.Set("LastLoginAt", DateTime.UtcNow));
        bool pending = doc.TryGetValue("PlayerProvisioningPending", out var flag)
            && flag.IsBoolean && flag.AsBoolean;
        return new User(id, doc.GetValue("Username", username).AsString, token, pending);
    }

    public bool VerifyToken(long playerId, string passToken)
    {
        EnsureIndexes();
        if (playerId <= 0 || string.IsNullOrEmpty(passToken)) return false;
        return _users.Find(PlayerFilter(playerId) & Builders<BsonDocument>.Filter.Eq("PassToken", passToken))
            .Limit(1).FirstOrDefault() != null;
    }
    public DateTime? GetLastLoginById(long playerId)
    {
        EnsureIndexes();
        var doc = _users.Find(PlayerFilter(playerId)).FirstOrDefault();
        if (doc == null || !doc.TryGetValue("LastLoginAt", out var value) || value.IsBsonNull) return null;
        return value.ToUniversalTime();
    }

    public bool CanProvisionPlayer(long playerId)
    {
        EnsureIndexes();
        if (playerId <= 0) return false;
        return _users.Find(PlayerFilter(playerId)
            & Builders<BsonDocument>.Filter.Eq("PlayerProvisioningPending", true))
            .Limit(1).FirstOrDefault() != null;
    }

    public void CompletePlayerProvisioning(long playerId)
    {
        EnsureIndexes();
        if (playerId <= 0) throw new ArgumentOutOfRangeException(nameof(playerId));
        // Idempotent: only the explicit flag on a new registration is changed.
        // Imported or established users never acquire permission to reset state.
        _users.UpdateOne(PlayerFilter(playerId)
            & Builders<BsonDocument>.Filter.Eq("PlayerProvisioningPending", true),
            Builders<BsonDocument>.Update.Set("PlayerProvisioningPending", false));
    }

    // Explicit migration only. Never reads legacy SQL or JSON files at runtime.
    public JArray ExportCredentialsJson()
    {
        EnsureIndexes();
        var result = new JArray();
        foreach (var doc in _users.Find(FilterDefinition<BsonDocument>.Empty).ToList())
        {
            var row = new JObject
            {
                ["id"] = PlayerId(doc), ["username"] = doc.GetValue("Username", "").AsString,
                ["password_hash"] = doc.GetValue("PasswordHash", "").AsString,
                ["pass_token"] = doc.GetValue("PassToken", "").AsString
            };
            foreach (var pair in new[] { ("CreatedAt", "created_at"), ("LastLoginAt", "last_login_at") })
                if (doc.TryGetValue(pair.Item1, out var value) && !value.IsBsonNull)
                    row[pair.Item2] = value.ToUniversalTime();
            result.Add(row);
        }
        return result;
    }

    public int ImportCredentialsJson(JArray users)
    {
        if (users == null) throw new ArgumentNullException(nameof(users));
        EnsureIndexes();
        var rows = new List<BsonDocument>();
        var usernames = new HashSet<string>(StringComparer.Ordinal);
        var playerIds = new HashSet<long>();
        long maximumId = 0;
        foreach (JToken item in users)
        {
            if (!(item is JObject row)) throw new InvalidDataException("Credential import rows must be objects.");
            long id = (row["id"] ?? row["PlayerId"] ?? row["PlayerID"])?.Value<long>() ?? 0;
            string username = (row["username"] ?? row["Username"])?.Value<string>() ?? "";
            string hash = (row["password_hash"] ?? row["PasswordHash"])?.Value<string>() ?? "";
            string token = (row["pass_token"] ?? row["PassToken"])?.Value<string>() ?? "";
            if (id <= 0 || username.Length == 0 || hash.Length == 0 || token.Length == 0)
                throw new InvalidDataException("Credential import requires positive id, username, password_hash and pass_token.");
            if (!usernames.Add(UsernameKey(username)) || !playerIds.Add(id))
                throw new InvalidDataException("Credential import contains duplicate usernames or player IDs.");
            rows.Add(new BsonDocument
            {
                { "_id", id }, { "PlayerId", id }, { "Username", username }, { "UsernameKey", UsernameKey(username) },
                { "PasswordHash", hash }, { "PassToken", token },
                { "CreatedAt", ReadDate(row["created_at"] ?? row["CreatedAt"]) ?? DateTime.UtcNow },
                { "LastLoginAt", ReadDate(row["last_login_at"] ?? row["LastLoginAt"]) is DateTime last ? (BsonValue)new BsonDateTime(last) : BsonNull.Value }
            });
            maximumId = Math.Max(maximumId, id);
        }

        // Reserve the complete input range before committing any credentials;
        // a failed counter write must never follow successful user inserts.
        if (maximumId > 0) GameStateStore.ReserveId("player", maximumId);
        int imported = 0;
        foreach (BsonDocument document in rows)
        {
            long id = document["PlayerId"].ToInt64();
            string username = document["Username"].AsString;
            var byName = FindUsername(username);
            var byId = _users.Find(PlayerFilter(id)).FirstOrDefault();
            if (byId != null && (byName == null || byId["_id"] != byName["_id"]))
                throw new InvalidDataException($"Credential import player ID {id} belongs to another username.");
            bool existingNumericId = false;
            if (byName != null)
            {
                foreach (string field in new[] { "PlayerId", "_id" })
                    if (byName.TryGetValue(field, out var value) && (value.IsInt64 || value.IsInt32))
                    {
                        if (value.ToInt64() != id)
                            throw new InvalidDataException("Credential import cannot remap an existing numeric player ID.");
                        existingNumericId = true;
                    }
            }
            if (existingNumericId)
            {
                if (!byName!["PasswordHash"].IsString || byName["PasswordHash"].AsString.Length == 0
                    || !byName.GetValue("PassToken", BsonNull.Value).IsString || byName["PassToken"].AsString.Length == 0)
                    throw new InvalidDataException("Existing numeric Mongo credentials are incomplete; repair explicitly instead of overwriting them from an export.");
                // An old export must never reset live passwords, tokens or dates.
                continue;
            }
            if (byName == null)
            {
                _users.InsertOne(document);
            }
            else
            {
                // The explicitly supplied ID fixes a legacy ObjectId-only row.
                // Match its old mapping too so a concurrent migration cannot be
                // overwritten after the identity checks above.
                var filter = Builders<BsonDocument>.Filter.Eq("_id", byName["_id"])
                    & (byName.TryGetValue("PlayerId", out var oldId)
                        ? Builders<BsonDocument>.Filter.Eq("PlayerId", oldId)
                        : Builders<BsonDocument>.Filter.Exists("PlayerId", false));
                var fields = document.DeepClone().AsBsonDocument;
                fields.Remove("_id");
                var result = _users.UpdateOne(filter, new BsonDocument("$set", fields));
                if (result.MatchedCount != 1)
                    throw new InvalidDataException("Legacy credentials changed during migration; retry the explicit import.");
            }
            imported++;
        }
        return imported;
    }
    private static DateTime? ReadDate(JToken? value) => value == null || value.Type == JTokenType.Null
        ? (DateTime?)null : value.Value<DateTime>().ToUniversalTime();
}
