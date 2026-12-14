# PDC roadmap: the rest of the PVE API

Goal: cover what the PVE API offers, so the web UI is rarely needed. It was built against a **single node**, so cluster-only features (migration, HA, replication, Ceph, cluster join) come last.

**Already in PDC:**
- Sign-in: password with TOTP, or API token. Saved connections and pinned certificates.
- Inventory: live status, node locks, task history.
- Create LXC and VM, clone, delete, and power actions.
- Snapshots, editing CPU and memory, growing disks.
- Native consoles: API shell, `pct enter`, SSH, RDP, SPICE and noVNC.
- ISOs and CT templates.
- Live host stats.

## How it fits in the app

**Sidebar:** Inventory · Hosts · Images · **Backups** · **Datacenter** · Activity · Settings

**Guest detail:** the right-hand panel becomes tabs.

| Tab | Contents |
|---|---|
| Summary | Today's panel, plus graphs and guest-agent info |
| Hardware | VMs only: disks, network cards, CD drive, display, serial port, USB/PCI, boot order |
| Resources | Containers only: CPU, memory, mount points, network cards, DNS, features |
| Options | Start at boot, startup order, protection, notes, tags, agent, OS type, hotplug |
| Cloud-init | VMs only, when a cloud-init drive is attached |
| Snapshots | Moved from today's dialog into a tab |
| Backups | This guest's backups: back up now, restore |
| Firewall | This guest's rules, options and IP sets |

**Host detail:** a host card opens a page with tabs for Summary/graphs, Updates, Network, Disks, System (services, log, time, DNS, hosts), Certificates and Firewall.

**Datacenter page:** tabs for Storage, Backup jobs, Pools, Firewall, Users and access, Notifications, Metric servers, Resource mappings, and later HA, Replication and SDN.

## Rules for every phase
- **Core first.** Each feature is a typed `PveClient` method with a test against `FakeHandler`, then the UI.
- **Show only what you're allowed to do.** Read `GET /access/permissions` once at login, and hide or disable actions the user's role doesn't allow. This doesn't matter as root@pam, but does with tokens and other users.
- **Show pending changes.** Settings that apply on the next reboot (`/pending`) are marked "applies after reboot", with a Reboot now button.
- **Confirm anything destructive**, and every long action becomes a task in Activity.
- **Edits are conflict-safe.** Read the config `digest` and send it back with each change, so a change made elsewhere in between isn't overwritten.

---

## Phase 1: Guest detail tabs, options, graphs, agent info
| Feature | API |
|---|---|
| Tabbed detail panel | (UI) |
| Graphs: CPU, memory, network, disk I/O (hour, day, week, month, year) | `GET nodes/{n}/{qemu\|lxc}/{id}/rrddata?timeframe=&cf=` |
| Guest agent: OS, hostname, IPs, uptime | `agent/get-osinfo`, `agent/get-host-name`, `agent/network-get-interfaces` |
| Options: start at boot, startup order and delays, protection, notes (Markdown), tags, agent on/off, OS type, hotplug, ACPI, KVM | `GET/PUT …/config` (`onboot`, `startup`, `protection`, `description`, `tags`, `agent`, `ostype`, `hotplug`) |
| Container options: unprivileged (read-only), console mode, tty count, features (nesting, keyctl, fuse, mount) | `PUT nodes/{n}/lxc/{id}/config` (`features`, `cmode`, `tty`) |
| Convert to template | `POST …/template` |
| Pending changes badge | `GET …/pending` |
| Guest-agent extras: set a user's password, freeze/thaw filesystems | `agent/set-user-password`, `agent/fsfreeze-*` |

## Phase 2: VM hardware and container resources
| Feature | API |
|---|---|
| Add a disk (bus, storage, size, cache, discard, SSD emulation, iothread) | `PUT …/config` `scsiN/virtioN/sataN/ideN=storage:size,...` |
| Detach, then delete, a disk (it becomes `unusedN` first) | `PUT …/config` `delete=scsi1`, then `delete=unused0` |
| Move a disk to another storage (optionally deleting the source) | `POST nodes/{n}/qemu/{id}/move_disk` |
| CD/DVD: insert ISO, eject, add a drive | `PUT …/config` `ide2=local:iso/x.iso,media=cdrom` / `none,media=cdrom` |
| Network cards: add, edit, remove (model, bridge, VLAN tag, MAC, firewall on/off, rate limit, link down) | `netN=virtio,bridge=vmbr0,tag=…` |
| Display: default, SPICE, VirtIO-GPU, serial terminal, none | `vga=qxl\|virtio\|serial0\|none` |
| **Serial port** (needed for the serial console) | `serial0=socket` |
| Boot order | `boot=order=scsi0;ide2;net0` |
| BIOS and machine: SeaBIOS/OVMF, EFI disk, TPM, q35/i440fx | `bios`, `efidisk0`, `tpmstate0`, `machine` |
| CPU type, sockets, NUMA, CPU flags, affinity | `cpu`, `sockets`, `numa`, `affinity` |
| Memory ballooning (minimum) | `balloon` |
| USB passthrough (host device or port, or a mapping) | `usbN=host=…` / `mapping=` ; device list `GET nodes/{n}/hardware/usb` |
| PCI passthrough (GPU etc.) | `hostpciN=…` ; `GET nodes/{n}/hardware/pci` |
| Audio, RNG, watchdog | `audio0`, `rng0`, `watchdog` |
| Container mount points: add, resize, remove, bind mounts | `mpN=storage:size,mp=/path` ; `PUT …/resize` ; `POST …/move_volume` |
| Container network cards: add, edit, remove (DHCP or static, IPv6, VLAN, firewall) | `netN=name=eth0,bridge=…,ip=…` |
| Container DNS: domain and servers | `searchdomain`, `nameserver` |

