#if HBS_NATIVE
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using UCS.Logic.Manager;

namespace UCS.Core.Distribution.Native;

// Only recording data crosses the RPC boundary; a live Device never does.
internal static class NativeCoopReplayStore
{
    internal static void Store(CoopReplayManager.Recording recording, long replayId, JObject replay, string entryJson)
        => CoopReplayManager.StoreSharedReplay(recording, replayId, replay, entryJson);
    internal static string Load(long replayId)
        => CoopReplayManager.TryLoadReplay(replayId, out string json) ? json : null;
    internal static List<string> TakePending(long playerId) => CoopReplayManager.TakeSharedPendingEntries(playerId);
}
#endif
