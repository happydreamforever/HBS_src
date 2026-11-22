#!/usr/bin/env python3
"""Start the published HBS.dll with temporary state and verify its listeners.

Uses alternate ports, temporary assets/configuration and a fresh hbs_test_smoke_*
database on an owned/explicit disposable loopback Mongo. Python 3, no packages.
"""
import argparse
import json
import os
from pathlib import Path
import shutil
import socket
import ssl
import struct
import subprocess
import tempfile
import time
import uuid
from urllib.error import HTTPError
from urllib.request import ProxyHandler, Request, build_opener

from smoke_mongo import TestMongo, loopback_endpoint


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
        chunk = stream.recv(count - len(data))
        if not chunk:
            raise AssertionError('server closed before completing its response')
        data.extend(chunk)
    return bytes(data)


def wait_listener(port, process, log, timeout=40):
    deadline = time.monotonic() + timeout
    while True:
        if process.poll() is not None:
            raise AssertionError('server exited {}; see {}'.format(process.returncode, log))
        try:
            with socket.create_connection(('127.0.0.1', port), timeout=.2):
                return
        except OSError:
            if time.monotonic() >= deadline:
                raise AssertionError('listener {} did not start; see {}'.format(port, log))
            time.sleep(.1)


def handshake(port, tls_context=None):
    with socket.create_connection(('127.0.0.1', port), timeout=4) as tcp:
        client = tls_context.wrap_socket(tcp, server_hostname='localhost') if tls_context else tcp
        try:
            if tls_context:
                assert client.version() == 'TLSv1.2', client.version()
            fingerprint = b'dotnet-smoke'
            payload = struct.pack('>5i', 1, 5, 30, 0, 125) + struct.pack('>i', len(fingerprint)) + fingerprint + struct.pack('>2i', 2, 2)
            client.sendall(struct.pack('>H', 10100) + len(payload).to_bytes(3, 'big') + b'\0\0' + payload)
            header = read_exact(client, 7)
            assert int.from_bytes(header[:2], 'big') == 20100, header.hex()
            length = int.from_bytes(header[2:5], 'big')
            assert length == 28, 'unexpected handshake response length: ' + str(length)
            response = read_exact(client, length)
            assert response[:4] == struct.pack('>i', 24), response.hex()
        finally:
            client.close()


def stop_child(process, timeout):
    if process is not None and process.poll() is None:
        process.terminate()
        try:
            process.wait(timeout=timeout)
        except subprocess.TimeoutExpired:
            process.kill()
            process.wait(timeout=5)


def auth_request(api, route, body, expected_status):
    request = Request(api + '/api/' + route, data=json.dumps(body).encode(),
                      headers={'Content-Type': 'application/json'})
    try:
        response = build_opener(ProxyHandler({})).open(request, timeout=8)
    except HTTPError as error:
        response = error
    with response:
        # Do not include response bodies in assertion messages: successful
        # replies contain the private native-login token.
        assert response.code == expected_status, 'unexpected auth HTTP status: ' + str(response.code)
        return json.loads(response.read())