## Phase 3: Backups
| Feature | API |
|---|---|
| Back up now: storage, mode (snapshot, suspend, stop), compression, notes, protected | `POST nodes/{n}/vzdump` |
| List backups, for each guest and each storage | `GET nodes/{n}/storage/{s}/content?content=backup&vmid=` |
| Restore to a new ID or over the original; choose storage; unique MACs | `POST nodes/{n}/qemu` with `archive=…` / `POST nodes/{n}/lxc` with `restore=1` |
| Delete a backup, protect it, edit its notes | `DELETE …/content/{volid}` ; `PUT …/content/{volid}` |
| Show a backup's config before restoring | `GET nodes/{n}/vzdump/extractconfig?volume=` |
| Scheduled backup jobs: list, create, edit, delete, run now, next run | `GET/POST/PUT/DELETE cluster/backup` ; `cluster/backup-info/not-backed-up` |
| Retention and pruning | job `prune-backups` ; `GET/DELETE nodes/{n}/storage/{s}/prunebackups` |
| Restore single files from PBS backups | `GET/… nodes/{n}/storage/{s}/file-restore/list` and `/download` |
| **Backups page** in the sidebar: every backup, filterable by guest, plus the "not backed up" warning | (UI) |

## Phase 4: Cloud-init and cloud images
| Feature | API |
|---|---|
| Cloud-init tab: user, password, SSH keys, IP config (DHCP or static, IPv4 and IPv6), DNS, upgrade packages | `ciuser`, `cipassword`, `sshkeys`, `ipconfigN`, `nameserver`, `ciupgrade` |
| Regenerate the cloud-init drive | `PUT nodes/{n}/qemu/{id}/cloudinit` |
| Preview what cloud-init will send | `GET …/cloudinit/dump?type=user\|network\|meta` |
| New VM from a cloud image: download a qcow2 (`content=import`), import it as the boot disk, add a cloud-init drive, optionally convert to a template | `download-url` with `content=import`; disk `import-from=…` |

## Phase 5: Host power, updates, logs and services
| Feature | API |
|---|---|
| Reboot or shut down the node | `POST nodes/{n}/status` `command=reboot\|shutdown` |
| Start, stop or suspend all guests | `POST nodes/{n}/startall` / `stopall` / `suspendall` |
| Host graphs | `GET nodes/{n}/rrddata` |
| Updates: refresh, list, changelog. The upgrade itself opens in the host shell (`apt dist-upgrade`) | `POST/GET nodes/{n}/apt/update` ; `GET …/apt/changelog` ; `GET …/apt/versions` |
| Package sources (enterprise or no-subscription) | `GET/PUT nodes/{n}/apt/repositories` |
| System log and journal, with search and follow | `GET nodes/{n}/syslog`, `GET nodes/{n}/journal` |
| Services: status, start, stop, restart, reload | `GET/POST nodes/{n}/services/{svc}/{start\|stop\|restart\|reload}` |
| Time zone, DNS, hosts file | `nodes/{n}/time`, `nodes/{n}/dns`, `nodes/{n}/hosts` |
| Subscription status | `GET nodes/{n}/subscription` |
| Certificates: view, upload a custom one | `GET nodes/{n}/certificates/info` ; `POST/DELETE …/certificates/custom` |
| Node report (for support) | `GET nodes/{n}/report` |

## Phase 6: Host network and disks
| Feature | API |
|---|---|
| Network interfaces: bridges, bonds, VLANs, OVS; create, edit, delete | `GET/POST/PUT/DELETE nodes/{n}/network[/{iface}]` |
| Review pending network changes, apply, or revert | `GET nodes/{n}/network` (pending diff) ; `PUT nodes/{n}/network` (apply) ; `DELETE` (revert) |
| Disks: list, SMART health, initialise GPT, wipe | `GET nodes/{n}/disks/list`, `…/disks/smart`, `POST …/disks/initgpt`, `PUT …/disks/wipedisk` |
| Create storage on a disk: ZFS pool, LVM, LVM-thin, directory | `POST nodes/{n}/disks/{zfs\|lvm\|lvmthin\|directory}` |
| ZFS pool status and scrub info | `GET nodes/{n}/disks/zfs/{name}` |

