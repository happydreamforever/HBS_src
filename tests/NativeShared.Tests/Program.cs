using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Core.Distribution.Native;
using UCS.Database;
using UCS.Helpers;
using UCS.Logic.Clan;
using UCS.Logic.Combat;
using UCS.Logic.Manager;

internal static class NativeSharedTestProgram
{
    private static int assertions;
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); assertions++; }
    private static void Reject<T>(Action action, string message) where T : Exception
    { try { action(); } catch (T) { assertions++; return; } throw new Exception(message); }
    private sealed class CountingRandom : Random
    {
        internal int Calls;
        public override int Next(int minimum, int maximum) { Calls++; return minimum; }
    }
    private static NewBaseGenerator PlacementGenerator(Random random)
    {
        var generator = (NewBaseGenerator)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(NewBaseGenerator));
        typeof(NewBaseGenerator).GetField("csvData", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(generator, new[,] { { 1 } });
        FieldInfo rng = typeof(NewBaseGenerator).GetField("rand", BindingFlags.Static | BindingFlags.Instance | BindingFlags.NonPublic);
        rng.SetValue(rng.IsStatic ? null : generator, random);
        return generator;
    }
    internal static void Main()
    {
        ConfigurationManager.AppSettings = new Dictionary<string, string> { ["LogLevel"] = "0", ["startDebugCommand"] = "false" };
        int sequence = 0;
        var calls = new List<JObject>();
        NativeSharedRpc.ConfigureClient(json =>
        {
            JObject call = JObject.Parse(json); calls.Add(call);
            var args = (JArray)call["arguments"];
            JToken result = JValue.CreateNull();
            string method = call.Value<string>("method");
            switch (method)
            {
                case "Get": result = JObject.FromObject(new Alliance { AllianceId = 9876543210123L, AllianceName = "Native force" }); break;
                case "Join":
                    ((JObject)args[0])["Members"] = new JArray(JObject.FromObject(new AllianceMember { AvatarId = 123, Name = "Member", Role = 1 }));
                    ((JObject)args[1])["Role"] = 1; break;
                case "TryStartCoopMission":
                    result = true; args[2] = JObject.FromObject(new Alliance { AllianceId = 9876543210123L, AllianceName = "Updated force" }); args[3] = JValue.CreateNull(); break;
                case "OpponentProfile": args[1] = 42; args[2] = 9876; break;
                case "PickOpponent": result = 9876543210123L; break;
                case "GetOrCreate": result = JObject.FromObject(new CombatState { PlayerId = 9876543210123L, GuardUntil = new DateTime(2030, 1, 1) }); break;
            }
            return new JObject { ["result"] = result, ["arguments"] = args }.ToString(Formatting.None);
        }, () => "frame:effect:" + sequence++);
        Alliance alliance = AllianceManager.Get(123);
        Check(alliance.AllianceId == 9876543210123L && alliance.AllianceName == "Native force", "Aggregate IDs survive RPC without precision loss");
        var member = new AllianceMember { AvatarId = 123, Role = 4 };
        AllianceManager.Join(alliance, member);
        Check(alliance.Members.Count == 1 && alliance.Members[0].AvatarId == 123, "Input aggregate is refreshed after native mutation");
        Check(member.Role == 1, "Input member mutation preserves original Join semantics");
        bool started = AllianceManager.TryStartCoopMission(9876543210123L, 1, out Alliance updated, out string reason);
        Check(started && updated.AllianceName == "Updated force" && reason == null, "Out arguments retain their original typed API");
        PvpTargetStore.OpponentProfile(123, out int level, out int score);
        Check(level == 42 && score == 9876, "Primitive out arguments round-trip");
        Check(PvpTargetStore.PickOpponent(123, new HashSet<long> { 456, 789 }) == 9876543210123L, "HashSet input and Int64 result preserve matchmaking signature");
        Check(calls.Last()["arguments"][1].Count() == 2, "Matchmaking exclusions cross the transport");
        CombatState combat = CombatStateManager.GetOrCreate(123);
        Check(combat.PlayerId == 9876543210123L && combat.GuardUntil.Year == 2030, "JsonProperty combat aggregate fields round-trip");
        Check(calls.Select(call => call.Value<string>("operationId")).Distinct().Count() == calls.Count, "Nested calls receive deterministic unique frame effect IDs");
        var firstRandom = new CountingRandom(); var secondRandom = new CountingRandom();
        NewBaseGenerator firstGenerator = PlacementGenerator(firstRandom), secondGenerator = PlacementGenerator(secondRandom);
        Check(firstGenerator.getRandomAvailablePosition(1, 1).SequenceEqual(new[] { 0, 0 }) && firstRandom.Calls == 2 && secondRandom.Calls == 0,
            "Constructing another player generator cannot replace an existing generator's RNG");
        Check(secondGenerator.getRandomAvailablePosition(1, 1).SequenceEqual(new[] { 0, 0 }) && secondRandom.Calls == 2,
            "Interleaved player generators retain independent RNG state");
        NativeSharedRpc.SetAuthoritativeWorker();
        Check(!NativeSharedRpc.IsRemote, "Shared service executes original managers locally");
        Reject<InvalidOperationException>(() => NativeSharedRpc.Dispatch("{\"manager\":\"System.IO.File\",\"method\":\"ReadAllText\",\"arguments\":[\"secret\"]}"), "Arbitrary reflection is forbidden");
        Reject<InvalidOperationException>(() => NativeSharedRpc.Dispatch("{\"manager\":\"PvpTargetStore\",\"method\":\"Save\",\"arguments\":[]}"), "Private persistence helpers are forbidden");
        Reject<InvalidOperationException>(() => NativeSharedRpc.Dispatch("{\"manager\":\"AllianceManager\",\"method\":\"Get\",\"arguments\":[]}"), "Unknown argument signatures are rejected");
        var forceA = new Alliance { AllianceId = 11, Members = new List<AllianceMember> { new AllianceMember { AvatarId = 101 } } };
        var forceB = new Alliance { AllianceId = 22, Members = new List<AllianceMember> { new AllianceMember { AvatarId = 202 } } };
        Check(NativeSharedChatStore.PathFor(101, forceA) != NativeSharedChatStore.PathFor(202, forceB), "Different forces have disjoint durable native chat histories");
        Reject<InvalidOperationException>(() => NativeSharedChatStore.PathFor(101, forceB), "A sender cannot read another force's history");
        Reject<InvalidOperationException>(() => NativeSharedChatStore.PathFor(101, null), "No alliance cannot access private force history");
        var field = typeof(GameStateStore).GetField("ReservedIds", BindingFlags.Static | BindingFlags.NonPublic);
        var counters = (ConcurrentDictionary<string, long>)field.GetValue(null);
        counters["aborted-floor"] = 9999;
        NativeSharedRpc.ResetCaches();
        Check(counters.IsEmpty, "Aborted shared transactions invalidate uncommitted counter floors");
        using var engine = new NativeSessionEngine(1, 1024);
        engine.Open("spectator", 10001, "test-native-token", "127.0.0.1", _ => { }, () => { });
        var device = ResourcesManager.GetConnectedClients().Single();
        using (var context = new NativeFrameContext(null, 10001, "subscription-test"))
        {
            string first = NativeSpectateSubscription.Open(device);
            var firstPayload = new JObject { ["subscription"] = first };
            Check(NativeSpectateSubscription.Header(device, firstPayload) && NativeSpectateSubscription.Data(device, firstPayload), "Header activates its pending subscription");
            string next = NativeSpectateSubscription.Open(device);
            Check(NativeSpectateSubscription.Failed(device, new JObject { ["subscription"] = next })
                && NativeSpectateSubscription.Data(device, firstPayload), "A rejected join preserves the previous spectator subscription");
            string delayed = NativeSpectateSubscription.Open(device);
            NativeSpectateSubscription.Close(device);
            Check(!NativeSpectateSubscription.Header(device, new JObject { ["subscription"] = delayed })
                && !NativeSpectateSubscription.Data(device, firstPayload), "Leave fences delayed headers and old stream data");
        }
        engine.Abort("spectator");
        Console.WriteLine("Native shared facade assertions: " + assertions);
    }
}
