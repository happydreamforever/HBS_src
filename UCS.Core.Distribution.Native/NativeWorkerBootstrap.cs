using System;
using UCS.Database;
using UCS.Packets;

namespace UCS.Core.Distribution.Native;

// Loads the same CSV/packet engine as the monolith without opening listeners or
// starting console/autosave threads. Native host owns transactions and liveness.
internal static class NativeWorkerBootstrap
{
    private static readonly object Sync = new object();
    private static bool initialized;
    internal static void Initialize()
    {
        lock (Sync)
        {
            if (initialized) return;
            GameStateStore.Initialize();
            new Logger();
            if (CSVManager.Tables == null) new CSVManager();
            new UCS.Core.Settings.Settings();
#if HBS_NATIVE
            Resources.Random = Random.Shared;
#else
            Resources.Random = new Random();
#endif
            Resources.DatabaseManager = new DatabaseManager();
            new ResourcesManager(cleanupSharedState: false);
            new ObjectManager();
            // Frame commits persist native player state. A legacy timer outside
            // the native transaction would bypass receipt/session consistency.
            ObjectManager.TimerReferenceMysql?.Dispose();
            ObjectManager.TimerReferenceRedis?.Dispose();
            ObjectManager.TimerReferenceMysql = null;
            ObjectManager.TimerReferenceRedis = null;
            new CommandFactory();
            new MessageFactory();
            ActivityLogInitializer.InitializeAsync().GetAwaiter().GetResult();
            ActivityLogManager.InitializeAsync().GetAwaiter().GetResult();
            initialized = true;
        }
    }
}
