"""Real Java SSLSocket <-> .NET SslStream transport checks.

From try_25/connection; the plaintext probe allows the server's full 10-second
handshake deadline plus scheduling margin on .NET Core 3.1.

Compile the two sample programs OUTSIDE the archive, then supply --java,
--classes, --dotnet, and --server-dll. All keys/certs are temporary fixtures.
No production files or endpoints are changed. Requires Python 3 and openssl.
"""
import argparse
import concurrent.futures
import os
from pathlib import Path
import socket
import ssl
import subprocess
import tempfile
import threading
import time


class Process:
    def __init__(self, command, env=None):
        self.lines = []
        self.proc = subprocess.Popen(command, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                     stderr=subprocess.STDOUT, text=True, env=env)
        self.reader = threading.Thread(target=self._read, daemon=True)
        self.reader.start()

    def _read(self):
        for line in self.proc.stdout:
            self.lines.append(line.rstrip())

    def wait_for(self, prefix, timeout=15):
        end = time.monotonic() + timeout
        while time.monotonic() < end:
            if any(line.startswith(prefix) for line in self.lines): return
            if self.proc.poll() is not None: break
            time.sleep(.03)
        raise AssertionError((prefix, self.lines))

    def stop(self, newline=False):
        if self.proc.poll() is None:
            if newline:
                self.proc.stdin.write('\n')
                self.proc.stdin.flush()
            else: self.proc.terminate()
            try: self.proc.wait(timeout=15)
            except subprocess.TimeoutExpired:
                self.proc.kill()
                self.proc.wait()
                raise AssertionError('Transport did not shut down')
        self.reader.join(timeout=2)


def openssl(*args):
    result = subprocess.run(['openssl', *map(str, args)], capture_output=True, text=True)
    if result.returncode: raise AssertionError(result.stderr)


def free_port():
    with socket.socket() as s:
        s.bind(('127.0.0.1', 0))
        return s.getsockname()[1]


def frame(payload, identifier=10101, version=0):
    return identifier.to_bytes(2, 'big') + len(payload).to_bytes(3, 'big') + version.to_bytes(2, 'big') + payload


