"""The Docker half of the demo: a pretend VM that boots, a pretend Docker Engine, and a pretend ssh.

demo_server.py imports this. demo-ssh.cmd runs it as a stand-in for ssh (point PDC_SSH at that file),
so PDC's real setup and connection code runs, without a VM, Docker or network behind it.

Nothing is installed or run anywhere. Set DEMO_FAIL=install before starting the demo server to see
setup fail once at that step.
Set DEMO_DOCKER=ready to start with the Docker machine (VM 105) already set up.
Any other running guest can be added as "a machine I already have": they all share a second Docker,
on the next port, with a couple of containers of its own.
"""
import base64
import hashlib
import json
import os
import re
import shlex
import io
import socket
import subprocess
import sys
import tarfile
import threading
import time
import urllib.parse
import urllib.request
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

PORT = int(os.environ.get("DEMO_DOCKER_PORT", "8007"))
SECOND = bool(os.environ.get("DEMO_SECOND"))  # this process is the second Docker
MARK = "PDC Docker machine"
IP = "192.168.1.45"


def image_id(ref, turn=0):
    return "sha256:" + hashlib.sha256(f"{ref}{turn}".encode()).hexdigest()


def container(cid, name, image, state, status, stack="", ports=(), cpu=0.0, mem=0, service=""):
    labels = {"com.docker.compose.project": stack, "com.docker.compose.service": service or name, "com.docker.compose.project.working_dir": f"/opt/stacks/{stack}",
              "com.docker.compose.project.config_files": f"/opt/stacks/{stack}/compose.yaml"} if stack else {}
    return {"Id": hashlib.sha256(f"{name}{cid}".encode()).hexdigest(), "Names": ["/" + name], "Image": image, "State": state, "Status": status,
            "Labels": labels, "cpu": cpu, "mem": mem, "ref": image, "raw": None, "ImageID": image_id(image),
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


if SECOND:
    EXAMPLES = [container(8, "whoami", "traefik/whoami:latest", "running", "Up 3 weeks", "", [(8081, 80)], 0.1, 12),
                container(9, "backup-job", "alpine:3", "exited", "Exited (1) 2 hours ago", "", [])]
NEWER = {"lscr.io/linuxserver/sonarr:latest", "louislam/uptime-kuma:1", "corentinth/it-tools:latest"}


def latest(ref):
    """What the registry has under that name now."""
    return image_id(ref, 1 if ref in NEWER else 0)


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
        self.kept = {}  # the .env of stacks removed without their data
        self.made = 100
        self.vm = None  # {"vmid", "cfg", "status", "booted"}
        self.installed = 0.0
        self.containers = []
        self.images = {r: {"id": image_id(r), "size": z} for r, z in (("jellyfin/jellyfin:latest", 1_100_000_000), ("lscr.io/linuxserver/sonarr:latest", 210_000_000), ("ghcr.io/immich-app/immich-server:release", 1_600_000_000),
                       ("postgres:16", 430_000_000), ("ghcr.io/immich-app/immich-machine-learning:release", 1_300_000_000), ("louislam/uptime-kuma:1", 440_000_000), ("corentinth/it-tools:latest", 60_000_000), ("nextcloud:29", 1_300_000_000), ("mariadb:11", 400_000_000))}
        if SECOND:
            self.files = {}
            self.images = {r: {"id": image_id(r), "size": z} for r, z in (("traefik/whoami:latest", 7_000_000), ("alpine:3", 8_000_000))}
        self.old = []  # [id, name, size] of versions whose name has moved on
        self.volumes = {**{v: v.split("_")[0] if "_" in v else "" for v in SIZES}, "old-notes": "", "7f" * 32: ""}
        if SECOND:
            self.volumes = {}
        self.nets = {"bridge": "172.17.0.0/16", "host": "", "none": "", "media_default": "172.18.0.0/16", "photos_default": "172.19.0.0/16", "tests_default": "172.20.0.0/16"}
        if SECOND:
            self.nets = {"bridge": "172.17.0.0/16", "host": "", "none": ""}
        self.fail = os.environ.get("DEMO_FAIL", "")
        if os.environ.get("DEMO_DOCKER") == "ready":
            self.vm = {"vmid": 105, "status": "running", "disk": 40, "cfg": {"name": "docker", "description": MARK, "memory": "4096", "vcpus": "2", "cores": "4", "scsi0": "local-lvm:vm-105-disk-0,size=40G"}}
            self.installed = 1.0

    def list(self):
        # A few examples turn up a little after Docker is installed, as if you'd started them.
        if self.installed and time.time() - self.installed > 45 and not self.containers:
            self.containers = [dict(c) for c in EXAMPLES]
        return self.containers

    def pull(self, ref):
        """The first pull of an image in NEWER finds a newer one; after that it's up to date."""
        i = self.images.get(ref)
        if not i:
            self.images[ref] = {"id": image_id(ref), "size": 187_000_000}
            return "Downloaded newer image for " + ref
        new = latest(ref)
        if i["id"] == new:
            return "Image is up to date for " + ref
        self.old.append([i["id"], ref.split(":")[0], i["size"]])
        i["id"] = new
        return "Downloaded newer image for " + ref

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


def read_frame(sock):
    """The text of one message from the client."""
    def take(n):
        b = b""
        while len(b) < n:
            more = sock.recv(n - len(b))
            if not more:
                raise OSError("closed")
            b += more
        return b
    head = take(2)
    size = head[1] & 127
    if size > 125:
        size = int.from_bytes(take(2 if size == 126 else 8), "big")
    mask = take(4)
    if head[0] & 15 == 8:
        raise OSError("closed")
    return bytes(c ^ mask[i % 4] for i, c in enumerate(take(size))).decode()


def host_shell(sock, send):
    """The host's shell. It only knows the lines PDC types to run a script in a container, and doesn't run it."""
    send("Linux pve1 (demo)\r\nroot@pve1:~# ")
    while True:
        text = read_frame(sock).split(":", 2)[-1]
        send(text.replace("\r", "\r\n"))
        m = re.search(r"PDCB (\w+);.*pct exec (\d+)", text)
        if m:
            time.sleep(1.5)
            send(f"\r\nPDCB{m[1]}\r\n")
            send(f"Demo server: this would have run in container {m[2]}.\r\n")
            for i in range(1, 41):
                time.sleep(0.25)
                send(f"\x1b[32mGet:{i}\x1b[0m http://deb.debian.org/debian trixie/main amd64 package-{i}\r\n")
            if text.rstrip().endswith("; exit"):
                return  # as on a real host: what's printed just before the shell ends can get lost
            send(f"\r\nPDCE{m[1]}:0:\r\nroot@pve1:~# ")


def serve_console(handler, shell=False):
    """The websocket behind PVE's consoles: says OK, then what a new Debian VM prints on its serial port."""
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
        read_frame(handler.connection)  # the login line
        send("OK")
        if shell:
            return host_shell(handler.connection, send)
        for line in boot_lines():
            time.sleep(1.2)
            send(line)
        time.sleep(20)
    except OSError:
        pass


def claude(body):
    """A pretend Claude for "Ask PDC": it knows two tricks, and follows the API's shape."""
    last = body["messages"][-1]["content"]
    said = last if isinstance(last, str) else " ".join(b.get("text", "") for b in last)
    results = [] if isinstance(last, str) else [b for b in last if b["type"] == "tool_result"]
    time.sleep(1)
    n = len(body["messages"])

    def use(tool, **args):
        return {"type": "tool_use", "id": f"toolu_{n}", "name": tool, "input": args}
    text = lambda t: {"type": "text", "text": t, "citations": None}
    if results:
        r = results[0]["content"]
        r = r if isinstance(r, str) else " ".join(b.get("text", "") for b in r)
        if "rejected" in r:
            blocks = [text("No problem, I've left it alone. What would you like instead?")]
        elif r.startswith("Request"):
            blocks = [text("That's done. (I'm the demo's pretend Claude, so this answer is always the same.)")]
        else:
            blocks = [text("- **dev-workstation** uses the most, then `nas`. Neither is close to its limit. (I'm the demo's pretend Claude, so this answer is always the same.)")]
    elif re.search(r"\bshow\b", said, re.I):
        blocks = [text('''## Your disks
**local-lvm** fills up first. Here's how they compare:

| Storage | Kind | Used | Full in about |
|:--|:--|--:|--:|
| `local-lvm` | LVM-thin | 71% | 5 months |
| `local` | Folder | 38% | over a year |
| `backups` | NFS | 52% | 9 months |

### What you can do
1. Delete old snapshots of **nas**, as they hold on to space you no longer see
2. Trim the containers:
   - It's quick, and nothing has to stop
   - Run this on the host

```bash
# every running container
pct list | awk '$2=="running" {print $1}' | xargs -n1 pct fstrim
```

---
Uptime Kuma is at http://192.0.2.10:3001, and there's more in [the guide](https://pve.proxmox.com/wiki/Storage).''')]
    elif re.search(r"\binstall\b", said, re.I):
        blocks = [use("run_in_container", guest="media", script="apt-get update\napt-get install -y nginx", reason="You asked for nginx.")]
    elif re.search(r"\b(make|create|spin)\b", said, re.I):
        blocks = [text("I'll set up a small Debian container for that."),
                  use("create_container", name="scratch", template="debian", memory_mb=1024, reason="You asked for a small container to try things in.")]
    else:
        blocks = [text("I'll have a look."), use("list_guests")]
    return {"id": f"msg_{n}", "type": "message", "role": "assistant", "model": body["model"], "content": blocks,
            "stop_reason": "tool_use" if blocks[-1]["type"] == "tool_use" else "end_turn", "stop_sequence": None, "stop_details": None,
            "container": None, "context_management": None, "usage": {"input_tokens": 1, "output_tokens": 1}}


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
            return self._send(200, [listed(c) for c in STATE.list()])
        if path == "images/json":
            now = int(time.time()) - 40 * 86400
            return self._send(200, [{"Id": i["id"], "RepoTags": [r], "RepoDigests": [r.rsplit(":", 1)[0] + "@" + i["id"]], "Size": i["size"], "Created": now} for r, i in STATE.images.items()]
                              + [{"Id": a, "RepoTags": [], "RepoDigests": [n + "@sha256:0"], "Size": z, "Created": now - 9 * 86400} for a, n, z in STATE.old])
        if path == "volumes":
            return self._send(200, {"Volumes": [{"Name": v, "Driver": "local", "CreatedAt": "2026-11-02T10:00:00Z", "Labels": {"com.docker.compose.project": s} if s else {}} for v, s in STATE.volumes.items()]})
        if path == "networks":
            return self._send(200, [{"Id": "net-" + n, "Name": n, "Driver": "bridge" if n not in ("host", "none") else n, "Internal": False, "IPAM": {"Config": [{"Subnet": s}] if s else []},
                                     "Labels": {"com.docker.compose.project": n[:-8]} if n.endswith("_default") else {}} for n, s in STATE.nets.items()])
        p = path.split("/")
        if path == "system/df":
            time.sleep(1)
            return self._send(200, {"Volumes": [{"Name": k, "UsageData": {"Size": v, "RefCount": 1}} for k, v in SIZES.items() if k in STATE.volumes]})
        if path == "demo/kept":
            return self._send(200, STATE.kept)
        if path == "demo/files":
            return self._send(200, STATE.files if STATE.list() or STATE.made > 100 else {})
        if p[0] == "distribution":
            time.sleep(0.2)
            return self._send(200, {"Descriptor": {"digest": latest("/".join(p[1:-1]))}})
        if p[0] == "images":
            ref = "/".join(p[1:-1])
            iid = STATE.images[ref]["id"] if ref in STATE.images else ref
            return self._send(200, {"Id": iid, "Config": {"Env": ["PATH=/usr/local/bin:/usr/bin:/bin"], "Cmd": ["start"], "Entrypoint": None, "Labels": {}}})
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
        url = urllib.parse.urlsplit(self.path)
        ask_for = urllib.parse.parse_qs(url.query)
        n = int(self.headers.get("Content-Length") or 0)
        body = json.loads(self.rfile.read(n)) if n else {}
        p = url.path.strip("/").split("/")
        if url.path == "/v1/messages":
            return self._send(200, claude(body))
        if self.path == "/auth":
            time.sleep(1)
            bad = "bad" in body["password"]
            return self._send(401 if bad else 200, {"message": "unauthorized: incorrect username or password"} if bad else {"Status": "Login Succeeded"})
        if self.path == "/demo/move":
            return self._send(200, move(body))
        if self.path == "/demo/job":
            return self._send(200, job(body))
        if p == ["volumes", "create"]:
            STATE.volumes[body["Name"]] = ""
            return self._send(201, {"Name": body["Name"]})
        if p == ["networks", "create"]:
            STATE.nets[body["Name"]] = ((body.get("IPAM") or {}).get("Config") or [{"Subnet": "172.21.0.0/16"}])[0]["Subnet"]
            return self._send(201, {"Id": "net-" + body["Name"]})
        if p == ["images", "prune"]:
            used = {c["ImageID"] for c in STATE.list()}
            gone = [i["size"] for i in STATE.images.values() if i["id"] not in used] + [z for a, _, z in STATE.old if a not in used]
            STATE.images = {r: i for r, i in STATE.images.items() if i["id"] in used}
            STATE.old = [o for o in STATE.old if o[0] in used]
            time.sleep(1)
            return self._send(200, {"ImagesDeleted": None, "SpaceReclaimed": sum(gone)})
        if p == ["containers", "create"]:
            if body["Image"] not in STATE.images:
                return self._send(404, {"message": "No such image: " + body["Image"]})
            return self._send(201, {"Id": make(ask_for["name"][0], body)["Id"]})
        c = self._find(p[1]) if len(p) == 3 else None
        if not c:
            return self._send(404, {"message": "No such container"})
        if p[2] == "rename":
            c["Names"] = ["/" + ask_for["name"][0]]
            return self._send(204)
        time.sleep(1)
        if p[2] == "start" and (clash := port_clash(c)):
            return self._send(500, {"message": f"driver failed: Bind for 0.0.0.0:{clash} failed: port is already allocated"})
        if p[2] == "start" and "FAIL=1" in ((c["raw"] or {}).get("Env") or []):
            c.update(State="exited", Status="Exited (1) 1 second ago")
            return self._send(204)
        if p[2] == "stop":
            c.update(State="exited", Status="Exited (0) 1 second ago")
        else:
            c.update(State="running", Status="Up 1 second", cpu=c["cpu"] or 0.5, mem=c["mem"] or 160)
        return self._send(204)

    def do_DELETE(self):
        p = urllib.parse.unquote(urllib.parse.urlsplit(self.path).path).strip("/").split("/")
        if p[0] == "images":
            ref = "/".join(p[1:])
            STATE.old = [o for o in STATE.old if o[0] != ref]
            STATE.images.pop(ref, None)
            return self._send(200, [])
        if p[0] in ("volumes", "networks"):
            where = STATE.volumes if p[0] == "volumes" else STATE.nets
            where.pop(p[1].removeprefix("net-"), None)
            return self._send(204)
        c = self._find(p[1])
        if c:
            STATE.containers.remove(c)
        return self._send(204 if c else 404, None if c else {"message": "No such container"})


def port_clash(c):
    taken = {p["PublicPort"] for o in STATE.list() if o is not c and o["State"] == "running" for p in o["Ports"]}
    return next((p["PublicPort"] for p in c["Ports"] if p["PublicPort"] in taken), None)


def mounts_of(c):
    """(kind, name, target, writable) for each place it keeps files."""
    if not c["raw"]:
        return MORE.get(c["Names"][0][1:], ([], [], 0))[1]
    binds = [b.split(":") for b in c["raw"]["HostConfig"].get("Binds") or []]
    return [("bind" if b[0].startswith("/") else "volume", b[0], b[1], len(b) < 3 or "ro" not in b[2]) for b in binds]


def net_of(c):
    if c["raw"]:
        mode = c["raw"]["HostConfig"].get("NetworkMode") or "bridge"
        return "bridge" if mode == "default" else mode
    return (c["Labels"]["com.docker.compose.project"] + "_default") if c["Labels"] else "bridge"


def listed(c):
    moved = STATE.images.get(c["ref"], {}).get("id") != c["ImageID"]
    return {**{k: v for k, v in c.items() if k not in ("cpu", "mem", "ref", "raw")}, "Image": c["ImageID"] if moved else c["ref"],
            "Mounts": [{"Type": k, "Name": n} if k == "volume" else {"Type": k} for k, n, _, _ in mounts_of(c)], "NetworkSettings": {"Networks": {net_of(c): {}}}}


def make(name, raw):
    """A container from what Docker's create call was sent."""
    STATE.made += 1
    ports = [(int(k.split("/")[0]), int(b["HostPort"] or 32768 + STATE.made)) for k, l in (raw["HostConfig"].get("PortBindings") or {}).items() for b in l]
    c = container(STATE.made * 10, name, raw["Image"], "created", "Created", "", ports, 0.5, 120)
    c.update(raw=raw, ImageID=STATE.images[raw["Image"]]["id"])
    for b in raw["HostConfig"].get("Binds") or []:
        if not b.startswith("/"):
            STATE.volumes.setdefault(b.split(":")[0], "")
    STATE.list()
    STATE.containers.append(c)
    return c


def job(q):
    """docker pull, and docker create then start."""
    ref = q["image"] if ":" in q["image"].split("/")[-1] else q["image"] + ":latest"
    if "missing" in ref:
        return {"lines": [f"Error response from daemon: pull access denied for {ref}, repository does not exist"], "code": 1}
    lines = [f"Pulling from {ref.split(':')[0]}", "4f4fb700ef54: Pull complete", "Status: " + STATE.pull(ref)] if not q["args"] or ref not in STATE.images else []
    if q["args"]:
        a, raw, name = q["args"], {"Image": ref, "Env": [], "HostConfig": {"Binds": [], "PortBindings": {}, "NetworkMode": "bridge"}}, f"happy_demo{STATE.made}"
        i = 0
        while i < len(a) and a[i].startswith("--"):
            k, v = a[i], a[i + 1]
            i += 2
            if k == "--name":
                name = v
            elif k == "--env":
                raw["Env"].append(v)
            elif k == "--volume":
                raw["HostConfig"]["Binds"].append(v)
            elif k == "--network":
                raw["HostConfig"]["NetworkMode"] = v
            elif k == "--restart":
                raw["HostConfig"]["RestartPolicy"] = {"Name": v}
            elif k == "--publish":
                out, inside = v.rsplit(":", 1) if ":" in v else ("", v)
                raw["HostConfig"]["PortBindings"][inside if "/" in inside else inside + "/tcp"] = [{"HostIp": "", "HostPort": out}]
        c = make(name, raw)
        if clash := port_clash(c):
            STATE.containers.remove(c)
            return {"lines": lines + [f"Error response from daemon: Bind for 0.0.0.0:{clash} failed: port is already allocated"], "code": 1}
        c.update(State="running", Status="Up 1 second")
        lines.append("Started.")
    return {"lines": lines, "code": 0}


def inspect(c):
    name = c["Names"][0][1:]
    env, _, code = MORE.get(name, ([], [], 0))
    mounts, raw, code = mounts_of(c), c["raw"], 1 if c["Status"].startswith("Exited (1)") else code
    if raw:
        env = [e for e in raw.get("Env") or []]
    up = c["State"] == "running"
    return {"Id": c["Id"], "Name": "/" + name, "Image": c["ImageID"], "Created": "2026-12-20T09:30:00Z",
            "State": {"Running": up, "Restarting": False, "StartedAt": "2026-12-28T08:00:00Z", "FinishedAt": "0001-01-01T00:00:00Z" if up else "2026-12-30T06:12:00Z", "ExitCode": 0 if up else code, "OOMKilled": False, "Error": "",
                      **({"Health": {"Status": "healthy"}} if name in ("jellyfin", "immich-server", "uptime-kuma") and up else {})},
            "Config": {"Image": c["ref"], "Tty": False, "Env": ["PATH=/usr/local/bin:/usr/bin:/bin"] + env, "Cmd": ["start"], "Labels": c["Labels"], "Hostname": c["Id"][:12]},
            "HostConfig": {"RestartPolicy": (raw or {}).get("HostConfig", {}).get("RestartPolicy") or {"Name": "unless-stopped" if up else "no"}, "NetworkMode": net_of(c), "Binds": [f"{n}:{t}" + ("" if rw else ":ro") for _, n, t, rw in mounts],
                           "PortBindings": {f"{p['PrivatePort']}/tcp": [{"HostIp": "", "HostPort": str(p["PublicPort"])}] for p in c["Ports"]}},
            "Mounts": [{"Type": k, "Name": n if k == "volume" else "", "Source": f"/var/lib/docker/volumes/{n}/_data" if k == "volume" else n, "Destination": t, "RW": rw} for k, n, t, rw in mounts],
            "NetworkSettings": {"Networks": {net_of(c): {"IPAddress": "172.18.0.%d" % (int(c["Id"][:2], 16) % 200 + 2)}}}}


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
        gone = STATE.files.pop(name, None)
        if gone and gone[".env"].strip() and not q["data"]:
            STATE.kept[name] = gone[".env"]
        return {"lines": [f"Container {c['Names'][0][1:]} Removed" for c in own], "code": 0}
    files = STATE.files.get(name)
    if q["hash"] and ".".join(hashlib.sha256(files[f].encode()).hexdigest() for f in ("compose.yaml", ".env")) != q["hash"]:
        return {"lines": [], "code": 9}
    if not q["hash"] and files:
        return {"lines": [f"There's already a stack called {name}."], "code": 1}
    if not q["hash"] and STATE.kept.get(name, q["env"]) != q["env"] and not q.get("aside"):
        return {"lines": [], "code": 10}
    services = read_compose(q["compose"])
    for v in services.values():
        if v["image"]:
            STATE.images.setdefault(v["image"], {"id": image_id(v["image"]), "size": 187_000_000})
    for s, v in services.items():
        if not v["image"]:
            return {"lines": [f'service "{s}" has neither an image nor a build context specified: invalid compose project'], "code": 1}
    STATE.list()
    STATE.kept.pop(name, None)
    STATE.files[name] = {"compose.yaml": q["compose"], ".env": q["env"]}
    STATE.made += 1
    if not q.get("start", True):
        return {"lines": ["Saved."], "code": 0}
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


def move(q):
    """Exports and imports: what a stack uses, and images and volumes that arrived."""
    if q["do"] == "look":
        own = [c for c in STATE.list() if c["Labels"].get("com.docker.compose.project") == q["name"]]

        def config(name):
            mounts = {c["Labels"]["com.docker.compose.service"]: mounts_of(c) for c in own}
            short = lambda n: n.removeprefix(q["name"] + "_")
            return {"name": name, "volumes": {short(n): {"name": f"{name}_{short(n)}"} for l in mounts.values() for k, n, _, _ in l if k == "volume"},
                    "services": {c["Labels"]["com.docker.compose.service"]: {"image": c["ref"], "volumes": [
                        {"type": k, "source": short(n) if k == "volume" else n, "target": t} for k, n, t, _ in mounts[c["Labels"]["com.docker.compose.service"]]]} for c in own}}
        return {"a": config(q["name"]), "b": config("pdc-name-check"), "volumes": list(STATE.volumes)}
    if q["do"] == "load":
        for r in q["images"]:
            STATE.images[r] = {"id": image_id(r), "size": 187_000_000}
    if q["do"] == "volume":
        if q["name"] in STATE.volumes:
            return {"code": 3}
        STATE.volumes[q["name"]] = q["stack"]
        SIZES[q["name"]] = q["size"]
    if q["do"] == "undo":
        for v in q["volumes"]:
            STATE.volumes.pop(v, None)
    return {"code": 0}


def start():
    httpd = ThreadingHTTPServer(("127.0.0.1", PORT), Engine)
    threading.Thread(target=httpd.serve_forever, daemon=True).start()
    # The second one ends when its standard input does, so it can't outlive this one.
    start.second = subprocess.Popen([sys.executable, os.path.abspath(__file__), "second"], stdin=subprocess.PIPE,
                                    env={**os.environ, "DEMO_SECOND": "1", "DEMO_DOCKER": "ready", "DEMO_DOCKER_PORT": str(PORT + 1)})


def second():
    threading.Thread(target=ThreadingHTTPServer(("127.0.0.1", PORT), Engine).serve_forever, daemon=True).start()
    sys.stdin.read()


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
    if do == "kept-env":
        say(base64.b64encode(ask("demo/kept").get(name, "").encode()).decode())
        return 0
    q = {"name": name, "do": do, "hash": "", "env": "", "compose": "", "replaces": "", "data": "--volumes" in script, "aside": "mv .env" in script}
    if do == "deploy":
        data = re.findall(r"^echo (\S*) \| base64 -d", script, re.M) if re.search(r"^echo \S+ \| base64 -d > .pdc-env", script, re.M) else [""] + re.findall(r"^echo (\S+) \| base64 -d", script, re.M)
        q["env"], q["compose"] = (base64.b64decode(x).decode() for x in data[:2])
        q["hash"] = (re.findall(r'= ([0-9a-f]{64}\.[0-9a-f]{64}) \]', script) or [""])[0]
        q["start"] = "\nup() (" in script
        q["replaces"] = (re.findall(r"^docker rename '([^']+)'", script, re.M) or [""])[0]
    r = tell("demo/stack", q)
    for line in r["lines"]:
        say(line)
        time.sleep(0.35)
    return r["code"]


def jobs(script):
    """Answers DockerJobs.cs, whose scripts start with "# pdc-job pull|run IMAGE"."""
    head = script.split("\n", 1)[0].split()
    line = re.search(r"\$\(docker create (.*?) 2>&1\) \|\|", script, re.S)
    if head[2] == "pull" and "docker image inspect" in script and any(head[3] == t for i in ask("images/json") for t in i["RepoTags"]):
        return 0
    r = tell("demo/job", {"image": head[3], "args": shlex.split(line.group(1)) if line else []})
    for l in r["lines"]:
        say(l)
        time.sleep(0.5)
    return r["code"]


def moves(script):
    """Answers StackPack.cs and ImageFiles, whose scripts start with "# pdc-move WHAT". Made-up data, but real TAR files."""
    head = script.split("\n", 1)[0].split()
    do, name = head[2], head[3] if len(head) > 3 else ""
    if sys.platform == "win32":
        import msvcrt
        msvcrt.setmode(0, os.O_BINARY)
    if do == "look":
        r = tell("demo/move", {"do": "look", "name": name})
        for part in ("amd64", json.dumps(r["a"]), json.dumps(r["b"])):
            say(part)
            say("==pdc==")
        for v in r["volumes"]:
            say(f"{v}|local|0")
        return 0
    if do in ("save", "read-volume"):
        if sys.platform == "win32":
            msvcrt.setmode(1, os.O_BINARY)
        names = shlex.split(script.split("docker save ", 1)[1]) if do == "save" else []
        with tarfile.open(fileobj=sys.stdout.buffer, mode="w|") as t:
            def put(path, data):
                i = tarfile.TarInfo(path)
                i.size = len(data)
                t.addfile(i, io.BytesIO(data))
            for i in range(12 if names else 4):
                put(f"blobs/{i}", os.urandom(4_000_000))
                time.sleep(0.4)
            if names:
                put("manifest.json", json.dumps([{"RepoTags": names}]).encode())
        return 0
    if do == "load":
        with tarfile.open(fileobj=sys.stdin.buffer, mode="r|*") as t:
            names = next((json.load(t.extractfile(i))[0]["RepoTags"] for i in t if i.name == "manifest.json"), [])
        while sys.stdin.buffer.read(1 << 20):
            pass
        time.sleep(1)
        tell("demo/move", {"do": "load", "images": names})
        for n in names:
            say("Loaded image: " + n)
        return 0
    if do == "write-volume":
        size = 0
        while b := sys.stdin.buffer.read(1 << 20):
            size += len(b)
        stack_ = re.search(r"compose.project=(\S+)", script)
        code = tell("demo/move", {"do": "volume", "name": name, "stack": stack_.group(1) if stack_ else "", "size": size})["code"]
        if code:
            sys.stderr.write(f"There's already a volume called {name}.\n")
        return code
    if do == "pause":
        q = {"name": name, "hash": "", "env": "", "compose": "", "replaces": "", "data": False}
        tell("demo/stack", {**q, "do": "stop"})
        say("ready")
        sys.stdin.buffer.read()
        tell("demo/stack", {**q, "do": "start"})
    if do == "undo":
        tell("demo/move", {"do": "undo", "volumes": re.findall(r"'([^']+)'", script)})
    return 0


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
    global PORT
    if "-F" in args and re.search(r"User root\b", open(args[args.index("-F") + 1], encoding="utf-8").read()):
        PORT += 1  # a machine that was added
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
    elif packed := re.search(r"f=\$\(mktemp\) && echo (\S+) \| base64 -d", command):
        return moves(base64.b64decode(packed.group(1)).decode())
    elif "docker version --format" in command:
        say("amd64")
    elif "f=$(mktemp)" in command or "cat > $d/s" in command:
        script = sys.stdin.read()
        if script.startswith("# pdc-move"):
            return moves(script)
        if script.startswith("# pdc-stack"):
            return stacks(script)
        if script.startswith("# pdc-job"):
            return jobs(script)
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
    elif "docker info -f" in command:
        say("63")
    elif "/etc/pdc-docker" in command or ".pdc/version" in command:
        say("2")
    elif "/var/lib/pdc/usage" in command:
        # A week in ten-minute blocks, with a busy evening that nearly filled the memory.
        now, mt = int(time.time()) // 600 * 600, 4096 * 1024
        for i in range(1008, 0, -1):
            hour = (i // 6) % 24
            share = 0.91 if i == 300 else 0.58 + 0.2 * (hour in (3, 4, 5))
            print(now - i * 600, 40 + 30 * (hour in (3, 4)), 2, int(mt * share), mt, 21 * 1048576, 39 * 1048576)
    elif command == "sh -s":
        first = sys.stdin.readline()
        if first.startswith("command -v docker"):
            say("ok")
            return 0
        if first.startswith(("set -e", "f=$HOME")):
            return 0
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
        sys.exit(second() if sys.argv[1:] == ["second"] else ssh(sys.argv[1:]))
    except (KeyboardInterrupt, BrokenPipeError, EOFError):
        sys.exit(1)
    except OSError as ex:
        sys.stderr.write(f"The demo server isn't running: {ex}\n")
        sys.exit(255)
