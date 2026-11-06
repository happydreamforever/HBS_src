using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UCS.Helpers;
using UCS.Core;
using UCS.Logic;
using UCS.Logic.Manager;
using UCS.Utilities.ZLib;

namespace CpuHotPaths.Tests;

internal static class Program
{
    private static int checks;
    private sealed class RandomBudgetExceeded : Exception { }
    private sealed class CountingRandom : Random
    {
        internal int Calls;
        public override int Next(int minValue, int maxValue)
        {
            if (++Calls > 3000) throw new RandomBudgetExceeded();
            return minValue; // Deterministically samples the same blocked cell.
        }
    }

    private static NewBaseGenerator Generator(int[,] grid, Random random)
    {
        var instance = (NewBaseGenerator)FormatterServices.GetUninitializedObject(typeof(NewBaseGenerator));
        typeof(NewBaseGenerator).GetField("csvData", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(instance, grid);
        var rng = typeof(NewBaseGenerator).GetField("rand", BindingFlags.Static | BindingFlags.Instance | BindingFlags.NonPublic);
        rng.SetValue(rng.IsStatic ? null : instance, random);
        return instance;
    }
    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
        checks++;
    }

    private sealed class Work : ConstructionItem
    {
        public override int ClassId => 0;
        internal Work(Level level, int seconds, bool constructing = true) : base(null, level)
        {
            m_vIsConstructing = constructing;
            m_vTimer = new UCS.Logic.Timer();
            m_vTimer.StartTimer(seconds, level.Avatar.LastTickSaved);
        }
    }

    private static int Main(string[] args)
    {
        ConfigurationManager.AppSettings = new Dictionary<string, string> { ["LogLevel"] = "0" };
        bool baseline = args.Contains("--baseline");
        var blockedRandom = new CountingRandom();
        bool exceeded = false;
        try
        {
            Check(Generator(new int[4, 4], blockedRandom).getRandomAvailablePosition(1, 1) == null,
                "Full grid returns no placement");
        }
        catch (RandomBudgetExceeded) { exceeded = true; }
        if (baseline)
            Console.WriteLine($"BASELINE blocked-grid retry limit exceeded: {exceeded}, RNG calls={blockedRandom.Calls}");
        else
        {
            Check(!exceeded && blockedRandom.Calls <= 2000, "Every placement attempt counts, including blocked origins");
            Check(Generator(new[,] { { 1 } }, new Random(1)).getRandomAvailablePosition(1, 1).SequenceEqual(new[] { 0, 0 }), "Only available cell is found");
            Check(Generator(new[,] { { 1 } }, new Random(1)).getRandomAvailablePosition(2, 1) == null, "Oversized footprint is rejected");
            Check(Generator(new int[0, 0], new Random(1)).getRandomAvailablePosition(1, 1) == null, "Empty grid returns no placement");
            Check(Generator(new[,] { { 0, 0 }, { 0, 1 } }, new CountingRandom()).getRandomAvailablePosition(1, 1).SequenceEqual(new[] { 1, 1 }),
                "Bounded fallback finds a valid cell when random trials repeatedly hit blocked cells");
            Check(!Generator(new[,] { { 1 } }, new Random(1)).checkPositionAvailable(int.MaxValue, 0, 1, 1), "Overflow-sized origin is rejected without exception");
        }

        if (!baseline)
        {
            JObject first = CpuDiagnostics.Sample();
            System.Threading.Thread.Sleep(30);
            JObject next = CpuDiagnostics.Sample();
            Check(first["cpu_cores_used"].Type == JTokenType.Null && next.Value<double>("interval_seconds") > 0,
                "CPU diagnostics requires two samples and uses an elapsed interval");
            Check(next.Value<int>("runtime_logical_processors") == Environment.ProcessorCount
                && next.Value<double>("cpu_cores_used") >= 0, "CPU report identifies runtime capacity and interval use");
            Console.WriteLine("DIAGNOSTICS " + next.ToString(Formatting.None));
        }

        var level = new Level();
        level.Avatar.LastTickSaved = new DateTime(2026, 11, 6, 12, 0, 0, DateTimeKind.Utc);
        var workers = new WorkerManager();
        var tasks = Enumerable.Range(1, 16).Select(i => new Work(level, i * 10)).ToArray();
        foreach (var task in tasks.Reverse()) workers.AllocateWorker(task);
        workers.GetShortestTaskGO(); // Warm up.
        var watch = Stopwatch.StartNew();
        int wrong = 0;
        for (int i = 0; i < 3000; i++) if (workers.GetShortestTaskGO() != tasks[0]) wrong++;
        watch.Stop();
        Console.WriteLine($"{(baseline ? "BASELINE" : "FIXED")} builder selection: 3000 calls, {watch.Elapsed.TotalMilliseconds:F2} ms, wrong selections={wrong}");
        if (!baseline)
        {
            Check(wrong == 0, "Builder selection always returns the true minimum");
            workers.AllocateWorker(new Work(level, 1, false));
            Check(workers.GetShortestTaskGO() == tasks[0], "Inactive construction is excluded");
            workers.DeallocateWorker(tasks[0]);
            Check(workers.GetShortestTaskGO() == tasks[1], "Removal updates the next shortest task");
            Check(new WorkerManager().GetShortestTaskGO() == null, "No active tasks yields null");
        }

        // Same production zlib implementation and a deterministic home-shaped
        // fixture: compare CPU cost/size only, without changing wire defaults.
        var home = new JObject { ["buildings"] = new JArray(Enumerable.Range(0, 600).Select(i => new JObject
            { ["data"] = 1000000 + i % 100, ["lvl"] = i % 15, ["x"] = i % 60, ["y"] = i / 60, ["name"] = "Island " + i })) };
        byte[] payload = Encoding.UTF8.GetBytes(home.ToString(Formatting.Indented));
        foreach (CompressionLevel compression in new[] { CompressionLevel.BestSpeed, CompressionLevel.Default, CompressionLevel.BestCompression })
        {
            byte[] last = null;
            using var process = Process.GetCurrentProcess();
            TimeSpan cpu = process.TotalProcessorTime;
            watch.Restart();
            for (int i = 0; i < 30; i++)
            {
                using var buffer = new MemoryStream();
                using (var zip = new ZlibStream(buffer, CompressionMode.Compress, compression, true)) zip.Write(payload, 0, payload.Length);
                last = buffer.ToArray();
            }
            watch.Stop();
            var cpuMs = (process.TotalProcessorTime - cpu).TotalMilliseconds;
            Check(ZlibStream.UncompressBuffer(last).SequenceEqual(payload), "Compression round-trip preserves the fixture");
            Console.WriteLine($"COMPRESSION level={(int)compression} calls=30 input={payload.Length} output={last.Length} wall_ms={watch.Elapsed.TotalMilliseconds:F2} cpu_ms={cpuMs:F2}");
        }
        Console.WriteLine($"PASS {checks} CPU hot-path assertions; runtime={Environment.Version}, processors={Environment.ProcessorCount}; synthetic fixtures, no live server/MongoDB.");
        return 0;
    }
}
