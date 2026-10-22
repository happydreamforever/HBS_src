# Real Task Force spectating

Branch: `feat/coop-spectate`. Build marker: `Coop spectate build 14`.

The server now publishes a real member's coop attack to the other members of
that Task Force. The existing solo mock remains available for diagnostics.
Real battles run for the attacker's actual battle duration; the mock's scripted
30-second duration does not apply.

## Configuration and manual test

Set `spectateMock=false` in the **running server's** `Config/server.properties`,
then restart the server. The checked-in configuration and example default to
false. An existing deployment configuration may be preserved by the build, so
check the copy beside the executable, such as
`bin/Release/net48/Config/server.properties`.

1. Log in on two devices with different accounts in the same Task Force. A
   third account can verify multiple viewers and late joining.
2. Open the operation and start an attack with account A.
3. Account B opens/taps that base. The under-attack label names A and enables
   **Spectate**. Enter spectating while A deploys troops and uses abilities.
4. Join with C later. C receives the pre-battle snapshot and all commands so
   far, then receives the same subsequent updates as B.
5. Leave/rejoin with B. A's attack and C's viewing continue. B receives a fresh
   header/backlog on rejoining.
6. Retreat or finish with A. Viewers receive the terminal command with ten
   seconds of playable retreat time. The base's attacker marker clears and
   new live joins are refused. A returns home through the normal result path.
7. Repeat, disconnecting A during combat. Viewers still receive a terminal
   update. Disconnecting during preparation instead releases waiting viewers
   with a replay-unavailable response, since no battle has begun.

Also test attacks on two different operation bases concurrently, a member of
another Task Force attempting to watch, and a second attacker clicking the
same base at the same time. Different bases have independent streams; a busy
base admits one attacker. A 50-player Task Force supports all 49 other members
watching the attacker. Each device watches one battle at a time.

Spectating remains the native live-replay UI. Command 603 has no victory or
defeat field, so this change does not add an attacker result/reward popup to
the spectator screen. The native retreat and replay-completion behavior is
retained.

## Implementation

### Admission and the actual battle snapshot

`AttackCoopBaseMessage.Process` calls `CoopSpectateManager.TryStartAttack`.
Admission checks the authoritative alliance roster, the target base, existing
attacker sessions and the attacker's battle state. Admission, battlefield
encoding and session publication share the same lock. Two simultaneous
requests cannot replace each other's real attack.

The attacker first receives the usual `NpcDataMessage` (24133).
`Processor.TrySend` reports encoding/queue failures so admission can restore
the previous state without creating a busy marker. It reports acceptance by
the send queue, rather than a client acknowledgement.

`NpcDataMessage.Encode` clears and rebuilds NPC pending-battle state, so the
coop flag and `CoopReplayManager.Begin` must run **after** that packet is
encoded. The recording contains the real attacker's army, troop and boat
levels, hero, selected abilities, artifact bonuses and identity. Its layout
is the exact `EncodedLevelJson` sent in 24133, including any file fallback.
Replay terrain continues to come from the coop base's native terrain mapping;
`coopReplayBaseLevel` is an optional deployment override.

Opening the session sets `CoopBase.AttackerName` and broadcasts 24165 and 24166
to online roster members. This is the client's existing gate for the
**Spectate** button. The marker is runtime state and is not persisted in the
alliance JSON.

### Joining and streaming

| Message | Behavior |
| --- | --- |
| 15004 | Join the requested base in the viewer's current Task Force. |
| 24118 | Pre-battle replay JSON, current playable clock and initial command backlog. |
| 24119 | Subsequent raw commands, additional backlog batches and empty clock updates. |
| 15005 | Unsubscribe the viewer without changing the attack. |
| 24127 | Refuse an unavailable/unauthorized session, or release a cancelled preparation. |

Joining checks the authoritative roster, rather than trusting only the
avatar's cached alliance ID. The attacker cannot watch their own battle and
a player already attacking cannot join another stream. A header and all its
backlog batches are queued under the same session lock as new updates, which
prevents updates overtaking a late viewer's header. Batches retain the native
512-command limit and commands have no added length prefixes. The header's
JSON `cmd` array stays empty to avoid executing the backlog twice.

`ExecuteCommandsMessage` (14102) collects exact payload bytes for the supported
battle commands: 603 EndCombat, 604 CastSpell, 605 DeployLandingShip and
606 UseHeroAbility. It records and forwards only complete turns. Unknown,
truncated or trailing command data does not publish a partial replay turn;
invalid command counts do not allocate an unbounded command list. Recognized
home/mission commands are processed by the server but excluded from the
battle stream. Empty valid turns advance the replay clock so spectators
continue simulating when the attacker makes no new actions.

### Ending and cleanup

