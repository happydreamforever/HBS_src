#if HBS_NATIVE
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Database;
using UCS.Logic.Clan;
using UCS.Logic.Combat;
using UCS.Logic.Manager;

namespace UCS.Core.Distribution.Native;

// Only the original shared-domain APIs below may cross this boundary. Native
// packet identifiers, CSV rules and manager implementations stay unchanged.
internal static class NativeSharedRpc
{
    [ThreadStatic] private static int dispatchDepth;
    private static Func<string, string> request;
    private static Func<string> nextOperationId;
    private static readonly JsonSerializerSettings JsonSettings = new JsonSerializerSettings
    {
        TypeNameHandling = TypeNameHandling.None,
        ObjectCreationHandling = ObjectCreationHandling.Replace,
        MaxDepth = 64
    };
    private static readonly Dictionary<string, Type> Managers = new Dictionary<string, Type>(StringComparer.Ordinal)
    {
        ["AllianceManager"] = typeof(AllianceManager), ["PvpTargetStore"] = typeof(PvpTargetStore),
        ["OutpostManager"] = typeof(OutpostManager), ["AllianceMemberStatsStore"] = typeof(AllianceMemberStatsStore),
        ["CombatStateManager"] = typeof(CombatStateManager), ["WarManager"] = typeof(WarManager),
        ["NpcGeneration"] = typeof(NpcBaseGenerationManager), ["CoopReplayStore"] = typeof(NativeCoopReplayStore), ["ChatStore"] = typeof(NativeSharedChatStore), ["SpectateStore"] = typeof(NativeSpectateStore)
    };
    private static readonly Dictionary<string, HashSet<string>> Operations = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal)
    {
        ["AllianceManager"] = Names("Create Get All FindByMember Search Join RemoveMember SetRole AddRequest TakeRequest UpdateSettings CollectIntel GetCoopMissionConfigurations TryStartCoopMission TryGetCoopBase TryUpdateCoopBaseNote TryRegisterCoopAttack TryRegisterCoopSabotage HealCoopBase TryMarkCoopSummaryReported"),
        ["PvpTargetStore"] = Names("EnsurePlayer EnsureTile TileFor OpponentFor IsDestroyed MarkDestroyed MarkDestroyedWhereOpponent ReplaceOpponent PlaceRevengeTarget PickOpponent OpponentProfile OpponentName"),
        ["OutpostManager"] = Names("GetOwner GetNpcName GetLevelFile GetOutpostRes GetOutpostProduction Capture Release FindByOwner FindByOwnerAndId"),
        ["AllianceMemberStatsStore"] = Names("GetGrid"),
        ["CombatStateManager"] = Names("GetOrCreate RecordAttack OnBattleEnd ShieldExpiryUnix GuardExpiryUnix Cleanup CanAttack"),
        ["WarManager"] = Names("GetOrCreate CreateWar FindActiveWarForAlliance FindWarBetween ValidateTaskForceAttack RecordTaskForceAttack RemainingAttacks"),
        ["NpcGeneration"] = Names("GetGeneration AdvanceGeneration"),
        ["CoopReplayStore"] = Names("Store Load TakePending"),
        ["ChatStore"] = Names("Read Append Clear"),
        ["SpectateStore"] = Names("Open Append Join Leave Finish Gone")
    };

    internal static bool IsRemote => request != null && dispatchDepth == 0;
    internal static void ConfigureClient(Func<string, string> transport) => ConfigureClient(transport, NativeFrameContext.NextEffectId);
    internal static void ConfigureClient(Func<string, string> transport, Func<string> operationIds)
    {
        request = transport ?? throw new ArgumentNullException(nameof(transport));
        nextOperationId = operationIds ?? throw new ArgumentNullException(nameof(operationIds));
    }
    internal static void DisableClient() { request = null; nextOperationId = null; }
    internal static void SetAuthoritativeWorker() => DisableClient();
    internal static void ResetCaches()
    {
        // These are the only mutable manager caches. Reset after any aborted
        // transaction before another shared operation is accepted.
        Reset(typeof(AllianceManager), "_alliances", null); Reset(typeof(AllianceManager), "_seed", 1L);
        Reset(typeof(PvpTargetStore), "_store", null); Reset(typeof(NpcBaseGenerationManager), "_generations", null); Reset(typeof(OutpostManager), "_db", null);
        Reset(typeof(AllianceMemberStatsStore), "_grids", null); Reset(typeof(CombatStateManager), "_states", null);
        Reset(typeof(WarManager), "_wars", null); Reset(typeof(WarManager), "_nextWarId", 1L);
        Reset(typeof(CoopMissionCatalog), "_configurations", null);
        Reset(typeof(CoopMissionCatalog), "_baseCounts", Array.Empty<int>());
        Reset(typeof(CoopMissionCatalog), "_intelCosts", Array.Empty<int>());
        Reset(typeof(CoopMissionCatalog), "_coopNpcs", null);
        Reset(typeof(CoopMissionCatalog), "_levelJsonByNpcId", null);
        Reset(typeof(CoopMissionCatalog), "_baseLevelFileByNpcId", null);
        FieldInfo floors = typeof(GameStateStore).GetField("ReservedIds", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
            ?? throw new InvalidOperationException("Native counter floor cache is missing");
        object counters = floors.GetValue(null);
        counters.GetType().GetMethod("Clear", Type.EmptyTypes).Invoke(counters, null);
    }
    private static void Reset(Type type, string name, object value)
    {
        FieldInfo field = type.GetField(name, BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
            ?? throw new InvalidOperationException("Native manager cache field missing: " + type.Name + "." + name);
        field.SetValue(null, value);
    }

    internal static T Invoke<T>(string manager, string method, object[] arguments)
    {
        JToken value = Invoke(manager, method, arguments);
        return value == null || value.Type == JTokenType.Null ? default(T) : value.ToObject<T>(JsonSerializer.Create(JsonSettings));
    }
    internal static JToken Invoke(string manager, string method, object[] arguments)
    {
        if (!IsRemote || nextOperationId == null) throw new InvalidOperationException("Native shared RPC is not configured for this worker");
        var serializer = JsonSerializer.Create(JsonSettings);
        var payload = new JObject { ["operationId"] = nextOperationId(), ["manager"] = manager, ["method"] = method,
            ["arguments"] = JArray.FromObject(arguments, serializer) };
        string serialized = payload.ToString(Formatting.None);
        if (serialized.Length > 4 * 1024 * 1024) throw new ArgumentException("Shared-domain request exceeds its limit");
        var response = JObject.Parse(request(serialized));
        if (response["error"] != null) throw new InvalidOperationException("Native shared operation failed: " + (string)response["error"]);
        JArray updated = response["arguments"] as JArray ?? throw new JsonSerializationException("Shared-domain response has no arguments");
        if (updated.Count != arguments.Length) throw new JsonSerializationException("Shared-domain argument count changed");
        for (int index = 0; index < arguments.Length; index++)
        {
            object original = arguments[index];
            JToken item = updated[index];
            if (original is Alliance || original is WarState || original is AllianceMember)
                JsonConvert.PopulateObject(item.ToString(Formatting.None), original, JsonSettings);
            else if (original != null && item.Type != JTokenType.Null)
                arguments[index] = item.ToObject(original.GetType(), serializer);
            else arguments[index] = item;
        }
        return response["result"];
    }

    // Root hosts this dispatcher inside the native Mongo frame transaction and
    // its durable operation receipt. Reflection never selects arbitrary types.
    internal static string Dispatch(string json)
    {
        if (json == null || json.Length > 4 * 1024 * 1024) throw new ArgumentException("Shared-domain request exceeds its limit");
        JObject envelope = JObject.Parse(json);
        string manager = envelope.Value<string>("manager"), methodName = envelope.Value<string>("method");
        if (manager == null || methodName == null || !Managers.TryGetValue(manager, out Type target)
            || !Operations[manager].Contains(methodName)) throw new InvalidOperationException("Native shared operation is not allowlisted");
        if (!(envelope["arguments"] is JArray jsonArguments) || jsonArguments.Count > 16)
            throw new ArgumentException("Invalid shared-domain arguments");
        MethodInfo method = target.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
            .SingleOrDefault(candidate => candidate.Name == methodName && candidate.GetParameters().Length == jsonArguments.Count)
            ?? throw new InvalidOperationException("Native shared operation signature is not supported");
        var serializer = JsonSerializer.Create(JsonSettings);
        ParameterInfo[] parameters = method.GetParameters();
        object[] arguments = new object[parameters.Length];
        dispatchDepth++;
        try
        {
            for (int index = 0; index < parameters.Length; index++)
            {
                Type type = parameters[index].ParameterType;
                if (type.IsByRef) type = type.GetElementType();
                JToken value = jsonArguments[index];
                arguments[index] = value.Type == JTokenType.Null ? (type.IsValueType ? Activator.CreateInstance(type) : null)
                    : value.ToObject(type, serializer);
                if (arguments[index] is Alliance alliance)
                    arguments[index] = AllianceManager.Get(alliance.AllianceId) ?? throw new InvalidOperationException("Alliance no longer exists");
                if (arguments[index] is WarState war)
                    arguments[index] = WarManager.GetOrCreate(war.WarId);
            }
            HashSet<long> previousMembers = new HashSet<long>();
            if (manager == "AllianceManager")
            {
                Alliance prior = arguments.OfType<Alliance>().FirstOrDefault();
                if (prior == null && arguments.Length > 0 && arguments[0] is long id && methodName != "FindByMember") prior = AllianceManager.Get(id);
                if (prior?.Members != null) foreach (AllianceMember member in prior.Members) previousMembers.Add(member.AvatarId);
            }
            object result;
            try { result = method.Invoke(null, arguments); }
            catch (TargetInvocationException exception) when (exception.InnerException != null)
            { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(exception.InnerException).Throw(); throw; }
            if (manager == "AllianceManager") QueueAllianceChanges(methodName, arguments, result, previousMembers);
            return new JObject { ["result"] = result == null ? JValue.CreateNull() : JToken.FromObject(result, serializer),
                ["arguments"] = JArray.FromObject(arguments, serializer) }.ToString(Formatting.None);
        }
        finally { dispatchDepth--; }
    }

    private static void QueueAllianceChanges(string method, object[] arguments, object result, HashSet<long> previous)
    {
        if (NativeFrameContext.Current == null) return;
        if (!Names("Create Join RemoveMember SetRole UpdateSettings CollectIntel TryStartCoopMission TryUpdateCoopBaseNote TryRegisterCoopAttack TryRegisterCoopSabotage HealCoopBase TryMarkCoopSummaryReported").Contains(method)) return;
        if (result is bool succeeded && !succeeded) return;
        Alliance alliance = result as Alliance ?? arguments.OfType<Alliance>().FirstOrDefault();
        if (alliance == null && arguments.Length > 0 && arguments[0] is long id) alliance = AllianceManager.Get(id);
        if (alliance == null) return;
        if (alliance.Members != null) foreach (AllianceMember member in alliance.Members) previous.Add(member.AvatarId);
        bool coop = method.StartsWith("TryStartCoop", StringComparison.Ordinal) || method.StartsWith("TryUpdateCoop", StringComparison.Ordinal)
            || method.StartsWith("TryRegisterCoop", StringComparison.Ordinal) || method == "HealCoopBase";
        CoopBase changedBase = arguments.OfType<CoopBase>().FirstOrDefault();
        foreach (long recipient in previous)
        {
            var payload = new JObject { ["previousAllianceId"] = alliance.AllianceId, ["reason"] = method, ["coop"] = coop };
            if (changedBase != null) payload["base"] = JObject.FromObject(changedBase);
            NativeFrameContext.EnqueuePlayerEffect(recipient, "alliance.sync", payload);
        }
    }

    internal static T Argument<T>(object value) => value is JToken token
        ? token.Type == JTokenType.Null ? default(T) : token.ToObject<T>(JsonSerializer.Create(JsonSettings))
        : (T)value;
    private static HashSet<string> Names(string text) => new HashSet<string>(text.Split(' '), StringComparer.Ordinal);
}

#else
using System;
using Newtonsoft.Json.Linq;
namespace UCS.Core.Distribution.Native;
internal static class NativeSharedRpc
{
    internal static bool IsRemote => false;
    internal static T Invoke<T>(string manager, string method, object[] arguments) => throw new NotSupportedException("Native shared RPC requires HBS_NATIVE");
    internal static JToken Invoke(string manager, string method, object[] arguments) => throw new NotSupportedException("Native shared RPC requires HBS_NATIVE");
    internal static T Argument<T>(object value) => value is JToken token ? token.ToObject<T>() : (T)value;
}
#endif
