# Docker in PDC: the plan

Goal: one click gives you a Docker host on your PVE server, and PDC manages everything on it: containers, stacks, images, volumes and networks. It's optional. If you never set it up, nothing changes apart from one sidebar entry.

**Status (2026-12-31):** phase 0 passed on a real host. Phase 1 is done: set-up, resizing and containers all work on a real host. Phase 2 is done too, and works on a real host. Phase 3 is done, and its owner reports it works on a real host. Phases 4 and 5 are built and work against the demo server; on a real host they've only had a short try. The whole branch was then reviewed, and what that found is fixed. See [Where phases 4 and 5 stand](#where-phases-4-and-5-stand), [Where phase 3 stands](#where-phase-3-stands), [Where phase 1 stands](#where-phase-1-stands) and [Where phase 2 stands](#where-phase-2-stands).

**Read with:** the mockups in the PDC redesign canvas (Docker row), which show the setup, overview, containers, container page, stack page, new stack and images screens. Names and numbers in them are made up.

## Decisions

| Topic | Decision | Why |
|---|---|---|
| Where Docker runs | A dedicated Debian 13 VM that PDC creates | Docker supports Debian. A VM keeps Docker away from the host itself. |
| What PDC talks to | The Docker Engine directly, not Dockge, Arcane or Portainer | Nothing extra to install, update or sign in to |
| How it connects | SSH with a key PDC makes for this VM. API calls go through `docker system dial-stdio`. | No Docker port is opened on the network |
| Where the key lives | Windows Credential Manager | Access to Docker is as good as root on that VM |
| Stacks | Plain files at `/opt/stacks/<name>/compose.yaml`, with an optional `.env` | They work without PDC, and it's the layout Dockge uses |
| One VM or many | One to start with. More can be added, including ones PDC didn't make; one is shown at a time | Enough for a home lab |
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

- **Shells** open in Windows Terminal, like every other PDC console. Logs show live on the container and stack pages, and can be opened in the terminal too.
- **Published ports** are links that open in the browser.
- **Volumes are never deleted by default.** Removing a stack keeps its data unless you tick the box and confirm.
- **Secrets:** values that look like passwords are masked in the app, but they're stored as plain text in the stack's files, as with any Compose setup. PDC says so.

### A page for each container and stack

Click a name anywhere to open its page. It works like a guest's page: the others are listed under **Docker** in the sidebar, so you can hop between them.

**Container page**

| Part | Contents |
|---|---|
| Top | State, how long it's been up, image. Start or Stop, Restart, Shell, Delete, and a button that opens its port in the browser. |
| Summary | Live CPU and memory, the last few log lines, ports, networks, restart rule, health check, and the stack it belongs to. If it stopped with an error: the exit code, and a way to its logs. |
| Logs | Live, with a search box. Can be paused, or opened in the terminal. |
| Storage | Its volumes and folders, where each one is on the Docker VM, its size, and whether it's read-only |
| Settings | Environment variables. Values that look like passwords stay hidden until you press **Show**. |

**Stack page**

| Part | Contents |
|---|---|
| Top | How many of its containers are running. Start or Stop, and Restart, for the whole stack. |
| Summary | Its containers with state, port, CPU and memory, the totals, the storage it keeps, image updates, and removing the stack |
| Compose | The stack editor below, with **Save and deploy** |
| Logs | All its containers together, coloured by name. Can be narrowed to one container, and searched. |

**Changing a container** means recreating it, so where you change it depends on where it came from:
- **In a stack:** its page sends you to the stack's Compose tab, so the file always matches what's running.
- **On its own:** PDC offers to recreate it with the changes, or to turn it into a stack. It says that anything not kept in a volume or folder is lost.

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
| 2. Pages and stacks | Container page, then the stack page with its YAML editor, deploy and update, then the visual builder, then Paste docker run |
| 3. The rest of Docker | Single containers, images, volumes, networks, clean-up |
| 4. Fits in everywhere | Ctrl+K, Home's "Needs attention", image update badges, adding an existing Docker machine |
| 5. Moving and private images | Export a stack to one file and import it elsewhere, load images from a TAR, sign in to Docker Hub, GitHub and other registries |

Phase 1 ends with a real run on the PVE host, started by its owner.

## Where phase 1 stands

**Built**
- Core (`src/Pdc.Core/Docker`): setup in 7 resumable steps, SSH, Docker client, storage ranking, backup choice, resource advice, and a connection that finds the VM again if its address changes.
- App: `Services/DockerService.cs` and `Views/DockerPage*` (set-up form, progress, overview with the resources card, containers), plus the sidebar and Ctrl+K entries.
- Demo: `tools/demo-server/demo_docker.py` pretends to be the VM, Docker and ssh. `DEMO_FAIL=install` makes set-up fail once at that step.

**Checked on screen, against the demo**
- Set-up from start to finish, a failure at the install step, carrying on after PDC was killed, and stopping partway and deleting the VM.
- Overview, the memory bump, making memory smaller with its restart and reconnect, and making the disk bigger.
- Containers: list, live figures, start, logs, shell and delete.

**Checked on a real host**
- Set-up from start to finish, and live figures once a script mistake was fixed. VMs set up before that fix are repaired when PDC next connects.
- **Change size…**: a core and 1 GB of memory added, then taken away again, with PDC reconnecting after the restart.
- Containers: start, stop, and deleting one while it's running.

**Still to be seen on a real host**
- Growing the disk inside Debian, and formatting the second disk.
- The usage log that the advice relies on. It needs a few minutes before peaks appear, and a week before PDC suggests less.

