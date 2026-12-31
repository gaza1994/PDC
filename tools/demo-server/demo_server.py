"""A fake PVE API with made-up data, for screenshots and trying PDC without a real host.

Everything here is invented: the host, guests, addresses and tasks. It accepts any user name and
password, answers on https://127.0.0.1:8006 with a self-signed certificate, and pretends every
change worked. Making, starting, stopping, changing and deleting guests and snapshots shows up
until the demo server stops; other changes are only pretended. PDC's Docker set-up makes a
pretend VM too (see demo_docker.py). Commands are never run.

    python tools/demo-server/demo_server.py            # makes demo-cert.pem / demo-key.pem on first run (needs openssl)

Then run PDC with a separate settings folder so the demo never touches your real connections:

    $env:PDC_DATA_DIR = "$env:TEMP\\pdc-demo"; .\\PDC.exe

To try the Docker section too, also set PDC_SSH to the full path of tools/demo-server/demo-ssh.cmd.
To try "Ask PDC" with a pretend Claude, set PDC_CLAUDE to http://127.0.0.1:8007 and use any API key.
"""
import json
import math
import os
import re
import ssl
import subprocess
import sys
import time
import urllib.parse
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

import demo_docker

HERE = os.path.dirname(os.path.abspath(__file__))
PORT = int(os.environ.get("DEMO_PORT", "8006"))
NODE = "pve1"
NOW = int(time.time())
GiB = 1024 ** 3

# vmid, type, name, status, cores, mem GiB, disk GiB, cpu load (0-1), mem used share, tags, ip, os
GUESTS = [
    (100, "lxc", "reverse-proxy", "running", 1, 0.5, 8, 0.03, 0.42, "web", "192.168.1.20", "debian"),
    (101, "lxc", "dns", "running", 1, 0.5, 4, 0.01, 0.31, "network", "192.168.1.21", "alpine"),
    (102, "lxc", "home-automation", "running", 2, 2, 16, 0.06, 0.58, "home", "192.168.1.22", "debian"),
    (103, "lxc", "media", "running", 4, 4, 32, 0.18, 0.64, "media", "192.168.1.23", "ubuntu"),
    (104, "lxc", "git", "stopped", 2, 2, 20, 0.0, 0.0, "dev", "192.168.1.24", "debian"),
    (110, "qemu", "dev-workstation", "running", 4, 8, 64, 0.12, 0.47, "dev", "192.168.1.30", "l26"),
    (111, "qemu", "nas", "running", 2, 4, 32, 0.05, 0.71, "storage", "192.168.1.31", "l26"),
    (112, "qemu", "windows-lab", "stopped", 4, 8, 80, 0.0, 0.0, "lab;windows", "192.168.1.32", "win11"),
    (113, "qemu", "k8s-node", "running", 2, 4, 40, 0.22, 0.55, "lab", "192.168.1.33", "l26"),
    (9000, "qemu", "debian-13-cloud", "stopped", 2, 2, 10, 0.0, 0.0, "template", "", "l26"),
]
TEMPLATES = {9000}
LAST_RUN = [""]


def guest(vmid):
    return next((g for g in GUESTS if g[0] == vmid), None)


def wave(t, period, lo, hi, phase=0.0):
    """Smooth, repeatable numbers that look like real load."""
    x = math.sin(t / period + phase) * 0.6 + math.sin(t / (period / 3.7) + phase * 2) * 0.3 + math.sin(t / (period / 11) + phase) * 0.1
    return lo + (hi - lo) * (x + 1) / 2


def upid(kind, vmid="", start=None, user="root@pam"):
    start = start or NOW
    return f"UPID:{NODE}:{0x1A2B0 + hash((kind, vmid, start)) % 0xFFFF:08X}:{0x3C4D5E:08X}:{start:08X}:{kind}:{vmid}:{user}:"


TASKS = []
for i, (kind, vmid, ago, dur, status) in enumerate([
    ("vzdump", "", 3 * 3600, 640, "OK"),
    ("qmstart", "110", 26 * 3600, 4, "OK"),
    ("vzsnapshot", "103", 27 * 3600, 3, "OK"),
    ("aptupdate", "", 30 * 3600, 22, "OK"),
    ("vzdump", "", 27 * 3600 + 3 * 3600, 655, "OK"),
    ("qmshutdown", "112", 50 * 3600, 18, "OK"),
    ("download", "", 52 * 3600, 41, "OK"),
    ("vzcreate", "104", 75 * 3600, 12, "OK"),
    ("qmclone", "113", 98 * 3600, 25, "OK"),
    ("vzdump", "", 51 * 3600 + 3 * 3600, 702, "job errors"),
]):
    st = NOW - ago
    TASKS.append({"upid": upid(kind, vmid, st), "node": NODE, "type": kind, "id": vmid, "user": "root@pam",
                  "starttime": st, "endtime": st + dur, "status": status})


