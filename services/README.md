# HBS service runtimes

Use [HBS.Native](HBS.Native/README.md) for the distributed native v30.125 game.
It runs the original packet handlers, native cryptography, CSV/gameplay classes
and existing MongoDB save schema across TLS gateways, player workers and an
authoritative shared-state role. Each worker handles several players, with
ordered frames per player and concurrency across players. The native guide covers
the companion Android client, offline database migration, deployment, durable
intent recovery and real native integration tests.

The shared role currently serializes the original shared manager aggregates;
automatic per-alliance partitioning and measured production capacity are not
provided. Follow the native guide's operating limits and load-test the deployment.

The legacy executable and its optional read-only `--ranking-worker` also remain
available; see [the legacy ranking transport](../docs/REDIS_SERVICES.md). Do not
run legacy and native gameplay writers against the same active database.

## Separate JSON command prototype

The rest of this page documents **HBS.Distributed**, the earlier opt-in .NET 8
JSON command prototype. It has independent gateway, auth, player, alliance,
battle, ranking, notification, scheduler and job roles. Redis Streams carry
inter-process commands/replies/events; MongoDB is authoritative.

**Compatibility boundary:** HBS.Distributed uses the explicit JSON command
protocol and alternate gameplay schema below. Its fixture catalog and battle
validation integration are separate from the original game engine. Native game
clients use HBS.Native and its companion client bridge instead. The prototype
does not supply a trusted native combat adapter or grant synthetic combat rewards.

The prototype store refuses databases containing legacy `Players`, `Users`, `GameState`
or `Clans` collections. Conversely, legacy startup refuses a database with the
distributed runtime marker. Use a separate database and Redis namespace. There is
no automatic conversion of legacy saves into a different gameplay schema.

## Projects

```text
HBS.Distributed/
  Contracts/       Versioned commands, results and integration events
  Messaging/       Partitioned Redis streams, bounded queues, recovery
  Persistence/     Mongo leases, epochs, revisions, receipts, outboxes
  Domain/          Pure player, alliance, battle and job transitions
  Hosting/         Process roles, TLS gateway, auth, timers, outbox relay
  Projections/     Indexed rankings and private activity inboxes
HBS.Distributed.Tests/
  PersistenceChecks   Real replica-set transactions and stale-owner tests
  RedisChecks         Queue bounds, ordering, recovery and killed process
  DomainChecks        Workflow, authorization and compensation rules
  HostingChecks       Token validation and public trust boundary
  ProcessChecks       TLS gateway and separate service OS processes
```

## Build and run roles

```sh
dotnet publish services/HBS.Distributed -c Release -o /path/to/services
```

Set shared environment configuration on each role:

```sh
export HBS_MONGO_URI='mongodb://mongo:27017/?replicaSet=hbs'
export HBS_DATABASE='hbs_distributed'
export HBS_REDIS='redis:6379,abortConnect=true'
export HBS_NAMESPACE='production_v1'
export HBS_PARTITION_COUNT='16'
export HBS_TOKEN_KEY='<at-least-32-bytes-of-random-secret>' # gateway/auth only
export HBS_DOMAIN_CATALOG='/path/to/reviewed/catalog.json'
```

MongoDB must support transactions: a replica set or mongos is mandatory. For
production, configure authentication, TLS, majority writes, backups and failure
isolation. Redis should be a dedicated non-evicting messaging deployment with
persistence/replication appropriate to recovery requirements, separate from
ordinary evictable caches. Use Redis TLS/ACLs; the broker is a trusted service
boundary, never accessible to game clients. Only gateways accept public commands.
Workers and outbox relays authenticate as trusted service principals; direct
broker access can fabricate internal messages and must be restricted.

Start independent processes (run from any directory):

```sh
dotnet HBS.Distributed.dll --role auth
dotnet HBS.Distributed.dll --role player --partitions 0,2,4,6,8,10,12,14
dotnet HBS.Distributed.dll --role player --partitions 1,3,5,7,9,11,13,15
dotnet HBS.Distributed.dll --role alliance
dotnet HBS.Distributed.dll --role battle
dotnet HBS.Distributed.dll --role jobs
dotnet HBS.Distributed.dll --role scheduler
dotnet HBS.Distributed.dll --role rankings
dotnet HBS.Distributed.dll --role notifications
```

