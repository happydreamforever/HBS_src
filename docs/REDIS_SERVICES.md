# Redis services

The separate opt-in distributed runtime is documented in [services/README.md](../services/README.md).
This page describes the legacy server ranking extraction and its read-only transport.
The two runtimes use distinct databases and Redis namespaces.

This branch implements the first extraction: a standalone ranking worker and a
bounded Redis Streams read-service transport. MongoDB remains authoritative.
It does **not** enable multiple gameplay writers against one game database.
Player ownership/fencing, gateway separation, alliance ownership, battle
settlement and a transactional event outbox remain required for that topology.

## Run

Build `HBS.csproj` in Release and use the resulting deployment directory as the
working directory for both processes. Each process needs its own deployment
copy of `Config/server.properties`, pointing at the same MongoDB database.
The ranking process runs no game listener, web API, autosave, or console parser.

Configure both copies:

```properties
RedisCommunication=127.0.0.1:6379,abortConnect=true
RedisServiceNamespace=my_game_production
RedisQueueCapacity=1024
RedisRequestTimeoutMs=3000
```

Set `RedisRankingsEnabled=true` in the **game server** configuration. Start the
worker before enabling remote rankings:

```powershell
.\HBS.exe --ranking-worker
```

Start the game server normally in its own directory. Defaults leave remote
rankings disabled. To roll back, disable `RedisRankingsEnabled` and restart the
game server. The local ranking implementation remains available.

Use a distinct namespace for every environment/game database. Configure Redis
authentication/TLS in the StackExchange.Redis connection string. Restrict network
access to trusted service hosts: Redis messages are trusted internal input.
Use a dedicated Redis instance with `maxmemory-policy noeviction`; enable AOF
and replication according to deployment durability requirements. Redis persistence
settings determine which queued reads survive a Redis restart. They do not change
MongoDB game-state durability.

## Behavior

* Requests use `hbs:{namespace}:rankings`; replies have individual correlation IDs
  and expire after 60 seconds. Redis Cluster hash tags keep each namespace's Lua
  operations in one slot.
* Lua atomically enforces queue capacity before adding an entry. Requests have
  deadlines and a 64 KiB payload limit; responses are limited to 1 MiB.
* A renewable 15-second owner lease permits one active reader per service queue.
  Additional ranking workers are standbys. Independent service queues can run
  concurrently. This is not automatic horizontal partitioning of one queue.
* The worker reads entries in stream order and atomically publishes the reply
  and removes the entry only if it still owns the lease. Interrupted work remains
  for the next owner. Expired queued work is removed without execution.
* Read handlers may execute again after failure. They must not mutate state.
  Lease fencing protects reply publication; it does not fence MongoDB mutations.
  Consumer groups are not used: the retained stream head and exclusive reader
  lease provide recovery and ordering without a separate pending-entry list.
* Ranking snapshots refresh on demand every ten seconds. The worker reads fresh
  clan records to build a member index, avoiding the game process's alliance
  cache. Ranking freshness also depends on game-state autosave timing.
* With remote rankings enabled, failures do not trigger a full local database
  scan. The existing ranking message error handling logs the error and emits an
  empty ranking response. Redis connection failures at game startup fail startup.
* The current packet encoder waits synchronously for the bounded RPC. Moving
  packet response construction outside player/send locks is still needed to
  eliminate this wait from the player critical path. A snapshot rebuild can
  exceed a request deadline; its result is disposable and it cannot mutate game
  state. Cancellation is cooperative.
* This extraction avoids repeated scans per ranking request, but retains a full
  player scan per snapshot refresh. An indexed incremental ranking projection is
  a later optimization. It makes no measured throughput claim.

## Validation

The Redis tests require a disposable Redis server; they use unique namespaces
and do not flush databases:

```sh
dotnet run --project tests/RedisTransport.Tests -- 127.0.0.1:6379,abortConnect=true
```

They check FIFO processing, response correlation, queue bounds, payload limits,
timeouts, expired work, stale-owner reply rejection, failover, and a separate OS
worker process. Worker ownership assumes one authoritative Redis primary; an
asynchronous replica promotion can permit duplicate read execution.

The existing persistence suite optionally checks that all six ranking response
types preserve their fields through Redis:

```sh
HBS_TEST_REDIS_URI=127.0.0.1:6379,abortConnect=true \
  python3 tests/MongoPersistence.Tests/run.py --dotnet /path/to/dotnet
```

## Remaining migration

Before gameplay can be partitioned across workers:

1. Define decoded command/response contracts independent of Device/socket state.
2. Route each player to one worker with storage-enforced ownership epochs and
   revision-conditional writes across every player mutation path.
3. Add durable command IDs and transactional deduplication for spending/rewards.
4. Replace shared PvP/replay records with entity-owned state and extract alliance
   and battle coordination without direct access to other workers' live Levels.
5. Add a transactional outbox for committed events and projection consumers.
6. Separate the TCP gateway while retaining session nonce and response ordering.
7. Load-test login bursts, reconnect storms, worker crashes and database outages
   before enabling multiple gameplay writers.
