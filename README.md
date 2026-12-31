# PDC: PVE Desktop Client

A Windows desktop control panel for Proxmox VE hosts. Create and manage VMs and LXC containers, and jump straight into host shells, container shells and VM desktops, which open in native Windows tools (Windows Terminal, Remote Desktop, SPICE) rather than consoles drawn inside the app.

> **Unofficial.** PDC is an independent project and is not affiliated with or endorsed by Proxmox Server Solutions GmbH. Proxmox is a trademark of Proxmox Server Solutions GmbH.

> **Built with AI.** Most of PDC's code was written by an AI coding assistant (Claude, by Anthropic), directed, reviewed and tested day to day against a real Proxmox VE host. It works well for that setup, but treat it like any young project: check what an action will do before you use it on hosts or guests you care about. Issues and fixes are welcome.

![Home](docs/screenshots/home.png)

## Highlights

- **Shells in Windows Terminal, with no SSH set-up.** Host shell, `pct enter` (Ctrl+E) and serial consoles go through the PVE API's terminal proxy, the same one the web UI uses, and open as native Windows Terminal tabs. SSH is still there for logins that aren't `root@pam`.
- **Desktops in native tools.** Remote Desktop to Windows and Linux VMs, SPICE in `remote-viewer`, or the web console in your browser. PDC picks whichever will actually work.
- **One-click set-up inside guests** through the QEMU guest agent: turn on Remote Desktop (installs xrdp on apt, dnf with EPEL, or zypper distros, or enables it on Windows), set up a serial console, run commands, and send files by dragging them onto a VM.
- **Create and manage:** container and VM wizards (Linux and Windows presets, cloud images with cloud-init), clone from templates, snapshots, a hardware editor, options, tags and notes.
- **Backups:** back up now, browse, restore, protect and prune, plus scheduled backup jobs.
- **Hosts:** live CPU, memory, network and load graphs, updates, services, logs, network, disks, certificates and power.
- **Datacenter:** storage, ISO images and container templates (download from a URL, upload, or the template catalogue), pools, firewall, users and API tokens, notifications and more.
- **Docker, if you want it:** one click makes a Docker VM on your host, and PDC manages everything on it. See [Docker](#docker).
- **AI, if you want it:** ask Claude or another AI app for something, see exactly what it would do, and approve or reject it in PDC. See [AI](#ai).
- **Command palette** (Ctrl+K) to jump to any guest, container or action.
- **Installer and self-updating** (Velopack), and a crash screen instead of a silent exit.

| | |
|---|---|
| ![Guests](docs/screenshots/guests.png) | ![Guest page](docs/screenshots/guest.png) |
| ![Host page](docs/screenshots/host.png) | ![Command palette](docs/screenshots/palette.png) |
| ![Docker overview](docs/screenshots/docker.png) | ![Stack editor](docs/screenshots/docker-stack.png) |

## Docker

Optional: if you never set it up, the only difference is one entry in the sidebar.

- **One-click set-up:** PDC makes a Debian 13 VM, installs Docker in it, and adds it to your backup job. Or add a machine that already runs Docker.
- **Stacks:** a compose editor with a form and the YAML side by side, a `.env` editor, and **Paste docker run** to turn a command into a stack. They're plain files in `/opt/stacks`, so they work without PDC.
- **Containers, images, volumes and networks:** create, change, update and clean up, with live logs, figures and shells. Images with newer versions are marked.
- **Moving things:** export a stack with its images and data as one file and import it on another machine, or load and save image TAR files.
- **Private images:** sign in to Docker Hub, GitHub or another registry with an access token.
- **Room to grow:** PDC says when the VM is short of memory, CPU or disk, and one click makes it bigger.

PDC reaches Docker over SSH, so no Docker port is opened on your network. The key and any registry tokens are kept in Windows Credential Manager.

## AI

Off until you turn it on. PDC is an [MCP](https://modelcontextprotocol.io) server, so an AI app you already use can look at your server and ask for changes: "make me a Debian VM with nginx on it", or "why is my host's memory so high?"

![A request waiting for approval](docs/screenshots/mcp.png)

- **You approve every change in PDC**, with every setting, script and compose file shown first. You can let creating and changing things go ahead without asking. Deleting and running commands always ask.
- **Everything is in the feed:** what was asked for, what was looked at, and how it ended.
- **Ask PDC** is a chat inside PDC with the same approvals. It needs your own Claude API key, and you pay Anthropic for what you use. It uses Claude Haiku 5.5 unless you pick another model under **Model**:

  | Model | Per million tokens in | Per million tokens out |
  |---|---|---|
  | Claude Haiku 5.5 (default) | $0.10 ($0.50 once a chat passes 100,000 tokens) | $0.50 ($2.50 once a chat passes 100,000 tokens) |
  | Claude Sonnet 5.6 | $2 | $10 |
  | Claude Opus 5.6 | $4 | $20 |

  These are December 2026 prices in US dollars. See [current prices](https://claude.com/pricing#api).
  Chats are kept on your PC for 30 days, encrypted for your Windows account, so you can go back to one. You can delete them under **Chats**.
- **Watch it work:** what a command prints shows up as it runs. For Windows VMs it comes at the end.
- **What the AI looks at goes to the company that runs it.** PDC takes out the passwords and keys it recognises, but it can't know them all.

To connect an app, open **MCP** in the sidebar, turn it on and press **Connect an app…**.

## Install

Download `PVEDesktopClient-win-Setup.exe` from the [latest release](https://github.com/gaza1994/PDC/releases/latest) and run it. It installs for the current user only and keeps itself up to date.

The installer isn't code-signed yet, so Windows SmartScreen may warn you: choose **More info → Run anyway**.

### Requirements

- Windows 10 (19041) or later, or Windows 11, x64.
- A Proxmox VE host (built and tested against PVE 9).
- **Recommended:** Windows Terminal.
- **Optional:** `winget install RedHat.VirtViewer` for SPICE consoles, and the QEMU guest agent in your VMs for IP addresses, Run command, file transfer and one-click set-up.

### Signing in

Use the same user name and password as the PVE web UI (realm `pam` or `pve`), with a TOTP code if your account has one, or an API token. Host shells and `pct enter` need `root@pam`.

The host's self-signed certificate is trusted on first use and then pinned by its SHA-256 fingerprint. Passwords and tokens are kept in Windows Credential Manager, never in PDC's settings file.

## Build from source

Needs the .NET 10 SDK.

```powershell
dotnet test --project tests/Pdc.Core.Tests
dotnet build src/Pdc.App
.\src\Pdc.App\bin\Debug\net10.0-windows10.0.19041.0\win-x64\PDC.exe
```

### Releasing

Push a version tag and GitHub Actions does the rest: runs the tests, builds the installer, portable zip and update packages, and publishes them as a GitHub release.

```powershell
git tag v0.2.7
git push origin v0.2.7
```

Installed copies check this repo's releases each time they start. To build the same files locally instead (into `releases\`), run `.\build\release.ps1 -Version 0.2.7`.

### Try it without a PVE host

`tools/demo-server` is a fake PVE API with made-up data. It's what the screenshots were taken against.

```powershell
python tools/demo-server/demo_server.py
```

Then start PDC with a separate settings folder, so the demo never touches your real connections, and add a connection to `127.0.0.1` port `8006`. Any user name and password works.

```powershell
$env:PDC_DATA_DIR = "$env:TEMP\pdc-demo"; .\src\Pdc.App\bin\Debug\net10.0-windows10.0.19041.0\win-x64\PDC.exe
```

## Layout

- `src/Pdc.Core`: the PVE REST client, models, console launchers and settings storage. No UI code.
- `src/Pdc.App`: the WinUI 3 app (Windows App SDK, unpackaged and self-contained).
- `src/Pdc.Mcp`: `pdc-mcp.exe`, which AI apps start to reach the open PDC.
- `src/Pdc.Term`: `pdc-term.exe`, which bridges a PVE terminal session to Windows Terminal.
- `tests/Pdc.Core.Tests`: xUnit tests for the API client, launchers and helpers.
- `tools/demo-server`: the fake PVE API for screenshots and trying PDC out.
- `docs/ROADMAP.md`: how PDC covers the PVE API, phase by phase.
- `docs/DOCKER.md`: how the Docker side works, and why.
- `docs/MCP.md`: how AI gets in, and what it can and can't do.

Settings and logs live in `%LOCALAPPDATA%\PDC`, or in the folder named by `PDC_DATA_DIR`.

## License

[MIT](LICENSE): use it, change it and share it however you like.
