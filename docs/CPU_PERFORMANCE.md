# Server CPU investigation — 2026-11-06

Repository: `HBS_src`. Branch: `perf/cpu-core-utilization`, created after a
fast-forward pull of `origin/main` at `3e8f88c`.

The server can run different players concurrently on multiple CPU cores. It does
not have a single global command-processing thread or a four-core limit.
However, there are expensive operations and shared-state bottlenecks that can
prevent efficient scaling. Two concrete defects were reproduced and fixed on
this branch. Their contribution to the reported production CPU incident has not
been measured: no running HBS process was present in this workspace during the
inspection, and the production OS, runtime, active-player count and CPU profile
were not available.

## Verified defects and changes

### Base placement could consume one core indefinitely

`UCS.Logic.Manager/NewBaseGenerator.cs`, `getRandomAvailablePosition`:

Previously, the loop stopped after 1,000 failed trials **only when the sampled
origin cell itself was available**. A sampled blocked cell did not advance the
counter. If the grid had no available cells, the loop never terminated. A nearly
full grid could also require far more than 1,000 random samples.

This is reachable through procedural NPC generation:
`NpcDataMessage.Encode` → `NpcBaseGenerationManager.GenerateNpcBase` →
`NewBaseGenerator.Generate` → object/pattern/mine placement. NPC regeneration is
enabled by default unless `npcBaseGeneration=off` is configured. It is also used
by the explicit generator tools.

The fix counts every random trial, rejects invalid footprints early and performs
a finite scan of valid origins after the random budget. It returns `null` when
there is no position. `checkPositionAvailable` now checks bounds before indexing
instead of using an exception for candidates beyond the grid edge. Successful
random trials retain the existing draw order. Placement can change when the new
fallback is used. This bounds the placement search; it is not a proof that every
other loop in the generator is bounded for every possible configuration.

A deterministic blocked-grid regression fixture forced the original code past
3,000 RNG calls before the test interrupted it. The fixed version stops after
2,000 RNG calls (1,000 trials), completes its finite scan and returns `null`.
The tests also verify that the scan finds a remaining free cell even when every
random trial samples a blocked cell.

### Builder selection scheduled unnecessary parallel work and raced

`UCS.Logic.Manager/WorkerManager.cs`, `GetShortestTaskGO`:

`Parallel.ForEach` shared `currentGOTime`, `shortestGOTime` and `shortestTaskGO`
between iterations without synchronization. It could choose the wrong task.
It also scheduled parallel work to find the minimum in a small per-player list.

The fix uses a single scan with iteration-local task time. A 16-task fixture,
queried 3,000 times, produced one wrong selection with the original code and none
with the fix. One recorded baseline took 175.08 ms; the final fixed run took
8.36 ms. These are local microbenchmark timings on a shared host, not a server
throughput or latency guarantee. Tests check inactive tasks, task removal and an
empty list as well. This method is used by `FinishTaskOfOneWorker`; it is not
evidence of a cost incurred on every packet.

## Updated code parts

Line numbers refer to the source snapshot on this branch.

| File | Updated section | What changed |
| --- | --- | --- |
| `UCS.Logic.Manager/NewBaseGenerator.cs` | `checkPositionAvailable`, line 834 | Reject invalid coordinates, dimensions and footprints before scanning; remove exception-driven bounds checking. |
| `UCS.Logic.Manager/NewBaseGenerator.cs` | `getRandomAvailablePosition`, line 1023 | Count every random trial, cap trials at 1,000, then scan valid origins once and return a position or `null`. |
| `UCS.Logic.Manager/WorkerManager.cs` | `GetShortestTaskGO`, line 65 | Replace the shared-variable `Parallel.ForEach` with a sequential minimum search and an iteration-local time value. |
| `UCS.Core/CpuDiagnostics.cs` (new) | `Sample`, line 18 | Read process CPU time, elapsed monotonic time, runtime CPU count, Windows affinity, GC mode/counters, memory and ThreadPool availability; calculate interval usage after two samples. |
| `UCS.Helpers/ParserThread.cs` | Console help, line 62; `case "cpu"`, line 118 | Register `/cpu` and print the diagnostics sample as JSON. |
| `tests/CpuHotPaths.Tests/Program.cs` (new) | `Main`, line 58; fixture helpers above it | Exercise production placement, builder-selection and diagnostics methods; compare compression levels and assert round trips. |
| `tests/CpuHotPaths.Tests/CpuHotPaths.Tests.csproj` (new) | Test-host project | Compile actual production source under .NET 8 without changing the production .NET Framework 4.8 target. |
| `tests/CpuHotPaths.Tests/README.md`, `.gitignore` (new) | Test instructions and local artifacts | Document regression/comparison commands and exclude generated measurement artifacts. |

## How the server uses CPU cores

