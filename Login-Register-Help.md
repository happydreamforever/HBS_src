# Login / Register Help

> Historical guide: the MySQL account store and setup below have been replaced
> by MongoDB-authoritative persistence. Current build/runtime instructions are in
> [BUILD_NETCORE31.md](docs/BUILD_NETCORE31.md) and
> [MONGODB_PERSISTENCE.md](docs/MONGODB_PERSISTENCE.md).
> The current HTTP login and registration endpoints have no application rate limit.

End-to-end guide for the HTTP login system grafted on top of the original
Boom Beach private-server codebase. Covers what was added, how it works,
how to build and run on Windows, and how to troubleshoot.

---

## 1. What this adds

The original server only had the game's TCP protocol (port 9339) with the
anonymous-device-account flow: a fresh client sends `UserID=0`, server
allocates a new ID, sends it back, client persists it locally. No way for
two players on different devices to use the same account, no real
username/password, no DB persistence of credentials.

This branch adds:

- **HTTP `/api/register` and `/api/login`** on a second port (default 88)
- **`users` table in MySQL** with bcrypt-style PBKDF2 password hashing
- **IP-pairing bridge**: when the launcher logs a user in over HTTP, the
  server remembers `IP → (playerId, passToken)` for 120 s. When a game
  TCP connection arrives from the same IP, the server substitutes those
  credentials regardless of what the client had cached locally
- A small Android launcher app (`boom-sm-launcher/` in the client repo)
  with login/register UI

The original game protocol is untouched — same libsodium-encrypted
`10101 Authentication`, same post-auth message burst.

---

## 2. Architecture in one picture

```
[ Phone ]                                        [ Server PC ]
                                                  ─────────────
  BoomSm Launcher (Kotlin/Compose)
       │
       │ POST http://server:88/api/login            ┌─────────────┐
       │  { username, password }                 →  │ WebAPI :88  │
       │                                            │ AuthService │
       │ 200 { playerId, passToken, username }   ←  │ +Mysql users│
       │                                            └─────┬───────┘
       │                                                  │
       │ also records  IP → (playerId, token)             │
       │           in PendingLoginCache (120 s TTL)       │
       ▼                                                  │
  Intent → com.supercell.boombeach.GameApp                │
       │                                                  │
       │ Boom Beach native code (libg.so) starts          │
       │ TCP connect, sends 10101 Authentication          │
       │   (UserID=0 first time, or cached UserID)        │
       │                                                  │
       │                                            ┌─────▼───────┐
       │                                            │ Game :9339  │
       │                                            │ CheckClient │
       │                                            │   ↓         │
       │                                            │ if pairing  │
       │                                            │ for this IP │
       │                                            │ → use it    │
       │                                            │ else use    │
       │                                            │   what game │
       │                                            │   sent      │
       │                                            └─────┬───────┘
       │ 20104 Authentication_OK { playerId, token } ←────┘
       │ + AvatarStream, OwnHomeData, etc.
       ▼
  Game shows base for the right player
```

---

## 3. What changed in the server code

All changes are layered on top of the original UCS-derived codebase
(`/path/to/Boom_Server_Client/HBS_src/`). Zero `Reconstruction.Protocol`
references. Zero `UseReconstruction*` flags.

### New files

| File | Purpose |
|---|---|
| `UCS.Database/Schema.sql` | DDL for `ubsdb.users` (id, username, password_hash, pass_token, created_at, last_login_at). AUTO_INCREMENT starts at 100000 so it doesn't collide with legacy `Saves/pp/*.json` ids. |
| `UCS.Database/AuthRepository.cs` | Register / Login / VerifyToken over raw `MySqlCommand`. Uses the bundled **MySql.Data.dll** provider. |
| `UCS.Helpers/PasswordHasher.cs` | PBKDF2-HMACSHA256, 100k iterations, 16-byte salt, 32-byte hash. Stored as `PBKDF2-SHA256$iters$salt$hash`. |
| `UCS.Helpers/PendingLoginCache.cs` | `ConcurrentDictionary<ip, (playerId, token, expiresAt)>` with 120 s TTL. `Record(ip,...)` on HTTP login success; `TryConsume(ip,...)` from the game TCP auth path. |
| `UCS.WebAPI/AuthService.cs` | Handles `POST /api/register` and `POST /api/login`. Validates the JSON body, calls `AuthRepository`, calls `PendingLoginCache.Record()` on success, and provisions starting player state at registration time. |
| `Config/server.properties` | Runtime config shipped in the repo. Includes the new `MysqlConnectionString` key and `APIPort=88`. |

