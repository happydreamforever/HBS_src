# try_25 connection TLS on .NET Core 3.1

Branch: `feat/try25-tls-netcore31`, created from `main` at `e2b37d2`.

This integrates the **server** implementation saved in
`issues/try_25/connection/connection/tls/server/`. It uses the archive's
additional TLS listener and its environment variable names. It also ports
the .NET Core 3.1 build/runtime compatibility changes from
`feat/netcore31-server`, without bringing that branch's same-port TLS design.

## Connection flow

```text
Android libg.so
    -> local TCP 127.0.0.1:9339 on the Android device
    -> NativeTlsBridge / SSLSocket, with certificate and hostname validation
    -> TLS 1.2 to server:19339
    -> GameTlsListener / SslStream
    -> HbsTlsAdapter -> Device.Process -> existing game message handlers
```

The normal `ServerPort` (usually `9339`) remains the raw game listener.
Existing clients can continue to use it. The extra TLS port is enabled only
when `BOOM_GAME_TLS_PFX` is set. A TLS connection never falls back to raw TCP.
The existing Sodium/Pepper packet encryption and message payloads are unchanged.

This server branch does not edit the Android project or `libg.so`. The TLS
client still needs the archive's `NativeTlsBridge.java`, startup integration,
and audited native loopback endpoints. Changing Java `SERVER_URL` or pointing
the unmodified native socket at port `19339` does not enable game TLS.
The archived endpoint patcher supports the exact library hash recorded in
the archive; a different library needs its endpoint offsets checked first.

## Build with the actual 3.1 SDK

Use SDK **3.1.426** and runtime **3.1.32**, or the corresponding Windows x64
SDK. The project supports `net48;netcoreapp3.1`; select the framework explicitly.

From the repository root on Linux:

```bash
export DOTNET_ROOT="$HOME/dotnet31"
export PATH="$DOTNET_ROOT:$PATH"
export DOTNET_MULTILEVEL_LOOKUP=0
dotnet --version
dotnet --list-runtimes

dotnet restore HBS.csproj -p:TargetFrameworks=netcoreapp3.1
dotnet publish HBS.csproj -c Release -f netcoreapp3.1 \
  -p:TargetFrameworks=netcoreapp3.1 --no-restore --self-contained false \
  -p:UseAppHost=false -o bin/Release/netcoreapp3.1/try25-publish
```

`-p:TargetFrameworks=netcoreapp3.1` limits restore to Core, so a Linux build
does not need the Framework 4.8 targeting pack. Windows PowerShell uses the
same `dotnet` commands on one line each. The original Windows Framework
build remains available with `dotnet build HBS.csproj -c Release -f net48`.

For the existing offline package bundle, add this option to `dotnet restore`:

```text
--source /home/dev/codes/boom/workspace/issues/10.22/netcore3.1.env/linux.netcore3.1/nuget-feed
```

On this Ubuntu 24.04 x64 machine, the private OpenSSL 1.1 and ICU environment
prepared for the previous Core 3.1 build is required before both build and run:

```bash
source /home/dev/codes/boom/workspace/issues/10.22/netcore3.1.env/linux.netcore3.1/ubuntu24-compat/env.sh
```

That script is specific to the installed Ubuntu 24.04 libraries. Other Linux
hosts need the native dependencies appropriate to their own distribution.
The application requests `Microsoft.NETCore.App` `3.1.0` and selects an installed
3.1 patch runtime. This artifact does not require Mono or .NET 8.

## Run

Deploy the **whole publish directory**, including `HBS.dll`,
`HBS.runtimeconfig.json`, `HBS.deps.json`, dependency DLLs, `runtimes/`, `Config/`,
and `Gamefiles/`. Edit the published `Config/server.properties` for your ports
and databases, and migrate your existing `Saves/` when deploying player data.
An existing published `server.properties` survives republishing.

With TLS disabled, run from the publish directory:

```bash
cd bin/Release/netcoreapp3.1/try25-publish
dotnet HBS.dll
```

To enable the archive's additional TLS listener:

```bash
export BOOM_GAME_TLS_PFX=/absolute/path/to/server.pfx
read -rs -p 'PFX password: ' BOOM_GAME_TLS_PFX_PASSWORD; echo
export BOOM_GAME_TLS_PFX_PASSWORD
export BOOM_GAME_TLS_PORT=19339
dotnet HBS.dll
```