def fragmented_and_oversized_http(port):
    body = b'{"username":"!","password":"123456"}'
    header = (b'POST /api/login HTTP/1.1\r\nHost: localhost\r\nContent-Length: '
              + str(len(body)).encode() + b'\r\n\r\n')
    with socket.create_connection(('127.0.0.1', port), timeout=4) as client:
        for part in (header[:10], header[10:-3], header[-3:] + body[:4], body[4:]):
            client.sendall(part)
            time.sleep(.01)
        response = bytearray()
        while True:
            chunk = client.recv(4096)
            if not chunk:
                break
            response.extend(chunk)
        assert response.startswith(b'HTTP/1.1 400 '), 'fragmented HTTP request was not parsed'
        assert json.loads(response.split(b'\r\n\r\n', 1)[1]).get('error') == 'invalid_username'
    with socket.create_connection(('127.0.0.1', port), timeout=4) as client:
        client.sendall(b'POST /api/login HTTP/1.1\r\nHost: localhost\r\nContent-Length: 1048576\r\n\r\n')
        assert client.recv(1) == b'', 'oversized HTTP request was not closed'


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--dotnet', default='dotnet')
    parser.add_argument('--publish', type=Path, default=Path(__file__).resolve().parents[1] / 'bin/Release/netcoreapp3.1/publish')
    parser.add_argument('--log', type=Path, default=Path(tempfile.gettempdir()) / 'hbs-dotnet-smoke.log')
    parser.add_argument('--output', type=Path)
    parser.add_argument('--no-web-api', action='store_true', help='Verify background lifetime with the WebAPI disabled')
    parser.add_argument('--tls-pfx', type=Path, help='PFX for an isolated TLS startup check')
    parser.add_argument('--tls-cafile', type=Path, help='Trusted public certificate for localhost')
    parser.add_argument('--tls-password-env', default='HBS_TLS_TEST_PASSWORD')
    parser.add_argument('--mongo-uri', default=os.environ.get('HBS_TEST_MONGO_URI'),
                        help='Explicit disposable unauthenticated loopback Mongo URI; never a production endpoint')
    parser.add_argument('--mongod', default=shutil.which('mongod'), help='Launch this owned mongod when --mongo-uri is omitted')
    args = parser.parse_args()
    if bool(args.tls_pfx) != bool(args.tls_cafile):
        parser.error('--tls-pfx and --tls-cafile must be supplied together')
    if args.mongo_uri:
        try:
            loopback_endpoint(args.mongo_uri)
        except ValueError as error:
            parser.error(str(error))
    elif not args.mongod:
        parser.error('supply an owned mongod executable or --mongo-uri for an explicit disposable loopback Mongo')
    publish = args.publish.resolve()
    dotnet = shutil.which(args.dotnet) or args.dotnet
    assert (publish / 'HBS.dll').is_file(), f'publish the netcoreapp3.1 server first: {publish}'
    args.log = args.log.resolve()
    args.log.parent.mkdir(parents=True, exist_ok=True)
    ports = dict(zip(('game', 'api', 'ready', 'admin', 'tls', 'mongo'), free_ports(6)))
    with tempfile.TemporaryDirectory(prefix='hbs-dotnet-smoke-') as temporary:
        run = Path(temporary)
        for entry in publish.iterdir():
            if entry.name in ('Saves', 'Logs', 'Config'):
                continue
            if entry.is_dir():
                shutil.copytree(entry, run / entry.name)
            else:
                shutil.copy2(entry, run / entry.name)
        shutil.copytree(publish / 'Config', run / 'Config')
        (run / 'Saves/pp').mkdir(parents=True)
        database = 'hbs_test_smoke_' + uuid.uuid4().hex
        mongo_process = None
        process = None
        mongo = None
        mongo_ready = False
        database_owned = False
        idle_admin = None
        idle_ready = None
        owned_uri = 'mongodb://127.0.0.1:{}/?serverSelectionTimeoutMS=2000&connectTimeoutMS=1000&socketTimeoutMS=5000&retryWrites=false'.format(ports['mongo'])
        uri = args.mongo_uri or owned_uri
        ports['mongo'] = loopback_endpoint(uri)[1]
        updates = {
            'ServerPort': str(ports['game']), 'APIPort': str(ports['api']), 'APIHost': '127.0.0.1',
            'ReadyNotifierPort': str(ports['ready']), 'AdminChatNotifierPort': str(ports['admin']),
            'UseWebAPI': str(not args.no_web_api).lower(), 'CacheServer': 'false', 'MaxOnlinePlayers': '10', 'Animation': 'false',
            'useCustomPatch': 'false', 'spectateMock': 'false', 'LogLevel': '0',
            'MongoConnectionString': uri,
            'MongoDatabaseName': database,
            'MysqlConnectionString': 'server=127.0.0.1;port=1;user id=smoke;password=;database=unused;connection timeout=1',
        }
        config = run / 'Config/server.properties'
        content = []
        for line in config.read_text().splitlines():
            key = line.split('=', 1)[0]
            if not line.startswith('#') and key in updates:
                content.append(key + '=' + updates.pop(key))
            else:
                content.append(line)
        content.extend(key + '=' + value for key, value in updates.items())
        config.write_text('\n'.join(content) + '\n')
        environment = dict(os.environ)
        environment['DOTNET_CLI_HOME'] = str(run / '.dotnet-home')
        # The main contract always has raw TCP plus an optional additional TLS
        # listener. Never inherit a caller's production certificate or endpoint.
        for key in list(environment):
            if key.startswith('BOOM_GAME_TLS_'):
                del environment[key]
        if args.tls_pfx:
            environment.update(BOOM_GAME_TLS_PFX=str(args.tls_pfx.resolve()),
                               BOOM_GAME_TLS_PFX_PASSWORD=os.environ.get(args.tls_password_env, ''),
                               BOOM_GAME_TLS_PORT=str(ports['tls']))
        with args.log.open('w') as log:
            try:
                if not args.mongo_uri:
                    mongo_path = run / 'mongo-data'
                    mongo_path.mkdir()
                    mongo_process = subprocess.Popen([
                        args.mongod, '--bind_ip', '127.0.0.1', '--port', str(ports['mongo']),
                        '--dbpath', str(mongo_path), '--logpath', str(run / 'mongod.log'), '--logappend',
                        *([] if os.name == 'nt' else ['--nounixsocket']), '--wiredTigerCacheSizeGB', '0.25',
                        '--setParameter', 'diagnosticDataCollectionEnabled=false',
                    ], stdin=subprocess.DEVNULL, stdout=log, stderr=subprocess.STDOUT)
                mongo = TestMongo(uri, database)
                deadline = time.monotonic() + 30
                while not mongo_ready:
                    try:
                        mongo.ping()
                        mongo_ready = True
                    except (OSError, EOFError, RuntimeError):
                        if (mongo_process and mongo_process.poll() is not None) or time.monotonic() >= deadline:
                            raise AssertionError('disposable Mongo did not become ready; see ' + str(args.log))
                        time.sleep(.1)
                assert mongo.player_counts() == {'Players': 0, 'Users': 0}, 'smoke database is not fresh'
                database_owned = True
                process = subprocess.Popen([dotnet, 'HBS.dll'], cwd=run, env=environment,
                                           stdin=subprocess.DEVNULL, stdout=log, stderr=subprocess.STDOUT)
                wait_listener(ports['game'], process, args.log)
                handshake(ports['game'])
                if args.tls_pfx:
                    wait_listener(ports['tls'], process, args.log)
                    context = ssl.create_default_context(cafile=str(args.tls_cafile.resolve()))
                    handshake(ports['tls'], context)
                    handshake(ports['game'])  # Enabling TLS must never replace raw ServerPort.

                if not args.no_web_api:
                    api = f"http://127.0.0.1:{ports['api']}"
                    wait_listener(ports['api'], process, args.log)
                    # Malformed requests must not create accounts. The later
                    # positive cycle creates exactly one unique disposable user.
                    for route, body, expected in (
                        ('login', {'username': '!', 'password': '123456'}, 'invalid_username'),
                        ('register', {'username': 'smoke_user', 'password': 'x'}, 'invalid_password'),
                    ):
                        assert auth_request(api, route, body, 400).get('error') == expected
                    # The HTTP server must process both routes beyond the former
                    # combined 10-per-IP limit, then still accept valid auth.
                    for index in range(20):
                        route = 'login' if index % 2 == 0 else 'register'
                        body = {'username': '!', 'password': '123456'}
                        assert auth_request(api, route, body, 400).get('error') == 'invalid_username'
                    fragmented_and_oversized_http(ports['api'])
                    assert mongo.player_counts() == {'Players': 0, 'Users': 0}, 'invalid requests created an account'
                    credentials = {'username': 'smk_' + uuid.uuid4().hex[:8], 'password': uuid.uuid4().hex}
                    registered = auth_request(api, 'register', credentials, 200)
                    player_id, token = registered.get('playerId'), registered.get('passToken')
                    assert isinstance(player_id, int) and player_id > 0 and isinstance(token, str) and token, 'invalid auth identity response'
                    before_login = mongo.paired_player_state(player_id)
                    logged_in = auth_request(api, 'login', credentials, 200)
                    assert logged_in.get('playerId') == player_id and logged_in.get('passToken') == token, 'login replaced the registered identity/token'
                    assert mongo.paired_player_state(player_id) == before_login, 'login reset the paired player state'
                    assert auth_request(api, 'register', credentials, 409).get('error') == 'username_taken'
                    wrong_password = dict(credentials, password=uuid.uuid4().hex)
                    assert auth_request(api, 'login', wrong_password, 401).get('error') == 'invalid_credentials'
                for kind in ('ready', 'admin'):
                    wait_listener(ports[kind], process, args.log)
                    with socket.create_connection(('127.0.0.1', ports[kind]), timeout=3):
                        pass
                # Keep a partial line pending: shutdown must interrupt the
                # notifier's blocking reader on .NET Core 3.1/Linux.
                idle_admin = socket.create_connection(('127.0.0.1', ports['admin']), timeout=3)
                idle_admin.sendall(b'smoke-probe')
                idle_ready = socket.create_connection(('127.0.0.1', ports['ready']), timeout=3)
                time.sleep(1)
                assert process.poll() is None, 'server crashed after serving requests'
                expected_accounts = 0 if args.no_web_api else 1
                assert mongo.player_counts() == {'Players': expected_accounts, 'Users': expected_accounts}, 'unexpected smoke account count'
                if args.no_web_api:
                    with socket.socket() as probe:
                        probe.settimeout(.2)
                        assert probe.connect_ex(('127.0.0.1', ports['api'])) != 0, 'WebAPI was enabled unexpectedly'
                result = {'startup': True, 'handshake_10100_20100': True,
                          'auth_input_validation': not args.no_web_api, 'notifier_listeners': True,
                          'repeated_same_ip_auth': not args.no_web_api,
                          'fragmented_and_oversized_http': not args.no_web_api,
                          'temporary_state_only': True, 'tls': bool(args.tls_pfx),
                          'additional_tls_handshake': bool(args.tls_pfx), 'raw_listener_preserved': True,
                          'database': database, 'mongo_process_owned': mongo_process is not None,
                          'positive_auth_roundtrip': not args.no_web_api,
                          'paired_player_state_preserved': not args.no_web_api,
                          'test_accounts_created': expected_accounts, 'background_stdin_closed': True,
                          'ports': ports, 'log': str(args.log)}
            finally:
                try:
                    stop_child(process, 25)
                    if database_owned:
                        mongo.drop()
                finally:
                    if idle_admin:
                        idle_admin.close()
                    if idle_ready:
                        idle_ready.close()
                    stop_child(mongo_process, 25)
            assert process.returncode == 0, f'unclean shutdown: {process.returncode}; see {args.log}'
            result['clean_shutdown'] = True
            result['idle_notifier_shutdown'] = True
            result['disposable_database_dropped'] = True
            if args.output:
                args.output.parent.mkdir(parents=True, exist_ok=True)
                args.output.write_text(json.dumps(result, indent=2) + '\n')
            print(json.dumps(result, indent=2))
            print('PASS .NET HBS.dll startup, game handshake, notifier listeners and clean shutdown'
                  + ('; WebAPI disabled' if args.no_web_api else '; WebAPI verified'))


if __name__ == '__main__':
    main()
