#!/usr/bin/env python3
"""Build production-source Mongo integration checks and run against disposable Mongo.

Default: launch an owned loopback mongod on a dynamic port, run write and fresh
process read stages, then stop only that child and run runtime and cold-start outage
checks. An externally supplied HBS_TEST_MONGO_URI runs write/read only; its Mongo
process is never stopped. All test databases must use the hbs_test_* prefix.
"""
import argparse
from datetime import datetime, timezone
import hashlib
import json
import os
from pathlib import Path
import shutil
import signal
import socket
import subprocess
import sys
import time
import uuid

ROOT = Path(__file__).resolve().parents[2]
PROJECT = Path(__file__).with_name('MongoPersistence.Tests.csproj')


def free_port():
    with socket.socket() as holder:
        holder.bind(('127.0.0.1', 0))
        return holder.getsockname()[1]


def fingerprint(path):
    return {str(p.relative_to(path)): hashlib.sha256(p.read_bytes()).hexdigest()
            for p in sorted(path.rglob('*')) if p.is_file()}


def configure_workdir(work):
    (work / 'Gamefiles/level').mkdir(parents=True)
    (work / 'Gamefiles/csv').mkdir()
    (work / 'Config').mkdir()
    (work / 'Logs').mkdir()
    for source, target in (
        ('Gamefiles/starting_pp.json', 'Gamefiles/starting_pp.json'),
        ('Gamefiles/level/starting_home.json', 'Gamefiles/level/starting_home.json'),
        ('Gamefiles/csv/resources.csv', 'Gamefiles/csv/resources.csv'),
        ('Gamefiles/csv/offers.csv', 'Gamefiles/csv/offers.csv'),
    ):
        shutil.copy2(ROOT / source, work / target)
    (work / 'Gamefiles/integration-seed.json').write_text('{"source":"immutable"}\n')
    saves = work / 'Saves'
    (saves / 'pp').mkdir(parents=True)
    (saves / 'level').mkdir()
    (saves / 'local-only.json').write_text('{"source":"stale-local-json-must-not-be-used"}\n')
    (saves / 'pp/999999.json').write_text('{"PlayerID":999999,"PlayerName":"stale"}\n')
    (saves / 'level/999999.json').write_text('{"buildings":[],"source":"stale"}\n')
    for entry in saves.rglob('*'):
        entry.chmod(0o500 if entry.is_dir() else 0o400)
    saves.chmod(0o500)
    legacy = work / 'legacy-input'
    def legacy_json(relative, value):
        path = legacy / relative
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(json.dumps(value, ensure_ascii=False) + '\n')
    def legacy_avatar(player_id, revision):
        return {'PlayerID': player_id, 'PlayerName': 'migrated_' + str(player_id),
                'revision': revision, 'longValue': 9007199254740993}
    def legacy_home(revision):
        return {'revision': revision, 'seed': 12345, 'buildings': [], 'obstacles': [], 'traps': []}
    for player_id, revision in ((12001, 11), (12002, 12), (10001, 999)):
        legacy_json(f'Saves/pp/{player_id}.json', legacy_avatar(player_id, revision))
    legacy_json('Saves/level/12001.json', legacy_home(11))
    legacy_json('Saves/level/10001.json', legacy_home(999))
    legacy_json('Saves/level/12004.json', legacy_home(13))
    legacy_json('Gamefiles/level/starting_home.json', legacy_home(91))
    legacy_json('Gamefiles/starting_home.json', {'legacy-template': True})
    legacy_json('Gamefiles/level/save/base1.json', legacy_home(92))
    legacy_json('Saves/migration-extra.json', [9007199254740993, {'legacy': True}])
    legacy_json('Saves/integration/object.json', {'source': 'older-legacy-state'})
    legacy_json('Config/alliances.json', [])
    legacy_json('Config/member_stats.json', {'legacy-member': {'attacks': 2}})
    (legacy / 'Saves/pp/12003.json').write_text('{malformed-avatar')
    (legacy / 'Saves/migration-broken.json').write_text('{malformed-state')
    for entry in legacy.rglob('*'):
        entry.chmod(0o500 if entry.is_dir() else 0o400)
    legacy.chmod(0o500)
    return fingerprint(saves)