Use a server certificate with its private key in the PFX. Its Subject
Alternative Name must match the host configured in the client's Java bridge.
For a private CA, distribute only the public CA certificate to the client.
Relative PFX paths resolve from the server's working directory.

PowerShell equivalent, from the published directory:

```powershell
$env:BOOM_GAME_TLS_PFX = 'D:\Certificates\server.pfx'
$env:BOOM_GAME_TLS_PFX_PASSWORD = [System.Net.NetworkCredential]::new('', (Read-Host 'PFX password' -AsSecureString)).Password
$env:BOOM_GAME_TLS_PORT = '19339'
dotnet .\HBS.dll
```

Linux background launch with output redirected:

```bash
mkdir -p Logs
nohup dotnet HBS.dll >Logs/console.log 2>&1 </dev/null &
echo $! > hbs.pid
# Stop the same process gracefully:
kill -TERM "$(cat hbs.pid)"
```

`dotnet HBS.dll &` also works as a background shell job. `nohup` plus redirection
allows it to survive terminal logout; a service manager is preferable for a
permanent deployment. Ctrl+C or SIGTERM stops both game listeners and normal
client cleanup. The server logs `[GameTLS] TLS 1.2 listener started on ...` when
the TLS listener is enabled.

### TLS settings

These are **process environment variables**, not `server.properties` keys.

| Variable | Default / meaning |
| --- | --- |
| `BOOM_GAME_TLS_PFX` | Unset: no TLS listener. Set: server PFX path. |
| `BOOM_GAME_TLS_PFX_PASSWORD` | PFX password; never logged. |
| `BOOM_GAME_TLS_PORT` | `19339`; valid range `1..65535`, distinct from other listeners. |
| `BOOM_GAME_TLS_MAX_CONNECTIONS` | `MaxOnlinePlayers` from `server.properties`; pending handshakes count too. |
| `BOOM_GAME_TLS_MAX_PAYLOAD` | `1048576` bytes; range `0..16777215`. |
| `BOOM_GAME_TLS_HANDSHAKE_TIMEOUT_SECONDS` | `10`; range `1..600`. |
| `BOOM_GAME_TLS_WRITE_TIMEOUT_SECONDS` | `10`; range `1..600`. |

The server rejects invalid settings, a missing private key, an expired/not-yet-
valid certificate, or a listener bind failure. Certificate validation happens
before database/listener initialization. TLS is fixed to 1.2 for compatibility
with the supplied bridge. It does not request a client certificate; player
authentication still uses the existing game protocol.

The TLS session limit is independent of the raw listener's receive pool. The
archive's transport default remains 128 for standalone use; the HBS adapter
uses the deployment's `MaxOnlinePlayers` unless overridden. It does not impose
a shared cap on authenticated players across the two transports.

This branch does not read the other TLS implementation's `GameTlsEnabled`,
`GameTlsCertificatePath`, or `HBS_TLS_CERT_PASSWORD` settings. WebAPI HTTP,
READY, and admin chat keep their separate transports. Optional
`ReadyNotifierPort` / `AdminChatNotifierPort` config values default to 9877 / 9878.

## Implementation files