## Where phase 2 stands

**Built**
- Core (`src/Pdc.Core/Docker`): `ComposeFile` changes one value in a compose file and refuses any edit that would alter something else. Also `.env` files, reading `docker run`, container details, and everything stacks do.
- App: `ContainerPage`, `StackPage`, `StackEditor` (builder and YAML, each following the other), `LogView`, a Stacks tab, and the sidebar list.
- Demo: `DEMO_DOCKER=ready` starts with the Docker machine already set up. Stacks and live logs work in it.

**Checked**
- Test 4 passed: awkward files keep their comments, layout and unknown options. Thousands of half-typed files are read without an unexpected error.
- On screen, against the demo: every tab of both pages, a port clash and the failed deploy it causes, a bad name, broken YAML, **Paste docker run**, a new stack, swapping a container for a stack, a stack with passwords, and removing a stack with its data.

**Tried on a real host**
- Pasting a `docker run` command, deploying, logs, and changing a port and deploying again.
- Renaming a service failed: compose made the new container before removing the old one, and both had the same `container_name`. PDC now removes containers whose service has gone from the file before it runs `up`, once the images are there. Renaming works since.

**Added after that**
- `.env` as rows, with paste and import. It says which values no container gets, because compose only uses `.env` to fill in `${NAME}`, and can pass them on.
- Service and container names told apart: a stack's containers go by their service, the builder has a box for each name, and renaming a service takes a `container_name` that was the same along with it.
- Suggestions while typing YAML (`ComposeHints`), also on Ctrl+Space.

**Still to be seen on a real host**
- Putting the old container back when a swap fails.
- That following a log leaves nothing running on the VM when PDC is killed.

**Left for later**

## Where phase 3 stands

**Built**
- Core: `DockerThings` (images, volumes, networks), `DockerJobs` (downloading and starting, left to the machine's own docker), `ContainerForm` (a single container's settings, to and from Docker), and swapping a container for a changed one.
- App: Images, Volumes and Networks tabs (`DockerPage.Things`), and one form for a new container or a change to one (`ContainerDialog`), which can be filled in from a `docker run` command.
- A swap makes the new container first, stops the old one, starts the new one and watches it for a few seconds. The old one is deleted last, and started again if anything fails. Settings the form doesn't show are kept.
- Updating an image fetches it, then moves over the containers on the older version: single ones by a swap, and running stacks with `up`.
- Volumes are only cleaned up by ticking them, and nothing is ticked to begin with.

**Checked on screen, against the demo**
- Cleaning up images, the volume clean-up box, a new network, a new container, a port that's taken, **Paste docker run**, changing and renaming a container, a change that fails, and updating an image used by a single container and by a stack.

**Tried on a real host**
- Reported working on 2026-12-30, after being asked to try a new container, a change, a change that fails, cleaning up images and updating one.

**Next:** phases 4 and 5, which are built.

## Phase 5: moving stacks, and private images

**Export a stack** (stack page, **⋯ → Export…**)
- One file, saved on the PC: the compose file, every image the stack uses, and a list of what's inside.
- `.env` is a tick box, off to begin with, because it usually holds passwords.
- Data is a tick box, with sizes shown. It covers the stack's named volumes. The stack stops while they're copied, so databases copy cleanly, then starts again, also when the copy fails.
- Folders on the machine (`/srv/media:/media`) aren't included. The box lists them, so nobody finds out afterwards.
- Images only run on the same kind of processor. The list records it, and importing on another kind warns first.

**Import a stack** (Stacks tab)
- Shows what's inside before anything changes: name, containers, ports already taken, volumes that already exist.
- Never overwrites a stack or a volume. It asks for another name instead.
- The file comes from outside, so its names and paths are checked before anything is unpacked.

**Import an image** (Images tab)
- Loads a TAR made by `docker save`, and says which images arrived. One image can be exported the same way.
- A TAR made by `docker export` is a container's files, not an image. It's recognised and explained.

**Registries**
- Public images from anywhere already work by full name, such as `ghcr.io/owner/app:1.2`.
- Sign in with a user name and access token to Docker Hub, GitHub (`ghcr.io`) or another address. The token is tried when it's added.
- GitHub needs a classic token with `read:packages`.
- Tokens stay in Windows Credential Manager. The machine gets them only for the length of a download, so none are left on the VM.
- Used everywhere PDC downloads: images, new containers, stacks and updates. Commands typed in the machine's shell don't have them.

## Where phases 4 and 5 stand

**Built**
- Phase 4: Docker in Ctrl+K, on Home and as update marks, and adding Docker machines that already exist (as root or another user, by a pasted command or through the guest agent).
- Phase 5: everything above. Files stream straight between this PC and the machine, so neither needs room for a second copy.

**Checked**
- Unit tests, and every screen against the demo server.
- 1 GB sent both ways through the real scripts and pipes with a stand-in for ssh and Docker: contents identical, a cancelled copy stops within a second and leaves nothing, and a paused stack starts again.

**Only a real host can show**
- Any of phases 4 and 5 with real Docker, and real registries: update checks, and signing in to Docker Hub and GitHub.
- Several GB over a real SSH connection.
- Moving a database's volume and starting it on another machine.

## Rules
- The rules in [ROADMAP.md](ROADMAP.md) apply here too: core first with tests, confirm anything destructive, long actions show in Activity.
- The demo server gains a fake Docker host, so screenshots never show a real setup.
- Not planned: Kubernetes, Swarm, and building images from source.