def resources():
    out = []
    for vmid, kind, name, status, cores, mem, disk, cpu, memshare, tags, ip, os_ in GUESTS:
        running = status == "running"
        out.append({
            "id": f"{kind}/{vmid}", "type": kind, "vmid": vmid, "name": name, "node": NODE, "status": status,
            "maxcpu": cores, "cpu": wave(time.time(), 40, cpu * 0.6, cpu * 1.4, vmid) if running else 0,
            "maxmem": int(mem * GiB), "mem": int(mem * GiB * memshare) if running else 0,
            "maxdisk": disk * GiB, "disk": int(disk * GiB * 0.38) if kind == "lxc" else 0,
            "uptime": (86400 + (vmid * 35711) % 1_900_000) if running else 0, "tags": tags,
            "template": 1 if vmid in TEMPLATES else 0,
            "netin": vmid * 9_100_000, "netout": vmid * 4_300_000, "diskread": vmid * 3_000_000, "diskwrite": vmid * 2_100_000,
        })
    out.append({"id": f"node/{NODE}", "type": "node", "node": NODE, "status": "online", "cpu": node_cpu(), "maxcpu": 16,
                "mem": int(41.3 * GiB), "maxmem": 64 * GiB, "disk": 38 * GiB, "maxdisk": 94 * GiB, "uptime": 1_840_000})
    for s in STORAGE:
        out.append({"id": f"storage/{NODE}/{s['storage']}", "type": "storage", "storage": s["storage"], "node": NODE,
                    "status": "available", "disk": s["used"], "maxdisk": s["total"], "content": s["content"], "plugintype": s["type"]})
    return out


def node_cpu():
    return wave(time.time(), 60, 0.08, 0.22)


STORAGE = [
    {"storage": "local", "type": "dir", "content": "iso,vztmpl,backup,import", "total": 94 * GiB, "used": 38 * GiB, "avail": 56 * GiB, "active": 1, "enabled": 1, "shared": 0},
    {"storage": "local-lvm", "type": "lvmthin", "content": "images,rootdir", "total": 830 * GiB, "used": 312 * GiB, "avail": 518 * GiB, "active": 1, "enabled": 1, "shared": 0},
    {"storage": "bulk", "type": "lvm", "content": "images,rootdir", "total": 1907 * GiB, "used": 240 * GiB, "avail": 1667 * GiB, "active": 1, "enabled": 1, "shared": 0},
    {"storage": "backups", "type": "nfs", "content": "backup", "total": 3600 * GiB, "used": 1420 * GiB, "avail": 2180 * GiB, "active": 1, "enabled": 1, "shared": 1},
]


def content(storage, kind):
    day = 86400
    if storage == "local" and kind in (None, "iso"):
        isos = [("debian-13.1.0-amd64-netinst.iso", 0.75), ("ubuntu-24.04.3-live-server-amd64.iso", 2.9),
                ("virtio-win-0.1.285.iso", 0.75), ("Win11_24H2_English_x64.iso", 5.4)]
        items = [{"volid": f"local:iso/{n}", "format": "iso", "content": "iso", "size": int(s * GiB), "ctime": NOW - (i + 3) * 9 * day} for i, (n, s) in enumerate(isos)]
        if kind == "iso":
            return items
    if storage == "local" and kind in (None, "vztmpl"):
        tpls = [("debian-13-standard_13.1-2_amd64.tar.zst", 0.12), ("ubuntu-24.04-standard_24.04-2_amd64.tar.zst", 0.14),
                ("alpine-3.22-default_20250617_amd64.tar.xz", 0.003)]
        return [{"volid": f"local:vztmpl/{n}", "format": "tzst", "content": "vztmpl", "size": int(s * GiB), "ctime": NOW - (i + 5) * 11 * day} for i, (n, s) in enumerate(tpls)]
    if storage == "backups" and kind in (None, "backup"):
        out = []
        for d in range(3):
            for vmid, kindg, name, *_ in GUESTS:
                if vmid in TEMPLATES or vmid == 104:
                    continue
                ts = NOW - 3 * 3600 - d * day
                stamp = time.strftime("%Y_%m_%d-%H_%M_%S", time.gmtime(ts))
                ext = "tar.zst" if kindg == "lxc" else "vma.zst"
                pre = "lxc" if kindg == "lxc" else "qemu"
                out.append({"volid": f"backups:backup/vzdump-{pre}-{vmid}-{stamp}.{ext}", "format": ext, "content": "backup",
                            "vmid": vmid, "size": int(GiB * (0.4 + (vmid % 7) * 0.9)), "ctime": ts,
                            "notes": name, "protected": 1 if (d == 2 and vmid == 111) else 0, "subtype": kindg})
        return out
    return []


