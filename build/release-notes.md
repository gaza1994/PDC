### Which file do I want?

| File | What it is |
|---|---|
| **`PVEDesktopClient-win-Setup.exe`** | **The installer: most people want this.** Installs for your user only (no admin needed), adds Start menu and desktop shortcuts, and keeps PDC up to date. |
| `PVEDesktopClient-win-Portable.zip` | Portable copy. Unzip anywhere and run `PDC.exe`. Doesn't install anything. |
| `*.nupkg`, `releases.win.json`, `RELEASES`, `assets.win.json` | Used by PDC's built-in updater. You don't need to download these. |

The installer isn't code-signed yet, so Windows SmartScreen will warn: choose **More info → Run anyway**. Installed copies update themselves: a **Restart to update** button appears in the top bar when a new version is ready.

