# PDC: PVE Desktop Client

A Windows desktop control panel for PVE hosts. It creates and manages VMs and LXC containers, and opens shells and desktops in native Windows tools rather than drawing its own consoles.

Not affiliated with Proxmox Server Solutions GmbH.

## What it does

- **Inventory:** VMs, containers and templates across the cluster, with search, filters, live CPU, memory and disk figures, and power controls.
- **Consoles (native):**
  - Host shell: a Windows Terminal tab running `ssh user@node`.
  - **pct enter** (Ctrl+E): `ssh -t user@node [sudo] pct enter <ctid>`, giving a root shell inside the container.
  - `pct console` and VM serial console (`qm terminal`).
  - SSH or Remote Desktop to a guest's own IP, which comes from the QEMU guest agent or the LXC interfaces.
  - SPICE in `remote-viewer`, with the PVE web console in your browser as a fallback.
- **Create:** container and VM wizards (with Linux and Windows presets) and clone from a template.
- **Manage:** snapshots, editing CPU and memory, growing disks, and delete (with typed confirmation). The Activity page tracks tasks and shows their logs.
- **Security:**
  - Secrets live in Windows Credential Manager.
  - Self-signed PVE certificates are trusted on first use and pinned by SHA-256 fingerprint.
  - TOTP and API tokens are supported.

## Requirements

- Windows 10 19041+ or Windows 11, and the .NET 10 SDK to build.
- OpenSSH client (built into Windows). Windows Terminal is recommended.
- Optional: `winget install RedHat.VirtViewer` for SPICE.
- For one-click shells, your SSH public key should be in `~/.ssh/authorized_keys` on each node. Each node card on the Hosts page has a **Test SSH** button.

## Build and run

```powershell
dotnet test --project tests/Pdc.Core.Tests
dotnet build src/Pdc.App
.\src\Pdc.App\bin\Debug\net10.0-windows10.0.19041.0\win-x64\PDC.exe
```

## Layout

- `src/Pdc.Core`: the PVE REST client, models, native console launchers and storage. It has no UI code.
- `src/Pdc.App`: the WinUI 3 app (Windows App SDK 2.7, unpackaged and self-contained).
- `tests/Pdc.Core.Tests`: xUnit v3 tests for the API client, launchers and create specs.

## Known quirk

The Windows App SDK 2.7 XAML compiler crashes with an unhelpful internal error (WMC9999) when the Inventory list uses an `x:Bind` DataTemplate. Those rows are built in code instead (`InventoryPage.BuildRow`).