| Area | Current execution model | Consequence |
| --- | --- | --- |
| Connections | Raw sockets use `SocketAsyncEventArgs`; TLS has asynchronous connection read loops. Independent connections can execute concurrently. | Multiple players can occupy multiple cores; idle connections do not each require a dedicated busy thread. |
| Player commands | `Device.Process` holds the lock returned by `ResourcesManager.GetPlayerLock(playerId)`; pre-login has a device-local lock. | One player's ordered state changes are serial. Different player IDs use different locks. Keep ordering and crypto nonce correctness. |
| Player persistence | `DatabaseManager.Save` takes the same player's lock. Autosave uses bounded `Parallel.ForEach`. | Serialization and synchronous database calls can delay commands for that player. Waiting for Mongo is not itself CPU execution. |
| Autosave workers | `MongoAutosaveWorkers=4` in the tracked config; accepted range 1–32. | Four limits concurrent autosaves only. It does not restrict network handlers or the entire server to four cores. Raising it can increase Mongo contention and GC/serialization CPU. |
| Shared managers | Alliance membership and mutation use a global alliance lock; replay, spectator and other shared state have their own locks. | Unrelated players can wait on shared operations. Extra cores cannot execute the same protected section simultaneously. |
| Garbage collection | Production is x64 .NET Framework 4.8. `app.config` does not explicitly enable server GC. | A standalone Windows deployment normally defaults to workstation GC. Check the running process; runtime/hosting overrides can differ. Server GC is a measured tuning choice, not a way to parallelize game logic. |

More threads do not establish efficient core usage. Threads may be blocked on a
lock, network I/O or MongoDB. CPU profiling identifies executing stacks;
contention and I/O traces identify waits. Do not parallelize messages for the same
player or change ThreadPool limits to the CPU count as a general fix.

