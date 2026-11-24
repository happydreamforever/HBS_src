# Build the default .NET Core 3.1 server

`HBS.csproj` targets **netcoreapp3.1** by default as an **ASP.NET Core 3.1**
application (`Microsoft.NET.Sdk.Web`, `Microsoft.AspNetCore.App` shared
framework). The assembly name is `HBS`, so normal builds produce
`bin/Release/netcoreapp3.1/HBS.dll`. The default application is not the old
`net48/HBS.exe` and is not retargeted to .NET 8 by using a newer build SDK.

## Toolchain and compiler

Use the .NET Core SDK **3.1.200** (or a later 3.1.x such as **3.1.426**) to verify
the original toolchain. The ASP.NET Core 3.1 targeting pack ships inside those
SDKs, so building needs no extra download. The existing
Linux x64 SDK archive in this workspace is:

```text
/home/dev/codes/boom/workspace/issues/10.22/dotnet-sdk-3.1.426-linux-x64.tar.gz
```

Install that SDK separately when another SDK is already used for tests:

```bash
dotnet31_root="$HOME/dotnet31"
mkdir -p "$dotnet31_root"
tar -xzf /path/to/dotnet-sdk-3.1.426-linux-x64.tar.gz -C "$dotnet31_root"
export DOTNET_ROOT="$dotnet31_root"
export PATH="$DOTNET_ROOT:$PATH"
dotnet --info
```

The source uses C# 10. `Directory.Build.props` selects the private build-only
`Microsoft.Net.Compilers.Toolset` **4.0.1** for SDK 3.1 and full-framework VS
MSBuild. Its compiler can run on .NET Core 3.1; it is not deployed as a server
dependency. Newer SDK builds use their own compiler. VS2019 can build through the
package while its older editor parser still reports some newer syntax as errors.
See [PORTABLE_BUILD.md](PORTABLE_BUILD.md) for that trade-off.

Unsigned shifts in the decompiled crypto/compression sources use unsigned casts
and ordinary shifts rather than C# 11 `>>>`. Preserve their zero-filling and
32-bit arithmetic when changing those sources.

## Build, publish and run

From the repository root:

```bash
dotnet restore HBS.csproj
dotnet build HBS.csproj -c Release --no-restore
dotnet publish HBS.csproj -c Release --self-contained false \
  -p:UseAppHost=false -o bin/Release/netcoreapp3.1/publish
cd bin/Release/netcoreapp3.1/publish
dotnet HBS.dll
```

Configure `Config/server.properties` in the deployment directory first.
`MongoConnectionString` and `MongoDatabaseName` identify the authoritative store;
startup fails when it cannot initialize MongoDB. Use the full publish output,
including runtime/dependency JSON, DLLs, native dependency folders, `Config/` and
`Gamefiles/`. Start with that directory as the working directory. Publishing
seeds a missing `Config/server.properties` and preserves an existing runtime
copy.

The framework-dependent assembly requests `Microsoft.AspNetCore.App` 3.1.0 (which
brings `Microsoft.NETCore.App` 3.1.0) and uses an installed 3.1 patch runtime,
such as 3.1.2 or 3.1.32. Install the **ASP.NET Core** runtime, not only the base
.NET Core runtime: `dotnet --list-runtimes` must list `Microsoft.AspNetCore.App 3.1.x`.
The IIS Hosting Bundle is not needed; the server is a console host. The Core
target includes the compatibility `System.Security.Permissions` package and
EPPlus's .NET Standard implementation for the existing legacy dependencies.

The earlier portability branch verified SDK 3.1.426/runtime 3.1.32 under
RHEL 8 / UBI 8 x64 with OpenSSL 1.1, ICU 60, zlib and Kerberos libraries. That is
a specific native dependency environment; it is not evidence for every current
Linux distribution or for this merge's complete gameplay behavior. Keep
verification of the merged source separate from that historical result.

## ASP.NET Core hosting

`Program.Main` loads `Config/server.properties` and initializes MongoDB first, so
an unavailable Mongo still fails startup with exit code 1 before any listener
opens. It then runs a Generic Host built in `UCS.Hosting/HbsHost.cs`:

| Hosted service | What it runs |
| --- | --- |
| `GameServerHostedService` | `Resources.Initialize`/`Shutdown`: the raw game gateway (`ServerPort`, 9339), the optional additional TLS listener (`BOOM_GAME_TLS_*`), and the READY (9877) and admin-chat (9878) notifiers. These keep their own sockets; ports, framing and TLS contract are unchanged. |
| `OptionalWebHostService` "WebAPI" | Kestrel + MVC controllers in `UCS.WebAPI` on `APIHost`:`APIPort` when `UseWebAPI=true`. |
| `OptionalWebHostService` "Patch server" | Kestrel static files plus a directory listing of the working directory on `PatchPort` (default 89, optional key) when `useCustomPatch=true`. |

