using UCS.Core.Distribution.Native;
using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using UCS.Helpers;
using UCS.Database;
using UCS.Logic.Manager;

namespace UCS.Core;

// Persistent per-tile NPC base regeneration.
// Real Boom Beach regenerates a defeated NPC base with a fresh procedural layout.
// Here we keep a generation counter per map tile (persisted to
// Config/npc_base_generation.json) so the next attack on a defeated tile is served
// a freshly generated base instead of the same static level file. Disabled with
// npcBaseGeneration=off in Config/server.properties.
internal static class NpcBaseGenerationManager
{
    private const string StorePath = "Config/npc_base_generation.json";

    private static readonly object _lock = new object();

    private static Dictionary<long, int> _generations;

    private static bool? _enabled;

    internal static bool IsEnabled()
    {
        if (_enabled.HasValue)
        {
            return _enabled.Value;
        }
        _enabled = true;
        try
        {
            if (ConfigurationManager.AppSettings != null &&
                ConfigurationManager.AppSettings.TryGetValue("npcBaseGeneration", out string value))
            {
                _enabled = !string.Equals(value.Trim(), "off", StringComparison.OrdinalIgnoreCase);
            }
        }
        catch
        {
            _enabled = true;
        }
        return _enabled.Value;
    }

    internal static int GetGeneration(long tileId)
    {
        if (NativeSharedRpc.IsRemote)
        {
            return NativeSharedRpc.Invoke<int>("NpcGeneration", "GetGeneration", new object[] { tileId });
        }

        lock (_lock)
        {
            EnsureLoaded();
            if (!_generations.TryGetValue(tileId, out int generation))
            {
                generation = 0;
                _generations[tileId] = generation;
            }
            return generation;
        }
    }

    internal static void AdvanceGeneration(long tileId)
    {
        if (NativeSharedRpc.IsRemote)
        {
            NativeSharedRpc.Invoke("NpcGeneration", "AdvanceGeneration", new object[] { tileId });
            return;
        }

        lock (_lock)
        {
            EnsureLoaded();
            int generation = _generations.TryGetValue(tileId, out int current) ? current : 0;
            _generations[tileId] = generation + 1;
            Save();
        }
    }

    internal static int SeedFor(long tileId)
    {
        unchecked
        {
            int generation = GetGeneration(tileId);
            return (int)((tileId * 2654435761L) ^ (generation * 0x9E3779B9L) ^ 0x5F3759DFL) & 0x7FFFFFFF;
        }
    }

    // Builds a complete home JSON object for the given NPC map tile, scaled by the
    // player's level. Uses the fully self-contained default config of NewBaseGenerator
    // (procedural grid + default pools), so no Config/maps or Config/patterns files are
    // required. The seed is derived from the tile id + persistent generation counter,
    // so a defeated tile always respawns with a different layout.
    internal static string GenerateNpcBase(int levelId, double difficulty, int hqLevel)
    {
        int seed = SeedFor(levelId);
        JObject config = NewBaseGenerator.DefaultConfig(difficulty, hqLevel);
        config["Seed"] = seed;
        JObject home = new JObject
        {
            { "upgrade_outpost_defenses", false },
            { "buildings", new JArray() },
            { "secondsFromLastTreeRespawn", 0 },
            { "traps", new JArray() },
            { "map_unliberation_timer", 0 },
            { "map_spawn_timer", 0 },
            { "obstacles", new JArray() },
            { "decos", new JArray() },
            { "resource_ships", new JArray() },
            { "seed", seed },
            { "deepsea_spawn_timer", 0 }
        };
        try
        {
            NewBaseGenerator generator = new NewBaseGenerator(config.ToString(), difficulty, seed);
            JObject generated = JObject.Parse(generator.Generate());
            if (generated["buildings"] != null)
            {
                home["buildings"] = generated["buildings"];
            }
            if (generated["traps"] != null)
            {
                home["traps"] = generated["traps"];
            }
            if (generated["obstacles"] != null)
            {
                home["obstacles"] = generated["obstacles"];
            }
            if (generated["decos"] != null)
            {
                home["decos"] = generated["decos"];
            }
        }
        catch (Exception ex)
        {
            Logger.WriteError("NpcBaseGenerationManager.GenerateNpcBase failed for tile " + levelId + ": " + ex.Message);
        }
        return home.ToString();
    }

    private static void EnsureLoaded()
    {
        if (_generations != null)
        {
            return;
        }
        var loaded = new Dictionary<long, int>();
        if (GameStateStore.TryReadAllText(StorePath, out string json))
        {
            JObject obj = JObject.Parse(json);
            if (obj["generations"] is JObject generations)
            {
                foreach (JProperty property in generations.Properties())
                {
                    if (long.TryParse(property.Name, out long tileId))
                    {
                        loaded[tileId] = property.Value.Value<int>();
                    }
                }
            }
        }
        _generations = loaded;
    }

    private static void Save()
    {
        JObject obj = new JObject
        {
            { "generations", JObject.FromObject(_generations) }
        };
        try
        {
            GameStateStore.WriteAllText(StorePath, obj.ToString());
        }
        catch
        {
            _generations = null;
            throw;
        }
    }
}
