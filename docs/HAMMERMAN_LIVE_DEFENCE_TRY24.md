# Hammerman Strikes Back live defence — try 24

The immediate Return screen found in device testing is addressed by the
[try 24 follow-up](HAMMERMAN_LIVE_DEFENCE_FOLLOWUP_TRY24.md). Use its updated
validation results and build instructions with the latest branch commits.

Branch in both repositories: `fix/hammerman-live-defence-try24`.

Defend now starts a live battle on the player's own home. Native Hammerman AI
lands its event fleet and fires gunboat abilities; commands are sent to the
server throughout combat. The server accepts an explicit native outcome when
the result screen returns home. A confirmed hold advances the stage and grants
prototype parts. A loss, interrupted connection, or missing result keeps the
same stage. The server charges the attempt once and never treats it as an
attack on the player's own resources or victory points.

Both the server and client updates are required. The client's existing live
bridge needed correction because this 30.125 binary has no caller of the event
AI entry point and no outbound defence result message.

## Rules and evidence

Read the Boom Beach wiki's [Hammerman Strikes Back rules](https://boombeach.fandom.com/wiki/Hammerman_Strikes_Back_(Threat)):
seven stages, Hammerman attacking your home, loss when your HQ falls, retries
on the same stage, a gold attempt cost, and prototype rewards on success.
The modern Threat page also describes newer unlocks and troops; this change
uses the supplied 30.125 native logic and CSVs for exact legacy calculations.

The ARMv7 `libg.so` was inspected directly, including these paths:

| Native location | Meaning |
| --- | --- |
| `0x2897d0`, `0x28b7fe` | Defend enters transition 5 and sends empty 14185 |
| `0x2f6774`, `0x2f4c38` | Tutorial defence uses `LogicNpcAttack(false)` |
| `0x31ea38`, `0x2f6494` | 24107 decoder and direct battle load |
| `0x2f7658`, `0x2f791c` | Hammerman helper and indexed fleet population |
| `0x2f75fc`, `0x2e8fc2` | Event start and `LogicNpcAttack(true)` |
| `0x2e5d58` | AI ticks and queues native 605/604 commands |
| `0x2f5380`, `0x2f5ba4` | Battle completion; battle log records attacker win |
| `0x31edec` | GoHome encoder, originally only one boolean |
| `0x2d8914` | Deterministic prototype reward calculation |

The stock event normally loads 24114 as a replay, which suppresses action
traffic. Loading a normal attack without installing Hammerman's AI instead
creates the wrong combat role. The fix retains native game state 2 for 14102
streaming but installs the event defence AI; `CombatHUD` identifies Hammerman
from that AI. State 5 would suppress the required action packets.

## Wire contract

1. Client sends empty **14185** on Defend.
2. Server sends **24107** containing the complete home JSON, owner avatar, and
   a separately encoded visitor avatar. Both battle snapshots select event 7,
   stage N, seed 522. The owner keeps the player's boats. The visitor allocates
   every landing-boat slot, including empty ones, for native indexed writes.
3. Its eight trailing integers are
   `1, 0, -1, 0, 0x484D4400|N, clientUnixTime, 0, 0`.
   The marker becomes `LogicLevel+0x110`; tile -1 avoids normal attacked-tile
   map logic. Ordinary attacks carry no marker and bypass the event hook.
4. Native entry applies `LogicHammermanAttackHelper` to the visitor and starts
   the event AI. It retains the existing direct-load recorder and command
   manager. Landing **605**, artillery **604**, and end **603** arrive through
   **14102**. The server records command id, native tick, and exact payload.
5. Native battle completion records `1 - battleLog.attackerWon` and level tick.
   Returning home sends **14101**: its normal bool followed by three big-endian
   integers, marker|N, result (`0=lost`, `1=held`, `2=unconfirmed`), end tick.
   The extension is consumed once; ordinary GoHome messages remain one bool.
6. Server requires the current pending stage, matching marker, live actions,
   and a plausible end tick at least as late as the last action. It settles
   before returning **24101** so stage and inventory refresh immediately.

The server encodes the owner balance **before** subtracting `5*AttackCost`.
Native `startHammermanAttack` subtracts that cost from its local owner snapshot;
sending the already charged balance would double-charge the UI. The server
persists its own deduction exactly once.

Prototype draws match the native inclusive loop:
`1 + floor(stage*6/10)`, seeded with `stage*7 + 522*16`, using the existing
signed-shift `LogicRandom` replica. Stage seven sets a persisted completion
flag and further Defend requests are refused without charging or rewarding.
The existing test cheat `hm stage N` clears completion for another test.

## Native patch delivery

