# Portable .NET Core 3.1 builds and Visual Studio 2019

The default production target is `netcoreapp3.1`. A portable deployment still
needs its external game/configuration assets and authoritative MongoDB database.
Changing the package shape does not turn local `Saves/` into runtime storage.

## Windows x64 framework-dependent single file

From the repository root:

```powershell
dotnet publish HBS.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true
```

Output is normally `bin/Release/netcoreapp3.1/win-x64/publish/`. The Windows
`HBS.exe` here is a Core apphost/bundle; it is not the former .NET Framework
executable. A matching **x64 ASP.NET Core 3.1 runtime** (`Microsoft.AspNetCore.App`,
which includes the .NET Core 3.1 runtime) must be installed on the target machine.

## Windows x64 self-contained single file

.NET Core 3.1 also supports bundling a self-contained application:

```powershell
dotnet publish HBS.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true
```

This form includes the selected runtime, so that machine does not need a
separately installed .NET Core runtime. The target OS/architecture and native
prerequisites must still match the chosen RID.

In .NET Core 3.1, single-file deployment extracts bundled dependencies before
execution. Do not rely on the non-extracting behavior of later runtime versions
or on a fixed bundle size/extraction directory. Verify startup under the actual
SDK/runtime combination being deployed.

## External assets and current state

Deploy and verify the whole publish directory:

| Item | Purpose |
| --- | --- |
| `HBS.exe` | The RID-specific apphost/single-file bundle. |
| `Config/` | Runtime configuration and immutable fallback assets, resolved from the working directory. |
| `Gamefiles/` | CSV/content/level assets resolved from the working directory. |
| Certificate material | External PFX when additional TLS is enabled; its password is supplied through the environment. |

`Config/` and `Gamefiles/` must exist next to the launched deployment and remain
accessible through its working directory. Confirm their required files exist in
the staged output after publishing; a bundle by itself does not satisfy this
application's relative-file contract. A fresh publish seeds
`Config/server.properties`; preserve the intended runtime copy during updates.
Run `HBS.exe` with the deployment directory as the working directory.

Player saves, accounts, alliances and mutable game records remain in MongoDB.
Use the intended database connection and stop the previous writer before an
update. Legacy data imports are explicit operations, documented in
[MONGODB_PERSISTENCE.md](MONGODB_PERSISTENCE.md); copying `Saves/` files is not a
restore or migration.

For a framework-dependent folder containing `HBS.dll` and its runtime/dependency
files instead of a single bundle, use the commands in
[BUILD_NETCORE31.md](BUILD_NETCORE31.md).

## Visual Studio 2019

Open `HBS.sln` in VS2019 with the .NET development tools and SDK 3.1.426 installed.
The project builds C# 10 source through the private Roslyn 4.0.1 compiler package
selected by `Directory.Build.props` for full-framework MSBuild/SDK 3.1. Modern
CLI SDKs use their own compatible compiler.

The packaged compiler changes the build, not the VS2019 editor parser. Its
older editor can show C# 10 syntax as errors and offer incomplete IntelliSense
while the build succeeds. Rewriting the source to older syntax is not required
for this build route. The independent .NET 8 regression projects use their own
newer SDK and are not part of the production runtime requirement.
