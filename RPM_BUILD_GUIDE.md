# Build & Run HBS Server as an RPM

> Historical guide: the .NET 8/Mono/MySQL instructions below describe an older
> setup. For the current .NET Core 3.1/MongoDB baseline, use
> [BUILD_RPM.md](BUILD_RPM.md), [BUILD_NETCORE31.md](docs/BUILD_NETCORE31.md) and
> [MONGODB_PERSISTENCE.md](docs/MONGODB_PERSISTENCE.md).

Packages the server into an `hbs-server` RPM: compiled binaries + game data
under `/opt/hbs-server`, a systemd service running as the unprivileged `hbs`
user, and a `hbs-server` CLI launcher for foreground runs.

Packaging sources: [`packaging/rpm/`](packaging/rpm/)

## Prerequisites

- `rpmbuild` (`rpm-build` on Fedora/RHEL, or `rpm` on Debian/Ubuntu)
- .NET SDK 8.0+ (`dotnet-sdk-8.0`; needed for `dotnet restore` + `dotnet build`)
- `git` (source tarball is generated with `git archive`)
- A target **RPM-based** host for install (Fedora, RHEL, Rocky, Alma, Amazon Linux, openSUSE)

## Build the RPM

```bash
cd /home/ubuntu/codes/top/Boom-sm/HBS_src

# 1. Create the standard rpmbuild tree
mkdir -p ~/rpmbuild/{SPECS,SOURCES,BUILD,RPMS,SRPMS,BUILDROOT}

# 2. Create source tarball from committed tree
#    (bin/, obj/, Logs/, Saves/ are gitignored and correctly excluded)
git archive --format=tar --prefix=hbs-server-1.0.0/ HEAD \
  | gzip > ~/rpmbuild/SOURCES/hbs-server-1.0.0.tar.gz

# 3. Copy packaging helpers
cp packaging/rpm/hbs-server.sh \
   packaging/rpm/hbs-server.service \
   ~/rpmbuild/SOURCES/
cp packaging/rpm/hbs-server.spec ~/rpmbuild/SPECS/

# 4. Build the RPM
rpmbuild --define "_topdir $HOME/rpmbuild" -ba ~/rpmbuild/SPECS/hbs-server.spec
```

On **Debian/Ubuntu** (cross-build), add `--nodeps` because apt-installed
packages aren't in the RPM database:

```bash
rpmbuild --define "_topdir $HOME/rpmbuild" --nodeps -ba ~/rpmbuild/SPECS/hbs-server.spec
```

### Output

```
~/rpmbuild/RPMS/x86_64/hbs-server-1.0.0-1.x86_64.rpm
~/rpmbuild/SRPMS/hbs-server-1.0.0-1.src.rpm
```

The `%build` step runs `dotnet restore` + `dotnet build -c Release` inside
the mock buildroot, so the RPM is always built from source.

## Install

Copy the `.rpm` to the target RPM-based host, then:

```bash
# Using dnf (recommended — resolves dependencies)
sudo dnf install ./hbs-server-1.0.0-1.x86_64.rpm

# Or using rpm directly (no dependency resolution — install mono-complete first)
sudo rpm -i hbs-server-1.0.0-1.x86_64.rpm
```

The package declares `Requires: mono-complete`, so `dnf` pulls it in
automatically — but only if the [Mono project's repo](https://www.mono-project.com/download/stable/#download-lin)
is enabled first. Enable that repo before installing, or `dnf` will fail.

### Dependencies

| Package | Purpose |
|---|---|
| `mono-complete` | Runs the .NET Framework 4.8 binary |
| MongoDB or MySQL/MariaDB | Game database (see config below) |

## Configure

After install, edit `/opt/hbs-server/Config/server.properties` (saved as
`%config(noreplace)` — upgrades won't overwrite your changes).

### Database Provider

Choose your backend by setting `DatabaseProvider`:

```properties
# --- MySQL (default) ---
DatabaseProvider=mysql
MysqlConnectionString=server=db.example.com;port=3306;user id=hbs;password=xxx;CharSet=utf8mb4;database=ubsdb

# --- MongoDB ---
DatabaseProvider=mongodb
MongoConnectionString=mongodb://db.example.com:27017/ubsdb
```

### Other essential settings

```properties
ServerPort=9339
APIPort=8088
APIHost=*
MaxOnlinePlayers=1000
CacheServer=false
UseWebAPI=true
```

### Database setup

**MongoDB** is the only database. Collections are auto-created on first access;
no schema script is needed. Set `MongoConnectionString` and `MongoDatabaseName`
in `Config/server.properties`.

## Run

### As a systemd service (recommended)

Runs as unprivileged `hbs` user, restarts on failure:

```bash
sudo systemctl enable --now hbs-server
journalctl -u hbs-server -f
```

### Manually (foreground)

```bash
hbs-server
```

Both launch `mono /opt/hbs-server/HBS.exe` from `/opt/hbs-server` — the
app resolves `Config/`, `Gamefiles/`, `Saves/`, `Logs/` relative to its
current directory.

## Management

### Server console commands

Once the server is running, type these in the console (or via `systemd`
journal input):

| Command | Description |
|---|---|
| `/status` | Show online players, connections, version |
| `/saveall` | Save all players to the database |
| `/shutdown` | Graceful shutdown |
| `/restart` | Restart the server |
| `/maintenance` | Enable maintenance mode |
| `/clear` | Clear console screen |
| `/help` | List all commands |

### Service management

```bash
sudo systemctl status hbs-server
sudo systemctl restart hbs-server
sudo systemctl stop hbs-server
sudo journalctl -u hbs-server -f --no-hostname
```

### Logs

```
/opt/hbs-server/Logs/   — per-run log files written by the server
journalctl -u hbs-server — systemd journal (stdout/stderr)
```

## Example: Full deploy walkthrough

```bash
# ---- Build host (Fedora 40) ----
cd ~/HBS_src
git archive --format=tar --prefix=hbs-server-1.0.0/ HEAD | gzip > ~/rpmbuild/SOURCES/hbs-server-1.0.0.tar.gz
cp packaging/rpm/hbs-server.{sh,service} ~/rpmbuild/SOURCES/
cp packaging/rpm/hbs-server.spec ~/rpmbuild/SPECS/
rpmbuild --define "_topdir $HOME/rpmbuild" -ba ~/rpmbuild/SPECS/hbs-server.spec

# ---- Target host (Rocky Linux 9) ----
# Copy the RPM
scp ~/rpmbuild/RPMS/x86_64/hbs-server-1.0.0-1.x86_64.rpm root@rocky-host:

# Enable Mono repo and install
sudo dnf install -y https://www.mono-project.com/download/stable/#download-lin
sudo dnf install -y ./hbs-server-1.0.0-1.x86_64.rpm

# Edit config for MongoDB
vim /opt/hbs-server/Config/server.properties
  # DatabaseProvider=mongodb
  # MongoConnectionString=mongodb://localhost:27017/ubsdb

# Start
sudo systemctl enable --now hbs-server
journalctl -u hbs-server -f
```

## Uninstall

```bash
sudo dnf remove hbs-server
# Or: sudo rpm -e hbs-server
```

This stops and disables the service and removes all files *except*
`/opt/hbs-server/Saves/`, `/opt/hbs-server/Config/`, and
`/opt/hbs-server/Logs/` (they're marked `%config(noreplace)` or owned
as runtime state). Clean them manually if desired:

```bash
sudo rm -rf /opt/hbs-server
sudo userdel hbs
sudo groupdel hbs
```
