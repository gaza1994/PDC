# Docker in PDC: the plan

Goal: one click gives you a Docker host on your PVE server, and PDC manages everything on it: containers, stacks, images, volumes and networks. It's optional. If you never set it up, nothing changes apart from one sidebar entry.

**Status (2026-12-29, paused):** phase 0 passed on a real host. Phase 1 is written but only partly checked, and hasn't run on a real host. See [Where phase 1 stands](#where-phase-1-stands).

**Read with:** the mockups in the PDC redesign canvas (Docker row), which show the setup, overview, containers, stack, `docker run` and images screens. Names and numbers in them are made up.

## Decisions

| Topic | Decision | Why |
|---|---|---|
| Where Docker runs | A dedicated Debian 13 VM that PDC creates | Docker supports Debian. A VM keeps Docker away from the host itself. |
| What PDC talks to | The Docker Engine directly, not Dockge, Arcane or Portainer | Nothing extra to install, update or sign in to |
| How it connects | SSH with a key PDC makes for this VM. API calls go through `docker system dial-stdio`. | No Docker port is opened on the network |
| Where the key lives | Windows Credential Manager | Access to Docker is as good as root on that VM |
| Stacks | Plain files at `/opt/stacks/<name>/compose.yaml`, with an optional `.env` | They work without PDC, and it's the layout Dockge uses |
| One VM or many | One VM to start with; the code allows for several | Enough for a home lab |
| Resource bumps | PDC advises, you click | PDC only runs while it's open, and a runaway container shouldn't be able to eat the host |

## One-click setup

**The screen** has sensible defaults, so the normal path is one button:

| Setting | Default |
|---|---|
| Name | `docker` |
| Size | 2 cores, 4 GB memory, 40 GB disk |
| Disk goes on | The best storage: NVMe, then SATA SSD, then hard disk, going by the disk type PVE reports and never by the storage's name. Between equals: one that supports snapshots, then most free space. Any SSD is a good choice, so only hard disks are marked as slower. Every usable storage is listed with its type and free space. |
| Second disk | Off. Optional, from any storage, for bulky data such as media. Mounted at `/data`. |
| Address | DHCP, or a static address |
| Start when the host boots | On |
| Backups | On: joins the existing backup job |

**What it does**, each step shown as it runs:

1. Make an SSH key.
2. Download the Debian 13 cloud image, once. If no storage accepts imports, offer to turn that on for one.
3. Create the VM with start on boot, a serial port, the guest agent setting, and hotplug for disk, network, CPU and memory.
4. Start it and find its address.
5. Install Docker Engine, Compose and the guest agent, from Docker's and Debian's own repositories.
6. Create `/opt/stacks`, then run a test container and remove it.
7. Join the backup job.

**If a step fails:** say what went wrong in plain words, with **Try again** from that step or **Delete the VM**. Closing PDC part-way is safe: it offers to carry on next time.

**Backups**
- A job that covers all guests already includes the new VM. If the VM's ID is on its exclude list, say so.
- A job that lists guests gets this one added.
- Several jobs: use the one that covers the most guests, and let you change it.
- No job: offer to create a nightly one.
- The last screen names the job and its next run.

**An existing Docker machine** can be added instead: PDC installs its key through the guest agent (VMs) or `pct` (containers). This comes after the one-click path.

## Resources, with the guesswork taken out

A card on the Docker page shows memory, CPU and disk now, the peak over the last day and week, and which containers use the most.

| Advice | When |
|---|---|
| More memory | Peak above 85% in the last week |
| More cores | Above 80% for a sustained stretch, not a short spike |
| More disk | Above 80% full. Offers to clean up unused images first. |
| Less memory or fewer cores | Peak under 30% for a week. Shown quietly, never as a warning. |

- **The button** says exactly what will change, for example "Go from 4 to 6 GB".
- **The host comes first:** advice counts what every running guest is allowed to use and keeps a reserve for the host. If there's no room, it says so.
- **Limits:** disks only grow. Shrinking memory or cores needs a restart, and the button says so.
- The thresholds are starting points, to tune with real use.

## The Docker section

A **Docker** entry in the sidebar, between Hosts and Storage & images.

| Tab | Contents |
|---|---|
| Overview | Resources card, stacks and their state, anything needing attention |
| Containers | State, image, ports, CPU, memory. Start, stop, restart, logs, shell, recreate, delete. |
| Stacks | Create, edit, deploy, update, stop, delete. Visual builder and YAML side by side, with a check before deploying. |
| Images | Pull, update, delete, clean up unused |
| Volumes | Size, what uses them, create, delete, clean up unused |
| Networks | Create, delete, what's connected |

- **Shells and live logs** open in Windows Terminal, like every other PDC console. A log preview shows in the app.
- **Published ports** are links that open in the browser.
- **Volumes are never deleted by default.** Removing a stack keeps its data unless you tick the box and confirm.
- **Secrets:** values that look like passwords are masked in the app, but they're stored as plain text in the stack's files, as with any Compose setup. PDC says so.

### The stack editor