## Phase 7: Datacenter storage, pools, tags, bulk actions
| Feature | API |
|---|---|
| Storage: list, add, edit, remove (Directory, NFS, SMB/CIFS, PBS, LVM, ZFS, iSCSI); content types, which nodes, shared | `GET/POST/PUT/DELETE storage[/{id}]` ; NFS/SMB/PBS discovery `nodes/{n}/scan/{nfs\|cifs\|pbs}` |
| Storage summary and graphs | `nodes/{n}/storage/{s}/status`, `…/rrddata` |
| Pools: create, delete, add and remove guests and storages | `GET/POST/PUT/DELETE pools` |
| Tags: tag style and colours, filter by tag | `GET/PUT cluster/options` (`tag-style`) |
| Bulk actions in Inventory: select several guests to start, stop, shut down, tag, back up or delete | Per-guest calls, queued as tasks |
| Datacenter options: keyboard layout, console viewer, MAC prefix, migration network | `GET/PUT cluster/options` |

## Phase 8: Firewall
| Feature | API |
|---|---|
| Rules at datacenter, node and guest level: add, edit, delete, reorder, enable | `cluster/firewall/rules`, `nodes/{n}/firewall/rules`, `…/{qemu\|lxc}/{id}/firewall/rules` |
| Options: enable, policies, log levels | `…/firewall/options` |
| Security groups | `cluster/firewall/groups` |
| IP sets and aliases | `cluster/firewall/ipset`, `cluster/firewall/aliases` (and per guest) |
| Firewall log viewer | `nodes/{n}/firewall/log`, `…/{id}/firewall/log` |
| Macro list for the rule editor | `cluster/firewall/macros` |

## Phase 9: Users and access
| Feature | API |
|---|---|
| Users: create, edit, disable, set expiry, change password | `access/users`, `PUT access/password` |
| Groups and roles; custom roles with chosen privileges | `access/groups`, `access/roles` |
| Permissions: grant a user, group or token a role on a path | `GET/PUT access/acl` |
| **API tokens**: create (secret shown once), privilege separation, expiry, delete | `access/users/{u}/token/{id}` |
| Two-factor: TOTP, WebAuthn and recovery keys for each user | `access/tfa` |
| Realms: view; add LDAP, AD or OpenID | `access/domains` |
| "Make a PDC token" helper: one click creates a token with the right role and saves it as a connection | (UI over the above) |

## Phase 10: Notifications, metrics, certificates, mappings, SDN
| Feature | API |
|---|---|
| Notification targets (email, SMTP, Gotify, webhook) and matchers; send a test | `cluster/notifications/endpoints/*`, `…/matchers`, `…/targets/{name}/test` |
| Metric servers (InfluxDB, Graphite) | `cluster/metrics/server` |
| Let's Encrypt (ACME): accounts, plugins, order a certificate | `cluster/acme/*`, `nodes/{n}/certificates/acme/certificate` |
| Resource mappings (named PCI and USB devices) | `cluster/mapping/pci`, `cluster/mapping/usb` |
| SDN: zones, VNets, subnets, apply (useful even on one node for isolated networks) | `cluster/sdn/zones`, `…/vnets`, `…/subnets`, `PUT cluster/sdn` |

## Phase 11: Cluster features (last; built against a single node)
| Feature | API |
|---|---|
| Create a cluster, show join info, join | `cluster/config`, `cluster/config/join` |
| Migrate a VM or container (online or offline) | `POST …/{qemu\|lxc}/{id}/migrate`, preconditions `GET …/migrate` |
| High availability: resources, rules or groups, status | `cluster/ha/*` |
| Replication jobs | `cluster/replication`, `nodes/{n}/replication` |
| Ceph: status, OSDs, monitors, pools | `nodes/{n}/ceph/*`, `cluster/ceph/*` |

---

## Rough size
| Phase | Size | Notes |
|---|---|---|
| 1 | M | Tab layout, a graph control (drawn on a Canvas, no chart library), options form |
| 2 | L | The biggest: one editor per device type |
| 3 | M | Backups page, restore dialog, job editor |
| 4 | S–M | Cloud-init tab, cloud-image wizard |
| 5 | M | Host detail page and its tabs |
| 6 | M | Network editor needs care (apply/revert) |
| 7 | M | Storage add forms for each type |
| 8 | M | Rule editor shared by all three levels |
| 9 | M | |
| 10 | M | |
| 11 | L | Little use on one node |

**Order:** 1 → 2 → 3 → 5 → 4 → 7 → 6 → 9 → 8 → 10 → 11.
- Phase 2 includes the serial port and SPICE display, which unblock two console features already in PDC.
- Phase 3 covers backups, which you're already using.
- Phase 5 gives the host its own page.
