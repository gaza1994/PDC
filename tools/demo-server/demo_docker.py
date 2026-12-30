"""The Docker half of the demo: a pretend VM that boots, a pretend Docker Engine, and a pretend ssh.

demo_server.py imports this. demo-ssh.cmd runs it as a stand-in for ssh (point PDC_SSH at that file),
so PDC's real setup and connection code runs, without a VM, Docker or network behind it.

Nothing is installed or run anywhere. Set DEMO_FAIL=install before starting the demo server to see
setup fail once at that step.
Set DEMO_DOCKER=ready to start with the Docker machine (VM 105) already set up.
"""
import base64
import hashlib
import json
import os
import re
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


def container(cid, name, image, state, status, stack="", ports=(), cpu=0.0, mem=0, service=""):
    labels = {"com.docker.compose.project": stack, "com.docker.compose.service": service or name, "com.docker.compose.project.working_dir": f"/opt/stacks/{stack}",
              "com.docker.compose.project.config_files": f"/opt/stacks/{stack}/compose.yaml"} if stack else {}
    return {"Id": hashlib.sha256(f"{name}{cid}".encode()).hexdigest(), "Names": ["/" + name], "Image": image, "State": state, "Status": status,
            "Labels": labels, "cpu": cpu, "mem": mem,
            "Ports": [{"IP": "0.0.0.0", "PrivatePort": a, "PublicPort": b, "Type": "tcp"} for a, b in ports]}


EXAMPLES = [
    container(1, "jellyfin", "jellyfin/jellyfin:latest", "running", "Up 6 days", "media", [(8096, 8096)], 14.2, 1130),
    container(2, "sonarr", "lscr.io/linuxserver/sonarr:latest", "running", "Up 6 days", "media", [(8989, 8989)], 0.8, 236),
    container(3, "immich-server", "ghcr.io/immich-app/immich-server:release", "running", "Up 2 days", "photos", [(2283, 2283)], 3.1, 612),
    container(4, "immich-db", "postgres:16", "running", "Up 2 days", "photos", [], 0.6, 340),
    container(5, "immich-ml", "ghcr.io/immich-app/immich-machine-learning:release", "exited", "Exited (1) 3 hours ago", "photos"),
    container(6, "uptime-kuma", "louislam/uptime-kuma:1", "running", "Up 9 days", "", [(3001, 3001)], 0.4, 118),
    container(7, "it-tools", "corentinth/it-tools:latest", "exited", "Exited (0) 5 days ago", "", []),
]


# What inspect says beyond the list: settings, mounts, exit code.
MORE = {
    "jellyfin": (["TZ=Europe/London", "JELLYFIN_PublishedServerUrl=http://192.168.1.45:8096"], [("volume", "media_jellyfin-config", "/config", True), ("bind", "/data/media", "/media", False)], 0),
    "sonarr": (["PUID=1000", "PGID=1000", "TZ=Europe/London"], [("volume", "media_sonarr-config", "/config", True), ("bind", "/data/media", "/media", True)], 0),
    "immich-server": (["DB_HOSTNAME=immich-db", "DB_PASSWORD=made-up-password"], [("bind", "/data/photos", "/usr/src/app/upload", True)], 0),
    "immich-db": (["POSTGRES_USER=immich", "POSTGRES_PASSWORD=made-up-password"], [("volume", "photos_db", "/var/lib/postgresql/data", True)], 0),
    "immich-ml": ([], [("volume", "photos_models", "/cache", True)], 1),
    "uptime-kuma": (["TZ=Europe/London"], [("volume", "uptime-kuma", "/app/data", True)], 0),
}
SIZES = {"media_jellyfin-config": 1_900_000_000, "media_sonarr-config": 214_000_000, "photos_db": 860_000_000, "photos_models": 1_200_000_000, "uptime-kuma": 41_000_000}
FILES = {
    "media": {"compose.yaml": """# Films and TV
services:
  jellyfin:
    image: jellyfin/jellyfin:latest
    container_name: jellyfin
    restart: unless-stopped
    ports:
      - "8096:8096"      # web
    volumes:
      - jellyfin-config:/config
      - /data/media:/media:ro
    environment:
      TZ: Europe/London
      JELLYFIN_PublishedServerUrl: http://192.168.1.45:8096
    devices:
      - /dev/dri:/dev/dri   # transcoding

  sonarr:
    image: lscr.io/linuxserver/sonarr:latest
    container_name: sonarr
    restart: unless-stopped
    depends_on:
      - jellyfin
    ports:
      - "8989:8989"
    volumes:
      - sonarr-config:/config
      - /data/media:/media
    environment:
      - PUID=1000
      - PGID=1000
      - TZ=Europe/London

volumes:
  jellyfin-config:
  sonarr-config:
""", ".env": ""},
    "photos": {"compose.yaml": """services:
  immich-server:
    image: ghcr.io/immich-app/immich-server:release
    container_name: immich-server
    restart: always
    depends_on: [immich-db]
    ports: ["2283:2283"]
    volumes:
      - /data/photos:/usr/src/app/upload
    environment:
      DB_HOSTNAME: immich-db
      DB_PASSWORD: ${DB_PASSWORD}

  immich-db:
    image: postgres:16
    container_name: immich-db
    restart: always
    volumes:
      - db:/var/lib/postgresql/data
    environment:
      POSTGRES_USER: immich
      POSTGRES_PASSWORD: ${DB_PASSWORD}

  immich-ml:
    image: ghcr.io/immich-app/immich-machine-learning:release
    container_name: immich-ml
    volumes:
      - models:/cache

volumes:
  db:
  models:
""", ".env": "DB_PASSWORD=made-up-password\n"},
}


