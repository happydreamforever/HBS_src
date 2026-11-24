# Build the .NET Core 3.1 / MongoDB server RPM

The package installs the full framework-dependent publish output under
`/opt/hbs-server`, a systemd service running as user `hbs`, and the
`/usr/bin/hbs-server` foreground launcher. Both launch
`/usr/bin/dotnet /opt/hbs-server/HBS.dll` with `/opt/hbs-server` as the working
directory. MongoDB is authoritative for accounts and mutable game/server state.

Packaging sources:

- [hbs-server.spec](packaging/rpm/hbs-server.spec)
- [hbs-server.service](packaging/rpm/hbs-server.service)
- [hbs-server.sh](packaging/rpm/hbs-server.sh)

See [BUILD_NETCORE31.md](docs/BUILD_NETCORE31.md) for the source build and
[MONGODB_PERSISTENCE.md](docs/MONGODB_PERSISTENCE.md) for persistence/imports.
`RPM_BUILD_GUIDE.md` and `Login-Register-Help.md` retain historical instructions;
their MySQL/Mono/.NET 8 setup is not the current package contract.

## Build prerequisites

Use an RPM build host with `rpmbuild`, `git` and the package
`dotnet-sdk-3.1`. The spec declares `BuildRequires: dotnet-sdk-3.1` and the
installed server requires `aspnetcore-runtime-3.1` (the ASP.NET Core 3.1
shared framework, which pulls in `dotnet-runtime-3.1`). The selected package repository
must provide those pinned versions and their native dependencies for the target
distribution; this package does not bundle a runtime or configure repositories.

Run these commands from a complete, committed checkout. `git archive` contains
committed files only, so uncommitted merge fixes are not included in the tarball.

```sh
mkdir -p ~/rpmbuild/{SPECS,SOURCES,BUILD,RPMS,SRPMS,BUILDROOT}
git archive --format=tar --prefix=hbs-server-1.0.0/ HEAD \
  | gzip > ~/rpmbuild/SOURCES/hbs-server-1.0.0.tar.gz
cp packaging/rpm/hbs-server.sh packaging/rpm/hbs-server.service ~/rpmbuild/SOURCES/
cp packaging/rpm/hbs-server.spec ~/rpmbuild/SPECS/
rpmbuild --define "_topdir $HOME/rpmbuild" -ba ~/rpmbuild/SPECS/hbs-server.spec
```

The spec builds from source using:

```sh
dotnet publish HBS.csproj -c Release --self-contained false \
  -p:UseAppHost=false -o rpm-publish
```

It copies the **entire** publish directory, including `HBS.dll`,
`HBS.runtimeconfig.json`, `HBS.deps.json`, dependency DLLs, `runtimes/` native
assets and published `Gamefiles/Config`. Copying only DLLs would omit files
required to launch and resolve runtime dependencies. A generated RPM file list
includes every published top-level file/tree; configuration and writable
compatibility directories receive separate package attributes.

Expected package output:

```text
~/rpmbuild/RPMS/x86_64/hbs-server-1.0.0-1.x86_64.rpm
~/rpmbuild/SRPMS/hbs-server-1.0.0-1.src.rpm
```

An apt-based cross-build host may require `rpmbuild --nodeps` because its SDK is
not registered in the RPM database. That only bypasses dependency checking at
build time; it does not supply a missing SDK or validate the resulting package
on the target distribution.

## Configure and run an installed package

On an appropriate RPM-based target, install the built RPM with its package
manager. Before starting it, configure
`/opt/hbs-server/Config/server.properties` with at least:

```properties
MongoConnectionString=mongodb://127.0.0.1:27017/?serverSelectionTimeoutMS=10000
MongoDatabaseName=ubsdb
ServerPort=9339
UseWebAPI=true
APIPort=9876
```

Use the actual deployment's Mongo endpoint/database and remaining settings.
MongoDB must be reachable at startup; an unreachable endpoint does not activate
a local JSON-save fallback. No MySQL schema or MySQL/MariaDB service is required
by this baseline. Existing local saves/credentials require the documented
explicit migration/import, not automatic startup import.

`Config/*` and the retained legacy `config.ucs` are installed with
`%config(noreplace)` so package upgrades preserve local configuration. Empty
`Saves/`, `Logs/`, `Library/` and `Patch/` compatibility/work directories remain
owned by `hbs`; player state remains in MongoDB rather than those local saves.

The unit is ordered after `network-online.target` and `mongod.service`, and wants
both. A remote Mongo deployment does not require a local mongod process, but
still requires network and database readiness. The application validates Mongo
availability itself. It runs with closed stdin and receives SIGTERM on stop.

```sh
sudo systemctl enable --now hbs-server
journalctl -u hbs-server -f
# Or run in the foreground:
hbs-server
```

The normal game listener remains raw TCP on `ServerPort`. Optional TLS uses the
separate `BOOM_GAME_TLS_*` environment contract described in
[GAME_TLS.md](docs/GAME_TLS.md); enabling it does not replace raw port 9339.

## Validation scope

No RPM was built, installed or deployed while updating these packaging files.
The merged application publish and runtime smoke checks are separate from RPM
package validation. On a build host with the tools available, first parse the
spec with `rpmspec -P packaging/rpm/hbs-server.spec`, build it, and inspect the
RPM's file/config/dependency lists before testing installation on a disposable
target. Neither a successful source publish nor spec parsing alone proves the
system package installs and upgrades correctly.
