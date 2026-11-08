using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Sockets;
using Newtonsoft.Json.Linq;
using UCS.Helpers;
using UCS.Logic.Manager;
using UCS.Packets;
using UCS.Packets.Commands.Client;

namespace ResourceShipIds.Tests;

internal static class Program
{
    private static int checks;
    private static void Check(bool value, string message)
    {
        if (!value) throw new Exception(message);
        checks++;
    }
    private static int Main()
    {
        ConfigurationManager.AppSettings = new Dictionary<string, string> { ["LogLevel"] = "0" };
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var device = new Device(socket);
        const int start = CoopRewardShipService.FirstResourceShipObjectId;
        var a = new JObject { ["data"] = 35000000, ["name"] = "A" };
        var b = new JObject { ["data"] = 35000000, ["name"] = "B" };
        var c = new JObject { ["data"] = 35000000, ["name"] = "C" };
        var ships = new JArray(a, b, c);
        var home = new JObject { ["resource_ships"] = ships };
        bool Resolve(Device client, JObject json, int id, JToken expected) =>
            CoopRewardShipService.TryResolveSessionShip(client, json, id, out JObject actual)
            && ReferenceEquals(actual, expected);
        Check(!CoopRewardShipService.TryResolveSessionShip(device, home, start, out _), "No implicit mapping before a home is published");
        CoopRewardShipService.RebuildSessionIndex(device, home);
        Check(Resolve(device, home, start, a), "Initial A");
        Check(Resolve(device, home, start + 1, b), "Initial B");
        Check(Resolve(device, home, start + 2, c), "Initial C");
        a.Remove();
        Check(!CoopRewardShipService.TryResolveSessionShip(device, home, start, out _), "Collected A cannot resolve again");
        Check(Resolve(device, home, start + 1, b), "B retains its original runtime ID after removal");
        Check(Resolve(device, home, start + 2, c), "C retains its original runtime ID after removal");
        var d = new JObject { ["data"] = 35000000, ["name"] = "D" };
        ships.Add(d);
        Check(Resolve(device, home, start + 2, c), "An unpublished append cannot reassign C's ID to D");
        Check(!CoopRewardShipService.TryResolveSessionShip(device, home, start + 3, out _), "Appended D has no client ID before publication");
        JObject clone = (JObject)home.DeepClone();
        var rollback = CoopRewardShipService.CaptureRollbackIndex(device, home, clone);
        c.Remove(); // Simulate a failed collection after mutation.
        CoopRewardShipService.RestoreSessionIndex(device, rollback);
        Check(Resolve(device, clone, start + 1, clone["resource_ships"][0]), "Rollback rebinds B without compacting IDs");
        Check(Resolve(device, clone, start + 2, clone["resource_ships"][1]), "Rollback rebinds C without compacting IDs");
        Check(!CoopRewardShipService.TryResolveSessionShip(device, clone, start, out _), "Rollback does not resurrect consumed A's ID");
        Check(!CoopRewardShipService.TryResolveSessionShip(device, clone, start + 3, out _), "Rollback does not publish D");
        Check(!CoopRewardShipService.TryResolveSessionShip(device, home, start + 1, out _), "Map tokens must belong to the current home");
        JObject durable = CoopRewardShipService.CapturePersistentSessionIndex(device, clone);
        var restoredDevice = new Device(socket);
        JObject restoredHome = (JObject)clone.DeepClone();
        CoopRewardShipService.RestorePersistentSessionIndex(restoredDevice, restoredHome, durable);
        Check(Resolve(restoredDevice, restoredHome, start + 1, restoredHome["resource_ships"][0]), "Worker restore preserves B's published ID after compaction");
        Check(Resolve(restoredDevice, restoredHome, start + 2, restoredHome["resource_ships"][1]), "Worker restore preserves C's published ID after compaction");
        Check(!CoopRewardShipService.TryResolveSessionShip(restoredDevice, restoredHome, start, out _), "Worker restore cannot resurrect collected A");
        Check(!CoopRewardShipService.TryResolveSessionShip(restoredDevice, restoredHome, start + 3, out _), "Worker restore cannot publish appended D");
        CoopRewardShipService.RebuildSessionIndex(device, clone); // Full home return/reload.
        Check(Resolve(device, clone, start, clone["resource_ships"][0]), "Full reload starts a new ID epoch");
        Check(Resolve(device, clone, start + 2, clone["resource_ships"][2]), "Full reload publishes D in final array order");
        var other = new Device(socket);
        Check(!CoopRewardShipService.TryResolveSessionShip(other, clone, start, out _), "Mappings are device-specific");
        Check(!CoopRewardShipService.TryResolveSessionShip(device, clone, 0, out _), "Bare array index is rejected");
        byte[] Int(int value) => new[] { (byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value };
        using var reader = new UCS.Helpers.Binary.Reader(Int(start + 2).Concat(Int(1)).Concat(Int(123)).ToArray());
        var command = new CollectResourceShipCommand(reader, device, 534);
        command.Decode();
        Check(command.ResourceShipObjectId == start + 2 && command.ChoiceIndex == 1 && reader.BaseStream.Position == 12,
            "Command 534 decodes runtime object ID, selected card, then base subtick");
        Console.WriteLine($"PASS {checks} resource-ship ID checks; no Mongo connection or game listener started.");
        return 0;
    }
}