def read_compose(text):
    """Just enough of compose's format for the files PDC writes: services with an image, name and ports."""
    services, name, inside, key = {}, None, False, None
    for line in text.split("\n"):
        line = re.sub(r"\s+#.*$", "", line.rstrip())
        if not line.strip() or line.strip().startswith("#"):
            continue
        indent = len(line) - len(line.lstrip())
        if indent == 0:
            inside = line.startswith("services:")
        elif inside and indent == 2 and line.endswith(":"):
            name = line.strip()[:-1]
            services[name] = {"image": "", "container_name": "", "ports": []}
        elif inside and name and indent == 4 and ":" in line:
            key, _, value = line.strip().partition(":")
            value = value.strip().strip("\"'")
            if key in ("image", "container_name"):
                services[name][key] = value
            elif key == "ports" and value.startswith("["):
                services[name]["ports"] += re.findall(r"(\d+):(\d+)", value)
        elif inside and name and key == "ports":
            services[name]["ports"] += re.findall(r"(\d+):(\d+)", line)
    return services


class State:
    def __init__(self):
        self.files = {k: dict(v) for k, v in FILES.items()}
        self.made = 100
        self.vm = None  # {"vmid", "cfg", "status", "booted"}
        self.installed = 0.0
        self.containers = []
        self.fail = os.environ.get("DEMO_FAIL", "")
        if os.environ.get("DEMO_DOCKER") == "ready":
            self.vm = {"vmid": 105, "status": "running", "disk": 40, "cfg": {"name": "docker", "description": MARK, "memory": "4096", "vcpus": "2", "cores": "4", "scsi0": "local-lvm:vm-105-disk-0,size=40G"}}
            self.installed = 1.0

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
        if path == "system/df":
            time.sleep(1)
            return self._send(200, {"Volumes": [{"Name": k, "UsageData": {"Size": v, "RefCount": 1}} for k, v in SIZES.items()]})
        if path == "demo/files":
            return self._send(200, STATE.files if STATE.list() or STATE.made > 100 else {})
        if p[0] == "images":
            return self._send(200, {"Config": {"Env": ["PATH=/usr/local/bin:/usr/bin:/bin"], "Cmd": ["start"], "Entrypoint": None, "Labels": {}}})
        if len(p) == 3 and p[0] == "containers":
            c = self._find(p[1])
            if not c:
                return self._send(404, {"message": f"No such container: {p[1]}"})
            if p[2] == "json":
                return self._send(200, inspect(c))
            if p[2] == "logs":
                name = c["Names"][0][1:]
                lines = [f"[demo] {name}: line {i}, made up for the demo" for i in range(1, 60)]
                if c["Status"].startswith("Exited (137"):
                    lines.append("Killed: out of memory")
                return self._send(200, raw=b"".join(bytes([1, 0, 0, 0]) + len(b).to_bytes(4, "big") + b for b in ((l + "\n").encode() for l in lines)))
        return self._send(404, {"message": "Not in the demo"})

    def do_POST(self):
        if self.path == "/demo/stack":
            return self._send(200, stack(json.loads(self.rfile.read(int(self.headers["Content-Length"])))))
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