`--partitions all` is the default. Additional consumers of the same partition
stand by behind its Redis lease; explicit disjoint partition assignments spread
work. Mongo entity leases independently reject stale writers. A configured worker
name is always suffixed with a fresh process GUID. The partition count is a
namespace-level manifest; changing it in place is rejected. Move partitions by
stopping/draining their old assignment, waiting for authoritative leases to
expire, then starting the new owner. Automated load-based partition rebalancing
is not included.

Worker roles embed their outbox relay. An additional `--role outbox` process can
relay pending records for all domain services; publication is at-least-once and
receivers deduplicate. Retained outbox records are not automatically deleted.
After a broker loss, pause ingress and republish retained history:

```sh
dotnet HBS.Distributed.dll --role outbox --replay-from 2026-11-08T00:00:00Z --replay-only true
```

This resets publication markers for the retained interval; embedded relays (or a
normal outbox role) republish it. Recover projection consumer groups from retained
history before resuming traffic. Automated outbox archival is not included.

The example `deploy/catalog.example.json` demonstrates the supported command
schema. Its values are fixture balance, **not a translation of existing HBS CSV
balance**. Player and battle roles require an explicitly supplied catalog and
will not silently use test defaults.

For the gateway, also configure:

```sh
export HBS_LISTEN='0.0.0.0'
export HBS_PORT='9440'
export HBS_TLS_CERTIFICATE='/path/to/server.pfx'
export HBS_TLS_PASSWORD='<certificate-password>'
dotnet HBS.Distributed.dll --role gateway
```

A TCP load balancer can front multiple gateways. Each connection owns its TLS
session and sequential response stream. Disconnecting a gateway requires client
reconnect; sessions are not socket-migrated. Tests can explicitly enable
`HBS_ALLOW_PLAINTEXT_LOOPBACK=true` on a loopback listener only. Non-loopback
plaintext startup is rejected.

## Command protocol

Each TLS application frame is four bytes of unsigned big-endian payload length,
then one UTF-8 JSON object. Requests are limited to 64 KiB by default; responses
to 1 MiB. One outstanding request is processed per connection, preserving wire
response order. Public ingress never accepts internal/origin metadata from JSON.

Register/login:

```json
{"operationId":"unique-operation-id","service":"auth","type":"auth.register","payload":{"username":"alice","password":"a-long-password"}}
```

`auth.login` has the same payload. Authentication payloads are AES-GCM encrypted between gateway and auth workers
before entering Redis, so AOF/history does not retain plaintext passwords. The
auth role decrypts them before computing password-safe deduplication receipts.
Successful authentication returns a signed,
expiring bearer token and playerId. Registration provisions the player through an
outbox command; a very early session open can report `player_not_found`. Retry
that rejected open with a new operation ID after provisioning completes.

Open a connection-bound player session:

```json
{"operationId":"unique-open-id","service":"player","type":"session.open","token":"<token>"}
```

Then send player mutations/queries with monotonically increasing sequence numbers,
starting at 1. Cross-domain alliance/battle requests consume that same player
sequence because the player owner authorizes them first.

```json
{"operationId":"unique-upgrade-id","service":"player","type":"player.upgrade","token":"<token>","sequence":1,"payload":{"building":"hq"}}
```

The gateway stamps player identity from the token, ignoring a supplied actor ID.
Public player requests always target the authenticated player. Internal spending,
settlement, provisioning and validation callbacks are not public operations.

Supported public commands:

| Service | Commands |
|---|---|
| auth | `auth.register`, `auth.login` |
| player | `session.open`, `player.get`, `player.upgrade`, `player.finishUpgrade` |
| alliance | `alliance.create`, `alliance.join`, `alliance.leave`, `alliance.chat`, `alliance.setRole`, `alliance.startMission`, `alliance.get` |
| battle | `battle.start`, `battle.get`, `battle.finish` |
| rankings | `rankings.get` (top 100 maximum, optional allianceId) |
| notifications | `inbox.get`, `inbox.ack` |
| player/alliance/battle | `operation.get` (actor-restricted committed result lookup) |

Alliance/battle commands specify `entityId`; the gateway first commits a
`player.authorize` receipt **and the target command in the player's outbox**.
The synchronous target request carries the same operation and trusted identity,
so duplicates cannot apply twice. A gateway crash cannot abandon an already
accepted cross-domain command. The authorization receipt binds the full target
payload, not just its route.

