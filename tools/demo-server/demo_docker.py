"""The Docker half of the demo: a pretend VM that boots, a pretend Docker Engine, and a pretend ssh.

demo_server.py imports this. demo-ssh.cmd runs it as a stand-in for ssh (point PDC_SSH at that file),
so PDC's real setup and connection code runs, without a VM, Docker or network behind it.

Nothing is installed or run anywhere. Set DEMO_FAIL=install before starting the demo server to see
setup fail once at that step.
"""
import base64
import hashlib
import json
import os
import socket
import sys
import threading
import time
import urllib.parse
import urllib.request
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

PORT = int(os.environ.get("DEMO_DOCKER_PORT", "8007"))
MARK = "PDC Docker machine"
IP = "192.168.1.45"


def container(cid, name, image, state, status, stack="", ports=(), cpu=0.0, mem=0):
    return {"Id": hashlib.sha256(name.encode()).hexdigest(), "Names": ["/" + name], "Image": image, "State": state, "Status": status,
            "Labels": {"com.docker.compose.project": stack} if stack else {}, "cpu": cpu, "mem": mem,
            "Ports": [{"IP": "0.0.0.0", "PrivatePort": a, "PublicPort": b, "Type": "tcp"} for a, b in ports]}


EXAMPLES = [
    container(1, "jellyfin", "jellyfin/jellyfin:latest", "running", "Up 6 days", "media", [(8096, 8096)], 14.2, 1130),
    container(2, "sonarr", "lscr.io/linuxserver/sonarr:latest", "running", "Up 6 days", "media", [(8989, 8989)], 0.8, 236),
    container(3, "immich-server", "ghcr.io/immich-app/immich-server:release", "running", "Up 2 days", "photos", [(2283, 2283)], 3.1, 612),
    container(4, "immich-db", "postgres:16", "running", "Up 2 days", "photos", [], 0.6, 340),
    container(5, "immich-ml", "ghcr.io/immich-app/immich-machine-learning:release", "exited", "Exited (137) 3 hours ago", "photos"),
    container(6, "uptime-kuma", "louislam/uptime-kuma:1", "running", "Up 9 days", "", [(3001, 3001)], 0.4, 118),
    container(7, "it-tools", "corentinth/it-tools:latest", "exited", "Exited (0) 5 days ago", "", []),
]


