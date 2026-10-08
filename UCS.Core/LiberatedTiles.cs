using System;
using System.IO;
using Newtonsoft.Json.Linq;
using UCS.Helpers;
using UCS.Logic.Manager;

namespace UCS.Core;

// Per-player liberated map tiles: an npc_base the player has WON becomes a
// liberated island (client node type 7) instead of instantly respawning.
//
// Client law (libg 30.125): LogicLevel::updateMapSpawns (0x2e5ead) re-invades
// liberated islands on its own while the game runs - it picks a tile whose
// getOriginalNodeType is 3 (npc_base), generates a fresh NPC with
// getNpcForPlayer and installs it via LogicPlayerMap::addElement (0x2eff0d)
// with type 3, so the tile never needs the server for the comeback. What the
// server owns is the login-blob face of the tile: PlayerMapState.EncodeNode
// encodes it as type 7 (Liberated) while the win is younger than
// RespawnWindowSeconds, and as a live npc_base (next generation seed, see
// NpcBaseGenerationManager) afterwards.
//
// Persisted to Config/liberated_tiles.json:
//   { "players": { "<uid>": { "<tile>": liberatedAtUnix } } }
internal static class LiberatedTiles
{
    private const string StorePath = "Config/liberated_tiles.json";

    private const int DefaultRespawnHours = 20;

    private static readonly object Lock = new object();

    private static JObject _store;

    // How long a won npc_base stays liberated in the server-encoded map. The
    // client's own unliberation roll (globals-gated, hours-scale) can bring the
    // base back earlier mid-session; this window only bounds what a re-login
    // resurrects. Override with liberatedRespawnHours in Config/server.properties.
    internal static int RespawnWindowSeconds
    {
        get
        {
            try
            {
                if (ConfigurationManager.AppSettings != null &&
                    ConfigurationManager.AppSettings.TryGetValue("liberatedRespawnHours", out string value) &&
                    int.TryParse(value.Trim(), out int hours) && hours > 0)
                {
                    return hours * 3600;
                }
            }
            catch
            {
            }
            return DefaultRespawnHours * 3600;
        }
    }

    internal static void MarkLiberated(long playerId, int tileIndex)
    {
        lock (Lock)
        {
            EnsureLoaded();
            string uid = playerId.ToString();
            if (_store["players"]?[uid] is not JObject tiles)
            {
                tiles = new JObject();
                ((JObject)_store["players"])[uid] = tiles;
            }
            tiles[tileIndex.ToString()] = TimeManager.getLocalTimeStamp();
            Save();
        }
    }

    // Unix seconds the tile was liberated, 0 when it is not liberated.
    internal static long GetLiberatedAt(long playerId, int tileIndex)
    {
        lock (Lock)
        {
            EnsureLoaded();
            if (_store["players"]?[playerId.ToString()]?[tileIndex.ToString()] is JValue value)
            {
                return value.Value<long>();
            }
            return 0;
        }
    }

    internal static void Clear(long playerId, int tileIndex)
    {
        lock (Lock)
        {
            EnsureLoaded();
            ((JObject)_store["players"]?[playerId.ToString()])?.Remove(tileIndex.ToString());
            Save();
        }
    }

    private static void EnsureLoaded()
    {
        if (_store != null)
        {
            return;
        }
        try
        {
            _store = File.Exists(StorePath) ? JObject.Parse(File.ReadAllText(StorePath)) : new JObject();
        }
        catch
        {
            _store = new JObject();
        }
        if (_store["players"] is not JObject)
        {
            _store["players"] = new JObject();
        }
    }

    private static void Save()
    {
        try
        {
            File.WriteAllText(StorePath, _store.ToString());
        }
        catch
        {
        }
    }
}