Services start in that order and stop in reverse: the game server is initialized
before an HTTP port answers and is torn down after HTTP has stopped. Each HTTP
surface is its own Kestrel host so that a port conflict (or a privileged port 89
for a non-root user) is logged and the game gateway keeps running, as it did with
the hand-written listeners. `SIGINT`/`SIGTERM` request a graceful stop within a
20 second budget, then the existing Mongo-backed player cleanup runs.

WebAPI routes (JSON bodies and error shapes are unchanged):

| Route | Controller |
| --- | --- |
| `POST /api/register`, `POST /api/login` | `AuthController` |
| `GET /api/players`, any method on `/api/player/{id}` | `PlayersController` |
| `GET /api/alliances[/{id}]` | `AlliancesController` |
| `GET /api/sabotage?player=` | `SabotageController` |
| any other `/api/<name>[/...]` | `StatisticsController` (statistics JSON) |
| everything else | statistics HTML page (`WebAPI/HTML/Statistics.html`) |

The HTTP client address recorded by login is always the plain IPv4 text the game
gateway later sees (`PendingLoginCache` pairs them), and `OPTIONS` answers `204`
with the open CORS headers on every path.

Two settings are pinned in `HBS.csproj` because the Web SDK changes their defaults:
`ServerGarbageCollection=false` (the game server has always used workstation GC)
and `EnableDefaultContentItems=false` (the tree's `*.json` assets keep their
explicit `None` publish rules). The SDK 3.1.200 incremental build does not
notice a change to the GC property: delete `obj/**/HBS.genruntimeconfig.cache`
and `bin/**/HBS.runtimeconfig*.json` after editing it.

Test projects that compile `UCS*/**/*.cs` themselves
(`ConnectionTls.Tests`, `MongoPersistence.Tests`, `ResourceShipIds.Tests`) and the
.NET 8 hosts that load the built `HBS.dll` (`ChanceToGet`, `CoopSpectate`,
`HammermanPacket`, `LayoutCommands`) carry
`<FrameworkReference Include="Microsoft.AspNetCore.App" />`: the production code
hosts Kestrel/MVC, and MongoDB.Driver's `Microsoft.Extensions.Logging.Abstractions`
now comes from that shared framework instead of an app-local copy.

## Database and update policy

MongoDB holds current users, avatars, homes, alliances and mutable game state.
Copying local `Saves/` into a new deployment does not restore that state.
Publishing does not run a migration. Keep the intended database/configuration,
back it up before an update, and stop the previous writer before switching the
runtime. Use explicit reviewed import commands only when importing legacy data;
see [MONGODB_PERSISTENCE.md](MONGODB_PERSISTENCE.md).

## Background operation and TLS

For a standalone shell deployment:

```bash
mkdir -p Logs
nohup dotnet HBS.dll >Logs/console.log 2>&1 </dev/null &
echo $! > hbs.pid
# Stop the process gracefully later:
kill -TERM "$(cat hbs.pid)"
```

Run in the foreground under a service supervisor, with the deployment directory
as its working directory, instead of using `nohup` inside a service definition.
Shutdown closes listeners and routes connected players through the existing
Mongo-backed cleanup. Redirected stdin must not make the process exit or start
an unreadable console loop.

Raw TCP remains on port 9339 by default. Optional TLS is an **additional**
listener, normally 19339, selected through `BOOM_GAME_TLS_*`; see
[GAME_TLS.md](GAME_TLS.md). The old same-port `GameTlsEnabled` design is not the
active runtime configuration.

## Regression boundaries

Build the production project before tests that reference its output. Their
reference is `bin/Release/netcoreapp3.1/HBS.dll`, not a Framework executable.
Existing .NET 8 test hosts continue to exercise production code or the built
assembly with a separate SDK:

```bash
/path/to/dotnet8/dotnet run --project tests/ChanceToGet.Tests -c Release
/path/to/dotnet8/dotnet run --project tests/HammermanPacket.Tests -c Release
/path/to/dotnet8/dotnet run --project tests/LayoutCommands.Tests -c Release
```

Those .NET 8 hosts provide gameplay regressions, but do not verify the actual
3.1 runtime. The production-linked Mongo fixture targets Core 3.1 and runs with
the matching SDK/runtime:

```bash
python3 tests/MongoPersistence.Tests/run.py --dotnet /path/to/dotnet31/dotnet
```

The Mongo runner uses an owned disposable database/work directory. Also run the
real published assembly under 3.1 separately, including
startup with Mongo, raw and additional TLS handshakes, account registration/login,
notifier behavior and graceful shutdown. The published-server fixture is
`tests/smoke_dotnet.py`; inspect its `--help` for isolated Mongo/TLS options.

```bash
python3 tests/smoke_dotnet.py --dotnet /path/to/dotnet31/dotnet \
  --publish bin/Release/netcoreapp3.1/publish --mongod /path/to/mongod
```

