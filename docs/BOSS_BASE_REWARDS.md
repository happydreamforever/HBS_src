# Boss-base victory resources

Branch: `fix/boss-base-rewards`, from main `e2b37d2`. This branch is independent
of `fix/pvp-uncollected-loot`.

## Client evidence

Client: supplied ARM libg.so 30.125, SHA256
`b21969f949d8f5318bc318186dc670ed1b999897be18b5a4f1fae8607995440e`.

* `LogicGameMode::takeLootSnapShot` (0x2f68b9) reads a fixed boss's resource
  bundle from its `npcs.csv` row. The ordinary server NPC heuristic
  (`400/250/120/60 * level`) does not describe these rewards.
* For a type-3 event node with subtype <= -3, the Dr. T path uses
  `LogicEventManager::getDrTerrorLootMultiplier` (0x2d8063),
  `LogicEventData::getDrTerrorLootMultiplier` (0x2c7b59), and the dummy NPC's
  `DefenseValue` as a divisor. For encoded progress `p`:

  ```text
  n = p + 1
  multiplier = R0 + n * (R1 + n * R2)
  base[resource] = dummyNpc.Loot[resource] * multiplier / max(1, dummyNpc.DefenseValue)
  ```

  Each division truncates as an integer. Coefficients are read from `events.csv`.
  The `R` coefficients determine loot; the separate `C` coefficients determine
  generated defenses. Using the displayed stage as a different zero-based value
  would shift the reward, so calculation uses the actual encoded node progress.
* `LogicGameMode::setLootForAttacker` (0x2f7165) adds the Resource Reward statue
  percentage separately to each material: `base + base * boost / 100`. This is
  artifact effect 9; active powder doubles the statue's percentage. The wire
  carries the unboosted bundle and the encoded avatar carries the boost.
* The patched GoHome encoder (0x31edec -> 0x3234ec) writes the captured 24-word
  CGT result. Capture at 0x31dd6c includes native win, tile and bonus inventory
  for NPC attacks, including fixed bosses. The server uses this existing result.

Native execution in the workspace's `scripts/native_boss_rewards_probe.py`
verified **34 loot snapshots and 170 boosted bundles**. CSV and object bindings,
clock/battle-log adapters and string setup are adapted; the actual ARM reward
instructions execute. All 23 relevant boss NPC rows and 13 event rows were also compared against
the mounted client CSV assets, with no reward/data differences. The fixtures are committed in
`tests/BossRewards.Tests/native-boss-rewards.json`. This is an arithmetic/protocol
check, not a complete Android battle or graphics simulation.

## Fixed bosses and active events

`BossBaseRewards.ForTile` discovers every `unique_npc_*` node through the actual
region table. Fixed bosses resolve the NPC row belonging to that node's level
file. Their exact CSV bundles are displayed on the map and used for victory.
For example, the fixed Hammerman island at tile 12288 (`boss3.json`) offers
48,750 gold, 33,000 wood, 7,920 stone and 900 iron before statue bonuses.

This main branch activates a generated tropical Dr. T event for test player
100026 (kkk). Its stage is encoded as `-(stage+3)`. At encoded stage 1 its
base reward is **45,000 gold / 30,000 wood / 20,000 stone / 10,000 iron**.
A +43% Resource Reward statue under powder (+86% effective) makes that
**83,700 / 55,800 / 37,200 / 18,600**.

Other accounts and the currently inactive volcano island keep their fixed
boss format and corresponding fixed CSV rewards. Event calculations for both
Dr. T coefficient sets, plus the mercenary coefficient set, are covered by the
native fixtures; this change retains the existing event activation policy.

The current Gearheart island is type 8. Native
`LogicPlayerMap::isGearheartActive` (0x2f3523) requires a type-3 node bound to a
Gearheart-event NPC before enabling weekly persistent-event mode. The current
island therefore uses fixed `boss7.json` rewards (135,000 / 107,250 / 99,000 /
90,750), rather than the weekly destroyed-building thresholds in
`persistent_event_rewards.csv`. Periodic Gearheart threshold/progress settlement
requires that separate event mode and is outside this fixed-boss reward change.

Previously, NpcDataMessage unconditionally substituted event/dummy NPC IDs on
four boss tiles even when their map nodes were fixed bosses. It now sends the
same NPC row and level that its map/reward definition names. This also removes
the blanket exclusion that prevented fixed Gearheart victories from confirming.

## Settlement

At battle load, the server captures the boss tile, encoded stage and boosted
material bundle in `Device.PendingBossBattle`. The snapshot uses the same row
as the outgoing 24133. A map quote cannot change the amount midway through a
battle; later statue/stage changes do not change an already-loaded reward.
Custom/editor, coop and player-base loads cannot arm a boss reward.

A matching winning 14101 credits the captured four materials before the normal
home refresh. Storage caps apply, including zero capacity for an unavailable
resource; an already-over-cap wallet is preserved. The avatar is saved to disk.
A generated Dr. T win advances and persists its stage through this real client
return path, using the existing 1..7 test cycle. Fixed boss wins do not advance
the Dr. T event. The ordinary NPC bundle/generation logic stays separate.

Clearing pending battle state clears the snapshot. A duplicate or wrong-tile
report, a loss, scouting, bool-only Return or an invalidated session cannot
claim materials or advance the event. The obsolete 14116 compatibility handler
cannot consume a boss snapshot or grant client-provided resources without an
active pending battle. Existing native stone/part/Intel reporting is retained.
Battle-entry cost policy and fixed-island respawn policy retain their existing
server behavior.

## Build and tests

Run from this server checkout:

```sh
dotnet build HBS.csproj -c Release
dotnet run --project tests/BossRewards.Tests -c Release
```

The suite uses the production server assembly, real CSVs, real map/NPC packet
encoders, native result decoding and real avatar saves. It covers every fixed
boss tile, all seven active Dr. T stages, native arithmetic/bonus reference
cases, NPC-row consistency, persistence, caps, defeat/scouting, duplicate and
mismatched returns, stale snapshots and mode exclusions. All mutable fixtures
are placed in a temporary directory.

To regenerate the native fixture from the workspace (Python dependencies are in
`scripts/requirements-libg.txt`):

```sh
python scripts/native_boss_rewards_probe.py --repo HBS_boss_rewards \
  --output scripts/analysis/native-boss-rewards.json
```

The existing ChanceToGet, HammermanLive, HammermanPacket, LayoutCommands and
CoopSpectate regression suites are also run. Actual device validation remains
pending; no running player's saves were changed during these checks.

Verified on 2026-10-20: production build passed with 0 errors; BossRewards
**356** checks, ChanceToGet **34**, HammermanLive **405**, HammermanPacket
**28**, LayoutCommands **122**, CoopSpectate **105** — **1,050 checks passed**.
