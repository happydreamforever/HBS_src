# Construction resource and diamond settlement

Branch: `feat/resource-cost-logging`. Client: supplied ARM `libg.so` 30.125,
SHA256 `b21969f949d8f5318bc318186dc670ed1b999897be18b5a4f1fae8607995440e`.

## Why the Cannon balances diverged

The old handlers treated the last command integer as remaining build seconds.
It is the command's **execution subtick**, at 60 subticks per second. They also
read an upgrade's price and duration from the current CSV row instead of the
target row. Finally, the speedup handler only logged a price; it did not settle
diamonds or complete construction.

`IsInstant = true` on command 502 has a specific native meaning: buy the **entire
target-level resource bundle with diamonds**, add the full construction price,
and finish immediately. Stored materials are untouched, regardless of whether
the wallet could afford the materials normally. It is different from starting
an upgrade with resources and later speeding it up with command 504.

The reported sequence now settles as follows:

| Action | Target CSV material bundle | Resource diamonds | Time diamonds | Total diamond debit |
| --- | --- | ---: | ---: | ---: |
| Place Cannon normally | 11,600 wood + 2,030 stone | 0; spends materials | 0 | 0 |
| Finish that construction, 504 | Already paid | 0 | 42 | **42** |
| Instant upgrade to displayed level 2 | 13,200 wood + 2,320 stone | 46 | 46 | **92** |
| Instant upgrade to displayed level 3 | 19,600 wood + 3,900 stone | 63 | 53 | **116** |
| Instant upgrade to displayed level 4 | 32,000 wood + 7,100 stone | 92 | 64 | **156** |

These four diamond debits total **406**. The 502 instant upgrades do not deduct
the material bundles from the stored wood/stone balances a second time.

## Commands and wallet behavior

| Command | Settlement |
| --- | --- |
| 500, normal placement | Spend row 0 resources; start row 0 construction duration. |
| 500, instant placement | Buy full row 0 bundle with diamonds and pay full construction time. |
| 502, normal upgrade | Spend row `current + 1` resources; start that row's timer. |
| 502, instant upgrade | Buy full row `current + 1` bundle with diamonds and pay full construction time. |
| 504, finish an existing construction | Pay only its remaining fraction of the full construction diamond price. |
| 594, resource-shortage wrapper | Buy only missing resources, then execute the embedded 500 or 502. |

594 now decodes the optional embedded command and its own trailing subtick,
rather than assuming a fixed 502 payload. Both the embedded and outer commands
have timestamps. An empty wrapper and unsupported embedded command cannot grant
materials. Known unsupported inner commands are still decoded completely to
preserve command-stream alignment; nesting has the existing depth limit.

Produced statues and prototypes retain their separate production-payment paths;
placing an already-produced object does not charge its production cost again.

## Price calculations

### Construction speedup

The native base time curve is:

```text
minutes = floor(totalSeconds / 60)
s = floor(sqrt(50 * minutes))
base = max(1, floor(floor(sqrt(s * s * s)) / 16))
fullPrice = floor(base * DIAMOND_COST_MULTIPLIER_UPGRADE_BUILDINGS / 100)
price = ceil(fullPrice * remainingSeconds / totalSeconds)
```

The shipped multiplier is 100. A completed or zero-duration timer costs zero.
Use the full duration to select the curve, then scale the price by the remaining
fraction. Calling the base curve with only the remaining duration gives a
different answer. For a 7,200-second Cannon construction with 3,600 seconds
left, the correct price is `ceil(42 * 3600 / 7200) = 21` diamonds.

The session records `endSubtick = startSubtick + durationSeconds * 60` and computes
`remainingSeconds = ceil(max(0, endSubtick - commandSubtick) / 60)`. A full home
message 24101 rebuilds these clocks from the outgoing saved countdowns because
the client restarts its level subtick clock. Saved countdowns and wallet values
are persisted after accepted operations. Other production timers continue to
advance by their existing wall-clock rules.

### Resources bought with diamonds

Let `required` be a material's complete target-level cost and `missing` the
amount being bought. For an instant purchase, `missing = required`. For a
shortage purchase, `missing = max(0, required - stored)`.

