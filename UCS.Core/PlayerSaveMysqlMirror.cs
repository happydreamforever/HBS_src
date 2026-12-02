using System;
using UCS.Database;
using UCS.Logic;

namespace UCS.Core;

// Compatibility name for existing callers. MongoDB is the only mutable store;
// a player save writes avatar and home together in one player document.
internal static class PlayerSaveMysqlMirror
{
    public static void Save(Level level)
    {
        if (level?.Avatar == null || level.homeBaseManager == null) return;
        lock (ResourcesManager.GetPlayerLock(level.Avatar.UserID))
        {
            Save(level.Avatar.UserID, level.Avatar.SaveTOJSONHBVer, level.homeBaseManager.jsonObject.ToString());
        }
    }

    // Fingerprint of the last state autosave wrote, per player.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<long, string> LastAutosave =
        new System.Collections.Concurrent.ConcurrentDictionary<long, string>();

    internal static void ForgetAutosave(long playerId) => LastAutosave.TryRemove(playerId, out _);

    // Autosave: write only when the player's state changed since the last write.
    // hbLastSave advances on every save, so it is excluded from the comparison:
    // loading ticks timers by (now - stored hbLastSave), so an older stored value
    // with otherwise identical state reloads to the same result. Callers hold the
    // player lock. Returns true when a write happened.
    internal static bool SaveIfChanged(Level level)
    {
        if (level?.Avatar == null || level.homeBaseManager == null) return false;
        long playerId = level.Avatar.UserID;
        string avatarJson = level.Avatar.SaveTOJSONHBVer;
        Newtonsoft.Json.Linq.JObject home = level.homeBaseManager.jsonObject;
        Newtonsoft.Json.Linq.JToken stamp = home["hbLastSave"];
        string homeJson;
        string fingerprint;
        if (stamp != null)
        {
            long saved = (long)stamp;
            home["hbLastSave"] = 0;
            string withoutStamp = home.ToString();
            home["hbLastSave"] = saved;
            fingerprint = Fingerprint(avatarJson, withoutStamp);
            if (LastAutosave.TryGetValue(playerId, out string previous) && previous == fingerprint) return false;
            homeJson = home.ToString();
        }
        else
        {
            homeJson = home.ToString();
            fingerprint = Fingerprint(avatarJson, homeJson);
            if (LastAutosave.TryGetValue(playerId, out string previous) && previous == fingerprint) return false;
        }
        Save(playerId, avatarJson, homeJson);
        LastAutosave[playerId] = fingerprint;
        return true;
    }

    private static string Fingerprint(string avatarJson, string homeJson)
    {
        using (var sha = System.Security.Cryptography.SHA256.Create())
        {
            sha.TransformBlock(System.Text.Encoding.UTF8.GetBytes(avatarJson), 0, System.Text.Encoding.UTF8.GetByteCount(avatarJson), null, 0);
            byte[] home = System.Text.Encoding.UTF8.GetBytes(homeJson);
            sha.TransformFinalBlock(home, 0, home.Length);
            return Convert.ToBase64String(sha.Hash);
        }
    }

    public static void Save(long playerId, string avatarJson, string homeJson)
    {
        if (playerId <= 0) throw new ArgumentOutOfRangeException(nameof(playerId));
        if (string.IsNullOrEmpty(avatarJson)) throw new ArgumentException("Avatar JSON is required", nameof(avatarJson));
        if (string.IsNullOrEmpty(homeJson)) throw new ArgumentException("Home JSON is required", nameof(homeJson));
        lock (ResourcesManager.GetPlayerLock(playerId))
        {
            GameStateStore.WritePlayer(playerId, avatarJson, homeJson);
            LastAutosave.TryRemove(playerId, out _);
        }
    }

    public static void Ensure(long playerId, string avatarJson, string homeJson)
    {
        lock (ResourcesManager.GetPlayerLock(playerId))
            GameStateStore.EnsurePlayer(playerId, avatarJson, homeJson);
    }

    public static void SaveHome(long playerId, string homeJson)
    {
        lock (ResourcesManager.GetPlayerLock(playerId))
            GameStateStore.SaveHome(playerId, homeJson);
    }

    public static void SaveJsonFile(string stateKey, string jsonContent)
    {
        GameStateStore.WriteAllText(stateKey, jsonContent);
    }

    // Retained for old admin-command callers. Running servers never read legacy
    // JSON save directories; migration belongs to an explicit offline tool.
    public static (int Saved, int Skipped, int Failed) MigrateJsonSavesToMysql()
    {
        throw new NotSupportedException("JSON/MySQL migration is disabled. Import legacy saves into MongoDB with the offline migration tool.");
    }
}
