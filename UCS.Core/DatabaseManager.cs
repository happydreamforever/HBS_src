using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading.Tasks;
using UCS.Database;
using UCS.Logic;
using UCS.Logic.Clan;
using UCS.Helpers;
using MongoDB.Driver;

namespace UCS.Core;

// Legacy entry points all use the same MongoDB player document, regardless of
// a caller's historical Save enum. Redis/MySQL are not persistence fallbacks.
internal class DatabaseManager
{
    public void CreateAccount(Level player)
    {
        PlayerSaveMysqlMirror.Ensure(player.Avatar.UserID, player.Avatar.SaveTOJSONHBVer,
            player.homeBaseManager.jsonObject.ToString());
    }

    public Level GetAccount(long playerId)
    {
        if (!GameStateStore.TryReadPlayer(playerId, out string avatar, out string home)) return null;
        return new Level(playerId, null, avatar, home);
    }

    public List<long> GetAllPlayerIds() => GameStateStore.GetPlayerIds().ToList();

    public List<long> GetAllClanIds() => AllianceManager.All().Select(alliance => alliance.AllianceId).ToList();

    public long GetMaxAllianceId() => GetAllClanIds().DefaultIfEmpty(0L).Max();

    public long GetMaxPlayerId() => GameStateStore.GetMaximumPlayerId();

    public Task Save(Level player)
    {
        Persist(player);
        return Task.CompletedTask;
    }

    public Task Save(List<Level> players, UCS.Logic.Enums.Save mode = UCS.Logic.Enums.Save.HBSimple)
    {
        if (players == null) throw new ArgumentNullException(nameof(players));
        int workers = int.Parse(Utils.ParseConfigString("MongoAutosaveWorkers", "4"));
        if (workers < 1 || workers > 32) throw new InvalidOperationException("MongoAutosaveWorkers must be between 1 and 32.");
        var failures = new ConcurrentQueue<Exception>();
        Parallel.ForEach(players, new ParallelOptions { MaxDegreeOfParallelism = workers }, (player, loop) =>
        {
            try { Persist(player, onlyOnline: true); }
            catch (Exception error)
            {
                failures.Enqueue(error);
                // An unavailable pool/server is not a per-player defect. Stop
                // scheduling the rest of a large batch; retain it for next tick.
                if (error is MongoConnectionException || error is TimeoutException) loop.Stop();
            }
        });
        // One bad player must not prevent the rest of the batch from saving.
        // Still fail the batch explicitly; callers retain dirty levels for retry.
        if (!failures.IsEmpty) throw new AggregateException("One or more player saves failed.", failures);
        return Task.CompletedTask;
    }

    private static void Persist(Level player, bool onlyOnline = false)
    {
        if (player?.Avatar == null || player.homeBaseManager == null) return;
        lock (ResourcesManager.GetPlayerLock(player.Avatar.UserID))
        {
            // A snapshot captured before a reconnect/logout must never overwrite
            // the replacement session or a newer acknowledged disconnect save.
            bool online = ResourcesManager.m_vInMemoryLevels.TryGetValue(player.Avatar.UserID, out Level current);
            if ((online && current != player) || (onlyOnline && !online)) return;
            player.homeBaseManager.ProcessHomeBase();
            // Autosave skips players whose state did not change; every other save
            // (logout, explicit) always writes.
            if (onlyOnline) PlayerSaveMysqlMirror.SaveIfChanged(player);
            else PlayerSaveMysqlMirror.Save(player);
        }
    }
}
