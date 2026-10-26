#!/usr/bin/env python3
"""Test the try_25 publish under a transient user service and detached nohup.

Requires Linux, a user systemd manager, Python 3 and openssl. Uses temporary
certificates/state, alternate ports and unavailable database endpoints. Never
installs/enables a deployment service or authenticates a player account.
"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import shlex
import shutil
import signal
import socket
import ssl
import struct
import subprocess
import tempfile
import time
from urllib.error import HTTPError
from urllib.request import Request, urlopen


def command(*args):
    return subprocess.run(args, check=True, text=True, stdout=subprocess.PIPE,
                          stderr=subprocess.STDOUT).stdout.strip()


def free_ports(count):
    holders = [socket.socket() for _ in range(count)]
    try:
        for holder in holders:
            holder.bind(('127.0.0.1', 0))
        return [holder.getsockname()[1] for holder in holders]
    finally:
        for holder in holders:
            holder.close()


def read_exact(stream, count):
    data = bytearray()
    while len(data) < count:
        part = stream.recv(count - len(data))
        assert part, 'Connection closed before the game reply completed'
        data.extend(part)
    return bytes(data)


def handshake(port, context=None):
    client = socket.create_connection(('127.0.0.1', port), timeout=3)
    try:
        if context:
            client = context.wrap_socket(client, server_hostname='localhost')
            assert client.version() == 'TLSv1.2'
        fingerprint = b'service-daemon-smoke'
        payload = (struct.pack('>5i', 1, 5, 30, 0, 125)
                   + struct.pack('>i', len(fingerprint)) + fingerprint
                   + struct.pack('>2i', 2, 2))
        frame = struct.pack('>H', 10100) + len(payload).to_bytes(3, 'big') + b'\0\0' + payload
        client.sendall(frame)
        header = read_exact(client, 7)
        assert int.from_bytes(header[:2], 'big') == 20100, header.hex()
        assert int.from_bytes(header[2:5], 'big') == 28
        assert read_exact(client, 28)[:4] == struct.pack('>i', 24)
        return client
    except BaseException:
        client.close()
        raise


def status(pid):
    try:
        fields = Path(f'/proc/{pid}/stat').read_text().split(') ', 1)[1].split()
    except FileNotFoundError:
        return None
    return {'state': fields[0], 'parent': int(fields[1]), 'tty': int(fields[4])}


def service_status(unit):
    output = command('systemctl', '--user', 'show', unit, '--property=MainPID',
                     '--property=ActiveState', '--property=NRestarts',
                     '--property=Result', '--property=ExecMainStatus')
    return dict(line.split('=', 1) for line in output.splitlines() if '=' in line)


def wait_ready(get_pid, port, context, previous_pid=None):
    deadline = time.monotonic() + 35
    while time.monotonic() < deadline:
        pid = get_pid()
        if pid and pid != previous_pid:
            process = status(pid)
            if process and process['state'] not in ('T', 't', 'Z'):
                try:
                    with handshake(port, context):
                        return pid
                except OSError:
                    pass
        time.sleep(.1)
    raise TimeoutError('Server did not become ready')


def prepare(publish, run):
    run.mkdir()
    for entry in publish.iterdir():
        if entry.name in ('Saves', 'Logs', 'Config', 'hbs.pid', 'core'):
            continue
        if entry.is_dir():
            shutil.copytree(entry, run / entry.name)
        else:
            shutil.copy2(entry, run / entry.name)
    shutil.copytree(publish / 'Config', run / 'Config',
                    ignore=shutil.ignore_patterns('*.pfx', '*.p12', '*.key'))
    (run / 'Saves/pp').mkdir(parents=True)
    ports = dict(zip(('game', 'tls', 'api', 'ready', 'admin'), free_ports(5)))
    updates = {
        'ServerPort': str(ports['game']), 'APIPort': str(ports['api']), 'APIHost': '127.0.0.1',
        'ReadyNotifierPort': str(ports['ready']), 'AdminChatNotifierPort': str(ports['admin']),
        'UseWebAPI': 'true', 'CacheServer': 'false', 'MaxOnlinePlayers': '20', 'Animation': 'false',
        'useCustomPatch': 'false', 'spectateMock': 'false', 'LogLevel': '1',
        'MongoConnectionString': 'mongodb://127.0.0.1:1/?serverSelectionTimeoutMS=100&connectTimeoutMS=100',
        'MongoDatabaseName': 'hbs_service_smoke_unused',
        'MysqlConnectionString': 'server=127.0.0.1;port=1;user id=smoke;password=;database=unused;connection timeout=1',
    }
    config = run / 'Config/server.properties'
    lines = []
    for line in config.read_text().splitlines():
        key = line.split('=', 1)[0]
        if not line.lstrip().startswith('#') and key in updates:
            lines.append(key + '=' + updates.pop(key))
        else:
            lines.append(line)
    lines.extend(key + '=' + value for key, value in updates.items())
    config.write_text('\n'.join(lines) + '\n')
    return ports


def check_endpoints(ports, context):
    for kind in ('game', 'tls'):
        with handshake(ports[kind], context if kind == 'tls' else None):
            pass
    deadline = time.monotonic() + 10
    while True:
        try:
            with urlopen(f"http://127.0.0.1:{ports['api']}/api/players", timeout=3) as response:
                assert response.status == 200 and json.loads(response.read()) == []
            break
        except OSError:
            if time.monotonic() > deadline:
                raise
            time.sleep(.1)
    request = Request(f"http://127.0.0.1:{ports['api']}/api/login", data=b'{"username":"!","password":"123456"}',
                      headers={'Content-Type': 'application/json'})
    try:
        urlopen(request, timeout=3)
    except HTTPError as error:
        assert error.code == 400 and json.loads(error.read())['error'] == 'invalid_username'
    else:
        raise AssertionError('WebAPI did not validate malformed input')
    for kind in ('ready', 'admin'):
        with socket.create_connection(('127.0.0.1', ports[kind]), timeout=3):
            pass


def assert_closed(ports):
    for kind, port in ports.items():
        with socket.socket() as client:
            client.settimeout(.3)
            assert client.connect_ex(('127.0.0.1', port)) != 0, f'{kind} listener remained open'


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--publish', type=Path, default=Path(__file__).resolve().parents[1] / 'bin/Release/netcoreapp3.1/try25-publish')
    parser.add_argument('--dotnet', default='dotnet')
    parser.add_argument('--env-script', type=Path, help='Optional Bash runtime compatibility environment')
    parser.add_argument('--output', type=Path, default=Path('/tmp/hbs-try25-service-daemon.json'))
    parser.add_argument('--log', type=Path, default=Path('/tmp/hbs-try25-service-daemon.log'))
    args = parser.parse_args()
    publish = args.publish.resolve()
    dotnet = Path(shutil.which(args.dotnet) or args.dotnet).resolve()
    assert (publish / 'HBS.dll').is_file() and dotnet.is_file()
    args.log = args.log.resolve()
    args.output = args.output.resolve()
    command('systemctl', '--user', 'show', '--property=Version')
    unit = f'hbs-try25-smoke-{os.getpid()}.service'
    unit_started = False
    daemon_pid = None
    idle = None
    daemon_log = ''
    result = {'branch': 'feat/try25-tls-netcore31', 'publish': str(publish),
              'dll_sha256': hashlib.sha256((publish / 'HBS.dll').read_bytes()).hexdigest(),
              'temporary_state_only': True, 'authenticated_player_gameplay_tested': False}
    with tempfile.TemporaryDirectory(prefix='hbs-try25-service-') as directory:
        work = Path(directory)
        # Fixture keys exist only for this test and are removed with work.
        def openssl(*values):
            subprocess.run(['openssl', *map(str, values)], check=True, stdout=subprocess.DEVNULL, stderr=subprocess.PIPE)
        openssl('req', '-x509', '-newkey', 'rsa:2048', '-nodes', '-days', '1',
                '-keyout', work / 'server.key', '-out', work / 'server.pem',
                '-subj', '/CN=localhost', '-addext', 'subjectAltName=DNS:localhost',
                '-addext', 'basicConstraints=critical,CA:FALSE')
        openssl('pkcs12', '-export', '-inkey', work / 'server.key', '-in', work / 'server.pem',
                '-out', work / 'server.pfx', '-passout', 'pass:fixture-only')
        context = ssl.create_default_context(cafile=work / 'server.pem')
        context.minimum_version = context.maximum_version = ssl.TLSVersion.TLSv1_2
        service_run = work / 'systemd'
        service_ports = prepare(publish, service_run)
        daemon_run = work / 'nohup'
        daemon_ports = prepare(publish, daemon_run)
        prefix = '#!/usr/bin/env bash\nset -euo pipefail\n'
        if args.env_script:
            prefix += 'source ' + shlex.quote(str(args.env_script.resolve())) + '\n'
        wrapper = work / 'run-hbs.sh'
        wrapper.write_text(prefix + 'exec ' + shlex.quote(str(dotnet)) + ' HBS.dll </dev/null\n')
        environment_file = work / 'service.env'
        # Set only known runtime variables; do not copy unrelated credentials
        # or the caller's game TLS configuration into this disposable service.
        runtime_keys = ('DOTNET_ROOT', 'DOTNET_MULTILEVEL_LOOKUP', 'LD_LIBRARY_PATH',
                        'CLR_ICU_VERSION_OVERRIDE', 'DOTNET_SYSTEM_GLOBALIZATION_INVARIANT')
        environment = {key: os.environ[key] for key in runtime_keys if key in os.environ}
        environment.update({'BOOM_GAME_TLS_PFX': str(work / 'server.pfx'),
                            'BOOM_GAME_TLS_PFX_PASSWORD': 'fixture-only',
                            'BOOM_GAME_TLS_PORT': str(service_ports['tls']),
                            'DOTNET_CLI_HOME': str(work / 'dotnet-home')})
        environment_file.write_text('\n'.join(key + '=' + json.dumps(value) for key, value in environment.items()) + '\n')
        environment_file.chmod(0o600)
        try:
            command('systemd-run', '--user', '--unit=' + unit,
                    '--property=Type=simple', '--property=Restart=on-failure',
                    '--property=RestartSec=1s', '--property=TimeoutStopSec=30',
                    '--property=LimitNOFILE=65536', '--property=LimitCORE=0',
                    '--property=StandardInput=null', '--property=StandardOutput=journal',
                    '--property=StandardError=journal', '--property=UMask=0027',
                    '--property=EnvironmentFile=' + str(environment_file),
                    '--property=WorkingDirectory=' + str(service_run), '/bin/bash', str(wrapper))
            unit_started = True
            get_service_pid = lambda: int(service_status(unit).get('MainPID', '0'))
            pid = wait_ready(get_service_pid, service_ports['tls'], context)
            process = status(pid)
            assert process['tty'] == 0 and process['state'] not in ('T', 't', 'Z')
            assert os.readlink(f'/proc/{pid}/fd/0') == '/dev/null'
            check_endpoints(service_ports, context)
            limits = Path(f'/proc/{pid}/limits').read_text()
            limit_line = next(line for line in limits.splitlines() if line.startswith('Max open files'))
            assert int(limit_line.split()[3]) == 65536
            print('PASS systemd service: detached runtime, TLS/raw game handshakes, WebAPI and notifiers', flush=True)
            command('systemctl', '--user', 'kill', '--kill-whom=main', '--signal=SIGKILL', unit)
            replacement = wait_ready(get_service_pid, service_ports['tls'], context, previous_pid=pid)
            assert int(service_status(unit)['NRestarts']) >= 1
            print('PASS systemd Restart=on-failure: replacement serves TLS handshake', flush=True)
            command('systemctl', '--user', 'restart', unit)
            manual_restart = wait_ready(get_service_pid, service_ports['tls'], context, previous_pid=replacement)
            assert manual_restart != replacement
            idle = socket.create_connection(('127.0.0.1', service_ports['admin']), timeout=3)
            idle.sendall(b'pending-test-line')
            command('systemctl', '--user', 'stop', unit)
            stopped = service_status(unit)
            assert stopped['ActiveState'] == 'inactive' and stopped['ExecMainStatus'] == '0' and stopped['Result'] == 'success', stopped
            assert_closed(service_ports)
            idle.close()
            idle = None
            assert not list((service_run / 'Saves/pp').glob('*.json'))
            result['service'] = {'transient_user_unit': unit, 'tls12_and_raw_handshakes': True,
                                 'web_api_and_notifiers': True, 'controlling_terminal': False,
                                 'stdin': '/dev/null', 'nofile_soft_limit': 65536,
                                 'automatic_restart_on_failure': True, 'systemctl_restart': True,
                                 'systemctl_stop_exit_code': 0, 'all_listeners_closed': True}
            print('PASS systemctl restart/stop: SIGTERM exit 0; listeners closed', flush=True)

            # Launch a real nohup job; the short-lived launching shell exits
            # before readiness/traffic checks. Test HUP explicitly afterward.
            daemon_environment = dict(os.environ)
            for key in list(daemon_environment):
                if key.startswith('BOOM_GAME_TLS_'):
                    daemon_environment.pop(key)
            daemon_environment.update(environment, BOOM_GAME_TLS_PORT=str(daemon_ports['tls']))
            (daemon_run / 'Logs').mkdir(exist_ok=True)
            launcher = prefix + 'nohup ' + shlex.quote(str(dotnet)) + ' HBS.dll >Logs/daemon-console.log 2>&1 </dev/null &\nprintf \'%s\\n\' "$!"\n'
            launched = subprocess.Popen(['/bin/bash', '-c', launcher], cwd=daemon_run, env=daemon_environment,
                                        text=True, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                                        start_new_session=True)
            launched_output, launched_error = launched.communicate(timeout=10)
            assert launched.returncode == 0, launched_error
            daemon_pid = int(launched_output.strip())
            wait_ready(lambda: daemon_pid, daemon_ports['tls'], context)
            process = status(daemon_pid)
            assert process['tty'] == 0 and process['parent'] != launched.pid
            assert os.readlink(f'/proc/{daemon_pid}/fd/0') == '/dev/null'
            check_endpoints(daemon_ports, context)
            os.kill(daemon_pid, signal.SIGHUP)
            # Remain detached through a periodic MemoryThread cleanup as well.
            deadline = time.monotonic() + 7
            while time.monotonic() < deadline:
                process = status(daemon_pid)
                assert process and process['state'] not in ('T', 't', 'Z'), process
                time.sleep(.1)
            with handshake(daemon_ports['tls'], context):
                pass
            print('PASS nohup daemon: launching shell exited; SIGHUP ignored; TLS still serves', flush=True)
            idle = socket.create_connection(('127.0.0.1', daemon_ports['admin']), timeout=3)
            idle.sendall(b'pending-test-line')
            os.kill(daemon_pid, signal.SIGTERM)
            deadline = time.monotonic() + 15
            while time.monotonic() < deadline:
                process = status(daemon_pid)
                if process is None or process['state'] == 'Z':
                    break
                time.sleep(.1)
            else:
                raise AssertionError('nohup process did not shut down')
            assert_closed(daemon_ports)
            daemon_log = (daemon_run / 'Logs/daemon-console.log').read_text()
            assert 'Server shutdown complete.' in daemon_log
            assert not list((daemon_run / 'Saves/pp').glob('*.json'))
            daemon_pid = None
            idle.close()
            idle = None
            result['daemon'] = {'launcher_shell_exited': True, 'controlling_terminal': False,
                                'tls12_and_raw_handshakes': True, 'web_api_and_notifiers': True,
                                'sighup_survived': True, 'periodic_cleanup_survived': True,
                                'sigterm_shutdown_complete': True, 'all_listeners_closed': True}
            print('PASS nohup daemon: SIGTERM completed; listeners closed', flush=True)
        finally:
            if idle:
                idle.close()
            process = status(daemon_pid) if daemon_pid else None
            if process and process['state'] != 'Z':
                try:
                    os.kill(daemon_pid, signal.SIGKILL)
                except ProcessLookupError:
                    pass
            if unit_started:
                subprocess.run(['systemctl', '--user', 'stop', unit], check=False, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
                journal = command('journalctl', '--user', '-u', unit, '--no-pager', '--output=short-iso')
                args.log.write_text(journal + '\n\nNOHUP DAEMON\n' + daemon_log)
                subprocess.run(['systemctl', '--user', 'reset-failed', unit], check=False, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        result['test_processes_stopped'] = True
        result['production_service_installed_or_enabled'] = False
        args.output.write_text(json.dumps(result, indent=2) + '\n')
        print(json.dumps(result, indent=2))


if __name__ == '__main__':
    main()