Client `app/build.gradle.kts` applies checked-in
`tools/hammerman_live/patches.json` to the local, git-ignored ARMv7 library.
`assemble.py` contains the Thumb source; Windows builds do not need Python.
All seven patch sites are validated before writing. Stock bytes, the prior
live bridge revisions, and the current patch are accepted; other bytes fail
the build. Patch caves use inbound-only message encoders, preserving their
entry as `bx lr`. The hook restores the original epilogues and register ABI.

The result record is **writable memory**, not code: ELF RW `PT_LOAD.p_memsz`
and `.bss.sh_size` grow by 12 bytes at `0x6eb2e8`. The file size is unchanged.
PIC references work at different load bases. No writable result is placed in
the executable/read-only caves.

## Validation

- Server Release build: **0 errors**, 64 existing warnings, .NET SDK 8 targeting
  .NET Framework 4.8.
- Server test executable: **308 checks** across seven stages, held/lost/unknown
  outcomes, one-time charging, duplicate requests/results, insufficient gold,
  completed event refusal, missing/stale/invalid results, and actual 14102
  decoding with adjacent 605/604 payloads. The first command during battle
  does not resend home data. CSV, storage, home compression, and avatar
  fixtures are mocked; this does not claim full native avatar-decoder coverage.
- Native verification: patch migration and idempotence, ELF writable state,
  and **50 emulated Thumb checks** at two load bases. Checks include ABI,
  helper arguments, outcome inversion, aborted returns, ordinary attacks, and
  one-use big-endian GoHome serialization. Helper/AI external calls are mocked.
- Android `:app:assembleRelease`: **successful**, using JDK 17, SDK platform 35
  and build-tools 34.0.0. APK native bytes match patched source byte for byte.

An Android device was not available for a full rendered combat test. This
remains the necessary integration check, especially on an x86 emulator using
ARM translation. Rebuild and install the client together with the server.
The existing frozen Monday test scheduler remains; this change does not add
weekly resets or complete the server's separate alliance-intel subsystem.
The test scheduler may keep the stage-seven fleet visible after completion;
the server completion flag prevents repeat charges and awards.
Result reporting trusts the native client; this is not a server combat simulator.

## Windows fetch, pull, build, and run

Use PowerShell. Adjust `$boomRoot` to your local repository parent. Keep your
existing `local.properties` server address and supplied ARMv7 native libraries.
The client requires JDK 17 and Android SDK 35. Leave `hammerman_test` enabled
(default); `hammerman_test=false` disables this bridge.

```powershell
$boomRoot = 'D:\Test\Boom\run'
$branch = 'fix/hammerman-live-defence-try24'

Set-Location "$boomRoot\HBS_src"
git fetch origin
git switch $branch
git pull --ff-only origin $branch
dotnet build .\HBS.csproj -c Release

Set-Location "$boomRoot\boom-sm-client-java"
git fetch origin
git switch $branch
git pull --ff-only origin $branch
.\gradlew.bat :app:assembleRelease
adb install -r .\app\build\outputs\apk\release\app-release.apk

# Stop your old server before starting this one; use a separate terminal.
Set-Location "$boomRoot\HBS_src\bin\Release\net48"
.\HBS.exe
```

`git switch` creates a tracking branch automatically when it exists only on
origin. If you already have local edits, keep them before switching branches.
The server must run with its output directory as its working directory so
Config and Gamefiles resolve correctly. If your server normally runs from a
different directory with existing player saves, use that deployment's normal
working directory and copy the rebuilt binaries there; preserve those saves.
The APK uses the existing project signing configuration and requires the
existing game assets/OBB installation.

Optional server fixture test (requires .NET SDK 8):

```powershell
Set-Location "$boomRoot\HBS_src"
dotnet run --project .\tests\HammermanLive.Tests\HammermanLive.Tests.csproj -c Release
```

## Device checks

1. Open Hammerman's fleet on the existing eligible test account (100026).
   Compare its boats and prototype rewards with the battle.
2. Press Defend. The battle must show your own base and the defence HUD. Boats
   and gunboat fire must occur live; there must be no replay playback controls
   and no player troop-deployment attack bar.
3. Server log must show `[Hammerman] LIVE defence 24107`, repeated
   `[Hammerman] LIVE action 605/604`, then `[Hammerman] LIVE result`.
   `Saves/hammerman/*.json` retains received actions and the reported result.
4. Let your HQ fall: return home and check the stage stays the same. Hold a
   wave: check the stage increases and prototype inventory gains the reward.
   Verify gold falls once by the displayed cost and other resources/VP remain.
5. Quit before confirming a result, reconnect, and retry: no automatic win.
   Finish stage seven: repeated Defend must give no further charge or rewards.
6. Test an ordinary NPC battle and the tutorial defence as regression checks.

The archive under `workspace/final_errors/try_24/hammerman_live_defence/`
contains this report, all changed source files, native patch source/manifest,
the built APK and patched library, validation evidence, and exact commit IDs.
