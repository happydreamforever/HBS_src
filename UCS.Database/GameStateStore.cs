using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using MongoDB.Bson;
using MongoDB.Bson.IO;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;

namespace UCS.Database;

// The only durable store for mutable game state. Legacy-looking keys are
// identifiers in MongoDB, never paths that are written to the local disk.
internal static class GameStateStore
{
    private const int InlineLimit = 4 * 1024 * 1024;
    private const int ChunkSize = 1024 * 1024;
    private const string BlobMarker = "__hbsMongoBlob";
    private static readonly object InitLock = new object();
    private static volatile bool _initialized;
    // Only acknowledged counter floors are cached. Mongo counters are monotonic;
    // saving existing players must not contend on one shared counter document.
    private static readonly ConcurrentDictionary<string, long> ReservedIds = new ConcurrentDictionary<string, long>();
    private static readonly object CounterLock = new object();
    private static ProjectionDefinition<BsonDocument> BlobProjection(params string[] fields) =>
        new BsonDocument(fields.ToDictionary(field => field + "." + BlobMarker, field => (BsonValue)1))
            .Add("_id", 0);
    private static readonly JsonWriterSettings JsonSettings = new JsonWriterSettings
    {
        OutputMode = JsonOutputMode.RelaxedExtendedJson
    };

    private static IMongoCollection<BsonDocument> Players => Collection("Players");
    private static IMongoCollection<BsonDocument> States => Collection("GameState");
    private static IMongoCollection<BsonDocument> Chunks => Collection("GameStateChunks");
    private static IMongoCollection<BsonDocument> Counters => Collection("Counters");

    private static IMongoCollection<BsonDocument> Collection(string name) =>
        Mongo.Database.GetCollection<BsonDocument>(name).WithWriteConcern(WriteConcern.WMajority);

    public static void Initialize()
    {
        if (_initialized) return;
        lock (InitLock)
        {
            if (_initialized) return;
            // Refuse to accept users with an unavailable authoritative database.
            Mongo.Database.RunCommand<BsonDocument>(new BsonDocument("ping", 1));
            Players.Indexes.CreateOne(new CreateIndexModel<BsonDocument>(
                Builders<BsonDocument>.IndexKeys.Ascending("PlayerId"),
                new CreateIndexOptions<BsonDocument>
                {
                    Unique = true, Name = "uq_game_player_id",
                    PartialFilterExpression = Builders<BsonDocument>.Filter.Exists("PlayerId")
                }));
            Chunks.Indexes.CreateOne(new CreateIndexModel<BsonDocument>(
                Builders<BsonDocument>.IndexKeys.Ascending("Revision").Ascending("Index"),
                new CreateIndexOptions { Unique = true, Name = "uq_state_chunk_revision_index" }));
            // The game reserves IDs below 100000 for system shells. A fresh
            // Mongo database must allocate playable accounts above that range.
            ReserveIdCore("player", Math.Max(99999L, GetMaximumPlayerIdCore()));
            _initialized = true;
        }
    }

