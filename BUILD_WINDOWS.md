# Build and run HBS on Windows

The default server target is **.NET Core 3.1 / x64**. `dotnet build HBS.csproj -c Release`
builds `HBS.dll` under `bin/Release/netcoreapp3.1`; the production application
requires the **ASP.NET Core 3.1 runtime** (`Microsoft.AspNetCore.App` 3.1, which
includes the .NET Core 3.1 runtime; the "Hosting Bundle" is not needed because
the server is a console host, not an IIS site). A newer SDK can build that target
without changing its runtime requirement.

## Visual Studio 2019

Install Visual Studio 2019 with the .NET development tools and the **Windows x64
.NET Core SDK 3.1.426**. Open `HBS.sln`, select Release, and build HBS.
`Directory.Build.props` selects the build-only Roslyn 4.0.1 toolset for VS MSBuild
and SDK 3.1, allowing the existing C# 10 source to compile. VS2019's editor still
uses its older parser, so file-scoped namespaces and other C# 10 syntax can show
editor errors even when the build succeeds. See
[the compiler and packaging notes](docs/PORTABLE_BUILD.md).

The .NET Framework 4.8 Developer Pack is not required for the default Core build.
The independent .NET 8 regression hosts require their own newer SDK; they are
not the production application's runtime.

## Publish and start

From a PowerShell session in the server checkout:

```powershell
dotnet --list-sdks
dotnet --list-runtimes
dotnet restore HBS.csproj
dotnet build HBS.csproj -c Release --no-restore
dotnet publish HBS.csproj -c Release --self-contained false -p:UseAppHost=false -o bin/Release/netcoreapp3.1/publish
Set-Location .\bin\Release\netcoreapp3.1\publish
dotnet .\HBS.dll
```

Before starting, configure the publish directory's `Config/server.properties`
with the correct `MongoConnectionString`, `MongoDatabaseName`, listener ports
and API settings. MongoDB is mandatory and is checked before game traffic is
accepted. Do not start a second writer against an existing production database
as a deployment test.

Use the complete publish directory: `HBS.dll`, `HBS.runtimeconfig.json`,
`HBS.deps.json`, dependency DLLs, `runtimes/`, `Config/` and `Gamefiles/`.
Start from that directory because configuration and immutable game assets resolve
relative to the working directory. A missing `Config/server.properties` is
seeded when publishing; an existing runtime copy is preserved.

## Existing accounts and mutable state

Player, home, alliance, replay and other mutable state are stored in MongoDB.
Updating binaries does not convert or replace that schema. Preserve the intended
MongoDB connection/database and deployment configuration. Copying old local
`Saves/` files does **not** restore accounts or make them runtime authority.
A legacy import is a separate explicit operation; follow
[the MongoDB persistence guide](docs/MONGODB_PERSISTENCE.md) with backups and the
old writer stopped. The application's import arguments are also available from
the Core assembly, for example `dotnet HBS.dll --import-json-to-mongo <legacy-root>`.

## Listeners and TLS

Raw game TCP remains on `ServerPort` (normally 9339). The optional additional
TLS listener normally uses **19339**, configured by `BOOM_GAME_TLS_*`
environment variables. It does not replace raw TCP. WebAPI and notifier listeners
are separate; notifier defaults remain 9877 and 9878. See
[GAME_TLS.md](docs/GAME_TLS.md) for certificate configuration and verification.

The historical `GameTlsEnabled` / `GameTlsCertificatePath` properties configure a
different transport design and do not enable the active additional listener.

For Windows single-file apphost options, including framework-dependent and
self-contained deployment, see [PORTABLE_BUILD.md](docs/PORTABLE_BUILD.md).
For CLI/Linux setup and regression commands, see
[BUILD_NETCORE31.md](docs/BUILD_NETCORE31.md).
