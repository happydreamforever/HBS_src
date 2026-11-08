# Native distributed HBS

`HBS.Native` runs the existing HBS v30.125 packet handlers and gameplay classes
across a native gateway, player workers and an authoritative shared-state role.
It uses the original CSV/game files and MongoDB `Users`, `Players`, `Clans`,
`GameState`, chunks and activity records. It does not use the separate
`HBS.Distributed` demonstration command/gameplay schema.

The companion Android changes are on
[`boom-sm-client-java:feat/native-distributed-player-handling`](https://github.com/happydreamforever/boom-sm-client-java/tree/feat/native-distributed-player-handling).
See its [native gateway guide](https://github.com/happydreamforever/boom-sm-client-java/blob/feat/native-distributed-player-handling/docs/NATIVE_DISTRIBUTED_GATEWAY.md)
for build settings, local socket authentication and APK verification.

```text
Android launcher --HTTPS--> auth role /api/login or /api/register
       |
       +-- native libg stream --> app-local bridge --> TLS gateway
                                                      |
                                                Redis Streams
                                                      |
                                       player partition / worker
                                                      |
                             original native packet + command handlers
                                   |                    |
                            original Players      shared manager RPC
                                   |                    |
                                 MongoDB <------ shared-state role
                                                      |
                                      durable recipient-owner effects
```

Native game cryptography and its nonce state remain on the **player worker**.
The gateway owns TCP/TLS, authentication binding, frame boundaries and ordered
socket delivery. It forwards complete opaque native frames over the broker; it
never substitutes JSON gameplay commands for the original game protocol.

## Roles and ownership

| Role | Responsibility |
|---|---|
| `gateway` | Public TLS listener, verified player/token binding, native frame admission and ordered replies/pushes. |
| `auth` | The original web authentication API and provisioning of the original account/player schema. |
| `worker` | Multiple players per process; ordered processing per player and bounded concurrency across players. Runs original gameplay and packet classes. |
| `shared` | Authoritative original alliance/co-op, PvP, combat/war, outpost, NPC generation-counter, private chat and live-spectator managers. |
| `migrate` | Offline runtime-marker transition; does not replace existing game saves with another schema. |

Players map to fixed virtual Redis partitions by stable player ID hashing.
`--partitions` controls which partitions a worker serves; each worker can own
several partitions and each partition can contain many players. Consumers of the
same partition act as standbys. MongoDB player ownership uses a process incarnation,
monotonic epoch and server-time lease. Writes from an expired/superseded owner
cannot commit. Each worker's active native sessions keep separate crypto and
battle state; idle players do not get dedicated busy threads.

The shared role deliberately serializes original manager transactions because
several legacy managers cache and rewrite global JSON aggregates, and their
objects call into one another. This is a shared-operation coordination boundary;
ordinary personal player frames execute concurrently. Shared-role replicas are
standbys, not independent writers. Automatic per-alliance partitioning and
load-driven partition reassignment are not implemented. Measure shared-operation
queue age and player/database latency before increasing traffic: no user-count or
throughput capacity guarantee is established by this change.

## Build

From the server repository:

```sh
dotnet publish services/HBS.Native/HBS.Native.csproj -c Release -o /srv/hbs-native
```

The project compiles the actual `UCS*` production sources with `HBS_NATIVE` and
copies `Config/` and `Gamefiles/` into the output. Start roles with that deployment
directory as their working directory: `ConfigurationManager` initially reads
`Config/server.properties` before CLI overrides are applied. The existing
`HBS.csproj` remains the legacy executable; do not start it against a native-owned
database. Deploy matching reviewed client/server content packs.

MongoDB must be a replica set or mongos supporting transactions. A standalone
Mongo process is not sufficient. Configure MongoDB and Redis authentication/TLS,
network access and backups for the deployment. Redis is a private messaging
service, separate from evictable caches; use a non-evicting policy and persistence/
replication appropriate to the recovery plan. Native requests, replies, snapshots
and intent contents are AES-GCM sealed with operation/session context before
entering Redis or native session metadata. This does not replace broker access
controls or database security.

## Offline migration of an existing HBS database

This is an operational procedure, not an action automatically performed by build
or tests:

1. Stop all legacy HBS writers, web provisioning processes and import/admin jobs.
   Drain client connections and confirm no old process can resume writing.
2. Back up the original database and deployment configuration. Verify the target
   replica-set topology and the exact database name before any marker change.
3. Set the native deployment configuration below and explicitly run:

   ```sh
   cd /srv/hbs-native
   dotnet HBS.Native.dll --role migrate
   ```

4. Start native roles and verify auth, native login, gameplay state and shared
   operations before directing normal clients to the public gateway.

Migration changes `distributed_metadata` record `_id=runtime` from
`HBS.Legacy.v1` (or an unclaimed database) to `HBS.Native.v1`. The original
account, avatar, home, alliance and gameplay records remain in place. Native
ownership/session metadata is added as players use the new runtime. An unrelated
runtime marker, including `HBS.Distributed.v1`, is rejected.

Do not run `migrate` against an active user database. There is no automatic safe
reverse migration. Re-enabling a legacy writer while native actors, leases,
pending intents or outboxes are active can violate ownership and accepted-action
recovery. A rollback must stop the new writers and use an explicitly reviewed
restore/reconciliation plan; changing the marker alone is not a rollback plan.

## Configuration and startup

All native roles need the same database, namespace, partition count and secret:

```sh
export HBS_NATIVE_MONGO_URI='mongodb://mongo:27017/?replicaSet=hbs'
export HBS_NATIVE_DATABASE='ubsdb'
export HBS_NATIVE_REDIS='redis:6379,abortConnect=true'
export HBS_NATIVE_NAMESPACE='hbs-native-production'
export HBS_NATIVE_PARTITION_COUNT='16'
export HBS_NATIVE_SECRET='<at-least-32-bytes-of-random-secret>'
```

Keep the secret consistent across roles and restarts. Existing encrypted
snapshots, intents and receipts need it for recovery. Directly changing it makes
those records unreadable; secret rotation needs an explicit drain/re-encryption
procedure rather than an uncoordinated environment change.

Start the shared role, player workers and auth role under a supervisor with
restart/backoff. For example, two player workers covering disjoint partitions:

```sh
dotnet HBS.Native.dll --role shared
dotnet HBS.Native.dll --role worker --partitions 0,2,4,6,8,10,12,14
dotnet HBS.Native.dll --role worker --partitions 1,3,5,7,9,11,13,15
dotnet HBS.Native.dll --role auth
```

`--partitions all` is the default. Partition count is a Redis namespace manifest;
changing it in place is rejected. Plan namespace/partition migrations explicitly.
Each process gets a fresh worker incarnation. Native startup disables synthetic
co-op spectator mocks and legacy background autosave; frame commits own native
player persistence.

The auth role uses the original `APIHost`/`APIPort` configuration, normally port
8088. `HBS_NATIVE_AUTH_PORT` overrides the port. Bind its HTTP listener to an
appropriate private interface and publish it through an HTTPS reverse proxy.
Production clients require HTTPS authentication; do not publish password-bearing
HTTP endpoints directly or rely on source-IP pairing. The response contains the
existing `playerId` and `passToken` used by the companion launcher.

Gateway configuration:

```sh
export HBS_NATIVE_LISTEN='0.0.0.0'
export HBS_NATIVE_PORT='9443'
export HBS_NATIVE_CERTIFICATE='/run/secrets/game-gateway.pfx'
export HBS_NATIVE_CERTIFICATE_PASSWORD='<certificate-password>'
dotnet HBS.Native.dll --role gateway
```

A TCP load balancer can front multiple gateways. Certificates must be trusted by
the Android client and valid for the configured hostname. Plaintext requires
`HBS_NATIVE_PLAINTEXT_LOOPBACK=true` and a loopback listener; it is a local-test
option, not a public fallback after TLS failures.

Other native settings include `HBS_NATIVE_MAX_CONNECTIONS` (default 10,000) and
`HBS_NATIVE_MAX_FRAME` (default 1 MiB, maximum 4 MiB). These are admission bounds,
not measured capacity figures. CLI `--key value` settings override corresponding
`HBS_NATIVE_KEY` environment values. Mongo options also fall back to
`Config/server.properties`.

## Public connection contract

The companion client's app-local socket proof is local IPC authentication. The
Java bridge consumes that proof; it is **not** forwarded to the public gateway.
Refer to the companion client guide for its native socket guard details.

After completing public TLS, a new connection sends:

```text
4 bytes: ASCII HBSN
4 bytes: big-endian UTF-8 JSON byte count, at most 4096
N bytes: authentication JSON
then:   unchanged native v30 packet stream
```

```json
{"version":1,"playerId":123456,"passToken":"<HTTP-issued-token>","connectionId":"11111111-2222-4333-8444-555555555555"}
```

The server validates version, a positive 64-bit player ID, token (maximum 256
characters) and GUID connection ID against authoritative authentication data.
There is no extra acknowledgment byte before the original `10100` handshake.
The validated identity binds the worker session independently of IP address and
of stale credentials cached by libg. Native `10101`, authentication responses,
`OwnHomeData`, `14102`, keepalive and gameplay packets keep their original codecs.
A new connection starts a fresh native handshake; encrypted bytes are not replayed
across connection IDs.

## Commit, effects and recovery

Before executing a native frame, the worker durably records an intent bound to
that exact request and operation ID. Inside the player's fenced Mongo transaction
it runs original handlers, saves player/session/crypto state, records its receipt
and queues recipient-owner effects. Native output becomes deliverable only after
commit. Receipt replay returns the recorded response instead of advancing crypto
or applying the same frame twice.

Shared RPC is a separate process and transaction. The system does **not** claim
one Mongo transaction spans the player worker and shared role. Instead, shared
RPC receipts bind deterministic call IDs to the durable parent intent. If a
shared mutation committed before the parent frame failed, recovery resumes the
original accepted frame, obtains the recorded shared result and completes the
player side. A pending intent blocks a fresh replacement open for that player;
it is not silently discarded to make login succeed. Unrecoverable handler/data
bugs require repair and forward recovery. Deleting the intent can abandon already
committed shared effects and is not a safe reset procedure.

`NativeOutbox` carries committed cross-player effects and native pushes. Recipient
workers apply effects in their own ordered transactions; no worker mutates another
worker's cached avatar or consumes its encryption nonce. Outbox sequence and
coordinator ownership preserve publication ordering. Output sequence numbers let
the gateway merge ordinary replies with asynchronous pushes without duplication
or nonce reordering. A bounded output gap or write timeout closes the connection
rather than guessing which encrypted packet can be skipped.

Recovery loops requeue old incomplete intents, detect expired gateway presence
and enqueue ordered closes for orphaned sessions. A worker replacement can reload
the committed crypto snapshot and continue an existing live gateway connection.
A gateway failure requires client reconnect. Mongo ownership leases currently
last 30 seconds, gateway presence lasts 15 seconds, and recovery sweeps add delay;
these are implementation intervals, not a guaranteed recovery-time SLA.

Private alliance chat uses the MongoDB `GameState` key
`Config/native_alliance_stream/<allianceId>.json` and the shared role's current
roster and authenticated origin. This is a logical state key, not a local file.
The old global chat history is left archived;
it lacks reliable alliance attribution and is not guessed into private histories.
Co-op replay packets and live spectator streams use the original native formats.
Subscription generations survive session snapshots and reject late packets after
leave/account replacement. Original combat/result validation behavior is retained;
no fixture combat engine or alternate balance catalog replaces HBS gameplay.

Completed ordinary request receipts and intents have a 24-hour TTL; closed
sessions have a seven-day TTL. Incomplete intents do not expire. Shared-call and
internal-effect receipts and retained outboxes have no automatic archival policy;
their retention preserves deduplication during recovery and replay. Define
backups, recovery drills and operational monitoring before a large deployment.
Automatic reconstruction after Redis data loss is not implemented. Pause ingress
and reconcile retained outbox publication records with the restored broker before
resuming traffic; a published outbox flag records broker acceptance, not recipient
completion. Replay must preserve operation IDs and publication sequence.
Load-test login bursts, shared-operation contention, broker
backpressure, database latency and worker/gateway failure with representative home
sizes and gameplay. There is no automatic per-alliance rebalance controller.

## Validation

From the server repository, pure native transport/shared tests:

```sh
dotnet run --project tests/NativeSession.Tests/NativeSession.Tests.csproj
dotnet run --project tests/NativeShared.Tests/NativeShared.Tests.csproj
```

Replica-set persistence and real-process native integration tests require
**disposable loopback** MongoDB and Redis:

```sh
HBS_TEST_MONGO_URI='mongodb://127.0.0.1:27017/?replicaSet=hbs' \
  dotnet run --project tests/NativePersistence.Tests/NativePersistence.Tests.csproj

HBS_TEST_MONGO_URI='mongodb://127.0.0.1:27017/?replicaSet=hbs' \
HBS_TEST_REDIS_URI='127.0.0.1:6379,abortConnect=true' \
  dotnet run --project tests/NativeIntegration.Tests/NativeIntegration.Tests.csproj
```

The native integration fixture creates unique `hbs_test_*` databases, launches
owned role processes and exercises original encrypted handshakes/login/home data,
two player workers, alliance create/join and cross-worker chat. It kills a player
worker while keeping the TCP gateway connection alive and checks that native
crypto state resumes on a replacement. These tests do not migrate an existing
user database, certify every client UI on an Android device or establish peak-load
capacity. Run the legacy regression suites separately when changing shared codecs
or gameplay classes.