    public static string NormalizeKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) throw new ArgumentException("A state key is required", nameof(key));
        string normalized = key.Replace('\\', '/');
        if (Path.IsPathRooted(key) || Regex.IsMatch(normalized, @"^[A-Za-z]:/"))
        {
            Match root = Regex.Match(normalized, @"(?:^|/)(Saves|Config|Gamefiles)/", RegexOptions.IgnoreCase);
            if (!root.Success) throw new ArgumentException("Absolute state keys must identify Saves, Config, or Gamefiles", nameof(key));
            normalized = normalized.Substring(root.Groups[1].Index);
        }
        string[] parts = normalized.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries)
            .Where(part => part != ".").ToArray();
        if (parts.Length == 0 || parts.Any(part => part == ".."))
            throw new ArgumentException("State keys cannot traverse parent directories", nameof(key));
        if (parts[0].Equals("Saves", StringComparison.OrdinalIgnoreCase)) parts[0] = "Saves";
        if (parts[0].Equals("Config", StringComparison.OrdinalIgnoreCase)) parts[0] = "Config";
        if (parts[0].Equals("Gamefiles", StringComparison.OrdinalIgnoreCase)) parts[0] = "Gamefiles";
        return string.Join("/", parts);
    }

    private static bool PlayerKey(string key, out long id, out bool avatar)
    {
        Match match = Regex.Match(key, @"^Saves/(pp|level)/([0-9]+)\.json$", RegexOptions.IgnoreCase);
        id = 0;
        avatar = match.Success && match.Groups[1].Value.Equals("pp", StringComparison.OrdinalIgnoreCase);
        return match.Success && long.TryParse(match.Groups[2].Value, out id) && id > 0;
    }

    private static FilterDefinition<BsonDocument> PlayerFilter(long id) =>
        Builders<BsonDocument>.Filter.Or(Builders<BsonDocument>.Filter.Eq("PlayerId", id),
            Builders<BsonDocument>.Filter.And(Builders<BsonDocument>.Filter.Exists("PlayerId", false),
                Builders<BsonDocument>.Filter.Eq("_id", id)));

    public static bool Exists(string key)
    {
        Initialize();
        key = NormalizeKey(key);
        return PlayerKey(key, out long id, out bool _)
            ? Players.Find(PlayerFilter(id)).Project(Builders<BsonDocument>.Projection.Include("_id")).Limit(1).FirstOrDefault() != null
            : States.Find(Builders<BsonDocument>.Filter.Eq("_id", key)).Project(Builders<BsonDocument>.Projection.Include("_id")).Limit(1).FirstOrDefault() != null;
    }

    public static bool TryReadAllText(string key, out string json)
    {
        Initialize();
        key = NormalizeKey(key);
        if (PlayerKey(key, out long id, out bool avatar))
        {
            bool found = TryReadPlayer(id, out string avatarJson, out string homeJson);
            json = avatar ? avatarJson : homeJson;
            return found;
        }
        for (int retry = 0; retry < 4; retry++)
        {
            BsonDocument document = States.Find(Builders<BsonDocument>.Filter.Eq("_id", key)).FirstOrDefault();
            if (document == null) { json = null; return false; }
            try
            {
                json = ReadPayload(document["Value"]);
                return true;
            }
            catch (InvalidDataException)
            {
                BsonDocument latest = States.Find(Builders<BsonDocument>.Filter.Eq("_id", key)).FirstOrDefault();
                if (latest == null || !SameRevision(document, latest)) continue;
                throw;
            }
        }
        throw new IOException("State changed repeatedly while reading " + key);
    }

    public static string ReadAllText(string key)
    {
        if (TryReadAllText(key, out string json)) return json;
        throw new FileNotFoundException("MongoDB state does not exist: " + NormalizeKey(key), key);
    }

    // Seed inputs are allowed only for configuration/game assets. A missing
    // player save must never be restored from an old local Saves directory.
    public static string ReadAssetOrState(string key)
    {
        string normalized = NormalizeKey(key);
        if (TryReadAllText(normalized, out string json)) return json;
        if (!normalized.StartsWith("Config/", StringComparison.OrdinalIgnoreCase)
            && !normalized.StartsWith("Gamefiles/", StringComparison.OrdinalIgnoreCase))
            throw new FileNotFoundException("MongoDB state does not exist: " + normalized, key);
        return File.ReadAllText(normalized.Replace('/', Path.DirectorySeparatorChar));
    }

    public static void WriteAllText(string key, string json)
    {
        Initialize();
        key = NormalizeKey(key);
        if (PlayerKey(key, out long id, out bool avatar))
        {
            if (avatar) SaveAvatar(id, json); else SaveHome(id, json);
            return;
        }
        BsonValue value = PreparePayload(key, json);
        BsonDocument old = States.FindOneAndUpdate(Builders<BsonDocument>.Filter.Eq("_id", key),
            Builders<BsonDocument>.Update.Set("Value", value).Set("Revision", Guid.NewGuid().ToString("N"))
                .Set("UpdatedAtUtc", DateTime.UtcNow),
            new FindOneAndUpdateOptions<BsonDocument> { IsUpsert = true, ReturnDocument = ReturnDocument.Before,
                Projection = BlobProjection("Value") });
        CleanupPayload(old?.GetValue("Value", BsonNull.Value), value);
    }

    public static void CreateAllText(string key, string json)
    {
        Initialize();
        key = NormalizeKey(key);
        if (PlayerKey(key, out long _, out bool _))
            throw new InvalidOperationException("Create avatar and home together with EnsurePlayer");
        BsonValue value = PreparePayload(key, json);
        try
        {
            States.InsertOne(new BsonDocument
            {
                { "_id", key }, { "Value", value }, { "Revision", Guid.NewGuid().ToString("N") },
                { "UpdatedAtUtc", DateTime.UtcNow }
            });
        }
        catch (MongoWriteException error) when (error.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            CleanupPayload(value, null);
            throw new IOException("MongoDB state already exists: " + key, error);
        }
    }

    public static void Delete(string key)
    {
        Initialize();
        key = NormalizeKey(key);
        if (PlayerKey(key, out long _, out bool _))
            throw new InvalidOperationException("Player components cannot be deleted separately");
        BsonDocument old = States.FindOneAndDelete(Builders<BsonDocument>.Filter.Eq("_id", key),
            new FindOneAndDeleteOptions<BsonDocument> { Projection = BlobProjection("Value") });
        CleanupPayload(old?.GetValue("Value", BsonNull.Value), null);
    }

    public static string[] GetFiles(string directory, string pattern = "*.json") =>
        EnumerateFiles(directory, pattern).ToArray();

    public static IEnumerable<string> EnumerateFiles(string directory, string pattern = "*.json")
    {
        Initialize();
        string prefix = NormalizeKey(directory).TrimEnd('/') + "/";
        string namePattern = "^" + Regex.Escape(pattern).Replace(@"\*", ".*").Replace(@"\?", ".") + "$";
        var keys = States.Find(Builders<BsonDocument>.Filter.Regex("_id", new BsonRegularExpression("^" + Regex.Escape(prefix))))
            .Project(Builders<BsonDocument>.Projection.Include("_id")).ToList()
            .Select(document => document["_id"].AsString).ToList();
        if (prefix.Equals("Saves/pp/", StringComparison.OrdinalIgnoreCase))
            keys.AddRange(GetPlayerIds().Select(id => "Saves/pp/" + id + ".json"));
        if (prefix.Equals("Saves/level/", StringComparison.OrdinalIgnoreCase))
            keys.AddRange(GetPlayerIds().Select(id => "Saves/level/" + id + ".json"));
        return keys.Where(key => !key.Substring(prefix.Length).Contains("/")
                && Regex.IsMatch(key.Substring(prefix.Length), namePattern, RegexOptions.IgnoreCase))
            .Distinct(StringComparer.Ordinal).OrderBy(key => key, StringComparer.Ordinal).ToArray();
    }

    public static bool TryReadPlayer(long id, out string avatarJson, out string homeJson)
    {
        Initialize();
        if (id <= 0) throw new ArgumentOutOfRangeException(nameof(id));
        for (int retry = 0; retry < 4; retry++)
        {
            BsonDocument document = Players.Find(PlayerFilter(id)).FirstOrDefault();
            if (document == null) { avatarJson = homeJson = null; return false; }
            try
            {
                avatarJson = ReadPlayerComponent(document, "Avatar", "AvatarJson");
                homeJson = ReadPlayerComponent(document, "Home", "GameObjects", "HomeJson");
                ValidatePlayer(id, avatarJson, homeJson);
                return true;
            }
            catch (InvalidDataException)
            {
                BsonDocument latest = Players.Find(PlayerFilter(id)).FirstOrDefault();
                if (latest == null || !SameRevision(document, latest)) continue;
                throw;
            }
        }
        throw new IOException("Player changed repeatedly while reading " + id);
    }

    // Authentication only needs to validate that the pair exists; it does not
    // consume either JSON string. Ask Mongo for the inline BSON component types
    // and player ID instead of transferring and parsing the entire island.
    // Legacy strings and chunk references still use the full integrity checks.
    public static bool HasValidPlayer(long id)
    {
        Initialize();
        if (id <= 0) throw new ArgumentOutOfRangeException(nameof(id));
        var projection = new BsonDocument
        {
            { "_id", 0 },
            { "avatarType", new BsonDocument("$type", "$Avatar") },
            { "homeType", new BsonDocument("$type", "$Home") },
            { "avatarBlobType", new BsonDocument("$type", "$Avatar." + BlobMarker) },
            { "homeBlobType", new BsonDocument("$type", "$Home." + BlobMarker) },
            { "avatarId", "$Avatar.PlayerID" }
        };
        BsonDocument document = Players.Aggregate().Match(PlayerFilter(id))
            .Project<BsonDocument>(projection).FirstOrDefault();
        if (document == null) return false;
        if (document.GetValue("avatarType", "").AsString == "object"
            && document.GetValue("homeType", "").AsString == "object"
            && document.GetValue("avatarBlobType", "").AsString == "missing"
            && document.GetValue("homeBlobType", "").AsString == "missing"
            && document.TryGetValue("avatarId", out BsonValue savedId)
            && (savedId.IsInt32 || savedId.IsInt64) && savedId.ToInt64() == id)
            return true;

        return TryReadPlayer(id, out _, out _);
    }

    public static void WritePlayer(long id, string avatarJson, string homeJson)
    {
        Initialize();
        var parsed = ValidatePlayer(id, avatarJson, homeJson);
        // Reserve first: a counter failure must not report an already committed
        // player/reward write as failed. Gaps in numeric IDs are harmless.
        ReserveIdCore("player", id);
        BsonValue avatar = PreparePayload("Saves/pp/" + id + ".json", avatarJson, parsed.Avatar);
        BsonValue home = PreparePayload("Saves/level/" + id + ".json", homeJson, parsed.Home);
        BsonDocument old = Players.FindOneAndUpdate(PlayerFilter(id),
            Builders<BsonDocument>.Update.SetOnInsert("_id", id).Set("PlayerId", id)
                .Set("Avatar", avatar).Set("Home", home).Set("Revision", Guid.NewGuid().ToString("N"))
                .Set("UpdatedAtUtc", DateTime.UtcNow).SetOnInsert("CreatedAtUtc", DateTime.UtcNow),
            new FindOneAndUpdateOptions<BsonDocument> { IsUpsert = true, ReturnDocument = ReturnDocument.Before,
                Projection = BlobProjection("Avatar", "Home") });
        CleanupPayload(old?.GetValue("Avatar", BsonNull.Value), avatar);
        CleanupPayload(old?.GetValue("Home", BsonNull.Value), home);
    }

    public static void EnsurePlayer(long id, string avatarJson, string homeJson)
    {
        Initialize();
        ValidatePlayer(id, avatarJson, homeJson);
        ReserveIdCore("player", id);
        if (Players.Find(PlayerFilter(id)).Project(Builders<BsonDocument>.Projection.Include("_id")).FirstOrDefault() != null) return;
        BsonValue avatar = PreparePayload("Saves/pp/" + id + ".json", avatarJson);
        BsonValue home = PreparePayload("Saves/level/" + id + ".json", homeJson);
        try
        {
            UpdateResult result = Players.UpdateOne(PlayerFilter(id), Builders<BsonDocument>.Update
                .SetOnInsert("_id", id).SetOnInsert("PlayerId", id).SetOnInsert("Avatar", avatar)
                .SetOnInsert("Home", home).SetOnInsert("Revision", Guid.NewGuid().ToString("N"))
                .SetOnInsert("CreatedAtUtc", DateTime.UtcNow).SetOnInsert("UpdatedAtUtc", DateTime.UtcNow),
                new UpdateOptions { IsUpsert = true });
            if (result.UpsertedId == null) { CleanupPayload(avatar, null); CleanupPayload(home, null); }
        }
        catch (MongoWriteException error) when (error.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            // A concurrent Ensure won. Never replace its acknowledged state.
            if (!Players.Find(PlayerFilter(id)).Any()) throw;
            CleanupPayload(avatar, null); CleanupPayload(home, null);
        }
    }

    public static void SaveAvatar(long id, string json) => SaveComponent(id, "Avatar", json);
    public static void SaveHome(long id, string json) => SaveComponent(id, "Home", json);

    private static void SaveComponent(long id, string field, string json)
    {
        if (!TryReadPlayer(id, out string avatar, out string home))
            throw new InvalidOperationException("Player does not exist in MongoDB: " + id);
        ValidatePlayer(id, field == "Avatar" ? json : avatar, field == "Home" ? json : home);
        BsonValue value = PreparePayload("Saves/" + (field == "Avatar" ? "pp/" : "level/") + id + ".json", json);
        BsonDocument old = Players.FindOneAndUpdate(PlayerFilter(id), Builders<BsonDocument>.Update
            .Set(field, value).Set("PlayerId", id).Set("Revision", Guid.NewGuid().ToString("N"))
            .Set("UpdatedAtUtc", DateTime.UtcNow),
            new FindOneAndUpdateOptions<BsonDocument> { Projection = BlobProjection(field) });
        if (old == null) throw new InvalidOperationException("Player was deleted during save: " + id);
        CleanupPayload(old.GetValue(field, BsonNull.Value), value);
    }

    public static List<long> GetPlayerIds()
    {
        Initialize();
        return Players.Find(Builders<BsonDocument>.Filter.Empty)
            .Project(Builders<BsonDocument>.Projection.Include("PlayerId").Include("_id")).ToList()
            .Select(document => NumericId(document)).Where(id => id > 0).Distinct().OrderBy(id => id).ToList();
    }

    // Ranking scans use one cursor and never fetch home payloads. Legacy JSON
    // strings and chunked avatars remain readable; only a concurrent blob
    // replacement needs the normal paired-read retry path.
    public static IEnumerable<string> ReadPlayerAvatars()
    {
        Initialize();
        using (var cursor = Players.Find(FilterDefinition<BsonDocument>.Empty, new FindOptions { BatchSize = 256 })
            .Project(Builders<BsonDocument>.Projection.Include("PlayerId").Include("Avatar").Include("AvatarJson"))
            .ToCursor())
        {
            while (cursor.MoveNext())
            foreach (BsonDocument document in cursor.Current)
            {
                long id = NumericId(document);
                if (id <= 0) continue;
                string json;
                try { json = ReadPlayerComponent(document, "Avatar", "AvatarJson"); }
                catch (InvalidDataException)
                {
                    if (!TryReadPlayer(id, out json, out _)) continue;
                }
                yield return json;
            }
        }
    }

    public static long GetMaximumPlayerId() { Initialize(); return GetMaximumPlayerIdCore(); }

    private static long NumericId(BsonDocument document)
    {
        BsonValue value = document.GetValue("PlayerId", document.GetValue("_id", BsonNull.Value));
        return value.IsInt64 || value.IsInt32 ? value.ToInt64() : 0;
    }

    private static long GetMaximumPlayerIdCore()
    {
        long maximum = 0;
        foreach (string collection in new[] { "Players", "Users" })
        foreach (string field in new[] { "PlayerId", "_id" })
        {
            var filter = Builders<BsonDocument>.Filter.Or(
                Builders<BsonDocument>.Filter.Type(field, BsonType.Int64),
                Builders<BsonDocument>.Filter.Type(field, BsonType.Int32));
            BsonDocument doc = Collection(collection).Find(filter)
                .Sort(Builders<BsonDocument>.Sort.Descending(field))
                .Project(Builders<BsonDocument>.Projection.Include(field)).Limit(1).FirstOrDefault();
            if (doc != null) maximum = Math.Max(maximum, doc[field].ToInt64());
        }
        return maximum;
    }

    public static long NextId(string counter, long minimum = 0)
    {
        Initialize();
        if (minimum > 0) ReserveIdCore(counter, minimum);
        BsonDocument result;
        try
        {
            result = Counters.FindOneAndUpdate(Builders<BsonDocument>.Filter.Eq("_id", counter),
                Builders<BsonDocument>.Update.Inc("Value", 1L),
                new FindOneAndUpdateOptions<BsonDocument> { IsUpsert = true, ReturnDocument = ReturnDocument.After });
        }
        catch (MongoWriteException error) when (error.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            result = Counters.FindOneAndUpdate(Builders<BsonDocument>.Filter.Eq("_id", counter),
                Builders<BsonDocument>.Update.Inc("Value", 1L),
                new FindOneAndUpdateOptions<BsonDocument> { ReturnDocument = ReturnDocument.After });
        }
        long allocated = result["Value"].ToInt64();
        ReservedIds.AddOrUpdate(counter, allocated, (_, current) => Math.Max(current, allocated));
        return allocated;
    }

    public static void ReserveId(string counter, long minimum) { Initialize(); ReserveIdCore(counter, minimum); }

    private static void ReserveIdCore(string counter, long minimum)
    {
        minimum = Math.Max(0L, minimum);
        if (ReservedIds.TryGetValue(counter, out long known) && known >= minimum) return;
        lock (CounterLock)
        {
            if (ReservedIds.TryGetValue(counter, out known) && known >= minimum) return;
            try
            {
                Counters.UpdateOne(Builders<BsonDocument>.Filter.Eq("_id", counter),
                    Builders<BsonDocument>.Update.Max("Value", Math.Max(0L, minimum)), new UpdateOptions { IsUpsert = true });
            }
            catch (MongoWriteException error) when (error.WriteError.Category == ServerErrorCategory.DuplicateKey)
            {
                Counters.UpdateOne(Builders<BsonDocument>.Filter.Eq("_id", counter),
                    Builders<BsonDocument>.Update.Max("Value", Math.Max(0L, minimum)));
            }
            ReservedIds.AddOrUpdate(counter, minimum, (_, current) => Math.Max(current, minimum));
        }
    }

    private static (BsonDocument Avatar, BsonDocument Home) ValidatePlayer(long id, string avatarJson, string homeJson)
    {
        if (id <= 0) throw new ArgumentOutOfRangeException(nameof(id));
        BsonDocument avatar = BsonDocument.Parse(avatarJson);
        BsonDocument home = BsonDocument.Parse(homeJson);
        if (!avatar.TryGetValue("PlayerID", out BsonValue savedId)
            || (!savedId.IsInt32 && !savedId.IsInt64) || savedId.ToInt64() != id)
            throw new InvalidDataException("PlayerID does not match the MongoDB player key");
        return (avatar, home);
    }

    private static string ReadPlayerComponent(BsonDocument document, params string[] names)
    {
        foreach (string name in names)
        {
            if (!document.TryGetValue(name, out BsonValue value) || value.IsBsonNull) continue;
            // Compatibility with older Mongo-only/mirror documents containing JSON strings.
            string json = value.IsString ? value.AsString : ReadPayload(value);
            try { BsonDocument.Parse(json); }
            catch (Exception error) { throw new InvalidDataException("Malformed MongoDB player component " + name, error); }
            return json;
        }
        throw new InvalidDataException("MongoDB player record lacks " + names[0] + "; refusing to replace it with a default");
    }

    private static bool SameRevision(BsonDocument a, BsonDocument b) =>
        a.GetValue("Revision", BsonNull.Value).Equals(b.GetValue("Revision", BsonNull.Value));

    private static BsonValue PreparePayload(string key, string json, BsonValue parsed = null)
    {
        if (json == null) throw new ArgumentNullException(nameof(json));
        // Wrapping permits object, array and scalar JSON without changing its shape.
        BsonValue value = parsed ?? BsonDocument.Parse("{\"value\":" + json + "}")["value"];
        if (Encoding.UTF8.GetByteCount(json) <= InlineLimit)
        {
            // BSON array indexes/type markers can be much larger than compact
            // JSON. Measure BSON too before embedding a payload in a document.
            using (var measured = new MemoryStream())
            using (var writer = new BsonBinaryWriter(measured,
                new BsonBinaryWriterSettings { MaxDocumentSize = int.MaxValue }))
            {
                BsonSerializer.Serialize(writer, new BsonDocument("Value", value));
                writer.Flush();
                if (measured.Length <= InlineLimit) return value;
            }
        }
        byte[] bytes = Encoding.UTF8.GetBytes(json);
        string revision = Guid.NewGuid().ToString("N");
        int count = (bytes.Length + ChunkSize - 1) / ChunkSize;
        var chunks = new List<BsonDocument>();
        for (int index = 0; index < count; index++)
        {
            int offset = index * ChunkSize;
            byte[] data = new byte[Math.Min(ChunkSize, bytes.Length - offset)];
            Buffer.BlockCopy(bytes, offset, data, 0, data.Length);
            chunks.Add(new BsonDocument
            {
                { "_id", revision + "/" + index }, { "Revision", revision }, { "Key", key },
                { "Index", index }, { "Data", new BsonBinaryData(data) }, { "CreatedAtUtc", DateTime.UtcNow }
            });
        }
        Chunks.InsertMany(chunks);
        byte[] hash;
        using (SHA256 sha = SHA256.Create()) hash = sha.ComputeHash(bytes);
        return new BsonDocument
        {
            { BlobMarker, revision }, { "Key", key }, { "Length", bytes.Length },
            { "Count", count }, { "Sha256", new BsonBinaryData(hash) }
        };
    }

    private static string ReadPayload(BsonValue value)
    {
        if (!IsBlob(value)) return value.ToJson(JsonSettings);
        BsonDocument reference = value.AsBsonDocument;
        string revision = reference[BlobMarker].AsString;
        List<BsonDocument> chunks = Chunks.Find(Builders<BsonDocument>.Filter.Eq("Revision", revision))
            .Sort(Builders<BsonDocument>.Sort.Ascending("Index")).ToList();
        int expected = reference["Count"].AsInt32;
        if (chunks.Count != expected) throw new InvalidDataException("Incomplete MongoDB state chunks for " + reference["Key"]);
        using (var buffer = new MemoryStream())
        {
            for (int index = 0; index < expected; index++)
            {
                if (chunks[index]["Index"].AsInt32 != index || chunks[index]["Key"] != reference["Key"])
                    throw new InvalidDataException("Invalid MongoDB state chunk sequence");
                byte[] data = chunks[index]["Data"].AsBsonBinaryData.Bytes;
                buffer.Write(data, 0, data.Length);
            }
            byte[] bytes = buffer.ToArray();
            byte[] actual;
            using (SHA256 sha = SHA256.Create()) actual = sha.ComputeHash(bytes);
            if (bytes.Length != reference["Length"].AsInt32 || !actual.SequenceEqual(reference["Sha256"].AsBsonBinaryData.Bytes))
                throw new InvalidDataException("MongoDB state chunk length/checksum mismatch");
            return new UTF8Encoding(false, true).GetString(bytes);
        }
    }

    private static bool IsBlob(BsonValue value) => value != null && value.IsBsonDocument && value.AsBsonDocument.Contains(BlobMarker);

    private static void CleanupPayload(BsonValue old, BsonValue current)
    {
        if (!IsBlob(old) || (IsBlob(current) && old.AsBsonDocument[BlobMarker] == current.AsBsonDocument[BlobMarker])) return;
        try
        {
            Chunks.DeleteMany(Builders<BsonDocument>.Filter.Eq("Revision", old.AsBsonDocument[BlobMarker].AsString));
        }
        catch (MongoException error)
        {
            // The new revision is already acknowledged. Cleanup failure must not
            // turn that committed save into a failure or delete its new chunks.
            Console.Error.WriteLine("MongoDB obsolete-chunk cleanup failed: " + error.Message);
        }
    }
}