```text
if required <= 100000:
    x = floor(sqrt(required)) / RESOURCE_BUYING_COST_DIVISOR_1   # 2
    divisor2 = RESOURCE_BUYING_COST_DIVISOR_2                  # 150
    add = 1
else:
    x = floor(sqrt(required)) / BIG_RESOURCE_BUYING_COST_DIVISOR_1  # 4
    divisor2 = BIG_RESOURCE_BUYING_COST_DIVISOR_2                  # 30
    add = 35

cube = floor(x*x*x / divisor2)
# Native orders this as floor(x*x/divisor2)*x when x > 1024.
fullMaterialPrice = floor(sqrt(cube)) + add
# Gold only: multiply by RESOURCE_BUYING_COIN_MULTIPLIER (50) / 100.

if required > 10000000:
    missing = floor(missing / 200)
    required = floor(required / 200)

ratio = floor(200 * missing / required)
materialPrice = max(1, floor(fullMaterialPrice * ratio / 200))
```

All divisions shown use integers. A zero missing amount is skipped entirely,
so it contributes zero diamonds. Add the separate prices of each missing
material. The curve's denominator stays the **full required amount**; repricing
each shortage as a whole new bundle produces the wrong partial-wallet price.

CSV bundle layouts match the native parser: one value is gold, three values
are wood/stone/iron, and five values are diamonds/gold/wood/stone/iron.

## Edge cases and artifact effects

- A normal action with insufficient materials is rejected without a debit or
  construction change. It does not silently convert resources to diamonds.
- A shortage wrapper supports empty and partial wallets. After buying the
  deficit, the normal action consumes its required materials; the top-up is not
  retained as a free resource grant.
- The complete diamond bill is checked before any wallet changes. Exact balance
  succeeds; a smaller balance leaves resources, diamonds and construction intact.
- Invalid/removed objects, negative subticks, maximum-level upgrades, busy
  buildings, duplicate applied construction commands and battle-mode requests
  cannot repeat a construction debit. An already-finished timer costs nothing.
- Completion removes the timer and credits XP once. Fresh placements no longer
  credit XP both when starting and when finishing construction.
- The native build-cost and construction-time functions do **not** read statue
  bonuses. None of the 12 artifact effects discounts these prices, including
  powered statues. Production and reward effects belong to their own resource
  pipelines; stored materials are the balances used for shortage calculations.

## Native evidence and tests

Relevant native functions:

- `LogicUpgradeBuildingCommand::execute`, `0x2b6ffb`.
- `LogicBuilding::speedUpConstruction`, `0x2db03b`.
- `LogicGamePlayUtil::getSpeedUpCostWithMultiplier`, `0x2faf0d`.
- `LogicGamePlayUtil::getResourceDiamondCost`, `0x2fb26f`.
- `LogicBuyResourceBundleCommand::execute`, `0x2ad15d`.
- `LogicBuilding::getBuildCostInThisBase`, `0x2daa0f`.
- `LogicBuilding::getConstructionTimeInThisBase`, `0x2d9f25`.

The workspace script `scripts/native_construction_cost_probe.py` executes the
actual ARM pricing functions and 502 execution branches. Its CSV/global,
wallet, game-object, eligibility and listener bindings are adapters. It does
not simulate a complete Android level or validate worker/HQ rules. The committed
fixture contains **208 speedup prices, 372 resource prices and 72 upgrade
decisions**. Native command-manager decoding also confirmed the 500/502/504/594
byte layouts and their trailing execution subticks.

From the workspace, regenerate the reference fixture with the existing libg
Python dependencies installed:

```sh
python scripts/native_construction_cost_probe.py --repo HBS_src \
  --output HBS_src/tests/ConstructionCosts.Tests/native-construction-costs.json
```

From the server repository:

```sh
dotnet build HBS.csproj -c Release
dotnet run --project tests/ConstructionCosts.Tests -c Release
```

The focused suite invokes the production handlers and decoder, compares the
native fixtures, runs the reported Cannon sequence, checks shortages/timers and
all artifact effects, and reads saved avatar/home data back from disk. Mutable
fixtures use a temporary directory and an intentionally invalid MySQL connection
string, so this suite validates disk persistence without contacting a database.
In-game retesting with `kkk` remains the final client/UI confirmation.

Verified on 2026-10-21: Release build passed with 0 errors. ConstructionCosts
**1,399** checks, ChanceToGet **34**, HammermanLive **405**, HammermanPacket
**28** and LayoutCommands **122**: **1,988 checks passed**. The native fixture
checks are included in this total. The Hammerman suite also needed its existing
test doubles brought up to date with the branch's megabase/PvP members; these
changes affect only test compilation.
