#if HBS_NATIVE
using System;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UCS.Database;
using UCS.Logic.Clan;

namespace UCS.Core.Distribution.Native;

internal static class NativeSharedChatStore
{
    // The old global history is deliberately left archived: it contains no
    // trustworthy alliance attribution and must not be guessed into a roster.
    internal static string PathFor(long originPlayerId, Alliance alliance)
    {
        if (originPlayerId <= 0 || alliance == null || alliance.AllianceId <= 0 || alliance.GetMember(originPlayerId) == null)
            throw new InvalidOperationException("Native alliance history requires authoritative membership");
        return "Config/native_alliance_stream/" + alliance.AllianceId + ".json";
    }
    private static string CurrentPath(bool required)
    {
        long playerId = NativeFrameContext.Current?.PlayerId ?? 0;
        if (playerId <= 0) throw new InvalidOperationException("Native alliance history has no authenticated origin");
        Alliance alliance = AllianceManager.FindByMember(playerId);
        return alliance == null && !required ? null : PathFor(playerId, alliance);
    }
    private static JObject Load(string path) => path != null && GameStateStore.TryReadAllText(path, out string json)
        ? JObject.Parse(json) : new JObject { ["entries"] = new JArray() };
    internal static JObject Read() => Load(CurrentPath(false));
    internal static long Append(JObject entry)
    {
        string path = CurrentPath(true);
        if (entry == null || entry.Value<long?>("SenderID") != NativeFrameContext.Current.PlayerId)
            throw new InvalidOperationException("Native chat sender does not match the authenticated origin");
        JObject stream = Load(path);
        if (!(stream["entries"] is JArray entries)) { entries = new JArray(); stream["entries"] = entries; }
        entries.Add(entry.DeepClone());
        GameStateStore.WriteAllText(path, stream.ToString(Formatting.None));
        return AllianceManager.FindByMember(NativeFrameContext.Current.PlayerId).AllianceId;
    }
    internal static void Clear()
    {
        string path = CurrentPath(true);
        GameStateStore.WriteAllText(path, new JObject { ["entries"] = new JArray() }.ToString(Formatting.None));
    }
}
#endif
