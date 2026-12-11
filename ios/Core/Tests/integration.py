#!/usr/bin/env python3
"""End-to-end test of the proxy on macOS: integration.py PATH_TO_SIDELINK_PROXY

Uses only local servers. What it cannot cover is cellular and USB, which need a real phone.
"""
import concurrent.futures
import hashlib
import json
import os
import socket
import struct
import subprocess
import sys
import threading
import time

BLOB = os.urandom(1 << 20)


def free_port():
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]


def serve(handler, family=socket.AF_INET, host="127.0.0.1"):
    s = socket.socket(family)
    s.bind((host, 0))
    s.listen(512)

    def handle(c):
        with c:
            try:
                handler(c)
            except OSError:
                pass

    def loop():
        while True:
            c, _ = s.accept()
            threading.Thread(target=handle, args=(c,), daemon=True).start()

    threading.Thread(target=loop, daemon=True).start()
    return s.getsockname()[1]


def read_exact(s, n):
    data = b""
    while len(data) < n:
        part = s.recv(n - len(data))
        assert part, f"connection closed after {len(data)} of {n} bytes"
        data += part
    return data


def read_all(s):
    parts = []
    while part := s.recv(1 << 18):
        parts.append(part)
    return b"".join(parts)


def echo_after_eof(c):
    c.sendall(read_all(c))


def send_blobs(c):
    for _ in range(struct.unpack(">I", read_exact(c, 4))[0]):
        c.sendall(BLOB)


def request(host, port, command=1):
    if ":" in host:
        address = b"\x04" + socket.inet_pton(socket.AF_INET6, host)
    elif host.replace(".", "").isdigit():
        address = b"\x01" + socket.inet_aton(host)
    else:
        address = b"\x03" + bytes([len(host)]) + host.encode()
    return bytes([5, command, 0]) + address + struct.pack(">H", port)


def dial(host, port, command=1):
    s = socket.create_connection(("127.0.0.1", PROXY), 20)
    s.sendall(b"\x05\x01\x00")
    assert read_exact(s, 2) == b"\x05\x00"
    s.sendall(request(host, port, command))
    return s, read_exact(s, 10)[1]


def connect(host, port):
    s, code = dial(host, port)
    assert code == 0, f"SOCKS error {code}"
    return s


def test_address_types():
    v4, v6 = serve(echo_after_eof), serve(echo_after_eof, socket.AF_INET6, "::1")
    wrong = []
    for host, port in (("127.0.0.1", v4), ("localhost", v4), ("::1", v6)):
        for attempt in range(100):  # Small, quick connections are where races show up.
            started = time.time()
            try:
                with connect(host, port) as s:
                    s.sendall(b"hello")
                    s.shutdown(socket.SHUT_WR)  # Also proves half-closed connections work.
                    got = read_all(s)
            except (OSError, AssertionError) as e:
                got = repr(e)
            if got != b"hello":
                wrong.append((host, attempt, got, f"{time.time() - started:.3f}s"))
    assert not wrong, f"{len(wrong)} of 300 wrong, first: {wrong[:8]}"


def test_split_and_pipelined_handshake():
    port = serve(echo_after_eof)
    message = b"\x05\x01\x00" + request("127.0.0.1", port) + b"early data"
    with socket.create_connection(("127.0.0.1", PROXY), 20) as s:
        s.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
        for i in range(len(message)):
            s.sendall(message[i:i + 1])
            time.sleep(0.002)
        time.sleep(0.2)
        s.shutdown(socket.SHUT_WR)
        assert read_all(s)[12:] == b"early data"
    with socket.create_connection(("127.0.0.1", PROXY), 20) as s:
        s.sendall(message)
        time.sleep(0.2)
        s.shutdown(socket.SHUT_WR)
        assert read_all(s)[12:] == b"early data"