The runner launches and stops its own Mongo process unless an explicit disposable
loopback `--mongo-uri` is supplied. It generates a unique test database, never
uses the deployment's database settings, and never stops an external Mongo
process. Add TLS certificate options to check the extra TLS listener alongside
raw TCP; see [GAME_TLS.md](GAME_TLS.md).

`tests/ConnectionTls.Tests` and `tests/Tls.Tests` target Core 3.1 and exercise the
active additional TLS transport. The latter retains the imported independent
crypto/compression/Excel compatibility checks, with its transport cases updated
to `HbsTlsOptions` and `GameTlsListener`. See [GAME_TLS.md](GAME_TLS.md).

Offline source builds require the restored NuGet dependency cache as well as the
SDK. Copying an SDK archive alone does not supply this project's packages.

## Merge validation

The merged source was checked on **2026-11-08** using SDK **3.1.426** and runtime
**3.1.32** in the existing Linux validation image, as a nonroot user. These are
Core 3.1 runs rather than newer-runtime roll-forward results.

| Check | Result |
| --- | --- |
| Production Release build and framework-dependent publish with the genuine 3.1 SDK | Passed |
| Linux x64 framework-dependent single-file publish, external Config/Gamefiles, apphost startup/login/shutdown | Passed on Core 3.1 with a disposable database |
| Active transport, gateway lifecycle and crypto/compression (`ConnectionTls.Tests`) | 95 assertions passed |
| Imported suite ported to active TLS, including independent crypto/compression/Excel checks (`Tls.Tests`) | 337 assertions passed |
| Mongo persistence/domain runner on Core 3.1 | 725 assertions passed |
| Actual published server: raw mode, additional TLS mode, and WebAPI-disabled mode | All passed |
| Successful register/login, unchanged paired player state, duplicate registration and wrong password | Passed in disposable smoke databases |
| Idle/partial-line notifier connections during SIGTERM | Clean exit code 0 in all three smoke modes |
| Existing ChanceToGet, CoopSpectate, HammermanPacket and LayoutCommands test hosts referencing the Core server output | Builds passed; old gameplay fixtures were not run |

The smoke runs used alternate ports and unique disposable Mongo databases; they
did not use deployment state or stop an external Mongo process. This validates
the tested runtime paths, not a rendered Android session, measured user capacity
or VS2019 editor behavior. Windows gameplay and the chosen deployment's native
dependencies still need their own verification.
RPM packaging paths and dependencies were updated, but an RPM was not built or
installed in this validation environment.

## ASP.NET Core hosting validation

The move to the Generic Host/Kestrel/MVC architecture was checked on
**2026-11-23** with SDK **3.1.200** (runtime 3.1.2, `Microsoft.AspNetCore.App`
3.1.2) on Linux x64 against disposable Mongo databases and alternate ports.
Where noted, runtime 3.1.32 was used as well.

| Check | Result |
| --- | --- |
| Release build and framework-dependent publish, SDK 3.1.200 | Passed. The publish tree matches `main` except that the `Microsoft.Extensions.*` and `System.Security.Cryptography.Pkcs` copies now come from the shared framework; the runtimeconfig requests `Microsoft.AspNetCore.App` 3.1.0 with `System.GC.Server=false`; no `web.config`. |
| `tests/smoke_dotnet.py` on the published server: default, `--no-web-api`, and additional TLS | Passed on runtime 3.1.2; default plus additional TLS also passed on 3.1.32 |
| 44 WebAPI requests (every route, wrong methods, bad bodies, paging, case, OPTIONS) replayed against the `main` build | Same status, body and CORS headers |
| Lifecycle (28 checks): SIGTERM/SIGINT with a connected game client and a stalled HTTP body, busy WebAPI port, privileged patch port, Mongo down, busy game port, patch file serving and traversal attempts, 2 MiB body | Passed; HTTP bind failures are contained, game/Mongo failures still exit 1 |
| Linux x64 framework-dependent single-file publish | Starts, serves `/api/register`, exits 0 on SIGTERM. The win-x64 bundle was published but not run. |
| `MongoPersistence.Tests` | 725 assertions passed on runtime 3.1.32. The same suite is unstable with MongoDB 8.0 in this environment: it also failed on `main` (3.1.32 and 3.1.2) and on this branch (3.1.2) with MongoDB driver connection/selection errors. |
| `ResourceShipIds.Tests` (net8) | Compiles every production source |
| `ConnectionTls.Tests` | Not verified: its TLS client handshake fails in this environment on `main` as well (runtime 3.1.2). `Tls.Tests` was not run (needs PFX arguments). |
| `ChanceToGet`, `HammermanPacket`, `LayoutCommands`, `CoopSpectate` (net8 hosts) | Build; their fixtures still fail exactly as on `main` (they expect players that now live in Mongo), so they verify nothing yet |

Not covered: Windows runtime behavior, the VS2019 IDE, RPM build/install, real
game-client sessions, and performance or memory under load (the GC mode is
pinned to the previous workstation setting rather than measured).
