"""Local Windows checks. Pass --torrent to also start aria2 and test a local transfer."""
import argparse
import hashlib
import http.server
import pathlib
import shutil
import socket
import struct
import subprocess
import tempfile
import threading
import urllib.parse

ROOT = pathlib.Path(__file__).resolve().parents[2]
ARIA2 = ROOT / 'windows/Tools/aria2c.exe'
parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument('--torrent', action='store_true', help='Test a private transfer using aria2')
args = parser.parse_args()
if args.torrent and not ARIA2.exists():
    parser.error('Run windows/scripts/fetch-tools.ps1 first')


def bencode(value):
    if isinstance(value, int):
        return b'i' + str(value).encode() + b'e'
    if isinstance(value, bytes):
        return str(len(value)).encode() + b':' + value
    if isinstance(value, list):
        return b'l' + b''.join(map(bencode, value)) + b'e'
    return b'd' + b''.join(bencode(k) + bencode(value[k]) for k in sorted(value)) + b'e'


def free_port():
    with socket.socket() as s:
        s.bind(('127.0.0.1', 0))
        return s.getsockname()[1]


subprocess.run(['dotnet', 'build', str(ROOT / 'windows/tests'), '-c', 'Release'], check=True)
with tempfile.TemporaryDirectory(prefix='mc-magnet-test-') as temporary:
    work = pathlib.Path(temporary)
    seed = work / 'seed'
    payload = seed / 'sample'
    payload.mkdir(parents=True)
    # Deterministic, newly created data; no public swarm or third-party content.
    data = bytes(range(256)) * 32768
    contents = {'first.bin': data[:4*1024*1024], 'second.bin': data[4*1024*1024:]}
    for name, body in contents.items():
        (payload / name).write_bytes(body)
    piece_size = 65536
    info = {b'name': b'sample', b'piece length': piece_size, b'private': 1,
            b'pieces': b''.join(hashlib.sha1(data[i:i+piece_size]).digest()
                                for i in range(0, len(data), piece_size)),
            b'files': [{b'length': len(body), b'path': [name.encode()]}
                       for name, body in contents.items()]}
    infohash = hashlib.sha1(bencode(info)).hexdigest()
    seed_port = free_port()

    class Tracker(http.server.BaseHTTPRequestHandler):
        def do_GET(self):
            if self.path.startswith('/range'):
                if self.headers.get('Range'):
                    self.send_error(403)
                    return
                self.send_response(200)
                self.send_header('Content-Disposition', 'attachment; filename="plain.bin"')
                self.send_header('Content-Length', str(len(data)))
                self.end_headers()
                self.wfile.write(data)
                return
            peers = socket.inet_aton('127.0.0.1') + struct.pack('!H', seed_port)
            body = bencode({b'interval': 1, b'complete': 1, b'incomplete': 1, b'peers': peers})
            self.send_response(200)
            self.send_header('Content-Length', str(len(body)))
            self.end_headers()
            self.wfile.write(body)

        def log_message(self, *args):
            pass

    tracker = http.server.ThreadingHTTPServer(('127.0.0.1', 0), Tracker)
    threading.Thread(target=tracker.serve_forever, daemon=True).start()
    announce = f'http://127.0.0.1:{tracker.server_port}/announce'
    torrent = work / 'sample.torrent'
    torrent.write_bytes(bencode({b'announce': announce.encode(), b'info': info}))
    magnet = f'magnet:?xt=urn:btih:{infohash}&dn=sample&tr={urllib.parse.quote(announce, safe="")}'
    dotnet = shutil.which('dotnet')
    executable = ROOT / 'windows/tests/bin/Release/net10.0-windows/WindowsChecks.dll'
    checks = [dotnet, str(executable), str(work), str(torrent), magnet, announce]
    if not args.torrent:
        try:
            subprocess.run(checks, check=True, timeout=60)
        finally:
            tracker.shutdown()
            tracker.server_close()
        raise SystemExit(0)
    with (work/'seed.log').open('w') as seed_log:
        seeder = subprocess.Popen([ARIA2, '--no-conf=true', f'--dir={seed}', '--check-integrity=true',
                                   '--seed-ratio=0', '--max-upload-limit=768K', '--interface=127.0.0.1', '--seed-time=10',
                                   '--enable-dht=false', '--enable-dht6=false',
                                   '--enable-peer-exchange=false', f'--listen-port={seed_port}',
                                   str(torrent)], stdout=seed_log, stderr=subprocess.STDOUT)
        try:
            subprocess.run([*checks, '--torrent'],
                           check=True, timeout=150)
            print('PASS: private local torrent, magnet, range fallback and browser bridge')
        finally:
            seeder.terminate()
            seeder.wait(timeout=10)
            tracker.shutdown()
            tracker.server_close()