class State:
    def __init__(self):
        self.vm = None  # {"vmid", "cfg", "status", "booted"}
        self.installed = 0.0
        self.containers = []
        self.fail = os.environ.get("DEMO_FAIL", "")

    def list(self):
        # A few examples turn up a little after Docker is installed, as if you'd started them.
        if self.installed and time.time() - self.installed > 45 and not self.containers:
            self.containers = [dict(c) for c in EXAMPLES]
        return self.containers

    def cores(self):
        return int(self.vm["cfg"].get("vcpus", 2)) if self.vm else 2

    def mem_mb(self):
        return int(self.vm["cfg"].get("memory", 4096)) if self.vm else 4096

    def disk_gb(self):
        return int(self.vm["disk"]) if self.vm else 40

    def figures(self):
        run = [c for c in self.list() if c["State"] == "running"]
        t = time.time()
        used = 500 + sum(c["mem"] for c in run)
        busy = int(sum(c["cpu"] for c in run) * (1 + 0.2 * ((t // 3) % 3 - 1))) + 3
        return {"cores": self.cores(), "mem_mb": self.mem_mb(), "disk_gb": self.disk_gb(), "used_mb": used, "busy": busy,
                "stats": [[c["Id"], round(c["cpu"] * (1 + 0.15 * ((t // 3) % 3 - 1)), 2), c["mem"]] for c in run]}


STATE = State()


def boot_lines():
    key = base64.b64encode(b"\0\0\0\x0bssh-ed25519\0\0\0 " + b"d" * 32).decode()
    yield "Booting `Debian GNU/Linux'\r\n\r\nLoading Linux ...\r\n"
    yield "[    0.000000] Linux version 6.12 (demo)\r\n[  OK  ] Reached target network-online.target\r\n"
    yield "ci-info: ++++++++++++++++Net device info+++++++++++++++\r\n"
    yield f"ci-info: | ens18 | True | {IP} | 255.255.255.0 | global | bc:24:11:00:00:2d |\r\n"
    yield f"ci-info: |  lo   | True | 127.0.0.1 | 255.0.0.0 | host | . |\r\n"
    yield f"-----BEGIN SSH HOST KEY KEYS-----\r\nssh-ed25519 {key} root@docker\r\n-----END SSH HOST KEY KEYS-----\r\n"
    yield "\r\ndocker login: "


def serve_console(handler):
    """The websocket behind PVE's serial console: says OK, then what a new Debian VM prints."""
    accept = base64.b64encode(hashlib.sha1((handler.headers["Sec-WebSocket-Key"] + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11").encode()).digest()).decode()
    handler.send_response(101)
    for k, v in (("Upgrade", "websocket"), ("Connection", "Upgrade"), ("Sec-WebSocket-Accept", accept), ("Sec-WebSocket-Protocol", "binary")):
        handler.send_header(k, v)
    handler.end_headers()
    handler.wfile.flush()
    handler.close_connection = True

    def send(text):
        b = text.encode()
        head = bytes([0x82, len(b)]) if len(b) < 126 else bytes([0x82, 126]) + len(b).to_bytes(2, "big")
        handler.wfile.write(head + b)
        handler.wfile.flush()
    try:
        handler.connection.recv(4096)  # the login line
        send("OK")
        for line in boot_lines():
            time.sleep(1.2)
            send(line)
        time.sleep(20)
    except OSError:
        pass


class Engine(BaseHTTPRequestHandler):
    """Just enough of the Docker Engine API, plus /demo for the pretend ssh."""
    protocol_version = "HTTP/1.1"

    def log_message(self, fmt, *args):
        sys.stderr.write("docker %s %s\n" % (self.command, self.path))

    def _send(self, code, obj=None, raw=None):
        body = raw if raw is not None else (json.dumps(obj).encode() if obj is not None else b"")
        self.send_response(code)
        self.send_header("Content-Type", "application/json" if raw is None else "application/vnd.docker.raw-stream")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def _find(self, cid):
        return next((c for c in STATE.list() if c["Id"].startswith(cid) or c["Names"][0] == "/" + cid), None)

    def do_GET(self):
        path = urllib.parse.urlsplit(self.path).path.strip("/")
        if path == "demo":
            return self._send(200, STATE.figures())
        if path == "demo/installed":
            if STATE.fail == "install":
                STATE.fail = ""
                return self._send(200, {"ok": False})
            STATE.installed = STATE.installed or time.time()
            return self._send(200, {"ok": True})
        if path == "version":
            return self._send(200, {"Version": "29.0.0", "ApiVersion": "1.52"})
        if path == "containers/json":
            return self._send(200, [{k: v for k, v in c.items() if k not in ("cpu", "mem")} for c in STATE.list()])
        p = path.split("/")
        if len(p) == 3 and p[0] == "containers":
            c = self._find(p[1])
            if not c:
                return self._send(404, {"message": f"No such container: {p[1]}"})
            if p[2] == "json":
                return self._send(200, {"Id": c["Id"], "Config": {"Tty": False}})
            if p[2] == "logs":
                name = c["Names"][0][1:]
                lines = [f"[demo] {name}: line {i}, made up for the demo" for i in range(1, 60)]
                if c["Status"].startswith("Exited (137"):
                    lines.append("Killed: out of memory")
                return self._send(200, raw=b"".join(bytes([1, 0, 0, 0]) + len(b).to_bytes(4, "big") + b for b in ((l + "\n").encode() for l in lines)))
        return self._send(404, {"message": "Not in the demo"})

    def do_POST(self):
        p = urllib.parse.urlsplit(self.path).path.strip("/").split("/")
        c = self._find(p[1]) if len(p) == 3 else None
        if not c:
            return self._send(404, {"message": "No such container"})
        time.sleep(1)
        if p[2] == "stop":
            c.update(State="exited", Status="Exited (0) 1 second ago")
        else:
            c.update(State="running", Status="Up 1 second", cpu=c["cpu"] or 0.5, mem=c["mem"] or 160)
        return self._send(204)

    def do_DELETE(self):
        c = self._find(urllib.parse.urlsplit(self.path).path.strip("/").split("/")[1])
        if c:
            STATE.containers.remove(c)
        return self._send(204 if c else 404, None if c else {"message": "No such container"})


def start():
    httpd = ThreadingHTTPServer(("127.0.0.1", PORT), Engine)
    threading.Thread(target=httpd.serve_forever, daemon=True).start()


# -------------------------------------------------------------------- the pretend ssh

def ask(path):
    with urllib.request.urlopen(f"http://127.0.0.1:{PORT}/{path}", timeout=5) as r:
        return json.load(r)


def say(text):
    sys.stdout.write(text + "\n")
    sys.stdout.flush()


def ssh(args):
    tty = "-t" in args
    args = [a for a in args if a != "-t"]
    command = " ".join(args[args.index("pdc-docker") + 1:]) if "pdc-docker" in args else ""
    if tty or not command:
        say(f"Demo: this would be a terminal on the Docker machine{', running: ' + command if command else ''}.")
        input("Press Enter to close. ")
        return 0
    if command == "docker system dial-stdio":
        s = socket.create_connection(("127.0.0.1", PORT))

        def up():
            while True:
                b = os.read(0, 65536)
                if not b:
                    break
                s.sendall(b)
            s.shutdown(socket.SHUT_WR)
        if sys.platform == "win32":
            import msvcrt
            msvcrt.setmode(0, os.O_BINARY)
            msvcrt.setmode(1, os.O_BINARY)
        threading.Thread(target=up, daemon=True).start()
        while True:
            b = s.recv(65536)
            if not b:
                return 0
            os.write(1, b)
    f = ask("demo")
    if command.startswith("cloud-init"):
        time.sleep(2)
    elif "f=$(mktemp)" in command:
        if "docker-ce" in sys.stdin.read():
            for line in ("Get:1 http://deb.debian.org/debian trixie InRelease", "Reading package lists...", "Setting up qemu-guest-agent ...",
                         "Get:1 https://download.docker.com/linux/debian trixie InRelease", "Unpacking containerd.io ...", "Unpacking docker-ce-cli ..."):
                say(line)
                time.sleep(1.2)
            if not ask("demo/installed")["ok"]:
                say("E: Unable to fetch some archives, maybe the internet connection dropped?")
                return 100
            for line in ("Setting up docker-compose-plugin ...", "Setting up docker-ce ...", "Docker is installed."):
                say(line)
                time.sleep(1)
    elif "hello-world" in command:
        time.sleep(2)
        say("Hello from Docker!")
    elif "/etc/pdc-docker" in command:
        say("1")
    elif "/var/lib/pdc/usage" in command:
        # A week in ten-minute blocks, with a busy evening that nearly filled the memory.
        now, mt = int(time.time()) // 600 * 600, 4096 * 1024
        for i in range(1008, 0, -1):
            hour = (i // 6) % 24
            share = 0.91 if i == 300 else 0.58 + 0.2 * (hour in (3, 4, 5))
            print(now - i * 600, 40 + 30 * (hour in (3, 4)), 2, int(mt * share), mt, 21 * 1048576, 39 * 1048576)
    elif command == "sh -s":
        while True:
            f = ask("demo")
            for cid, cpu, mem in f["stats"]:
                say(f"c {cid} {cpu:.2f}% {mem}MiB / {f['mem_mb'] / 1024:.2f}GiB")
            say(f"h {int(time.time())} {f['busy']} {f['cores']} {f['used_mb'] * 1024} {int(f['mem_mb'] * 1024 * 0.96)} {21 * 1048576} {int(f['disk_gb'] * 0.98 * 1048576)}")
            say(".")
            time.sleep(3)
    elif command.startswith("nproc"):
        say(f"{f['cores']}\n{int(f['mem_mb'] * 1024 * 0.96)}")
    return 0


if __name__ == "__main__":
    try:
        sys.exit(ssh(sys.argv[1:]))
    except (KeyboardInterrupt, BrokenPipeError, EOFError):
        sys.exit(1)
    except OSError as ex:
        sys.stderr.write(f"The demo server isn't running: {ex}\n")
        sys.exit(255)