Either command 603 or a valid 14102 `BattleEnded` flush ends the live stream.
If the flush contains no 603, the server supplies one at the last battle tick.
The terminal update also advances `streamEnd` by 600 subticks (10 seconds), so
the client can play the retreat instead of pausing at its starting tick.
The server acknowledges the actual end flush with `CanProceedMessage`
(24117), including flushes containing actions and those exactly on a
60-subtick boundary.

After the final update is queued, the session clears its marker and viewer
list. Subsequent GoHome/cleanup calls do not send another ending. The recording
stops accepting commands once ended. GoHome preserves the existing replay
persistence and battle-log entry flow in `Saves/coop_replays.json`; this work
does not change battle rewards or coop damage settlement.

Attacker disconnect uses the same terminal path for a battle with actions.
Cancelled preparation has no playable EndCombat, so its viewers receive
24127 instead. Spectator disconnect/15005 releases only that subscription.
Membership changes stop unauthorized updates. Sessions whose operation/base
or pending attacker recording has changed are retired on subsequent stream
updates/admission/join requests.

The client library is ARM libg 30.125, SHA-256
`b21969f949d8f5318bc318186dc670ed1b999897be18b5a4f1fae8607995440e`.
`LogicEndCombatCommand::execute(LogicLevel*)` at `0x002b1745` rejects attack
preparation or an existing retreat; otherwise it calls `LogicLevel::retreat`
and notifies the game listener. This is why an empty cancelled preparation
uses a failure response. `LogicGameMode::appendLiveReplayCommands` at
`0x002f7469` recognizes 603 as the final-command marker. Addresses include the
Thumb bit. The existing native end probe checks this path together with
`GameMode::isPaused` and `LogicGameMode::isLiveReplayFullyPlayed`.

## Source files

| File | Responsibility |
| --- | --- |
| `UCS.Logic.Manager/CoopSpectateManager.cs` | Admission, markers, membership checks, viewers, backlog, clocks and endings. |
| `UCS.Packets.Messages.Client/AttackCoopBaseMessage.cs` | Real attack entry point. |
| `UCS.Packets.Messages.Client/ExecuteCommandsMessage.cs` | Complete-turn capture, command filtering and end acknowledgement. |
| `UCS.Packets.Messages.Client/GoHomeMessage.cs` | Finish viewers before replay persistence and normal settlement. |
| `UCS.Packets.Messages.Server/NpcDataMessage.cs` | Exposes the exact encoded battlefield layout. |
| `UCS.Logic.Manager/CoopReplayManager.cs` | Real snapshot, stored replays and recording freeze after completion. |
| `UCS.Logic.Clan/Alliance.cs` | Roster membership checks under the alliance store lock. |
| `UCS.Core.Network/Processor.cs` | Send result used to roll back failed admission. |
| `UCS.Packets.Messages.Server/LiveReplayPackets.cs` | Existing native-compatible 24118/24119/24127 encoders. |

## Automated verification

Build `HBS.csproj -c Release`, then run `tests/CoopSpectate.Tests`. The suite
references the production server assembly and uses temporary saves/configs.
Only socket draining is paused; real handlers, packet encoders, roster,
recording and send queues run. Coverage includes simultaneous real attack
requests, multiple viewers, late joins, independent bases, malformed turns,
non-battle command filtering, end flushes with/without 603, post-end recording
freeze, disconnects, stale battle state, removed members and failed encoding
followed by successful retry. The original solo-mock tests remain.

The `--export <directory>` option also exports `real-team-24118.bin` and
`real-team-end-24119.bin` for the existing native probes in
`workspace/scripts/`. These probes execute libg 30.125's actual packet and
command decoder code. Decoder checks and backend integration tests do not
replace the two-device Android UI test described above.

Verification on 2026-10-22:

| Check | Result |
| --- | --- |
| Release .NET Framework 4.8 build | Passed; 0 errors, 21 existing warnings. |
| `CoopSpectate.Tests --export <directory>` | 150 checks passed, including production real attacks and packet export. |
| `HammermanLive.Tests` | 405 checks passed. |
| `LayoutCommands.Tests` | 122 checks passed. |
| `ChanceToGet.Tests` | 34 checks passed. |
| `HammermanPacket.Tests` | 28 checks passed. |
| Native packet decoder self-test | Passed for header/data/failure packets and command payloads. |
| Native decoding of exported real-team packets | Passed; terminal 603 at tick 420, stream end 1020, no native warnings. |
| Native completion probe on harbor/factory terrain | Passed; retreat event, 600 playable subticks, zero replay failures and final completion. |

The local runtime configuration was also switched to `spectateMock=false`.
No running server was restarted and no Android devices were driven by these
automated tests. Repeat the manual flow on the deployed server after restart.
