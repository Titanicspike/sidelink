"""Runs pip with large downloads split over several connections, so Sidelink can use both links.

    python sidelink-pip.py install torch
    python sidelink-pip.py install -r requirements.txt
    py -3.12 sidelink-pip.py download numpy -d wheels

Run it with the Python you want to install into; everything after the script name goes to pip.

pip fetches each file over one connection, which Sidelink has to keep on one link. This script runs a small
mirror on this PC and points pip at it. When pip asks for a large file, the mirror fetches it from the real index
in parts, several at once, then hands it to pip. pip still checks every file's hash, and its cache keeps working.
It only uses the standard library.
"""
import gzip
import http.client
import http.server
import os
import queue
import re
import shutil
import subprocess
import sys
import tempfile
import threading
import time
import urllib.parse
import urllib.request

PORT = 47090  # Fixed, so pip's cache recognises files from one run to the next
CHUNK = 1 << 20
TIMEOUT = 60
PAGE_TYPES = ("text/html", "application/vnd.pypi.simple", "application/json")
DEBUG = bool(os.environ.get("SIDELINK_PIP_DEBUG"))
PASS_REQUEST = ("Accept", "User-Agent", "If-None-Match", "If-Modified-Since", "Cache-Control")
PASS_RESPONSE = ("Content-Type", "Cache-Control", "ETag", "Last-Modified", "Expires", "Age")


pool = threading.local()  # Kept-alive connections for pages and small files, one set per mirror thread
DIST = re.compile(r"\.(whl|zip|tar\.gz|tgz|tar\.bz2|tar\.xz)$")


def connect(host):
    proxy = os.environ.get("HTTPS_PROXY") or os.environ.get("https_proxy")
    if proxy:
        p = urllib.parse.urlsplit(proxy)
        conn = http.client.HTTPSConnection(p.hostname, p.port or 80, timeout=TIMEOUT)
        conn.set_tunnel(host, 443)
    else:
        conn = http.client.HTTPSConnection(host, timeout=TIMEOUT)
    return conn


def open_upstream(url, headers, method="GET"):
    """One request on a kept-alive connection. Redirects, 304 and errors come back as they are."""
    parts = urllib.parse.urlsplit(url)
    path = parts.path + (f"?{parts.query}" if parts.query else "")
    conns = pool.__dict__.setdefault("conns", {})
    for attempt in (1, 2):
        conn = conns.get(parts.netloc) or conns.setdefault(parts.netloc, connect(parts.netloc))
        try:
            conn.request(method, path, headers=headers)
            return conn.getresponse()
        except (OSError, http.client.HTTPException):
            conn.close()
            del conns[parts.netloc]
            if attempt == 2:
                raise


