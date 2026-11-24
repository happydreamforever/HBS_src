# HBS framework baseline

- The production server in `HBS.csproj` targets **.NET Core 3.1**
  (`netcoreapp3.1`) as an **ASP.NET Core 3.1** application
  (`Microsoft.NET.Sdk.Web`, `Microsoft.AspNetCore.App` shared framework,
  built and verified with SDK 3.1.200). This is the framework selected for main
  and future work. Keep production code/API usage compatible with that runtime
  and with ASP.NET Core 3.1 APIs (no `WebApplication`/minimal-API hosting from
  6.0+). A framework change requires an explicit user request.
- Server architecture: `Program` builds a Generic Host (`UCS.Hosting`). The raw
  game gateway, the optional additional TLS listener and the READY/admin-chat
  notifiers run as `GameServerHostedService`; the WebAPI (`UCS.WebAPI`, MVC
  controllers) and the optional patch file server each run as their own
  Kestrel host inside `OptionalWebHostService`, so a port conflict there is
  logged and never takes the game gateway down. Keep it that way: do not put
  game transports on Kestrel and do not make an HTTP bind failure fatal.
- Support Visual Studio 2019 builds. File-scoped namespaces and record structs
  use C# 10 through the private Roslyn 4.0.1 compiler package on VS2019/SDK3.1;
  do not introduce C# 11/12-only syntax. The older IDE parser can still display
  C# 10 editor diagnostics even when the packaged compiler builds successfully.
- Default build/publish commands must produce the Core 3.1 server, without
  selecting a .NET Framework or .NET 8 server target.
- Modern SDK test hosts do not change the production framework. Verify runtime
  compatibility changes with the genuine 3.1 SDK/runtime as well as relevant
  regression tests.
- Preserve MongoDB as the authoritative mutable store and fail startup when it
  is unavailable. Local Config/Gamefiles are external assets; local Saves are
  not a player-state fallback.
- Preserve the existing raw game listener and optional additional TLS listener
  configured by `BOOM_GAME_TLS_*`. Do not silently change existing clients to a
  different TLS port/protocol contract during framework maintenance.
