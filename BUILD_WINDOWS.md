# Build and Run on Windows (`HBS_src`)

## Prerequisites

1. Install the **.NET Framework 4.8 Developer Pack** or a recent Visual Studio/MSBuild toolchain.
2. Use `x64` Windows.

## Verify SDK

```powershell
dotnet --list-sdks
```

You need a toolchain that can build `net48` projects.

## Build

```powershell
cd D:\Test\Boom\Boom_Server_Client_Source\HBS_src
dotnet restore HBS.csproj
dotnet build HBS.csproj -c Release -f net48
```

## Runtime config

- Edit `Config/server.properties` before running.
- Ensure these runtime data files exist (included in this repo):
  - `Config/test_values.json`
  - `Config/alliance_stream.json`
  - `Config/inbox.json`
  - `Config/top_global_players.json`
  - `Config/replay.json`
- New optional reconstruction toggles:
  - `UseReconstructionEnvelope=false`
  - `UseReconstructionLoginRoundtrip=false`
  - `UseReconstructionPlainAuth=true`
  - `UseReconstructionPlainPostAuth=true`
  - `enableBaseCommand=true`
  - `startDebugCommand=false`

## Run

```powershell
dotnet run --project HBS.csproj -c Release -f net48
```

Or run compiled output directly:

```powershell
.\bin\Release\net48\HBS.exe
```

## Notes

- For the .NET Core 3.1 DLL build and try_25 TLS listener, follow
  [TRY25_TLS_NETCORE31.md](docs/TRY25_TLS_NETCORE31.md).
- SDK 3.1 builds use the private build-only Roslyn 4.0.1 package for C# 10.
- Package/dependency DLLs are local references in project root (`EPPlus.dll`, `EntityFramework.dll`, etc.), and are copied into build output.