Use the same operation ID, session and sequence when retrying a timeout. A timeout
means the outcome is unknown; it does not cancel an accepted operation. Business
rejections are also durable receipts and consume an ordinary player sequence.
Changing the payload under an existing operation ID returns operation_conflict.
Public operation IDs are internally namespaced by authenticated player, and
receipts are scoped by entity and trusted origin; one player cannot preempt
another player's operation or an internal settlement by choosing the same ID.
After reconnect opens a new session, use `operation.get` with payload
`{"operationId":"original-id"}` to recover a prior result without resubmitting it
under different session metadata. An old session cannot submit fresh commands.

## Consistency and workflows

* Each entity document holds its owner incarnation, monotonic epoch, lease expiry,
  revision and state. Mongo server time governs ownership; every write checks the
  active owner, epoch, unexpired lease and expected revision atomically.
* A transaction commits state, operation receipt and outbox effects together.
  Negative transitions discard partial state and effects. Redis is acknowledged
  only after this transaction commits.
* Commands are ordered per entity, with bounded concurrency across entities.
  Pending entries are reclaimed before new work. A lease-lost consumer cannot
  acknowledge or publish a reply; Mongo fencing still provides mutation safety
  during Redis primary failover.
* Alliance membership uses player-side reservation and correlated confirmation.
  A player cannot join two alliances simultaneously; delayed commit messages
  cannot reverse a completed leave.
* Battle coordination reserves both participants, captures immutable snapshots,
  records replay references and waits for **trusted combat validation**. The
  client cannot choose win/reward amounts. Invalid/expired workflows refund
  reservations; settlements use stable step IDs and participant acknowledgments.
* `battle.validationRequested` is an integration event. A real combat engine must
  consume it and submit `battle.validated` from the trusted combat principal.
  No such native HBS combat adapter is shipped here. Without it, submitted battles
  remain awaiting validation and are eventually expired/refunded.
* The scheduler persists upgrade/battle timers and commits timer effects into its
  outbox. Timer effects include the original upgrade completion identity, so a delayed old
  timer cannot finish or block a later upgrade. Workers validate due times again. A premature scheduler completion
  caused by clock skew is retryable without committing a permanent rejection;
  a supervisor must restart a failed consumer to reclaim pending work.
* Rankings consume versioned player summaries into indexed Mongo collections.
  Replayed older events cannot regress a newer score or membership. Notifications
  are private per-player records with explicit public-field allowlists and TTLs.
* Replay jobs hash and persist bounded recordings. The finite seeded NPC job
  demonstrates isolated CPU work; it is not the original NPC generator engine.

Each consuming service has a separate event group. Required groups for safe
retention: player=[rankings,scheduler,notifications], battle=[scheduler,notifications],
alliance/jobs=[notifications]. The relay trims only behind their acknowledged
watermarks. Missing/slow consumers intentionally retain events and eventually
apply bounded backpressure; they are not silently skipped.

## Operations and validation

Run roles under a supervisor with restart/backoff. A failed partition cancels its
sibling loops and leaves unfinished work unacknowledged. After a worker crash,
Redis ownership recovery and the 30-second Mongo entity lease bound takeover;
requests can time out during recovery. Gameplay success is reported only after
Mongo commits. Mongo failures never fall back to another authority.

Public gateway connection count, frame sizes, request rates, authentication
attempts, queue length, entity concurrency and response sizes are bounded. Metrics
are emitted via `System.Diagnostics.Metrics` meter `HBS.Distributed`: command count,
failure count and execution duration by service/type. A production collector,
readiness endpoint, automated scaling controller and capacity benchmark are still
operational integrations to add. This change makes no throughput/user-count claim.

The integration suite requires **disposable loopback** Redis and a Mongo replica
set. It uses unique hbs_test_* databases and never flushes Redis or drops a supplied
database. It launches and kills only its own service child processes.

```sh
HBS_TEST_MONGO_URI='mongodb://127.0.0.1:27017/?replicaSet=hbs' \
HBS_TEST_REDIS_URI='127.0.0.1:6379,abortConnect=true' \
  dotnet run --project services/HBS.Distributed.Tests
```

Tests cover ownership takeover, in-flight stale writers, transaction rollback,
concurrent retries, operation privacy, command sequences, stream recovery after
an OS process is killed, event fanout, actor/source spoofing, TLS framing, two
player worker processes, automatic upgrades, membership workflows and state
recovery on worker replacement. Legacy regression suites remain separate.