def test_errors_are_reported():
    for host, port, command, expected in (
        ("127.0.0.1", free_port(), 1, 5),
        ("does-not-exist.invalid", 80, 1, 4),
        ("127.0.0.1", 80, 3, 7),
    ):
        started = time.time()
        s, code = dial(host, port, command)
        s.close()
        assert code == expected, f"{host} command {command}: expected {expected}, got {code}"
        assert time.time() - started < 10, f"{host} took too long to fail"


def test_rejects_password_only_clients():
    with socket.create_connection(("127.0.0.1", PROXY), 20) as s:
        s.sendall(b"\x05\x01\x02")
        assert read_exact(s, 2) == b"\x05\xff"
        assert s.recv(1) == b""


def test_download_intact_and_fast():
    count = 1024
    port = serve(send_blobs)
    expected, actual, received = hashlib.sha256(), hashlib.sha256(), 0
    started = time.time()
    with connect("127.0.0.1", port) as s:
        s.sendall(struct.pack(">I", count))
        while part := s.recv(1 << 18):
            actual.update(part)
            received += len(part)
    seconds = time.time() - started
    for _ in range(count):
        expected.update(BLOB)
    assert received == count << 20 and actual.digest() == expected.digest()
    mbps = received * 8 / seconds / 1e6
    print(f"      {mbps:.0f} Mbps on one connection")
    assert mbps > 600, "slower than the phone's USB 2.0 port"


def test_upload_intact():
    def digest(c):
        c.sendall(hashlib.sha256(read_all(c)).digest())
    with connect("127.0.0.1", serve(digest)) as s:
        for _ in range(64):
            s.sendall(BLOB)
        s.shutdown(socket.SHUT_WR)
        assert read_all(s) == hashlib.sha256(BLOB * 64).digest()


def test_slow_reader_does_not_fill_memory():
    with connect("127.0.0.1", serve(send_blobs)) as s:
        s.sendall(struct.pack(">I", 1024))
        time.sleep(3)
        rss = int(subprocess.check_output(["ps", "-o", "rss=", "-p", str(PROCESS.pid)])) / 1024
        print(f"      {rss:.0f} MB resident")
        assert rss < 200


def status():
    with connect("status.sidelink.invalid", 80) as s:
        s.sendall(b"GET / HTTP/1.1\r\nHost: x\r\n\r\n")
        return json.loads(read_all(s).split(b"\r\n\r\n", 1)[1])


def check_nothing_left_open():
    for _ in range(50):
        if (active := status()["active"]) == 1:  # Only the status request itself.
            return
        time.sleep(0.1)
    raise AssertionError(f"{active - 1} connections left open")


def test_many_connections():
    port = serve(echo_after_eof)

    def one(i):
        data = BLOB[i:i + 50000]
        with connect("localhost", port) as s:
            s.sendall(data)
            s.shutdown(socket.SHUT_WR)
            return read_all(s) == data

    with concurrent.futures.ThreadPoolExecutor(100) as pool:
        assert all(pool.map(one, range(500)))


def ss_address(host, port):
    return request(host, port)[3:]


def uot_address(host, port):
    if ":" in host:
        return b"\x01" + socket.inet_pton(socket.AF_INET6, host) + struct.pack(">H", port)
    if host.replace(".", "").isdigit():
        return b"\x00" + socket.inet_aton(host) + struct.pack(">H", port)
    return b"\x02" + bytes([len(host)]) + host.encode() + struct.pack(">H", port)


def udp_echo():
    """Answers on 127.0.0.1 and ::1 alike, as names can resolve to either."""
    s = socket.socket(socket.AF_INET6, socket.SOCK_DGRAM)
    s.setsockopt(socket.IPPROTO_IPV6, socket.IPV6_V6ONLY, 0)
    s.bind(("::", 0))

    def loop():
        while True:
            data, sender = s.recvfrom(65535)
            s.sendto(b"echo:" + data, sender)

    threading.Thread(target=loop, daemon=True).start()
    return s.getsockname()[1]