def run(command, log, environment, cwd=ROOT, timeout=180):
    with log.open('w') as output:
        process = subprocess.run(command, cwd=cwd, env=environment, stdout=output,
                                 stderr=subprocess.STDOUT, timeout=timeout)
    if process.returncode:
        tail = '\n'.join(log.read_text(errors='replace').splitlines()[-45:])
        raise RuntimeError(f'{log.name} failed with exit {process.returncode}:\n{tail}')


def stage_result(log):
    for line in reversed(log.read_text(errors='replace').splitlines()):
        try:
            item = json.loads(line)
        except json.JSONDecodeError:
            continue
        if isinstance(item, dict) and 'assertions' in item:
            return item
    raise AssertionError(f'No completed stage result in {log}')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--dotnet', default='/tmp/coop-dotnet/dotnet')
    parser.add_argument('--mongod', default=shutil.which('mongod'))
    parser.add_argument('--packages', default='/tmp/coop-nuget')
    parser.add_argument('--output', type=Path)
    parser.add_argument('--no-build', action='store_true')
    args = parser.parse_args()
    label = datetime.now(timezone.utc).strftime('%Y%m%d-%H%M%S') + '-' + uuid.uuid4().hex[:8]
    output = (args.output or Path(__file__).with_name('artifacts') / label).resolve()
    output.mkdir(parents=True, exist_ok=False)
    work = output / 'work'
    work.mkdir()
    before = configure_workdir(work)
    environment = dict(os.environ, DOTNET_ROOT=str(Path(args.dotnet).resolve().parent),
                       DOTNET_CLI_HOME='/tmp/coop-dotnet-home', DOTNET_MULTILEVEL_LOOKUP='0',
                       NUGET_PACKAGES=args.packages, DOTNET_CLI_TELEMETRY_OPTOUT='1')
    database = os.environ.get('HBS_TEST_MONGO_DATABASE', 'hbs_test_mongo_' + uuid.uuid4().hex)
    if not database.startswith('hbs_test_'):
        parser.error('HBS_TEST_MONGO_DATABASE must begin hbs_test_; production databases are refused')
    mongod = None
    outage = None
    result = {'database': database, 'production_state_accessed': False,
              'database_mode': 'disposable MongoDB; no SQL/Redis; readonly stale Saves fixtures',
              'read_only_saves_enforced': os.geteuid() != 0 if hasattr(os, 'geteuid') else os.name != 'nt', 'stages': []}
    try:
        if not args.no_build:
            run([args.dotnet, 'restore', str(PROJECT), '--ignore-failed-sources', '--verbosity', 'quiet'],
                output / 'restore.log', environment, timeout=240)
            run([args.dotnet, 'build', str(PROJECT), '-c', 'Release', '--no-restore', '--verbosity', 'quiet'],
                output / 'build.log', environment, timeout=180)
        assembly = PROJECT.parent / 'bin/Release/net8.0/MongoPersistence.Tests.dll'
        if not assembly.is_file():
            raise FileNotFoundError(f'Build the integration project first: {assembly}')
        external_uri = os.environ.get('HBS_TEST_MONGO_URI')
        if external_uri:
            uri = external_uri
            result['mongo_process_owned'] = False
        else:
            if not args.mongod:
                raise FileNotFoundError('mongod is required, or supply HBS_TEST_MONGO_URI for an isolated loopback Mongo instance')
            port = free_port()
            mongo_path = output / 'mongo-data'
            mongo_path.mkdir()
            mongod = subprocess.Popen([
                args.mongod, '--bind_ip', '127.0.0.1', '--port', str(port),
                '--dbpath', str(mongo_path), '--logpath', str(output / 'mongod.log'),
                '--logappend', *([] if os.name == 'nt' else ['--nounixsocket']),
                '--wiredTigerCacheSizeGB', '0.25',
                '--setParameter', 'diagnosticDataCollectionEnabled=false',
            ], stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            result['mongo_process_owned'] = True
            result['mongo_pid'] = mongod.pid
            deadline = time.monotonic() + 30
            while True:
                if mongod.poll() is not None:
                    raise RuntimeError(f'Isolated mongod exited {mongod.returncode}; see mongod.log')
                try:
                    with socket.create_connection(('127.0.0.1', port), timeout=.2):
                        break
                except OSError:
                    if time.monotonic() > deadline:
                        raise TimeoutError('Isolated mongod did not start within 30 seconds')
                    time.sleep(.1)
            uri = f'mongodb://127.0.0.1:{port}/?serverSelectionTimeoutMS=600&connectTimeoutMS=300&socketTimeoutMS=1000&retryWrites=false'
        environment.update(HBS_TEST_MONGO_URI=uri, HBS_TEST_MONGO_DATABASE=database)
        game_port = free_port()
        environment['HBS_TEST_GAME_PORT'] = str(game_port)
        (work / 'Config/server.properties').write_text(
            f'MongoConnectionString={uri}\nMongoDatabaseName={database}\n'
            f'LogLevel=0\nServerPort={game_port}\nUseWebAPI=false\nAnimation=false\n')
        for stage in ('write', 'read', 'runtime-mismatch'):
            log = output / (stage + '.log')
            run([args.dotnet, str(assembly), stage], log, environment, cwd=work, timeout=180)
            result['stages'].append(stage_result(log))
            print(json.dumps(result['stages'][-1]), flush=True)
        if mongod:
            log = output / 'outage.log'
            trigger = output / 'mongod-stopped.signal'
            with log.open('w') as stream:
                outage = subprocess.Popen([args.dotnet, str(assembly), 'outage', str(trigger)],
                                          cwd=work, env=environment, stdin=subprocess.DEVNULL,
                                          stdout=stream, stderr=subprocess.STDOUT)
                deadline = time.monotonic() + 35
                while 'OUTAGE_READY' not in log.read_text(errors='replace'):
                    if outage.poll() is not None:
                        raise RuntimeError('Outage probe exited before it initialized against Mongo; see outage.log')
                    if time.monotonic() > deadline:
                        raise TimeoutError('Outage probe did not initialize in time')
                    time.sleep(.1)
                # Stop only this runner's known child, never a system/external Mongo.
                mongod.send_signal(signal.SIGTERM)
                mongod.wait(timeout=25)
                result['mongo_shutdown_exit_code'] = mongod.returncode
                trigger.write_text('Owned isolated mongod has stopped.\n')
                outage.wait(timeout=90)
            if outage.returncode:
                raise RuntimeError('Outage checks failed:\n' + '\n'.join(log.read_text(errors='replace').splitlines()[-35:]))
            result['stages'].append(stage_result(log))
            print(json.dumps(result['stages'][-1]), flush=True)
            startup_log = output / 'startup-outage.log'
            run([args.dotnet, str(assembly), 'startup-outage'], startup_log, environment, cwd=work, timeout=35)
            result['stages'].append(stage_result(startup_log))
            print(json.dumps(result['stages'][-1]), flush=True)
        else:
            result['outage_skipped'] = 'External test Mongo is never stopped. Omit HBS_TEST_MONGO_URI to run owned-process outage checks.'
        after = fingerprint(work / 'Saves')
        result['readonly_saves_unchanged'] = before == after
        if before != after:
            raise AssertionError('Local Saves fixtures were changed by integration checks')
        result['assembly_sha256'] = hashlib.sha256(assembly.read_bytes()).hexdigest()
        result['assertions'] = sum(stage['assertions'] for stage in result['stages'])
        result['pass'] = True
    except Exception as error:
        result.update({'pass': False, 'error': str(error)})
        print(str(error), file=sys.stderr, flush=True)
    finally:
        if outage and outage.poll() is None:
            outage.terminate()
            try:
                outage.wait(timeout=10)
            except subprocess.TimeoutExpired:
                outage.kill()
                outage.wait(timeout=10)
        if mongod and mongod.poll() is None:
            mongod.terminate()
            try:
                mongod.wait(timeout=25)
            except subprocess.TimeoutExpired:
                mongod.kill()
                mongod.wait(timeout=10)
        (output / 'result.json').write_text(json.dumps(result, indent=2) + '\n')
    print(json.dumps({'pass': result['pass'], 'assertions': result.get('assertions'), 'output': str(output)}), flush=True)
    return 0 if result['pass'] else 1


if __name__ == '__main__':
    raise SystemExit(main())