def inspect(c):
    name = c["Names"][0][1:]
    env, mounts, code = MORE.get(name, ([], [], 0))
    up = c["State"] == "running"
    return {"Id": c["Id"], "Name": "/" + name, "Image": "sha256:demo", "Created": "2026-12-20T09:30:00Z",
            "State": {"StartedAt": "2026-12-28T08:00:00Z", "FinishedAt": "0001-01-01T00:00:00Z" if up else "2026-12-30T06:12:00Z", "ExitCode": 0 if up else code, "OOMKilled": False, "Error": "",
                      **({"Health": {"Status": "healthy"}} if name in ("jellyfin", "immich-server", "uptime-kuma") and up else {})},
            "Config": {"Image": c["Image"], "Tty": False, "Env": ["PATH=/usr/local/bin:/usr/bin:/bin"] + env, "Cmd": ["start"], "Labels": c["Labels"], "Hostname": c["Id"][:12]},
            "HostConfig": {"RestartPolicy": {"Name": "unless-stopped" if up else "no"}, "NetworkMode": "bridge",
                           "PortBindings": {f"{p['PrivatePort']}/tcp": [{"HostIp": "", "HostPort": str(p["PublicPort"])}] for p in c["Ports"]}},
            "Mounts": [{"Type": k, "Name": n if k == "volume" else "", "Source": f"/var/lib/docker/volumes/{n}/_data" if k == "volume" else n, "Destination": t, "RW": rw} for k, n, t, rw in mounts],
            "NetworkSettings": {"Networks": {(c["Labels"].get("com.docker.compose.project", "") + "_default").lstrip("_") if c["Labels"] else "bridge": {"IPAddress": "172.18.0.%d" % (int(c["Id"][:2], 16) % 200 + 2)}}}}


def stack(q):
    """What docker compose would have done. Returns lines to print and an exit code."""
    name, do = q["name"], q["do"]
    own = [c for c in STATE.list() if c["Labels"].get("com.docker.compose.project") == name]
    if do in ("stop", "restart", "start") or do == "update":
        for c in own:
            on = do != "stop"
            c.update(State="running" if on else "exited", Status="Up 1 second" if on else "Exited (0) 1 second ago", cpu=c["cpu"] or 0.5, mem=c["mem"] or 160)
        return {"lines": [f"Container {c['Names'][0][1:]} {do}" for c in own], "code": 0}
    if do == "remove":
        STATE.containers = [c for c in STATE.list() if c not in own]
        STATE.files.pop(name, None)
        return {"lines": [f"Container {c['Names'][0][1:]} Removed" for c in own], "code": 0}
    files = STATE.files.get(name)
    if q["hash"] and hashlib.sha256(files["compose.yaml"].encode()).hexdigest() != q["hash"]:
        return {"lines": [], "code": 9}
    if not q["hash"] and files:
        return {"lines": [f"There's already a stack called {name}."], "code": 1}
    services = read_compose(q["compose"])
    for s, v in services.items():
        if not v["image"]:
            return {"lines": [f'service "{s}" has neither an image nor a build context specified: invalid compose project'], "code": 1}
    STATE.list()
    STATE.files[name] = {"compose.yaml": q["compose"], ".env": q["env"]}
    STATE.made += 1
    taken = {p["PublicPort"] for c in STATE.containers if c not in own and c["State"] == "running" and c["Names"][0][1:] != q["replaces"] for p in c["Ports"]}
    lines = ["Saved."]
    for s, v in services.items():
        for a, _ in v["ports"]:
            if int(a) in taken:
                return {"lines": lines + [f"Error response from daemon: failed to set up container networking: Bind for 0.0.0.0:{a} failed: port is already allocated"], "code": 1}
    STATE.containers = [c for c in STATE.containers if c not in own and c["Names"][0][1:] != q["replaces"]]
    for i, (s, v) in enumerate(services.items()):
        lines += [f"Image {v['image']} Pulling", f"Image {v['image']} Pulled", f"Container {s} Started"]
        n = v["container_name"] or f"{name}-{s}-1"
        STATE.containers.append(container(STATE.made * 10 + i, n, v["image"], "running", "Up 1 second", name, [(int(b), int(a)) for a, b in v["ports"]], 0.7, 150, s))
    return {"lines": lines, "code": 0}


