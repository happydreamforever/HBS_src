using System;
using System.Diagnostics;
using System.Runtime;
using System.Threading;
using Newtonsoft.Json.Linq;

namespace UCS.Core;

// Read-only, on-demand process samples. No timer, forced GC, affinity change or
// ThreadPool tuning. Two /cpu calls provide an interval CPU measurement.
internal static class CpuDiagnostics
{
    private static readonly object Gate = new object();
    private static bool _sampled;
    private static long _timestamp;
    private static TimeSpan _cpu;

    internal static JObject Sample()
    {
        lock (Gate)
        {
            using (var process = Process.GetCurrentProcess())
            {
                long now = Stopwatch.GetTimestamp();
                TimeSpan cpu = process.TotalProcessorTime;
                double seconds = _sampled ? (double)(now - _timestamp) / Stopwatch.Frequency : 0;
                double cores = seconds > 0 ? Math.Max(0, (cpu - _cpu).TotalSeconds / seconds) : 0;
                ThreadPool.GetAvailableThreads(out int availableWorkers, out int availableIo);
                ThreadPool.GetMinThreads(out int minWorkers, out int minIo);
                ThreadPool.GetMaxThreads(out int maxWorkers, out int maxIo);
                string affinity = null;
#if NET5_0_OR_GREATER
                if (OperatingSystem.IsWindows())
#else
                if (Environment.OSVersion.Platform == PlatformID.Win32NT)
#endif
                {
                    try { affinity = "0x" + process.ProcessorAffinity.ToInt64().ToString("X"); }
                    catch (System.ComponentModel.Win32Exception) { }
                    catch (NotSupportedException) { }
                }
                var report = new JObject
                {
                    ["process_id"] = process.Id,
                    ["runtime"] = Environment.Version.ToString(),
                    ["runtime_logical_processors"] = Environment.ProcessorCount,
                    ["windows_affinity_mask"] = affinity,
                    ["server_gc"] = GCSettings.IsServerGC,
                    ["interval_seconds"] = seconds,
                    ["cpu_cores_used"] = _sampled ? (JToken)cores : JValue.CreateNull(),
                    ["cpu_percent_of_runtime_capacity"] = _sampled ? (JToken)(100 * cores / Environment.ProcessorCount) : JValue.CreateNull(),
                    ["process_threads"] = process.Threads.Count,
                    ["worker_slots_in_use"] = maxWorkers - availableWorkers,
                    ["worker_min"] = minWorkers, ["worker_max"] = maxWorkers,
                    ["io_slots_in_use"] = maxIo - availableIo,
                    ["io_min"] = minIo, ["io_max"] = maxIo,
                    ["managed_memory_bytes"] = GC.GetTotalMemory(false),
                    ["gen0_collections"] = GC.CollectionCount(0),
                    ["gen1_collections"] = GC.CollectionCount(1),
                    ["gen2_collections"] = GC.CollectionCount(2)
                };
                _sampled = true;
                _timestamp = now;
                _cpu = cpu;
                return report;
            }
        }
    }
}
