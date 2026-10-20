# PvP loot from stored and uncollected resources (try_32)

Branch: `fix/pvp-uncollected-loot`, based on main `e2b37d2`.

`issues/try_32/old.md` describes an uncommitted wallet-only PvP helper.
That helper and its map/settlement hooks were absent from this checkout.
This change restores the transfer path and closes the uncollected-production hole.

## Pool and settlement

For each normal resource (gold, wood, stone, iron), available loot is:

```
floor((current wallet + current stock in all producers of this resource) / 5)
```

The existing server-designed 20% policy is retained. This is not an implementation
of the official game's complete Vault/loot calculation. Diamonds are excluded.
Unlike the old notes' NPC-style HQ gates, every normal resource actually owned
by a defender counts: moving stock from a producer to a wallet must not hide it.

The PvP map node encodes `[0, gold, wood, stone, iron]` in its existing five-int
bundle. Destroyed and self-owned tiles show zero. Quotes refresh on each encode;
a previously computed quote is only a nonblocking display fallback while a
holder is busy. Settlement never trusts that fallback or a client-provided amount.

A matching, winning native `GoHome` (14101 / CGT schema 1) recomputes the pool
under both players' locks. The defender loses 20% of wallet stock, with the
remaining portion of the total quote removed from producers. The attacker is
credited under storage caps, before the home refresh. Overflow is discarded,
matching the existing NPC reward policy; the defender still loses the raid amount.

Live defenders are changed in memory and on disk. Offline defenders' pp and home
JSON are updated while preserving unrelated fields. Both `Saves/pp/{id}.json`
and `Saves/level/{id}.json` are authoritative; this path follows the existing
`VictoryPointManager` disk-persistence convention. These writes are not a
multi-file crash-safe database transaction.

Example: a defender with **0 gold in the wallet and 500 uncollected gold**
now offers **100 gold**. A confirmed win leaves **400 gold in the producer**.
Collecting or reloading that saved home cannot restore the stolen 100.

## Producer state

`ResourceProduction` uses the real building CSV's per-level production rate and
capacity. The client stores `res_time` as seconds **until full**: `0` means full,
a missing field starts empty. Offline time comes from the per-building
`res_stamp_ms`, falling back to legacy `hbLastSave`. Future clocks and invalid
remaining times are clamped. Placed resource-production statue bonuses affect
rate and capacity, including the active powder multiplier.

Resource counts and deduction timers use the client's integer hour/minute/second
math, including its rounding. A timer can represent discrete quantities only;
the native deduction can round the remaining stock down. The server mirrors that
behavior rather than reintroducing stolen stock through a more generous timer.
Producer pins (`res_stamp_ms`, `res_pin`, `res_pin_sub`) are saved consistently.
Construction does not expose an active resource-production component in the client.

Home processing advances these timers before changing `hbLastSave`. Collection
command 506 now validates its load-order building id, credits only the amount
that fits, reduces the same timer, and persists both pieces of state. Previously
it merely logged the command. Collection is restricted to the logged-in home
state; it cannot run during a battle.

## Race and duplicate handling

Packet processing already holds the player's owner lock. Settlement never waits
for a defender while holding that packet lock: on contention it defers the return
and acquires the pair in player-id order. Quotes also use a nonblocking holder lock.
This avoids reciprocal-attack deadlocks and serializes collection, spending,
logout and raids. Deferred returns recheck pending state and its battle version, so an old queued
result cannot settle a later battle against the same target. A successful return
consumes that state, so replaying the result cannot award twice.

Existing-account authentication now holds the same owner lock from loading the
saves through registering the live level. A concurrent login therefore cannot
install a pre-raid snapshot after the raid has persisted reduced stock.

The obsolete 14116 compatibility packet cannot award PvP materials from its
client-supplied amounts. Client 30.125 uses the validated 14101 path. NPC
compatibility and Hammerman handling remain in their existing handlers.

Losses, scouting/bool-only returns, self attacks, NPC/coop battles and Hammerman
never use the PvP transfer. Bonus stones, parts, Intel and VP logic are unchanged.

## Verification and reproduction

Build production first, then run from the server repository:

```sh
dotnet build HBS.csproj -c Release
dotnet run --project tests/PvpLoot.Tests -c Release
```

The suite loads the production assembly and actual CSVs; all mutable save/config
fixtures live in a temporary directory. It covers native result decoding and
settlement, exact map-bundle framing, zero-wallet production loot, mixed pools,
live/offline saves, collection after a raid, stale quotes, offline clocks, storage
caps, duplicate returns, non-PvP exclusions and concurrent raid/collection/return
ordering.

`native-production-vectors.json` contains 558 independent reference cases exported
by executing `LogicResourceProductionComponent::getResourceCount` (0x30abd3) and
`decreaseResources` (0x30ada5) in the supplied ARM client. Only clock/timer adapters
and the signed-division import are hooked. Client SHA256:
`b21969f949d8f5318bc318186dc670ed1b999897be18b5a4f1fae8607995440e`.

The exporter is in the workspace's existing reverse-engineering tools:

```sh
../scripts/native_pvp_production_probe.py \
  --output tests/PvpLoot.Tests/native-production-vectors.json
```

It requires the Python dependencies in `../scripts/requirements-libg.txt` and the
client binary at that toolkit's default path. It does not simulate rendering,
network transport or a complete battle.

Regression suites: ChanceToGet, HammermanLive, HammermanPacket, LayoutCommands,
and CoopSpectate. Actual device PvP validation remains a manual follow-up; no
running account saves are modified by these tests.

Verified on 2026-10-20 against a clean export of the staged branch: production
build passed with 0 errors; PvP 1,175, ChanceToGet 34, HammermanLive 405,
HammermanPacket 28, LayoutCommands 122, CoopSpectate 105 checks passed
(**1,869 checks total**). Unrelated local source/config edits were excluded from
that export and left in the original working tree.