New stacks and existing ones open in the same editor, with three views: **Builder**, **Split** (the default) and **YAML**.

- **The builder** covers each container's name, image, restart rule, ports, storage, settings (environment variables) and what it starts after. Containers are added and removed as tabs.
- **Both sides stay in step.** Change a field and the YAML updates; change the YAML and the fields update. The selected container is highlighted in the YAML.
- **The YAML file is the real thing.** The builder changes only the lines it understands. Comments, order and options it has no field for are kept, and it says when a container has extra options in the YAML.
- **While the YAML has a mistake,** the builder pauses and points to the line, instead of guessing.
- **Passwords:** settings that look like passwords go in `.env`, and the YAML refers to them by name.
- **Live checks:** missing image, a port used twice or already taken on the Docker machine.
- **Paste docker run** is a button, not the starting point. It adds the command to the stack as another container. Any option it can't translate is listed, never dropped silently.

## To prove first

`tools/docker-proof` tests 1 to 3 on a throwaway VM, then deletes it. It uses PDC's saved connection, says what it will do, and asks before it starts:

```powershell
dotnet run --project tools/docker-proof
```

Add `-- --plan` to see the plan only, `-- --keep` to keep the VM, or `-- --cleanup` to delete one left behind.

**Results, 29 December 2026, on a real host: tests 1 to 3 all passed** in 1.8 minutes, download included.

| Test | Result | What it means for the design |
|---|---|---|
| Address from the boot output | Found 42 s after starting, with the VM's SSH host keys | DHCP by default. PDC checks the host key on its first connection instead of trusting it blindly. The fallbacks stay as fallbacks. |
| Memory, 2 to 3 GB live | Worked with no help | Memory bumps don't restart the VM |
| Cores, 3 to 4 live | Worked, but the new core had to be switched on inside the guest | Setup adds a small udev rule that does this. The rule itself is still to be tested. |
| Docker over SSH | First call 199 ms, then 1 ms. Live logs, live stats and a Compose stack all worked. | Used as planned |
| Installing Docker | 12 s | Setup should take around two minutes |


These decide details of the design, so they're tested on a throwaway VM before any UI is built.

1. **Finding the address.** Debian's cloud image has no guest agent (checked in the official package list). The plan is to read the address from the VM's serial output through the PVE API. Fallbacks, in order: a static address, then AlmaLinux, whose cloud image build includes the agent but which Docker doesn't list as supported.
2. **Growing memory and cores live.** PVE needs NUMA and hotplug turned on, and the guest has to bring the new memory online. If it isn't reliable on Debian 13, bumps restart the VM, with a warning.
3. **The Docker API over SSH from Windows,** including live streams such as logs and stats.
4. **Editing YAML without disturbing it,** before the builder in phase 2: change one value in a file with comments and unusual options, and everything else must stay the same.

## Build order

| Phase | What you get |
|---|---|
| 0. Prove it | Tests 1 to 3 above, with results written here |
| 1. One-click setup | Setup, basic container list with start, stop, logs and shell, and the resources card with bumps |
| 2. Stacks | YAML editor, deploy and update, then the visual builder, then Paste docker run |
| 3. The rest of Docker | Single containers, images, volumes, networks, clean-up |
| 4. Fits in everywhere | Ctrl+K, Home's "Needs attention", image update badges, adding an existing Docker machine |

Phase 1 ends with a real run on the PVE host, started by its owner.

## Where phase 1 stands

**Written**
- Core (`src/Pdc.Core/Docker`): setup in 7 resumable steps, SSH, Docker client, storage ranking, backup choice, resource advice, and a connection that finds the VM again if its address changes.
- App: `Services/DockerService.cs` and `Views/DockerPage*` (set-up form, progress, overview with the resources card, containers), plus the sidebar and Ctrl+K entries.
- Demo: `tools/demo-server/demo_docker.py` pretends to be the VM, Docker and ssh. `DEMO_FAIL=install` makes set-up fail once at that step.

**Checked**
- 128 unit tests passed. They ran before the app side was written; small changes to `DockerSession`, `DockerSsh` and `DockerSetup` came after.
- The shell scripts passed a syntax check, except the outer install script.
- On screen, against the demo: the set-up form, and progress through steps 1 to 4. The planned failure at step 5 stopped set-up, kept its progress and logged the reason. No private key was in the settings file.

**Not checked yet**
- The stopped screen, "Try again", "Delete the VM", and carrying on after PDC is closed.
- The overview, resources card, bump button, containers list, logs, shell and delete.
- The rule that switches new cores on, making memory or cores smaller (needs a restart), and growing the disk, all on a real VM.

**Next:** run the tests again, start the demo server with `DEMO_FAIL=install`, and go through the unchecked screens in that order. Then the owner runs set-up on the real host.

## Rules
- The rules in [ROADMAP.md](ROADMAP.md) apply here too: core first with tests, confirm anything destructive, long actions show in Activity.
- The demo server gains a fake Docker host, so screenshots never show a real setup.
- Not planned: Kubernetes, Swarm, and building images from source.