| Files | Change |
| --- | --- |
| `UCS.Core.Network/GameTlsListener.cs` | Archived direct TLS transport, exact 7-byte header/body reads, frame/session limits, serialized writes, timeouts, shutdown. Added configurable timeouts and cancellation of completed handshake timers. |
| `UCS.Core.Network/HbsTlsAdapter.cs` | One Device and real Token per TLS session; preserves remote IP and dispatches frames to `Device.Process`. Dedicated TLS args never enter the raw receive pool. |
| `UCS.Core.Network/HbsTlsOptions.cs` | Validates environment settings and loads an ephemeral PFX key before startup. |
| `UCS.Core.Network/Gateway.cs`, `Token.cs`, `UCS.Packets/Device.cs` | Extra listener startup, outgoing TLS routing, correct TLS connectivity checks, idempotent disconnect and shutdown. Raw TCP send queue remains in use for raw clients. |
| `UCS.Core/Resources.cs`, `UCS/Program.cs` | Own listener/certificate lifetime, fail startup on configuration errors, stay alive without console input, handle Ctrl+C/SIGTERM cleanup. |
| `UCS.Helpers/ConsoleInput.cs`, `ParserThread.cs`, `UCS.Core/Logger.cs`, `UCS.Core.Threading/MemoryThread.cs` | Foreground console input checks, background parser thread, redirected logging and no Unix title/cursor queries that can suspend a background shell job. |
| `UCS.Core.Network/ReadyNotifier.cs`, `AdminChatNotifier.cs`, `UCS.WebAPI/API.cs` | Cancellable accepts, interruption of pending notifier reads on Core 3.1 shutdown, and prevention of delayed WebAPI binding after a startup failure. |
| `HBS.csproj`, `Directory.Build.props` | Core 3.1 target, C# 10 build-only Roslyn 4.0.1 for SDK 3.1, output/publish data copying, dependency compatibility. |
| `UCS.Logic.Manager/BaseEditorManager.cs` | Consistent worksheet indexing with Core's EPPlus 4.5.3.3; net48 keeps its bundled EPPlus. |
| `UCS.Utilities.TweetNaCl/{curve25519,hsalsa20,poly1305,salsa20,verify_16}.cs`, `UCS.Utilities.ZLib/{DeflateManager,InflateBlocks,SharedUtils}.cs` | Replace C# 11 unsigned shifts with equivalent unsigned casts and shifts for the 3.1-compatible compiler. |
| `Properties/AssemblyInfo.cs`, `tests/ConnectionTls.*`, `tests/smoke_connection_tls.py` | Production assembly tests, Java bridge interoperability, and isolated published-server smoke checks. |
| `.gitignore`, `Config/server.properties.example`, `BUILD_WINDOWS.md`, this document | Ignore private key files and explain build/configuration. |

Core uses `System.Security.Permissions` 5.0.0 and EPPlus 4.5.3.3; MongoDB.Driver
is pinned to the already resolved 2.22.0 version. The new Roslyn package is a
private build dependency, not a runtime DLL requirement. The Core compatibility
tests cover published cryptographic vectors, independent DEFLATE data, and real
Excel worksheet reading.

## Verification and reproduction

Verification uses temporary certificates and state, alternate ports, and
deliberately unavailable database endpoints. It does not modify player saves
or enable a production TLS listener.

Verified on **2026-10-25**, Ubuntu 24.04 x64 with the private native compatibility
environment, SDK **3.1.426**, runtime **3.1.32**, and Java **21** for bridge tests.

| Check | Result |
| --- | --- |
| Release publish using the actual 3.1 SDK | Passed; existing source warnings remain. |
| Production TLS, gateway lifecycle, crypto/compression/Excel compatibility | **95 assertions passed**. |
| Archived Java bridge against the production TLS transport | **14 transport/security checks passed**. |
| Published HBS: raw and TLS game handshakes, plus Java bridge to real HBS | Passed. |
| WebAPI validation and both notifier listeners | Passed. |
| TLS startup and lifetime with WebAPI disabled | Passed. |
| Missing PFX and TLS/raw port conflict | Exit code **1**, no listeners left open. |
| SIGTERM with a pending notifier read | Exit code **0**. |
| Controlling-terminal Bash `dotnet HBS.dll &` | Two TLS handshakes across the periodic cleanup; no suspension; SIGTERM exit **0**. |
| Transient systemd user service | Raw/TLS game handshakes, WebAPI and notifiers passed; no terminal; stdin `/dev/null`. |
| systemd failure recovery and manual restart | Simulated SIGKILL triggered `Restart=on-failure`; replacement and `systemctl restart` served TLS. |
| `systemctl stop` with a pending notifier read | Exit **0**, unit inactive/success, all listeners closed. |
| Detached `nohup` process | Launching shell exited; explicit SIGHUP and periodic cleanup survived; TLS still served. |
| Detached process shutdown | SIGTERM logged shutdown completion and closed all listeners. |

The startup-error test exposed and fixed a race where delayed WebAPI database
initialization could bind after shutdown and keep a failed process alive.
The WebAPI listener now has a shared startup/stop lock and a background thread.

