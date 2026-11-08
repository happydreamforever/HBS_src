# Redis services

The distributed native v30.125 runtime is documented in the
[HBS.Native guide](../services/HBS.Native/README.md). It preserves the original
game protocol, gameplay classes and MongoDB save schema, with fenced player
workers, a TLS gateway, durable intents and recipient-owner effects over Redis.
Follow that guide for the companion Android client and offline migration.

This page documents only the legacy server's earlier standalone ranking worker
and bounded Redis Streams read-service transport. That extraction does not enable
multiple legacy gameplay writers against one game database. MongoDB remains
authoritative. The separate JSON command prototype is described in
[services/README.md](../services/README.md); it uses a different gameplay schema
and must use a separate database and Redis namespace.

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

## Native gameplay migration

The [native runtime](../services/HBS.Native/README.md) implements player ownership
and epochs, native session/crypto checkpoints, durable operation receipts and
intents, a transactional outbox, shared-manager RPC and ordered gateway replies
and pushes. Its integration fixture runs original encrypted login/home packets
through two player workers, cross-worker alliance operations and chat, and a live
TCP worker-failover recovery. The original combat/result behavior is preserved.

Shared operations currently pass through one authoritative shared-manager role
because several original managers persist global aggregates. Personal player
frames run concurrently; automatic per-alliance partitioning is still future
work. Shared RPC and player commits use a recoverable intent workflow across
separate transactions, not one transaction spanning processes.

Keep the legacy writer stopped after the explicit native marker migration.
Load-test login bursts, reconnect storms, shared-role contention, database outages
and worker/gateway failures before directing production traffic to the native
runtime. Neither this legacy ranking extraction nor the native integration tests
establishes a throughput or player-count guarantee.
