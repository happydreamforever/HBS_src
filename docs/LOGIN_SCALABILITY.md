# Login / concurrency scalability (branch `perf/login-scalability`)

Found with live load tests (real server + bots speaking the wire protocol, MongoDB 8.2, 32-core box;
tooling and raw results in `issues/12.1/bottlenecks/live`). Scenario: 2,000 existing + 2,000 new players, mixed play.

| | before | after |
|---|---|---|
| logged in | 2,617 / 4,000 | 4,000 / 4,000 (7 min hold, autosave cycles included) |
| last login done | 18 min | 16 s |
| keepalive p50 / p99 | 20 s / timeouts | 0.7 ms / 54 ms |
| kernel listen overflows | 20,571 | 0 |

## Changes
1. **No hard connection cap.** `MaxOnlinePlayers` only pre-sizes the socket-args pool; extra connections allocate
   instead of being silently dropped. Default config raised 200 -> 5000. Listen backlog 200 -> 4096.
2. **PvP placements are one MongoDB document per player** (`PvpTargets`), with a per-player lock, instead of one
   global lock + full-collection scan + whole-blob rewrite per login. Legacy `Saves/pvp_targets.json` entries are
   migrated on first touch. Opponent picking samples a cached player-id catalog (no scan per call).
3. **Player-id catalog** (`GameStateStore`): scanned once, refreshed in the background (covered index scan), updated on
   every player write. `GetPlayerIds()` stays an authoritative fresh scan for admin/API callers.
4. **Lean player reads**: no redundant BSON->JSON->BSON re-parsing (3.5 MB -> 0.8 MB allocated per read);
   opponent profile/name use a projection read plus a 10 s cache instead of decoding a whole player.
5. **Ranking snapshot** is built once (single flight) and refreshed in the background every 20 s; requests no longer
   rescan every avatar. Rankings can lag by up to ~20 s.
6. **Autosave writes only changed players** (fingerprint excluding `hbLastSave`); logout/explicit saves always write.
7. **Logger** is a queued single-writer (persistent file handle); callers never block on console/disk. Lines are shed
   (and counted) if the queue saturates; flushed at shutdown.
8. **Server GC** is on (`HBS.csproj`). Workstation GC is single-threaded and stalled all request threads. Server GC makes a heap per
   core; on big hosts cap it with `COMPlus_GCHeapCount=8` (the runtimeconfig knob does not exist on .NET 3.1; measured ~1.3 GB
   vs ~2.4 GB at 2,000 players on 32 cores). `COMPlus_gcServer=0` restores workstation GC.

## Not changed (measured or judged low value)
`coop_replays.json`, `outpost_ownership.json`, `member_stats.json` are still whole-document synchronous writes: they are
per-event, not per-login, and their callers rely on database failures being reported synchronously (outage test).

## Tests
`tests/MongoPersistence.Tests/LoginScalabilityChecks.cs` (catalog, per-player PvP documents + legacy migration,
projection profile, ranking cache, change-only autosave) in addition to the existing 725 assertions. net8 test suites were not run (no .NET 8 SDK here).
