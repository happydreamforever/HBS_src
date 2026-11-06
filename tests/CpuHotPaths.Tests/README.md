# CPU regression checks

This executable compiles the actual server source into a .NET 8 test host. It does
not start the server, connect to MongoDB or modify player data. Production still
targets .NET Framework 4.8; build `HBS.csproj` separately to check that target.

```sh
dotnet restore tests/CpuHotPaths.Tests/CpuHotPaths.Tests.csproj
dotnet run --project tests/CpuHotPaths.Tests/CpuHotPaths.Tests.csproj -c Release --no-restore
dotnet build HBS.csproj -c Release
```

The assertions cover exhausted grids, invalid dimensions, bounds checks, a scarce
free position missed by random trials, shortest active construction selection and
the two-sample CPU report. A deterministic RNG throws after 3,000 calls so a
regression to the original infinite placement loop fails without hanging the test.

The executable also reports builder-selection timings and zlib levels 1, 6 and 9
on a synthetic home-shaped JSON fixture. Compression round trips are checked.
These timings describe this fixture and test runtime, not production capacity.

`--baseline` is a manual comparison mode for an isolated copy with the original
placement and builder-selection implementations restored. It reports their
failures instead of enforcing the fixed behavior. It is not a separate copy of
the old implementations and is not the regression command above.

See [the CPU investigation](../../docs/CPU_PERFORMANCE.md) for the recorded
before/after results and the limitations of the measurements.
