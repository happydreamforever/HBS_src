# Hammerman immediate Return screen — try 24 follow-up

The device test loaded 24107 but reached the result screen before sending any
604/605 actions. The only command was 700 (544, tick 3). Returning sent 14101
and the server correctly refused to award an unconfirmed defence. Mongo startup
errors are separate from this battle path; this change does not address them.

## Changes

- The server supplies predicted troop counts and levels in the visitor snapshot
  instead of an entirely empty fleet. It retains all boat indices. Native fleet
  generation still determines the final army before loading finishes.
- Native setup moved from the end of `loadDirectAttackState` to its call to
  `loadingFinished` at 0x2f656c. The marker is read from the original stack
  argument, assigned to the level, then the fleet and Hammerman AI are created.
  The original loading call and recorder construction follow this setup.
- The marked defence's native `shouldEndBattle` check waits while its Hammerman
  AI has not queued its landing boats. The original AI keeps its 1300ms delay.
  Ordinary native checks resume after landing; ordinary attacks bypass the guard.
- The server reads the 14102 header's boolean rather than discarding it.
  `GameMode::setTransition` sends `sendEndTurn(true)`, while periodic
  `updateLogic` turns send false. Only the true defence flush receives 24117,
  including a final flush that contains actions. Empty running turns receive no
  premature Return acknowledgement. Other battle paths retain their old behavior.
- The result log and `Saves/hammerman/*.json` now include the actual marker,
  outcome, and end tick, plus the received action count. They can distinguish
  an absent hook (`marker=0`) from an unconfirmed defence without any actions.

## Evidence and limits

The native regression executes the original ARM `shouldEndBattle` and reproduces
the immediate end with zero visitor troops, zero deployed enemies, and pending
AI. With the patch it continues through all 21 countdown ticks, runs the original
AI's delayed landing branch, remains live with scheduled or deployed troops,
and ends after a real troop wipe or HQ end countdown. It also checks that an
ordinary empty attack still ends. This demonstrates the startup failure mechanism;
the supplied device log alone does not prove which native startup state it reached.

Validation completed:

- Server Release net48: 0 errors, 64 existing warnings.
- Server packet/settlement fixtures: 311 checks passed.
- Native migration, ABI, result reporting, and landing/end checks: 104 checks
  passed at two load addresses. Vendor, try_21, first try_24, and current bytes
  are supported; applying the current manifest is idempotent.
- Android Release APK built successfully. Its packaged ARMv7 library matches
  the local patched binary and all 10 manifest patch sites.

Fleet generation and landing allocation are mocked in native tests; server
fixtures mock storage, CSVs, and avatar serialization. No connected Android
device was used to verify rendered fighting. The next device test remains
necessary. The failure must not be considered visually verified yet.

## Windows commands — separate terminals

Client (JDK 17 / Android SDK 35, existing native inputs and game assets):

```powershell
Set-Location 'D:\Test\Boom\run\boom-sm-client-java'
git fetch origin
git switch fix/hammerman-live-defence-try24
git pull --ff-only origin fix/hammerman-live-defence-try24
.\gradlew.bat :app:clean :app:assembleRelease
adb install -r .\app\build\outputs\apk\release\app-release.apk
```

Keep `hammerman_test` enabled (the default). Reinstall the rebuilt APK; this
follow-up requires its native changes as well as the server update.

Server (stop the old running HBS before building; preserve existing saves):

```powershell
Set-Location 'D:\Test\Boom\run\HBS_src'
git fetch origin
git switch fix/hammerman-live-defence-try24
git pull --ff-only origin fix/hammerman-live-defence-try24
dotnet build .\HBS.csproj -c Release
Set-Location .\bin\Release\net48
.\HBS.exe
```

Press Defend on the same account. The base should stay in combat through the
landing delay and show Hammerman's boats/fighting. The server should receive
`LIVE action 605`, then subsequent actions, a true `LIVE end flush`, and
`LIVE native report: marker=0x484D4402` for stage 2. No stage or prototype
reward is awarded without actions and a valid native win report. If it still
returns immediately, retain these three Hammerman log lines and the new audit
JSON; the marker and tick now identify the startup path for further diagnosis.

The new archive is
`/home/dev/codes/boom/workspace/final_errors/try_24/hammerman_live_defence_followup/`.
It contains this report, changed code, the native patch manifest/source, APK and
library, validation notes, diffs, commit IDs, and SHA256 checksums.