def start():
    httpd = ThreadingHTTPServer(("127.0.0.1", PORT), Engine)
    threading.Thread(target=httpd.serve_forever, daemon=True).start()


# -------------------------------------------------------------------- the pretend ssh

def ask(path):
    with urllib.request.urlopen(f"http://127.0.0.1:{PORT}/{path}", timeout=5) as r:
        return json.load(r)


def tell(path, what):
    r = urllib.request.Request(f"http://127.0.0.1:{PORT}/{path}", json.dumps(what).encode(), {"Content-Type": "application/json"})
    with urllib.request.urlopen(r, timeout=10) as a:
        return json.load(a)


def stacks(script):
    """Answers DockerStacks.cs, whose scripts start with "# pdc-stack WHAT NAME"."""
    head = script.split("\n", 1)[0].split()
    do, name = head[2], head[3] if len(head) > 3 else ""
    files = ask("demo/files")
    if do == "list":
        for n in files:
            say(f"{n}/compose.yaml")
        return 0
    if do == "read":
        say(base64.b64encode(files[name]["compose.yaml"].encode()).decode())
        say(base64.b64encode(files[name][".env"].encode()).decode())
        return 0
    q = {"name": name, "do": do, "hash": "", "env": "", "compose": "", "replaces": ""}
    if do == "deploy":
        data = re.findall(r"^echo (\S*) \| base64 -d", script, re.M) if re.search(r"^echo \S+ \| base64 -d > .pdc-env", script, re.M) else [""] + re.findall(r"^echo (\S+) \| base64 -d", script, re.M)
        q["env"], q["compose"] = (base64.b64decode(x).decode() for x in data[:2])
        q["hash"] = (re.findall(r'= ([0-9a-f]{64}) \]', script) or [""])[0]
        q["replaces"] = (re.findall(r"^docker rename '([^']+)'", script, re.M) or [""])[0]
    r = tell("demo/stack", q)
    for line in r["lines"]:
        say(line)
        time.sleep(0.35)
    return r["code"]


def follow(command):
    """Made-up logs, then a new line now and then, until this side is closed."""
    who = re.search(r"-p '?([\w-]+)", command)
    fresh = "--since" not in command

    def names():
        with urllib.request.urlopen(f"http://127.0.0.1:{PORT}/containers/json", timeout=5) as r:
            every = json.load(r)
        if who:
            return [c["Labels"]["com.docker.compose.service"] + "-1" for c in every if c["Labels"].get("com.docker.compose.project") == who.group(1)]
        cid = re.search(r"(\w{64})", command)
        return [c["Names"][0][1:] for c in every if cid and c["Id"] == cid.group(1)]
    talk = ["[INF] Request finished in 12 ms", "[INF] Library scan complete, 0 errors", "[WRN] Slow query took 1.8 s", "[INF] Session opened from 192.168.1.20", "[ERR] error: could not reach metadata server, trying again"]

    def line(n, i, at):
        stamp = time.strftime("%Y-%m-%dT%H:%M:%S", time.gmtime(at)) + f".{i % 1000:03d}000000Z"
        say((f"{n:<18} | " if who else "") + f"{stamp} {talk[(i * 7 + len(n)) % len(talk)]}")
    if fresh:
        for n in names():
            for i in range(40):
                line(n, i, time.time() - (40 - i) * 47)
    threading.Thread(target=lambda: (sys.stdin.read(), os._exit(0)), daemon=True).start()
    i = 0
    while True:
        time.sleep(1.5)
        i += 1
        now = names()
        if now:
            line(now[i % len(now)], i, time.time())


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
    if "logs -f" in command:
        return follow(command)
    f = ask("demo")
    if command.startswith("cloud-init"):
        time.sleep(2)
    elif "f=$(mktemp)" in command:
        script = sys.stdin.read()
        if script.startswith("# pdc-stack"):
            return stacks(script)
        if "docker-ce" in script:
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
        say("2")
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