```bash
dotnet restore tests/ConnectionTls.Tests/ConnectionTls.Tests.csproj -p:TargetFrameworks=netcoreapp3.1
dotnet build tests/ConnectionTls.Tests/ConnectionTls.Tests.csproj -c Release -p:TargetFrameworks=netcoreapp3.1 --no-restore
dotnet tests/ConnectionTls.Tests/bin/Release/netcoreapp3.1/HBS.ConnectionTls.Tests.dll

dotnet restore tests/ConnectionTls.Echo/ConnectionTls.Echo.csproj -p:TargetFrameworks=netcoreapp3.1
dotnet build tests/ConnectionTls.Echo/ConnectionTls.Echo.csproj -c Release -p:TargetFrameworks=netcoreapp3.1 --no-restore
mkdir -p /tmp/hbs-try25-java
javac -d /tmp/hbs-try25-java tests/ConnectionTls.Tests/java/*.java
python3 tests/ConnectionTls.Tests/verify_tls_transport.py \
  --java "$(command -v java)" --classes /tmp/hbs-try25-java \
  --dotnet "$DOTNET_ROOT/dotnet" \
  --server-dll tests/ConnectionTls.Echo/bin/Release/netcoreapp3.1/ConnectionTls.Echo.dll
```

The Java sources under `tests/` are the archived bridge and test entry points,
used only to exercise the server. They are not an Android application patch.

Published-server tests (the TLS case requires a test CA and a localhost PFX):

```bash
python3 tests/smoke_connection_tls.py --publish bin/Release/netcoreapp3.1/try25-publish
export BOOM_GAME_TLS_PFX_PASSWORD=YOUR_TEST_PFX_PASSWORD
python3 tests/smoke_connection_tls.py --publish bin/Release/netcoreapp3.1/try25-publish \
  --tls-pfx /path/to/test-server.pfx --tls-cafile /path/to/test-ca.pem \
  --java "$(command -v java)" --bridge-classes /tmp/hbs-try25-java
```

Add `--no-web-api` to verify background lifetime with the WebAPI disabled.
These are transport/runtime checks; Android login and gameplay against live
databases remain deployment checks.

### Service and daemon test

The published DLL was also tested on **2026-10-25** using systemd **255** and
a real detached `nohup` job. Both modes had TLS enabled with temporary test
certificates. The service test checked raw/TLS game handshakes, WebAPI input
validation, both notifier ports, a 65536 file descriptor limit, automatic
restart after a simulated crash, manual restart, and clean stop. The daemon
test verified that the launcher shell had exited, the server had no controlling
terminal, explicit SIGHUP was ignored, and TLS still worked after periodic
cleanup. SIGTERM then completed normal shutdown.

The test used a **transient user service**, not an installed system-wide
deployment service. It stopped both processes and removed all temporary state
and private keys. No production service was installed or enabled. The host's
user manager has lingering disabled; automatic boot startup and survival after
the last login session ends were not part of the user-service test. An installed
system service with `WantedBy=multi-user.target` is the appropriate deployment
for boot startup.

Reproduce on this host from the repository root:

```bash
source /home/dev/codes/boom/workspace/issues/10.22/netcore3.1.env/linux.netcore3.1/ubuntu24-compat/env.sh
python3 tests/smoke_service_daemon.py \
  --publish bin/Release/netcoreapp3.1/try25-publish \
  --env-script /home/dev/codes/boom/workspace/issues/10.22/netcore3.1.env/linux.netcore3.1/ubuntu24-compat/env.sh
```

The test writes results to `/tmp/hbs-try25-service-daemon.json` and captures
the unit journal and daemon console in `/tmp/hbs-try25-service-daemon.log`.
The saved [verification result](TRY25_SERVICE_DAEMON_RESULTS.json) records the
tested DLL hash. `--output` and `--log` override those paths. Other Linux hosts
can use their own runtime environment or omit `--env-script` when the runtime
dependencies are already available. The test requires a reachable user systemd
manager and the `openssl` command.

The older `issues/10.23/service/hbs.service` points at the other branch's
`netcoreapp3.1/publish` directory. For this branch, its `WorkingDirectory` and
launcher server directory must point at `netcoreapp3.1/try25-publish`, and TLS
uses the `BOOM_GAME_TLS_*` variables described above.