def receive_exact(s, length):
    output = bytearray()
    while len(output) < length:
        part = s.recv(length - len(output))
        if not part: raise AssertionError('Unexpected EOF')
        output.extend(part)
    return bytes(output)


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument('--java', required=True)
    p.add_argument('--classes', required=True)
    p.add_argument('--dotnet', required=True)
    p.add_argument('--server-dll', required=True)
    a = p.parse_args()
    checks = []
    with tempfile.TemporaryDirectory(prefix='boom-tls-check-') as directory:
        d = Path(directory)
        # Endpoint guard accepts only the native loopback route, including the
        # regional override and shared port; fixtures are not production libs.
        native = d/'native-endpoint-fixture'
        with native.open('wb') as f:
            f.write(b'\x7fELF\x01\x01' + b'\0'*12 + b'\x28\0')
            for offset, size, value in [(0x576700, 5, b'9339'), (0x57673e, 23, b'127.0.0.1'),
                                        (0x576755, 29, b'127.0.0.1')]:
                f.seek(offset)
                f.write(value + b'\0'*(size-len(value)))
        command = [a.java, '-cp', a.classes, 'boom.connection.EndpointCheckMain', str(native), '9339']
        assert subprocess.run(command, capture_output=True).returncode == 0
        for offset, size, replacement in [(0x57673e, 23, b'100.99.99.21'),
                                           (0x576755, 29, b'redirect.example'), (0x576700, 5, b'9443')]:
            original = native.read_bytes()
            with native.open('r+b') as f:
                f.seek(offset)
                f.write(replacement + b'\0'*(size-len(replacement)))
            assert subprocess.run(command, capture_output=True).returncode != 0
            native.write_bytes(original)
        checks.append('native endpoint guard accepts loopback and rejects host/region/port bypasses')
        for name in ['ca', 'untrusted']:
            openssl('req', '-x509', '-newkey', 'rsa:2048', '-nodes', '-days', '1',
                    '-subj', '/CN=Boom Test ' + name, '-keyout', d/(name+'.key'), '-out', d/(name+'.pem'),
                    '-addext', 'basicConstraints=critical,CA:TRUE',
                    '-addext', 'keyUsage=critical,keyCertSign,cRLSign')
        openssl('req', '-newkey', 'rsa:2048', '-nodes', '-subj', '/CN=localhost',
                '-keyout', d/'server.key', '-out', d/'server.csr')
        (d/'server.ext').write_text('subjectAltName=DNS:localhost\nbasicConstraints=critical,CA:FALSE\n'
                                   'keyUsage=critical,digitalSignature,keyEncipherment\nextendedKeyUsage=serverAuth\n')
        openssl('x509', '-req', '-in', d/'server.csr', '-CA', d/'ca.pem', '-CAkey', d/'ca.key',
                '-CAcreateserial', '-days', '1', '-extfile', d/'server.ext', '-out', d/'server.pem')
        openssl('pkcs12', '-export', '-inkey', d/'server.key', '-in', d/'server.pem',
                '-certfile', d/'ca.pem', '-passout', 'pass:temporary-test-only', '-out', d/'server.pfx')
        tls_port = free_port()
        env = dict(os.environ, BOOM_GAME_TLS_PFX_PASSWORD='temporary-test-only')
        server = Process([a.dotnet, a.server_dll, str(d/'server.pfx'), str(tls_port)], env)
        bridge = None
        try:
            server.wait_for('LISTENING ')

            def start_bridge(host, ca):
                port = free_port()
                b = Process([a.java, '-Djava.net.preferIPv4Stack=true', '-cp', a.classes,
                             'boom.connection.BridgeMain', host, str(tls_port), str(port), str(ca)])
                b.wait_for('LISTENING ')
                return b, port

            bridge, port = start_bridge('localhost', d/'ca.pem')
            with socket.create_connection(('127.0.0.1', port), timeout=5) as s:
                s.settimeout(10)
                # Empty message plus a complete fragmented binary frame.
                empty = frame(b'', 10108, 65535)
                for byte in empty: s.sendall(bytes([byte]))
                assert receive_exact(s, len(empty)) == empty
                data = frame(bytes(range(256)) * 400)
                for start in range(0, len(data), 331): s.sendall(data[start:start+331])
                assert receive_exact(s, len(data)) == data
                # Coalesced frames must still be read independently by the TLS server.
                joined = frame(b'first', 14102) + frame(b'second\x00\xff', 14101)
                s.sendall(joined)
                assert receive_exact(s, len(joined)) == joined
            bridge.wait_for('TLS_READY TLSv1.2')
            checks.extend(['TLS 1.2 handshake', 'empty frame/version', 'fragmented 102400-byte binary payload',
                           'coalesced frames'])

            def roundtrip(index):
                with socket.create_connection(('127.0.0.1', port), timeout=5) as s:
                    s.settimeout(10)
                    data = frame(bytes([index]) * 4096)
                    s.sendall(data)
                    assert receive_exact(s, len(data)) == data
            for i in range(6): roundtrip(i)
            checks.append('six EOF/reconnect cycles')
            with concurrent.futures.ThreadPoolExecutor(max_workers=3) as pool:
                list(pool.map(roundtrip, [20, 21, 22]))
            checks.append('three simultaneous native TCP sessions')
            bridge.stop()
            bridge = None

            for host, ca, label in [('127.0.0.1', d/'ca.pem', 'wrong hostname rejected'),
                                     ('localhost', d/'untrusted.pem', 'untrusted CA rejected')]:
                bad, bad_port = start_bridge(host, ca)
                try:
                    with socket.create_connection(('127.0.0.1', bad_port), timeout=5) as s:
                        s.settimeout(10)
                        s.sendall(frame(b'never-forward-this'))
                        try: data = s.recv(32)
                        except ConnectionResetError: data = b''
                        assert data == b'', (label, data)
                    bad.wait_for('TLS_FAILED ')
                    assert not any(line.startswith('TLS_READY ') for line in bad.lines)
                finally: bad.stop()
                checks.append(label)

            # A leaf certificate cannot silently become a custom CA trust anchor.
            leaf = Process([a.java, '-cp', a.classes, 'boom.connection.BridgeMain', 'localhost',
                            str(tls_port), str(free_port()), str(d/'server.pem')])
            leaf.proc.wait(timeout=10)
            leaf.stop()
            assert leaf.proc.returncode != 0 and not any(x.startswith('LISTENING ') for x in leaf.lines)
            checks.append('leaf certificate trust bundle rejected')

            before = sum(x.startswith('FRAME ') for x in server.lines)
            with socket.create_connection(('127.0.0.1', tls_port), timeout=5) as s:
                s.settimeout(15)
                s.sendall(frame(b'plaintext-must-not-be-a-game-message'))
                try: reply = s.recv(64)
                except ConnectionResetError: reply = b''
                # A TLS alert is allowed; an echoed raw game frame is not.
                assert reply != frame(b'plaintext-must-not-be-a-game-message')
            assert sum(x.startswith('FRAME ') for x in server.lines) == before
            checks.append('plaintext game connection rejected')

            ctx = ssl.create_default_context(cafile=str(d/'ca.pem'))
            ctx.minimum_version = ctx.maximum_version = ssl.TLSVersion.TLSv1_2
            with ctx.wrap_socket(socket.create_connection(('127.0.0.1', tls_port), timeout=5),
                                 server_hostname='localhost') as s:
                s.settimeout(10)
                s.sendall(b'\x27\x75' + (1048577).to_bytes(3, 'big') + b'\0\0')
                assert s.recv(1) == b''
            checks.append('oversized payload rejected before allocation')
            assert any(x.startswith('CONNECTED 127.0.0.1:') for x in server.lines)
            checks.append('TLS listener exposes real socket peer')
        finally:
            if bridge is not None: bridge.stop()
            server.stop(newline=True)
        assert server.proc.returncode == 0, server.lines
        checks.append('listener/bridge shutdown completes')
    print('PASS:', len(checks), 'transport/security checks')
    for check in checks: print('  ' + check)


if __name__ == '__main__': main()