def test_shadowsocks_tcp():
    port = serve(echo_after_eof)
    for host in ("127.0.0.1", "localhost"):
        with socket.create_connection(("127.0.0.1", PROXY), 20) as s:
            s.sendall(ss_address(host, port) + b"plain")  # No reply comes first, unlike SOCKS.
            s.shutdown(socket.SHUT_WR)
            assert read_all(s) == b"plain", host


def read_uot(s, connected):
    address = None
    if not connected:
        kind = read_exact(s, 1)[0]
        size = {0: 4, 1: 16}.get(kind) or read_exact(s, 1)[0]
        address = (kind, read_exact(s, size), struct.unpack(">H", read_exact(s, 2))[0])
    length = struct.unpack(">H", read_exact(s, 2))[0]
    return address, read_exact(s, length)


def test_udp_over_tcp():
    port = udp_echo()
    v4, v6 = (0, socket.inet_aton("127.0.0.1"), port), (1, socket.inet_pton(socket.AF_INET6, "::1"), port)
    with socket.create_connection(("127.0.0.1", PROXY), 20) as s:
        # The request: not connected, with an address that is then ignored.
        s.sendall(ss_address("sp.v2.udp-over-tcp.arpa", 0) + b"\x00" + ss_address("0.0.0.0", 0))
        for host, want in (("127.0.0.1", [v4]), ("::1", [v6]), ("localhost", [v4, v6])):
            for i in range(20):
                payload = f"{host} {i}".encode() * (1 + i * 5)  # Up to about 1,200 bytes, like real packets.
                s.sendall(uot_address(host, port) + struct.pack(">H", len(payload)) + payload)
                address, data = read_uot(s, connected=False)
                assert data == b"echo:" + payload, (host, i, data[:40])
                assert address in want, (host, address)  # Replies name the IP address, even for a name.
        # Several packets in one write, split at awkward places.
        frames = b"".join(uot_address("127.0.0.1", port) + struct.pack(">H", 3) + bytes([65 + i]) * 3 for i in range(10))
        for i in range(0, len(frames), 7):
            s.sendall(frames[i:i + 7])
        got = sorted(read_uot(s, connected=False)[1] for _ in range(10))
        assert got == sorted(b"echo:" + bytes([65 + i]) * 3 for i in range(10)), got


def test_udp_over_tcp_connected():
    port = udp_echo()
    with socket.create_connection(("127.0.0.1", PROXY), 20) as s:
        s.sendall(ss_address("sp.v2.udp-over-tcp.arpa", 0) + b"\x01" + ss_address("127.0.0.1", port))
        for i in range(5):
            s.sendall(struct.pack(">H", 5) + b"ping" + bytes([48 + i]))
            assert read_uot(s, connected=True)[1] == b"echo:ping" + bytes([48 + i])


def test_status_says_udp():
    assert status()["udp"] is True


def test_only_reachable_on_loopback():
    with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as u:
        u.connect(("192.0.2.1", 9))  # Sends nothing; just picks the outward-facing address.
        address = u.getsockname()[0]
    assert not address.startswith("127.")
    try:
        socket.create_connection((address, PROXY), 3).close()
    except OSError:
        return
    raise AssertionError(f"proxy is exposed on {address}")


PROXY = free_port()
PROCESS = subprocess.Popen([sys.argv[1], str(PROXY)])
failed = 0
try:
    for _ in range(100):
        try:
            socket.create_connection(("127.0.0.1", PROXY), 1).close()
            break
        except OSError:
            time.sleep(0.1)
    for name, test in list(globals().items()):
        if name.startswith("test_"):
            try:
                test()
                check_nothing_left_open()
                print(f"ok    {name}", flush=True)
            except Exception as e:
                failed += 1
                print(f"FAIL  {name}: {type(e).__name__}: {e}", flush=True)
finally:
    PROCESS.kill()
sys.exit(1 if failed else 0)