Microsoft documents the [workstation/server GC behavior](https://learn.microsoft.com/en-us/dotnet/standard/garbage-collection/workstation-server-gc)
and [profiling CPU, allocation and blocking costs](https://learn.microsoft.com/en-us/dotnet/framework/performance/writing-large-responsive-apps).

## Other CPU and scaling risks to profile

These are source-level candidates. They have not been proven to dominate the
reported incident, and their behavior was not changed by this branch.

| Candidate and evidence | Why it matters | Follow-up if the profile confirms it |
| --- | --- | --- |
| `ZlibStream.CompressString/CompressBuffer` hard-code level 9 (`BestCompression`); packet writers call them for homes and other JSON. | Repeated full-home compression costs CPU on login/scout/home refresh. | Compare level 6 and level 1 on captured representative payloads and clients; measure bytes, CPU and latency before changing defaults. Cache only immutable results or versioned state, before session encryption. |
| `OwnHomeDataMessage` stringifies the full home with default indented JSON before compression. `VisitedHomeDataMessage` creates a regex to strip whitespace from JSON text. `ClientAvatar.Encode` reads `test_values` through `GameStateStore` and parses it for each encode. | Repeated JSON trees, strings and byte arrays increase allocation, CPU and GC. Mongo-backed reads add latency too. | Cache immutable templates with explicit invalidation, clone before mutation, emit compact JSON through the serializer and avoid regex edits of JSON strings. Validate wire output and names containing spaces. |
| `RankingListManager.LoadSnapshots` reads/parses every avatar and calls `AllianceManager.FindByMember` for each, before returning the top 100. `FindByMember` scans alliances and their members under a global lock. | Limiting the response to 100 does not limit the initial scan. Work grows with player count and alliance membership; repeated ranking requests repeat it. | Maintain an indexed ranking projection, query the top entries, cache snapshots with a defined freshness window, and maintain a player-to-alliance index on authoritative membership changes. |
| `Device.Process` logs every packet, and `ExecuteCommandsMessage` logs commands. `LogLevel=1` is tracked. `Logger` serializes writes through one semaphore, uses `async void`, opens a file per ordinary log line and writes colored console output. | Formatting, allocations and console work consume CPU. File I/O and queued log continuations can also create backlog and memory pressure. | Use a bounded buffered logger with one writer, sampled packet diagnostics and explicit severity levels while retaining errors. Level 2 still writes files; level 0 also suppresses error-file logging. |
| `ExecuteCommandsMessage.Process` calls `Level.Tick`, and `GameObjectManager.Tick` walks components and objects. | Work scales with active turns and base complexity, not just connected users. | Measure turn cost by message type and object count; schedule due timers and avoid unchanged-object work without breaking gameplay timing. |
| Serialization/save work inside the player lock; whole shared JSON documents and global manager locks. | Large saves add allocation and CPU; shared locks and synchronous persistence limit parallel throughput. | Capture consistent immutable snapshots, serialize outside critical sections where safe, keep ordered/versioned writes and prevent stale snapshots overwriting newer state. Partition shared state by entity. |
| Packet accumulation/copies and managed crypto; a decrypt miss can add up to 32 nearby-nonce probes after the original attempt. | Large packets, bursts or repeated invalid sessions can multiply byte allocation and cryptographic work. | Measure packet sizes and failures, retain disconnect limits, reduce copies only with explicit buffer ownership and cap work per connection. Preserve authentication, encryption and nonce ordering. |
| `MemoryThread.Clean` snapshots all in-memory players every six seconds and checks socket liveness; raw checks use `Socket.Poll(1000, ...)`. | An O(N) scan creates allocation and can spend time waiting for sockets at scale. Waiting time is distinct from CPU. | Prefer transport close notifications and bounded/partitioned liveness checks. The forced full GC previously found here is already removed on `main`. |
| Tracked `spectateMock=true`. | Synthetic spectator activity can add work when relevant sessions are active. | Verify the deployed config and disable mock traffic in real capacity measurements. |
| `NewBaseGenerator.rand` and `VProvider` are static mutable state replaced by each constructor. | Concurrent generators can interfere with each other's seeded results. Adding parallel generation without fixing ownership is unsafe. | Make generator state instance-owned with concurrency/determinism tests before introducing generation workers. |

A local compression comparison used the actual zlib implementation, a synthetic
64,813-byte indented home-shaped JSON payload and 30 compressions per level:

| Level | Output bytes | Total process CPU, baseline run | Total process CPU, final run |
| --- | ---: | ---: | ---: |
| 1 | 7,030 | 70 ms | 110 ms |
| 6 | 3,563 | 100 ms | 110 ms |
| 9 (current default) | 3,528 | 220 ms | 230 ms |

In this fixture level 9 saved only 35 bytes versus level 6, at substantially more
CPU. This supports investigating compression; it does not establish the best
production setting. All three outputs decompressed to the original bytes. No
compression level or protocol default was changed.

## Measure the running server

This branch adds `/cpu` to the interactive server console. Run it once, wait
about 5–10 seconds during the workload, and run it again. The first report has
`null` interval CPU values; later reports cover the interval since the previous
sample. It creates no background sampler and does not force a collection or
change affinity, ThreadPool settings or GC mode.

```text
/cpu
# wait 5–10 seconds with representative activity
/cpu
```

`cpu_cores_used` is delta process CPU seconds divided by elapsed wall seconds.
For example, 1.0 means roughly one logical CPU's worth of execution over the
interval; 5.5 means roughly 5.5. It does not say which specific cores executed.
`cpu_percent_of_runtime_capacity` normalizes this by
`runtime_logical_processors`. With six logical CPUs, one busy core is about
16.7% normalized, and six are about 100%. The inspected development environment
reported six logical CPUs; production may differ. OS tools use different
normalizations, so compare their definitions before comparing percentages.

The report includes process threads, runtime-visible processor count, Windows
affinity mask, actual GC mode, managed memory, collection counters and ThreadPool
availability. `worker_slots_in_use` includes workers waiting on I/O/locks and is
not the number of CPU cores in use. Collection counts are cumulative and do not
measure the percentage of time in GC. On .NET Framework, the processor count does
not prove the CPU entitlement of a VM/container or account for host contention;
check affinity, quotas and CPU limits separately. Other processes, including
MongoDB, are not included in HBS's process CPU counter.

See Microsoft's [process CPU-time definition](https://learn.microsoft.com/en-us/dotnet/api/system.diagnostics.process.totalprocessortime)
and [Windows performance-counter normalization](https://learn.microsoft.com/en-us/windows/win32/perfctrs/collecting-performance-data).

For the actual incident:

1. Identify whether HBS, `mongod` or another process consumes CPU. Record runtime,
   CPU limits, cores used, active users, messages/second and operation mix.
2. On Windows .NET Framework, capture a short PerfView/ETW or Visual Studio CPU
   trace during the spike. Inspect sampled stacks, allocations, GC pauses and
   contention. `/cpu` is a capacity sample, not a substitute for those stacks.
3. For a Linux deployment, first identify whether it runs Mono or modern .NET;
   use a compatible managed profiler. OS tools such as `pidstat -t -p PID 1` or
   `top -H -p PID` can show busy threads but do not identify managed hot methods.
4. Compare idle, sustained turn traffic, login/scout bursts, rankings and
   autosave. Record throughput and p95/p99 latency alongside CPU, GC, queue sizes
   and Mongo latency. One busy core with spare capacity suggests serial work or
   a loop; all cores busy suggests aggregate work or GC. Confirm either with
   stacks rather than assigning a cause from utilization alone.
5. Load-test fixes at a controlled rate on production-equivalent hardware and
   runtime. Distinguish 100,000 connected users from 100,000 actively issuing
   turns. These checks do not certify either capacity. Multi-process scaling
   also requires player/session ownership and distributed coordination; current
   in-process locks do not coordinate multiple server processes.

## Validation

- Production `HBS.csproj` Release build, target `net48`: passed with zero errors
  and 13 existing warnings.
- `tests/CpuHotPaths.Tests`: 16 assertions passed, using actual production methods
  under a .NET 8 test host and synthetic fixtures; no live server or MongoDB.
- `tests/ConnectionTls.Tests`: 93 transport, TLS lifecycle, crypto and compression
  assertions passed under its .NET 8 test host.
- `git diff --check`: passed.

The new test harness and run instructions are in
[`tests/CpuHotPaths.Tests`](../tests/CpuHotPaths.Tests/README.md). No production
capacity benchmark or live incident profile was available. Changes remain on the
new branch for review; this task does not deploy them.
