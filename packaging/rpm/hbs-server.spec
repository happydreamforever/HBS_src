%global _unitdir /usr/lib/systemd/system

Name:           hbs-server
Version:        1.0.0
Release:        1%{?dist}
Summary:        HBS game server (Boom Beach private server, .NET Core 3.1)

License:        MIT
URL:            https://example.com/hbs-server
Source0:        %{name}-%{version}.tar.gz
Source1:        hbs-server.sh
Source2:        hbs-server.service

BuildRequires:  dotnet-sdk-3.1
Requires:       aspnetcore-runtime-3.1
Requires(pre):  shadow-utils
Requires(post): systemd
Requires(preun): systemd
Requires(postun): systemd

%description
HBS is a Boom Beach-compatible private game server (custom TCP game
protocol + an embedded admin WebAPI) built on .NET Core 3.1. This package
builds the server from source and installs it under /opt/hbs-server,
along with a systemd unit and a command-line launcher.

The server requires reachable MongoDB for accounts and mutable player/server
state. Configure MongoConnectionString and MongoDatabaseName in
/opt/hbs-server/Config/server.properties. A legacy MySQL schema is not needed.

%prep
%setup -q

%build
dotnet publish HBS.csproj -c Release --self-contained false -p:UseAppHost=false -o rpm-publish

%install
rm -rf %{buildroot}
install -d %{buildroot}/opt/%{name}

# Copy the complete publish closure, including HBS.runtimeconfig.json,
# HBS.deps.json, runtime native assets and published Gamefiles/Config.
cp -a rpm-publish/. %{buildroot}/opt/%{name}/
install -m644 config.ucs %{buildroot}/opt/%{name}/

# Local compatibility/work directories are not authoritative player storage.
# MongoDB owns saves; these directories retain correct service permissions.
install -d %{buildroot}/opt/%{name}/Saves/pp
install -d %{buildroot}/opt/%{name}/Saves/level
install -d %{buildroot}/opt/%{name}/Logs
install -d %{buildroot}/opt/%{name}/Library
install -d %{buildroot}/opt/%{name}/Patch

install -Dm755 %{SOURCE1} %{buildroot}%{_bindir}/hbs-server
install -Dm644 %{SOURCE2} %{buildroot}%{_unitdir}/hbs-server.service

# Own every published top-level file/tree, including runtimes/. Config and
# writable compatibility directories receive explicit attributes below.
find %{buildroot}/opt/%{name} -mindepth 1 -maxdepth 1 \
    ! -name Config ! -name config.ucs ! -name Saves ! -name Logs \
    ! -name Library ! -name Patch \
    -printf '/opt/%{name}/%%f\n' > %{name}.files

%pre
getent group hbs >/dev/null || groupadd -r hbs
getent passwd hbs >/dev/null || useradd -r -g hbs -d /opt/%{name} -s /sbin/nologin -c "HBS game server" hbs
exit 0

%post
chown -R hbs:hbs /opt/%{name}/Saves /opt/%{name}/Logs /opt/%{name}/Library /opt/%{name}/Patch /opt/%{name}/Config
# Equivalent to the %%systemd_post macro, written out directly since
# the systemd rpm-macros package isn't assumed to be present wherever
# this spec is built.
if [ $1 -eq 1 ] ; then
    systemctl preset hbs-server.service >/dev/null 2>&1 || :
fi

%preun
# Equivalent to %%systemd_preun: stop and disable on full removal, but
# leave it running across an upgrade (arg $1 > 0).
if [ $1 -eq 0 ] ; then
    systemctl --no-reload disable --now hbs-server.service >/dev/null 2>&1 || :
fi

%postun
# Equivalent to %%systemd_postun_with_restart.
systemctl daemon-reload >/dev/null 2>&1 || :
if [ $1 -ge 1 ] ; then
    systemctl try-restart hbs-server.service >/dev/null 2>&1 || :
fi

%files -f %{name}.files
%dir /opt/%{name}
%dir /opt/%{name}/Library
%dir /opt/%{name}/Patch
%attr(-,hbs,hbs) %dir /opt/%{name}/Saves
%attr(-,hbs,hbs) %dir /opt/%{name}/Saves/pp
%attr(-,hbs,hbs) %dir /opt/%{name}/Saves/level
%attr(-,hbs,hbs) %dir /opt/%{name}/Logs
%dir /opt/%{name}/Config
%config(noreplace) /opt/%{name}/Config/*
%config(noreplace) /opt/%{name}/config.ucs
%{_bindir}/hbs-server
%{_unitdir}/hbs-server.service

%changelog
* Mon Nov 23 2026 HBS packaging <ops@example.com> - 1.0.0-1
- Require the ASP.NET Core 3.1 runtime: the server now hosts its WebAPI on Kestrel.
* Sun Nov 08 2026 HBS packaging <ops@example.com> - 1.0.0-1
- Publish the complete .NET Core 3.1 runtime closure and require MongoDB.
* Fri Jul 24 2026 HBS packaging <ops@example.com> - 1.0.0-1
- Initial RPM packaging of the HBS server.