### Modified files

| File | Change |
|---|---|
| `HBS.csproj` | Targets **`.NET Framework 4.8`** (`net48`) and uses the bundled `MySql.Data.dll` / `EntityFramework.dll` references. |
| `UCS.WebAPI/API.cs` | Routes `POST /api/register` and `POST /api/login` to `AuthService`. Listener prefix changed from `http://*:N/` to `http://+:N/` to match the `netsh add urlacl url=http://+:N/` namespace (mixing `*` and `+` causes `503 Service Unavailable`). URL parser strips `https?://` and drops empty path segments (so trailing slashes don't break dispatch). Bind failure prints the exact `netsh add urlacl` commands to fix it. |
| `UCS.Packets.Messages.Client/Authentication.cs` | `CheckClient()` always consults `PendingLoginCache` **first** (even when the client sent a non-zero `UserID`), so a fresh launcher login overrides the game's cached identity. Falls through to the original `NewUser()` / existing-account paths if no pairing. |
| `UCS.Logic/ClientAvatar.cs` (`LoadFromJSONHBSimple`) | Missing save file no longer marks the account banned — it now creates a fresh save from the `starting_pp.json` template with the requested ID. The "corrupted JSON" path is unchanged (still treats as banned). |
| `UCS.Logic.Manager/HomeBaseManager.cs` | `Directory.CreateDirectory("Saves/level")` before the `File.Copy` template fallback. Also catches `DirectoryNotFoundException` defensively. |
| `UCS.Core/ObjectManager.cs` | `Directory.CreateDirectory("Saves/pp")` before scanning for max player id. Path string normalized from `"Saves\\pp"` to `"Saves/pp"`. |
| `UCS.Core/Logger.cs` | Auto-creates `Logs/` directory on first write. |
| `UCS/Program.cs` | Wraps `GetConsoleWindow` / `SetWindowLong` / `SetLayeredWindowAttributes` in `OperatingSystem.IsWindows()` so the build runs on Linux too. |
| `UCS.Packets.Messages.Server/AvatarStreamMessage.cs` | Reads `AvatarStreamEntry_test` from `Config/test_values.json`. **Falls back to `int(0)` (single zero-count int32) when the JSON entry is empty.** The original sent zero bytes which crashed the client's parser. |
| `UCS.Packets.Messages.Server/MegabaseEventInfoMessage.cs` | Same JSON-with-int(0)-fallback pattern. |
| `UCS.Packets.Messages.Server/CoopMissionDataMessage.cs` | Same JSON-with-int(0)-fallback pattern. |

### Why the message fallbacks matter

`AvatarStreamMessage`, `MegabaseEventInfoMessage`, and `CoopMissionDataMessage`
all used `TestValueManager.ReadJToken(jObject[key])` against keys whose
test config shipped as `[]` (empty array). That produced **zero bytes
after the message header**, which made the game's native parser read
junk for the entry-count field and dereference a null pointer in
`libhoudini.so`. The fix is to fall back to a single `int32(0)` —
protocol-correct shape for "zero entries / no event / no mission" and
matches the `int(count) + entries` pattern `AllianceStreamMessage` uses.

When you populate `Config/test_values.json` with real entry payloads,
the JSON path wins; the `int(0)` is only the empty-config fallback.

---

## 4. What the client repo has

Two distinct pieces in `boom-sm-client`:

1. **`boom-sm-launcher/`** — separate Android app, Kotlin + Jetpack
   Compose. Login/Register tabs, confirm password on Register, settings
   screen for server URL. Persists credentials to DataStore. "Launch
   game" button starts `com.supercell.boombeach.GameApp` via Intent.
   Login is required on every cold start; only the last username is
   pre-filled.

2. **`boom-sm-client-apktool/`** — decompiled game APK tree. Contains
   the in-APK `LoginActivity` (smali at
   `smali/com/boomsm/login/{LoginActivity,AuthTask,AuthResult}.smali`)
   so the game APK itself shows the login screen when launched. This is
   what gives you a **single icon on the home screen** instead of two
   separate apps.

You can use either or both — they reach the same `/api/register` /
`/api/login` endpoints on the server. The in-APK version is the
recommended UX for a single-icon install.

---

## 5. Build and run the server on Windows

### Prerequisites

- **.NET Framework 4.8 Developer Pack** or a recent Visual Studio/MSBuild toolchain.
- **MySQL or MariaDB** running locally (or any host you can reach).
  XAMPP works fine — the bundled MariaDB on `localhost:3306` is what
  this guide assumes.

### One-time setup

```cmd
git clone https://github.com/happylucktomorrow/boom-sm-server.git
cd boom-sm-server

REM Apply the users-table schema once
mysql -uroot ubsdb < UCS.Database\Schema.sql

REM Open port 88 for the WebAPI (Admin cmd, ONCE):
netsh http add urlacl url=http://+:88/ user=Everyone
netsh http add urlacl url=http://+:88/api/ user=Everyone

REM Optionally open Windows Firewall for inbound 88 + 9339 (Admin cmd):
netsh advfirewall firewall add rule name="BoomSm WebAPI 88"  dir=in action=allow protocol=TCP localport=88
netsh advfirewall firewall add rule name="BoomSm Game 9339"  dir=in action=allow protocol=TCP localport=9339
```

If your MySQL credentials differ, edit `Config\server.properties`:

```ini
MysqlConnectionString=server=localhost;port=3306;user id=root;password=YOURPASS;CharSet=utf8mb4;database=ubsdb
```

### Build

```cmd
dotnet restore
dotnet build HBS.csproj -c Release
```

### Run

```cmd
bin\Release\net48\HBS.exe
```

Expected startup lines:

```
[UBS]    CSV Tables have been successfully loaded. (17)
[UBS]    HBSimple Database has been successfully loaded.(N players)
[UBS]    UBS has been started on 0.0.0.0:9339 in N Milliseconds !
[UBS]    The WebAPI has been started on '88'
```

The two ports it listens on:

| Port | Protocol | Purpose |
|---|---|---|
| 9339 | TCP | Game protocol (libsodium-encrypted) |
| 88 | HTTP | WebAPI: `/api/register`, `/api/login`, `/api/player/{id}`, `/api/` (stats) |

### Quick sanity test from a second cmd

```cmd
curl -X POST http://localhost:88/api/register ^
  -H "Content-Type: application/json" ^
  -d "{\"username\":\"testuser\",\"password\":\"hunter22\"}"
```

Expected: `{"playerId":100001,"passToken":"...","username":"testuser"}`.

If you get `<!DOCTYPE HTML ... Service Unavailable`, the URL ACL isn't
registered or the dotnet listener didn't bind — see § 9.

---

## 6. Build and run the client on Windows

The client repo has two artifacts. The recommended flow is the in-APK
LoginActivity (single icon).

### Prerequisites

- **Android Studio** (latest stable) **or** the CLI Android SDK
  build-tools 34.0.0+ and JDK 17+.
- **apktool** ≥ 2.9 — comes with the parent project at
  `D:\Test\Boom\Work\apktool_windows\apktool.bat`.
- The signing keystore at `D:\Test\Boom\Work\signing.keystore`
  (password: `password`).
- ADB on PATH (from Android SDK platform-tools).

### Build the game APK with in-APK login

```cmd
cd D:\Test\Boom\Work\boom-sm-client
git pull

REM Edit the server URL ONCE per network setup
notepad boom-sm-client-apktool\res\values\strings.xml
REM   Find the line:
REM     <string name="boomsm_server_url" translatable="false">http://10.0.2.2:88</string>
REM   Change to e.g. http://192.168.1.42:88 for a real phone on Wi-Fi.

REM Build + sign + install in one go:
build.bat run
```

`build.bat` runs:

1. `apktool b boom-sm-client-apktool -o boombeach_login_unsigned.apk`
2. `zipalign -f -p 4 boombeach_login_unsigned.apk boombeach_login_aligned.apk`
3. `apksigner sign --ks signing.keystore --out boombeach_login_signed.apk boombeach_login_aligned.apk`
4. `adb install -r boombeach_login_signed.apk`
5. `adb shell am start -n com.horsebean.bb/com.boomsm.login.LoginActivity`

After install, the **Boom Beach** icon on the phone goes straight to
the login screen.

### `build.bat` subcommands

| Command | Effect |
|---|---|
| `build.bat` | Rebuild + sign → `boombeach_login_signed.apk` |
| `build.bat install` | Above + `adb install -r` |
| `build.bat run` | Above + launches `LoginActivity` |
| `build.bat clean` | Removes intermediate `_unsigned` / `_aligned` APKs |

To skip the keystore password prompts on every build:

```cmd
set BOOMSM_KS_PASS=password
build.bat run
```

### Build the standalone launcher app (optional)

If you also want the separate-icon launcher (`com.boomsm.launcher`),
either open `boom-sm-client/boom-sm-launcher/` in Android Studio, or:

```cmd
cd D:\Test\Boom\Work\boom-sm-client\boom-sm-launcher
gradlew.bat :app:assembleDebug
adb install -r app\build\outputs\apk\debug\app-debug.apk
```

The launcher reads `serverUrl` from a per-app DataStore (set in the
in-app Settings screen the first time).

---

## 7. Configuration knobs

### `Config/server.properties`

| Key | Default | Notes |
|---|---|---|
| `ServerPort` | `9339` | Game TCP port |
| `APIPort` | `88` | WebAPI HTTP port. Requires URL ACL on Windows (§ 9). |
| `UseWebAPI` | `true` | Must be true for the auth endpoints to start |
| `MysqlConnectionString` | `server=localhost;port=3306;user id=root;password=;...` | Used by `AuthRepository` |
| `ClientVersion` | `30.125` | Must match what the client sends in `10101 Authentication` or the server replies error code 8 |
| `LogLevel` | `1` | 0 silent / 1 console+file / 2 verbose |
| `MaxOnlinePlayers` | `200` | |
| `enableBaseCommand` | `true` | In-game debug commands |
| `startDebugCommand` | `false` | |

### `Config/test_values.json`

Payload templates for messages that don't have full serializers in the
codebase. The server reads the named key, encodes it to bytes via
`TestValueManager.ReadJToken`, and appends to the message body. Keys
used by the post-auth burst:

| Key | Message |
|---|---|
| `AvatarStreamEntry_test` | `AvatarStreamMessage` |
| `MegabaseEventInfoMessage_test` | `MegabaseEventInfoMessage` |
| `CoopMissionDataMessage_test` | `CoopMissionDataMessage` |
| `OwnHomeDataMessage_end` | tail of `OwnHomeDataMessage` |
| `ClientAvatar_end` | tail of avatar encoding inside OwnHomeData |

The three test messages fall back to `int(0)` if their key is missing
or `[]`. The others append whatever is there (or nothing if empty —
which is fine because they're at the end of a longer real payload).

### `res/values/strings.xml` (in-APK login)

The server URL the game's `LoginActivity` POSTs to. Edit this once per
network setup before rebuilding the APK:

```xml
<string name="boomsm_server_url" translatable="false">http://10.0.2.2:88</string>
```

| Phone is | URL |
|---|---|
| Android Studio emulator | `http://10.0.2.2:88` |
| Real phone on same Wi-Fi as server | `http://<server-LAN-IP>:88` |
| Real phone over USB (`adb reverse tcp:88 tcp:88`) | `http://127.0.0.1:88` |
| Production over TLS | `https://yourserver.example.com` (needs TLS terminator in front) |

---

## 8. The login flow end to end

1. User opens **Boom Beach** on phone → `LoginActivity` shows.
2. User enters username + password → taps **Log in** (or **Register**).
3. `AuthTask` POSTs JSON to `http://<server>:88/api/login`.
4. Server's `AuthService.DoLogin`:
   - Validates username regex `[A-Za-z0-9_.-]{3,32}` and password length.
   - Looks up `users.username` in MySQL.
   - PBKDF2-verifies the password against the stored hash.
   - Returns `{playerId, passToken, username}`.
   - Records `clientIP → (playerId, passToken)` in
     `PendingLoginCache` (120 s TTL).
5. `LoginActivity` saves the credentials to `SharedPreferences` and
   `startActivity(com.supercell.boombeach.GameApp, extras=...)`.
6. Game's native code starts, libsodium-encrypts a `10101 Authentication`
   with **whatever it had cached** (UserID=0 on first ever launch, or
   a previously-bound UserID).
7. Server's `Authentication.CheckClient`:
   - **Always checks `PendingLoginCache.TryConsume(clientIP)` first.**
   - If a pairing is found → uses `(pairedId, pairedToken)`, calls
     `LogUser` as that player. Logs:
     `Authentication: claimed pending HTTP login for IP X.X.X.X -> PlayerID N`
   - Otherwise → falls through to existing-account or `NewUser()`.
8. Server sends `Authentication_OK` and the post-auth burst:
   - `AvatarStreamMessage`
   - `OwnHomeDataMessage`
   - `AllianceStreamMessage`
   - `MegabaseEventInfoMessage`
   - `IntelMessage`
   - `MaintenanceInboundMessage`
   - `OnlineProtectionTimeRunningOutMessage`
   - `CoopMissionDataMessage`
9. Game decodes them, draws the base. `KeepAliveMessage (10108)`
   starts cycling every ~5 s — proof the session is alive.

---

## 9. Troubleshooting

### Server: `WebAPI failed to bind http://+:88/: ...`

URL ACL not registered for this port, or another process owns it.
From an **Admin cmd**, run:

```cmd
netsh http add urlacl url=http://+:88/ user=Everyone
netsh http add urlacl url=http://+:88/api/ user=Everyone
```

Note the **`+`** (strong wildcard). The server binds `http://+:N/`. If
you ever did `netsh add urlacl url=http://*:N/` instead, that's the
wrong namespace — HTTP.SYS will return `503 Service Unavailable` while
your dotnet listener appears to start fine.

Check existing reservations:

```cmd
netsh http show urlacl | findstr :88
```

To remove a wrong one:

```cmd
netsh http delete urlacl url=http://*:88/
```

### Server: `Unable to connect to any of the specified MySQL hosts`

MySQL isn't running, or `MysqlConnectionString` is wrong. Test from
the same machine:

```cmd
mysql -uroot ubsdb -e "SELECT COUNT(*) FROM users;"
```

If that fails, fix the connection details before restarting the server.

### Client: `JSONException: Value <!DOCTYPE of type java.lang.String cannot be converted to JSONObject`

The phone hit HTTP.SYS's 503 page or some other web server's HTML page
instead of the dotnet listener. Either:
- Server isn't actually listening on the configured port (see above)
- The phone's `boomsm_server_url` points at the wrong IP / port
- A different webserver (XAMPP Apache, IIS) is hijacking the port

Sanity-check from the server PC:

```cmd
curl -X POST http://localhost:88/api/register -H "Content-Type: application/json" -d "{\"username\":\"smoke\",\"password\":\"hunter22\"}"
```

If that returns JSON, the server is fine and the client URL is wrong.
If that returns DOCTYPE, fix the server.

### Game crashes after `Authentication_OK` with `SIGSEGV at 0x8`

This was the bug that triggered the `test_values.json` fallback work
in § 3. If it re-appears, a different post-auth message is now broken.
To isolate: re-enable the bisect mode (comment out everything after
`new Authentication_OK(...).Send();` in `Authentication.LogUser()`) and
re-enable one at a time. Once you find the offender, check whether it
reads `TestValueManager.ReadJToken(...)` against an empty JSON array
and apply the same fallback pattern.

### Game shows ban dialog ("您的账号现已被永久封禁") on a brand-new account

Save file was missing and the loader's pre-fix behavior marked it
banned. Pull the latest server (`9ba4780` and later) — the fixed
`LoadFromJSONHBSimple` now creates a clean save from the template
instead of falsely banning.

### Wrong PlayerID in game after launcher login

The IP-pairing fired but the game's cached identity won. Confirm by
looking for this line in the server log:

```
Authentication: claimed pending HTTP login for IP X.X.X.X -> PlayerID N (overriding client UserID=M)
```

If you see it, IP-pairing did override. If you don't, the IPs didn't
match — likely because launcher and game went through different
network paths (one over Wi-Fi, one over cellular; or a reverse-proxy
stripped the client IP and the server sees the proxy IP instead).

For the launcher-and-game-on-same-phone case the IPs always match, so
this should "just work."

### "Same UserID for two different users"

Caused by `CheckClient` previously gating IP-pairing behind
`UserID <= 0 || UserToken == ""`. Fix is in `541d7f8` and later — the
cache is now consulted unconditionally.

---

## 10. Database

### Schema

`UCS.Database/Schema.sql`:

```sql
CREATE TABLE users (
    id            BIGINT       NOT NULL AUTO_INCREMENT,
    username      VARCHAR(64)  NOT NULL,
    password_hash VARCHAR(255) NOT NULL,
    pass_token    VARCHAR(64)  NOT NULL,
    created_at    DATETIME     NOT NULL DEFAULT CURRENT_TIMESTAMP,
    last_login_at DATETIME     NULL,
    PRIMARY KEY (id),
    UNIQUE KEY uq_users_username (username)
) ENGINE=InnoDB AUTO_INCREMENT=100000 DEFAULT CHARSET=utf8mb4;
```

### Reset users for a clean test

```cmd
mysql -uroot ubsdb -e "TRUNCATE users;"
del /Q D:\Test\Boom\Work\boom-sm-server\Saves\pp\1*.json
del /Q D:\Test\Boom\Work\boom-sm-server\Saves\level\1*.json
```

(Only files matching `1*.json` — i.e. IDs ≥ 100000 from HTTP-registered
accounts. Lower-numbered IDs are legacy anonymous device accounts.)

### Inspect users

```cmd
mysql -uroot ubsdb -e "SELECT id, username, created_at, last_login_at FROM users ORDER BY id DESC LIMIT 10;"
```

---

## 11. Notes and limitations

- **No HTTPS.** The HTTP listener serves plain HTTP. Anyone on the
  network can sniff passwords in transit. For LAN dev this is fine; for
  anything else put nginx with TLS in front.
- **No HTTPS means no client-IP rewrite.** If you do add a TLS
  terminator (nginx / Caddy / IIS), it'll appear as the source IP to
  the dotnet server, and `PendingLoginCache` will pair all phones to
  that single IP — defeating the purpose. Configure the proxy to send
  `X-Forwarded-For` and read it in `AuthService.DoLogin/DoRegister`
  before calling `PendingLoginCache.Record`.
- **120 s TTL** on the pairing cache. If the launcher takes longer
  than 2 minutes between the HTTP login and the game's TCP connect,
  the pairing expires and the game falls back to its cached identity.
  Tweak the `Ttl` field in `UCS.Helpers/PendingLoginCache.cs` if
  needed.
- **No password reset / forgot-password.** Out of scope for this
  branch. A simple "delete from users where username=..." is the
  manual workaround.
- **Player save files (`Saves/pp/*.json`, `Saves/level/*.json`) are
  still on disk, not in MySQL.** Only credentials live in the DB.
  Migrating game state to MySQL is a separate effort (the `Player`
  table in `UCS.Database/Mysql.cs` is the existing-but-dormant
  scaffolding for it).