class Mirror(http.server.BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"
    prefix = ""  # http://127.0.0.1:port/u/

    def log_message(self, *args):
        pass

    def upstream_url(self):
        if not self.path.startswith("/u/"):
            return None
        return "https://" + self.path[3:]

    def do_HEAD(self):
        self.handle_request(head=True)

    def do_GET(self):
        self.handle_request(head=False)

    def handle_request(self, head):
        started = time.monotonic()
        try:
            self.handle_request2(head)
        finally:
            if DEBUG:
                print(f"[mirror] {time.monotonic() - started:6.2f} s {self.command} {self.path[-70:]}", file=sys.stderr, flush=True)

    def handle_request2(self, head):
        url = self.upstream_url()
        if url is None:
            self.send_error(404)
            return
        headers = {h: self.headers[h] for h in PASS_REQUEST if self.headers[h]}
        self._started = False
        try:
            if DIST.search(urllib.parse.urlsplit(url).path):
                if head or not self.send_in_parts(url, headers):
                    response = open_upstream(url, headers, "HEAD" if head else "GET")
                    self.start(response.status, response, int(response.headers.get("Content-Length") or 0))
                    shutil.copyfileobj(response, self.wfile, CHUNK)
                return
            # Pages and small files such as .metadata: fetched compressed, read whole.
            response = open_upstream(url, {**headers, "Accept-Encoding": "gzip"}, "HEAD" if head else "GET")
            body = response.read()  # Read even for HEAD, so the connection can be used again
            if response.headers.get("Content-Encoding") == "gzip":
                body = gzip.decompress(body)
            if response.headers.get("Content-Type", "").startswith(PAGE_TYPES):
                body = self.rewrite(body, urllib.parse.urlsplit(url).netloc)  # Links point back at the mirror. Never other files: pip checks their hashes.
            length = int(response.headers.get("Content-Length") or 0) if head else len(body)
            self.start(response.status, response, length)
            if not head:
                self.wfile.write(body)
        except (OSError, http.client.HTTPException, ValueError) as e:
            if not self.headers_sent():
                self.send_error(502, str(e))
            else:
                self.close_connection = True

    def headers_sent(self):
        return getattr(self, "_started", False)

    def start(self, status, response, length):
        self._started = True
        self.send_response(status)
        for h in PASS_RESPONSE:
            if response.headers.get(h):
                self.send_header(h, response.headers[h])
        if location := response.headers.get("Location"):
            self.send_header("Location", self.rewrite(urllib.parse.urljoin(self.upstream_url(), location).encode()).decode())
        self.send_header("Content-Length", str(length))
        self.end_headers()

    def rewrite(self, body, host=None):
        body = body.replace(b"https://", self.prefix.encode())
        if host:  # Links that start with / belong to the page's own site
            body = re.sub(rb'((?:href|src)="|"url":\s*")/(?!/)', lambda m: m[1] + f"/u/{host}/".encode(), body)
        return body

    def send_in_parts(self, url, headers):
        """Large files: fetched in pieces by the workers and passed on in order. False to fetch normally."""
        probe = open_upstream(url, {h: v for h, v in headers.items() if h == "User-Agent"}, "HEAD")
        probe.read()
        size = int(probe.headers.get("Content-Length") or 0)
        if probe.status != 200 or size < 2 * PIECE or probe.headers.get("Accept-Ranges") != "bytes":
            return False
        with tempfile.TemporaryFile() as f:
            download = Download(url, size, f)
            self.start(200, probe, size)  # Straight away: pip gives up on a server that is silent for 15 s
            for i in range(len(download.pieces)):
                start, end = download.wait(i)
                with download.lock:
                    f.seek(start)
                    data = f.read(end - start + 1)
                self.wfile.write(data)
        return True


class Download:
    """A file split into pieces, which the workers fetch in any order."""

    def __init__(self, url, size, f):
        self.url, self.f = url, f
        self.pieces = [(s, min(s + PIECE, size) - 1) for s in range(0, size, PIECE)]
        self.done = [False] * len(self.pieces)
        self.failed = None
        self.lock = threading.Condition()
        for i in range(len(self.pieces)):
            jobs.put((self, i, 1))

    def wait(self, i):
        with self.lock:
            while not self.done[i] and self.failed is None:
                self.lock.wait()
            if self.failed is not None:
                raise OSError(f"a piece could not be fetched: {self.failed}")
        return self.pieces[i]


PIECE = 4 << 20
WORKERS = 8
jobs = queue.Queue()


def worker():
    """Keeps its own connection open, so the pieces it fetches go over one link without new handshakes."""
    conns = {}
    while True:
        download, i, attempt = jobs.get()
        start, end = download.pieces[i]
        parts = urllib.parse.urlsplit(download.url)
        try:
            conn = conns.get(parts.netloc) or conns.setdefault(parts.netloc, connect(parts.netloc))
            conn.request("GET", parts.path + (f"?{parts.query}" if parts.query else ""),
                         headers={"Range": f"bytes={start}-{end}", "User-Agent": "sidelink-pip"})
            r = conn.getresponse()
            if r.status != 206:
                r.read()
                raise ValueError(f"the server answered {r.status} to a byte range")
            position = start
            while chunk := r.read(CHUNK):
                with download.lock:
                    download.f.seek(position)
                    download.f.write(chunk)
                position += len(chunk)
            if position != end + 1:
                raise ValueError("a piece was cut short")
            with download.lock:
                download.done[i] = True
                download.lock.notify_all()
        except (OSError, ValueError, http.client.HTTPException) as e:
            if conn := conns.pop(parts.netloc, None):
                conn.close()
            if attempt < 3:
                jobs.put((download, i, attempt + 1))  # Another worker, likely on the other link, tries it
            else:
                with download.lock:
                    download.failed = e
                    download.lock.notify_all()


def start_mirror():
    for port in (PORT, 0):
        try:
            server = http.server.ThreadingHTTPServer(("127.0.0.1", port), Mirror)
            break
        except OSError:
            continue
    server.daemon_threads = True
    Mirror.prefix = f"http://127.0.0.1:{server.server_address[1]}/u/"
    threading.Thread(target=server.serve_forever, daemon=True).start()
    for _ in range(WORKERS):
        threading.Thread(target=worker, daemon=True).start()
    return server


def through_mirror(url):
    return Mirror.prefix + url[len("https://"):] if url.startswith("https://") else url


def configured_index():
    if url := os.environ.get("PIP_INDEX_URL"):
        return url
    result = subprocess.run([sys.executable, "-m", "pip", "config", "get", "global.index-url"],
                            capture_output=True, text=True)
    return result.stdout.strip() if result.returncode == 0 and result.stdout.strip() else "https://pypi.org/simple"


def pip_args(args):
    """Points every index pip is given at the mirror."""
    out, given = [], False
    i = 0
    while i < len(args):
        arg = args[i]
        if arg in ("-i", "--index-url", "--extra-index-url") and i + 1 < len(args):
            given |= arg != "--extra-index-url"
            out += [arg, through_mirror(args[i + 1])]
            i += 2
            continue
        if m := re.match(r"(--index-url|--extra-index-url)=(.*)", arg):
            given |= m[1] == "--index-url"
            arg = f"{m[1]}={through_mirror(m[2])}"
        out.append(arg)
        i += 1
    if out and out[0] in ("install", "download", "wheel"):
        if not given and "--no-index" not in out:
            out[1:1] = ["--index-url", through_mirror(configured_index())]
        out[1:1] = ["--trusted-host", "127.0.0.1"]
    return out


def main():
    if not sys.argv[1:]:
        print(__doc__)
        return 2
    start_mirror()
    env = {**os.environ}
    if extra := env.pop("PIP_EXTRA_INDEX_URL", None):
        env["PIP_EXTRA_INDEX_URL"] = " ".join(through_mirror(u) for u in extra.split())
    env.pop("PIP_INDEX_URL", None)
    # The mirror is on this PC: never send pip's requests to it through a proxy.
    env["NO_PROXY"] = ",".join(filter(None, [env.get("NO_PROXY"), "127.0.0.1"]))
    return subprocess.call([sys.executable, "-m", "pip", *pip_args(sys.argv[1:])], env=env)


if __name__ == "__main__":
    sys.exit(main())