def rrd(kind, vmid, timeframe):
    step = {"hour": 60, "day": 1800, "week": 10800, "month": 43200, "year": 604800}.get(timeframe, 60)
    pts = []
    for i in range(70, 0, -1):
        t = (NOW // step) * step - i * step
        if kind == "node":
            pts.append({"time": t, "cpu": wave(t, step * 9, 0.06, 0.24), "maxcpu": 16, "iowait": wave(t, step * 5, 0.0, 0.02, 1),
                        "loadavg": wave(t, step * 9, 0.6, 2.4), "memused": wave(t, step * 20, 38, 44) * GiB, "memtotal": 64 * GiB,
                        "netin": wave(t, step * 7, 2e5, 2.4e6), "netout": wave(t, step * 6, 1e5, 9e5, 2),
                        "rootused": 38 * GiB, "roottotal": 94 * GiB})
        else:
            g = guest(vmid)
            on = g and g[3] == "running"
            cpu = g[7] if g else 0
            pts.append({"time": t, "cpu": wave(t, step * 8, cpu * 0.5, cpu * 1.6, vmid) if on else 0, "maxcpu": g[4] if g else 1,
                        "mem": (wave(t, step * 15, 0.9, 1.1, vmid) * g[5] * g[8] * GiB) if on else 0, "maxmem": (g[5] if g else 1) * GiB,
                        "netin": wave(t, step * 6, 1e4, 6e5, vmid) if on else 0, "netout": wave(t, step * 5, 5e3, 2e5, vmid + 1) if on else 0,
                        "diskread": wave(t, step * 4, 0, 3e5, vmid + 2) if on else 0, "diskwrite": wave(t, step * 4, 1e4, 4e5, vmid + 3) if on else 0})
    return pts


def docker_vm(vmid):
    vm = demo_docker.STATE.vm
    return vm if vm and vm["vmid"] == vmid else None


def docker_vm_write(method, path, form):
    """Creating, changing, starting and deleting the pretend Docker VM. False if this isn't about it."""
    st = demo_docker.STATE
    if method == "POST" and path == f"nodes/{NODE}/qemu" and demo_docker.MARK in form.get("description", ""):
        vm = st.vm = {"vmid": int(form["vmid"]), "cfg": {k: v for k, v in form.items() if k not in ("vmid", "start")}, "status": "stopped", "disk": 3}
        for key in ("scsi0", "scsi1"):
            if key in form:
                store, size = form[key].split(",")[0].split(":", 1)
                vm["cfg"][key] = f"{store}:vm-{vm['vmid']}-disk-{key[-1]},size={size if size.isdigit() and size != '0' else 3}G"
    else:
        parts = path.split("/")
        vm = docker_vm(int(parts[3])) if len(parts) > 3 and parts[2] == "qemu" and parts[3].isdigit() else None
        if not vm:
            return False
        sub = "/".join(parts[4:])
        if method == "DELETE" and not sub:
            GUESTS[:] = [g for g in GUESTS if g[0] != vm["vmid"]]
            st.__init__()
            return True
        if sub == "resize":
            vm["disk"] = int(form["size"].rstrip("G"))
            vm["cfg"][form["disk"]] = vm["cfg"][form["disk"]].split(",size=")[0] + f",size={form['size']}"
        elif sub == "config":
            vm["cfg"].update(form)
        elif sub.startswith("status/"):
            vm["status"] = "stopped" if parts[-1] in ("stop", "shutdown") else "running"
    c = vm["cfg"]
    GUESTS[:] = [g for g in GUESTS if g[0] != vm["vmid"]] + [
        (vm["vmid"], "qemu", c["name"], vm["status"], int(c.get("vcpus", 2)), int(c["memory"]) / 1024, vm["disk"], 0.09, 0.7, "", demo_docker.IP, "l26")]
    return True


CHANGED = {}  # vmid: settings that were changed or made here
SNAPS = {v: [{"name": "before-upgrade", "description": "Before the big upgrade", "snaptime": NOW - 27 * 3600}] for v in (103, 110)}


def set_guest(vmid, **new):
    keys = ("vmid", "type", "name", "status", "cores", "mem", "disk", "cpu", "memshare", "tags", "ip", "os")
    GUESTS[:] = [tuple({**dict(zip(keys, g)), **new}[k] for k in keys) if g[0] == vmid else g for g in GUESTS]


def guest_write(method, path, form):
    """Making, changing and deleting ordinary guests."""
    parts = path.split("/")
    if len(parts) < 3 or parts[0] != "nodes" or parts[2] not in ("qemu", "lxc"):
        return
    kind = parts[2]
    if len(parts) == 3 and method == "POST":
        vmid = int(form["vmid"])
        size = re.search(r":(\d+)", form.get("rootfs", ""))
        GUESTS.append((vmid, kind, form.get("name") or form.get("hostname") or f"{kind}{vmid}", "running" if form.get("start") == "1" else "stopped",
                       int(form.get("cores", 1)), int(form.get("memory", 512)) / 1024, int(size.group(1)) if size else 3, 0.04, 0.3, form.get("tags", ""), f"192.168.1.{vmid % 250}",
                       "debian" if kind == "lxc" else form.get("ostype", "l26")))
        CHANGED[vmid] = {k: v for k, v in form.items() if k in ("description", "onboot", "agent", "ipconfig0", "ciuser", "cpu")}
        return
    vmid = int(parts[3]) if len(parts) > 3 and parts[3].isdigit() else 0
    if not guest(vmid):
        return
    sub = "/".join(parts[4:])
    if method == "DELETE" and not sub:
        GUESTS[:] = [g for g in GUESTS if g[0] != vmid]
        CHANGED.pop(vmid, None)
        SNAPS.pop(vmid, None)
    elif sub == "config":
        CHANGED.setdefault(vmid, {}).update({k: v for k, v in form.items() if k not in ("digest", "delete", "cores", "memory", "name", "hostname")})
        if "cores" in form:
            set_guest(vmid, cores=int(form["cores"]))
        if "memory" in form:
            set_guest(vmid, mem=int(form["memory"]) / 1024)
        if form.get("name") or form.get("hostname"):
            set_guest(vmid, name=form.get("name") or form["hostname"])
    elif sub == "resize":
        n = int(re.search(r"\d+", form["size"]).group())
        set_guest(vmid, disk=guest(vmid)[6] + n if form["size"].startswith("+") else n)
    elif sub.startswith("status/") and method == "POST":
        set_guest(vmid, status="stopped" if parts[-1] in ("stop", "shutdown") else "running")
    elif sub == "snapshot" and method == "POST":
        SNAPS.setdefault(vmid, []).append({"name": form["snapname"], "description": form.get("description", ""), "snaptime": int(time.time())})
    elif sub.startswith("snapshot/") and method == "DELETE":
        SNAPS[vmid] = [s for s in SNAPS.get(vmid, []) if s["name"] != parts[5]]


def guest_config(vmid):
    return {**first_config(vmid), **CHANGED.get(vmid, {})}


def first_config(vmid):
    if docker_vm(vmid):
        return {**docker_vm(vmid)["cfg"], "digest": "0" * 40}
    g = guest(vmid)
    vid, kind, name, status, cores, mem, disk, cpu, memshare, tags, ip, os_ = g
    mac = f"BC:24:11:{vid // 256 % 256:02X}:{vid % 256:02X}:5A"
    if kind == "lxc":
        return {"hostname": name, "arch": "amd64", "cores": cores, "memory": int(mem * 1024), "swap": 512, "ostype": os_,
                "rootfs": f"local-lvm:vm-{vid}-disk-0,size={disk}G", "net0": f"name=eth0,bridge=vmbr0,hwaddr={mac},ip={ip}/24,gw=192.168.1.1,type=veth",
                "unprivileged": 1, "features": "nesting=1", "onboot": 1, "tags": tags, "description": f"{name} container\n",
                "digest": "0" * 40}
    cfg = {"name": name, "cores": cores, "sockets": 1, "cpu": "x86-64-v2-AES", "memory": str(int(mem * 1024)), "ostype": os_,
           "scsihw": "virtio-scsi-single", "scsi0": f"local-lvm:vm-{vid}-disk-0,iothread=1,size={disk}G,ssd=1,discard=on",
           "net0": f"virtio={mac},bridge=vmbr0,firewall=1", "boot": "order=scsi0;ide2;net0", "ide2": "none,media=cdrom",
           "agent": "1", "numa": "0", "onboot": 1 if status == "running" else 0, "tags": tags, "digest": "0" * 40,
           "smbios1": "uuid=00000000-0000-4000-8000-%012d" % vid, "vmgenid": "00000000-0000-4000-8000-000000000000"}
    if os_.startswith("win"):
        cfg.update({"bios": "ovmf", "machine": "pc-q35-10.0", "efidisk0": f"local-lvm:vm-{vid}-disk-1,efitype=4m,size=4M",
                    "tpmstate0": f"local-lvm:vm-{vid}-disk-2,size=4M,version=v2.0", "vga": "qxl",
                    "ide0": "local:iso/virtio-win-0.1.285.iso,media=cdrom", "ide2": "local:iso/Win11_24H2_English_x64.iso,media=cdrom"})
    else:
        cfg["serial0"] = "socket"
    if vid == 9000:
        cfg.update({"template": 1, "ide2": "local-lvm:vm-9000-cloudinit,media=cdrom", "ciuser": "admin", "ipconfig0": "ip=dhcp"})
    return cfg


def guest_status(vmid):
    g = guest(vmid)
    r = next(x for x in resources() if x.get("vmid") == vmid)
    out = {k: r[k] for k in ("status", "cpu", "maxcpu", "mem", "maxmem", "disk", "maxdisk", "uptime", "name", "vmid", "netin", "netout", "diskread", "diskwrite")}
    out["cpus"] = g[4]
    if g[1] == "qemu":
        out["qmpstatus"] = g[3]
        out["agent"] = 1
    if vmid in TEMPLATES:
        out["template"] = 1
    return out


def handle_get(path, q):
    parts = path.strip("/").split("/")
    if path == "version":
        return {"version": "9.1.2", "release": "9.1", "repoid": "demo"}
    if path == "cluster/resources":
        r = resources()
        if q.get("type"):
            want = {"vm": ("qemu", "lxc")}.get(q["type"], (q["type"],))
            r = [x for x in r if x["type"] in want]
        return r
    if path == "cluster/status":
        return [{"type": "node", "name": NODE, "ip": "192.168.1.10", "online": 1, "local": 1, "nodeid": 1}]
    if path == "cluster/tasks":
        return TASKS
    if path == "cluster/nextid":
        return str(next(n for n in range(105, 9000) if not guest(n)))
    if path == "cluster/backup":
        return [{"id": "backup-nightly", "type": "vzdump", "schedule": "03:00", "storage": "backups", "enabled": 1, "all": 1,
                 "exclude": "9000", "mode": "snapshot", "compress": "zstd", "comment": "Nightly, everything",
                 "prune-backups": "keep-daily=7,keep-weekly=4", "next-run": NOW + 9 * 3600, "notes-template": "{{guestname}}"}]
    if len(parts) == 2 and parts[0] == "storage":
        s = next((x for x in STORAGE if x["storage"] == parts[1]), None)
        if not s:
            raise KeyError
        extra = {"local": {"path": "/var/lib/vz"}, "local-lvm": {"vgname": "pve", "thinpool": "data"}, "bulk": {"vgname": "bulk"}}.get(parts[1], {})
        return {"storage": s["storage"], "type": s["type"], "content": s["content"], **extra}
    if path == "cluster/backup-info/not-backed-up":
        return []
    if path == "nodes":
        return [{"node": NODE, "status": "online", "cpu": node_cpu(), "maxcpu": 16, "mem": int(41.3 * GiB), "maxmem": 64 * GiB,
                 "disk": 38 * GiB, "maxdisk": 94 * GiB, "uptime": 1_840_000, "level": "",
                 "ssl_fingerprint": "AA:BB:CC:DD:EE:FF:00:11:22:33:44:55:66:77:88:99:AA:BB:CC:DD:EE:FF:00:11:22:33:44:55:66:77:88:99"}]
    if len(parts) >= 2 and parts[0] == "nodes":
        rest = "/".join(parts[2:])
        if rest == "status":
            return {"cpu": node_cpu(), "cpuinfo": {"cpus": 16, "cores": 8, "sockets": 1, "model": "AMD Ryzen 7 5800X 8-Core Processor", "mhz": "3800.000"},
                    "memory": {"total": 64 * GiB, "used": int(41.3 * GiB), "free": int(22.7 * GiB)}, "swap": {"total": 8 * GiB, "used": 0, "free": 8 * GiB},
                    "rootfs": {"total": 94 * GiB, "used": 38 * GiB, "avail": 56 * GiB, "free": 56 * GiB}, "uptime": 1_840_000,
                    "loadavg": ["1.12", "0.98", "0.91"], "wait": 0.004, "kversion": "Linux 6.17.2-1-pve #1 SMP PREEMPT_DYNAMIC",
                    "pveversion": "pve-manager/9.1.2/demo", "boot-info": {"mode": "efi", "secureboot": 0},
                    "current-kernel": {"release": "6.17.2-1-pve", "sysname": "Linux", "machine": "x86_64"}}
        if rest == "rrddata":
            return rrd("node", 0, q.get("timeframe"))
        if rest == "storage":
            c = q.get("content")
            return [s for s in STORAGE if not c or c in s["content"].split(",")]
        if len(parts) >= 5 and parts[2] == "storage" and parts[4] == "content":
            return content(parts[3], q.get("content"))
        if rest == "apt/update":
            return [{"Package": p, "Title": t, "Version": v, "OldVersion": o, "Priority": "optional", "Section": "admin"} for p, t, v, o in [
                ("pve-manager", "Proxmox Virtual Environment management tools", "9.1.3", "9.1.2"),
                ("proxmox-kernel-6.17", "Latest Proxmox kernel image", "6.17.4-1", "6.17.2-1"),
                ("libpve-common-perl", "Proxmox VE base library", "9.0.12", "9.0.11"),
                ("openssl", "Secure Sockets Layer toolkit", "3.5.4-1", "3.5.3-1")]]
        if rest == "apt/repositories":
            return {"files": [], "errors": [], "digest": "0", "infos": [], "standard-repos": []}
        if rest == "certificates/info":
            return [{"filename": "pve-ssl.pem", "subject": f"/CN={NODE}.lan", "issuer": "/CN=PVE Cluster Manager CA", "san": [f"{NODE}.lan", "192.168.1.10"],
                     "notbefore": NOW - 200 * 86400, "notafter": NOW + 530 * 86400, "fingerprint": "AA:BB:CC:DD:EE:FF:00:11", "public-key-type": "rsaEncryption", "public-key-bits": 2048}]
        if rest == "network":
            return [
                {"iface": "enp5s0", "type": "eth", "active": 1, "autostart": 1, "method": "manual", "families": ["inet"]},
                {"iface": "vmbr0", "type": "bridge", "active": 1, "autostart": 1, "method": "static", "address": "192.168.1.10", "netmask": "24",
                 "cidr": "192.168.1.10/24", "gateway": "192.168.1.1", "bridge_ports": "enp5s0", "bridge_stp": "off", "bridge_fd": "0", "families": ["inet"]},
                {"iface": "vmbr1", "type": "bridge", "active": 1, "autostart": 1, "method": "static", "cidr": "10.10.0.1/24", "bridge_ports": "none",
                 "comments": "Lab network", "families": ["inet"]}]
        if rest == "services":
            return [{"service": s, "name": s, "desc": d, "state": "running", "active-state": "active", "unit-state": "enabled"} for s, d in [
                ("pveproxy", "PVE API Proxy Server"), ("pvedaemon", "PVE API Daemon"), ("pvestatd", "PVE Status Daemon"),
                ("pve-cluster", "The Proxmox VE cluster filesystem"), ("chrony", "chrony, an NTP client/server"),
                ("cron", "Regular background program processing daemon"), ("postfix", "Postfix Mail Transport Agent"),
                ("sshd", "OpenBSD Secure Shell server"), ("systemd-journald", "Journal Service")]]
        if rest in ("syslog", "journal"):
            lines = ["pvedaemon[1123]: <root@pam> successful auth for user 'root@pam'", "pveproxy[2210]: worker 2211 started",
                     "systemd[1]: Started pve-daily-update.service - Daily PVE download activities.",
                     "pvescheduler[3311]: INFO: Starting Backup of VM 110 (qemu)", "pvescheduler[3311]: INFO: Finished Backup of VM 110 (00:01:52)"]
            if rest == "journal":
                return [time.strftime("%b %d %H:%M:%S ", time.localtime(NOW - (len(lines) - i) * 120)) + NODE + " " + l for i, l in enumerate(lines)]
            return [{"n": i + 1, "t": time.strftime("%b %d %H:%M:%S ", time.localtime(NOW - (len(lines) - i) * 120)) + NODE + " " + l} for i, l in enumerate(lines)]
        if len(parts) >= 4 and parts[2] == "tasks":
            if parts[-1] == "status":
                t = next((x for x in TASKS if x["upid"] == parts[3]), None)
                return {"status": "stopped", "exitstatus": (t or {}).get("status", "OK"), "upid": parts[3], "node": NODE,
                        "type": (t or {}).get("type", "demo"), "starttime": (t or {}).get("starttime", NOW)}
            if parts[-1] == "log":
                return [{"n": 1, "t": "starting (demo server)"}, {"n": 2, "t": "nothing was changed: this is made-up data"}, {"n": 3, "t": "TASK OK"}]
        if rest == "disks/list":
            return [{"devpath": "/dev/nvme0n1", "type": "nvme", "model": "Demo NVMe 1TB", "size": 1000204886016, "health": "PASSED", "used": "LVM", "gpt": 1, "wearout": 97},
                    {"devpath": "/dev/sda", "type": "ssd", "model": "Demo SATA SSD 2TB", "size": 2000398934016, "health": "PASSED", "used": "LVM", "gpt": 1, "wearout": 99}]
        if rest == "disks/lvm":
            return {"leaf": 0, "children": [
                {"name": "pve", "leaf": 0, "size": 998 * GiB, "free": 16 * GiB, "children": [{"name": "/dev/nvme0n1p3", "leaf": 1, "size": 998 * GiB, "free": 16 * GiB}]},
                {"name": "bulk", "leaf": 0, "size": 1907 * GiB, "free": 1667 * GiB, "children": [{"name": "/dev/sda", "leaf": 1, "size": 1907 * GiB, "free": 1667 * GiB}]}]}
        if rest in ("hardware/pci", "hardware/usb", "aplinfo", "scan/lvm", "firewall/rules"):
            return []
        if len(parts) >= 4 and parts[2] in ("qemu", "lxc"):
            vmid = int(parts[3])
            if not guest(vmid):
                raise KeyError
            sub = "/".join(parts[4:])
            if sub == "config":
                return guest_config(vmid)
            if sub == "status/current":
                return guest_status(vmid)
            if sub == "rrddata":
                return rrd("guest", vmid, q.get("timeframe"))
            if sub == "pending":
                return [{"key": k, "value": v} for k, v in guest_config(vmid).items()]
            if sub == "snapshot":
                snaps = SNAPS.get(vmid, [])
                return snaps + [{"name": "current", "description": "You are here!", **({"parent": snaps[-1]["name"]} if snaps else {})}]
            g = guest(vmid)
            if sub == "interfaces":
                return [{"name": "lo", "inet": "127.0.0.1/8"}, {"name": "eth0", "inet": f"{g[10]}/24", "hwaddr": "bc:24:11:00:00:01"}]
            if sub == "agent/get-osinfo":
                if g[11].startswith("win"):
                    return {"result": {"id": "mswindows", "name": "Microsoft Windows", "pretty-name": "Windows 11 Pro", "version": "24H2", "kernel-release": "26100"}}
                return {"result": {"id": "debian", "name": "Debian GNU/Linux", "pretty-name": "Debian GNU/Linux 13 (trixie)", "version": "13", "kernel-release": "6.12.48+deb13-amd64"}}
            if sub == "agent/get-host-name":
                return {"result": {"host-name": g[2]}}
            if sub == "agent/network-get-interfaces":
                return {"result": [{"name": "lo", "ip-addresses": [{"ip-address": "127.0.0.1", "ip-address-type": "ipv4", "prefix": 8}]},
                                   {"name": "ens18", "hardware-address": "bc:24:11:00:00:02", "ip-addresses": [
                                       {"ip-address": g[10], "ip-address-type": "ipv4", "prefix": 24},
                                       {"ip-address": "fe80::be24:11ff:fe00:2", "ip-address-type": "ipv6", "prefix": 64}]}]}
            if sub == "agent/exec-status":
                return {"exited": 1, "exitcode": 0, "out-data": LAST_RUN[0]}
            if sub == "cloudinit/dump":
                return "#cloud-config\nhostname: debian-13-cloud\nuser: admin\n"
            if sub == "firewall/rules":
                return []
    if path.startswith("access/"):
        return [] if not path.endswith("permissions") else {"/": {"Sys.Audit": 1, "Sys.Modify": 1, "VM.Allocate": 1, "Datastore.Allocate": 1}}
    if path.startswith("pools") or path.startswith("cluster/"):
        return []
    raise KeyError


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, fmt, *args):
        sys.stderr.write("%s %s\n" % (self.command, self.path))

    def _send(self, code, obj, extra=None):
        body = json.dumps(obj).encode()
        self.send_response(code)
        self.send_header("Content-Type", "application/json;charset=UTF-8")
        self.send_header("Content-Length", str(len(body)))
        for k, v in (extra or {}).items():
            self.send_header(k, v)
        self.end_headers()
        self.wfile.write(body)

    def _api_path(self):
        u = urllib.parse.urlsplit(self.path)
        p = u.path
        if not p.startswith("/api2/json/"):
            return None, {}
        q = dict(urllib.parse.parse_qsl(u.query))
        return urllib.parse.unquote(p[len("/api2/json/"):]).rstrip("/"), q

    def _form(self):
        n = int(self.headers.get("Content-Length") or 0)
        return dict(urllib.parse.parse_qsl(self.rfile.read(n).decode())) if n else {}

    def do_GET(self):
        path, q = self._api_path()
        if path is None:
            return self._send(404, {"data": None})
        if path.endswith("/vncwebsocket") and self.headers.get("Upgrade", "").lower() == "websocket":
            return demo_docker.serve_console(self, shell="/qemu/" not in path)
        try:
            return self._send(200, {"data": handle_get(path, q)})
        except KeyError:
            return self._send(501, {"data": None, "message": f"Not in the demo server: {path}"})

    def _write(self):
        path, q = self._api_path()
        form = self._form()
        if path == "access/ticket":
            user = form.get("username", "root") + ("" if "@" in form.get("username", "") else "@" + form.get("realm", "pam"))
            return self._send(200, {"data": {"ticket": "PVE:" + user + ":DEMO::demo", "CSRFPreventionToken": "DEMO:demo", "username": user,
                                             "cap": {"vms": {"VM.Allocate": 1}, "nodes": {"Sys.Audit": 1}}}})
        if path is None:
            return self._send(404, {"data": None})
        if path.endswith("/agent/exec"):
            # PDC letting itself in to a Docker machine is the one thing it pretends to do.
            join = "authorized_keys" in form.get("command", "")
            LAST_RUN[0] = "PDC can sign in now.\nssh-ed25519 " + "A" * 68 + " root@demo\n" if join else "Demo server: commands aren't really run.\n"
            return self._send(200, {"data": {"pid": 4242}})
        if path.endswith("spiceproxy"):
            return self._send(501, {"data": None, "message": "SPICE isn't available on the demo server."})
        if path.endswith("/termproxy"):
            return self._send(200, {"data": {"port": 5900, "ticket": "DEMO", "user": "root@pam", "upid": upid("vncproxy", path.split("/")[3] if path.count("/") > 2 else "", int(time.time()))}})
        if docker_vm_write(self.command, path, {**q, **form}):
            time.sleep(1)
        else:
            guest_write(self.command, path, {**q, **form})
        kind = path.split("/")[-1]
        return self._send(200, {"data": upid("demo-" + kind, "", int(time.time()))})

    do_POST = _write
    do_PUT = _write
    do_DELETE = _write


def main():
    if demo_docker.STATE.vm:
        docker_vm_write("PUT", f"nodes/{NODE}/qemu/105/config", {})
    cert, key = os.path.join(HERE, "demo-cert.pem"), os.path.join(HERE, "demo-key.pem")
    if not (os.path.exists(cert) and os.path.exists(key)):
        subprocess.run(["openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "3650", "-subj", "/CN=pve1.demo",
                        "-keyout", key, "-out", cert], check=True, capture_output=True)
    httpd = ThreadingHTTPServer(("127.0.0.1", PORT), Handler)
    ctx = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    ctx.load_cert_chain(cert, key)
    httpd.socket = ctx.wrap_socket(httpd.socket, server_side=True)
    demo_docker.start()
    print(f"Demo PVE API on https://127.0.0.1:{PORT} - sign in with any user name and password. Ctrl+C to stop.", flush=True)
    httpd.serve_forever()


if __name__ == "__main__":
    main()
