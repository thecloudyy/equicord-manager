# Equicord Manager

[**Download EquicordManager.exe**](https://github.com/thecloudyy/equicord-manager/releases/latest/download/EquicordManager.exe) · [Release notes and SHA-256](https://github.com/thecloudyy/equicord-manager/releases/latest)

A Windows app for building [Equicord](https://github.com/Equicord/Equicord), applying or removing it from Discord, and managing user plugins.

## Quick start

1. On Windows 10 or 11 with **.NET Framework 4.8 or newer**, open `EquicordManager.exe` as a regular user.
2. Choose your Discord channel. **auto** looks for Stable, PTB, then Canary. You can also select a channel explicitly.
3. Check the Equicord folder and select **Build & Apply to Discord**. The manager downloads missing source and tools, installs dependencies, and builds Equicord. It then closes the selected Discord client, runs the official [Equilotl installer](https://github.com/Equicord/Equilotl), and starts Discord again.

To upgrade, close the manager and replace the EXE. Your saved folder and channel are read from `%APPDATA%\EquicordManager\config.json`. The manager also checks existing Equicord folders under ProgramData, LocalAppData and Desktop. New setups default to `%LOCALAPPDATA%\Equicord`.

**Fix in v2.0.1** — If a previous build failed at `git remote get-url origin`, retry with the new manager. You can reuse the downloaded files and plugins. The manager supplies the repository and revision for ZIP downloads. Use **Update from GitHub** in the manager for these installations, since Equicord's built-in Git updater needs a Git checkout. Existing Git checkouts and worktrees retain their own update behavior.

## What changed in v2

| | v1.0.0 | v2.1.4 |
| --- | ---: | ---: |
| Manager download | 33,020,976 bytes | 87,040 bytes (85.0 KiB) |
| Runtime | Bundled Python and Tk | Shared .NET Framework |
| Source updates | Copy plugins out and back | Update in place with rollback |
| Dependency installs | Reinstall on source updates | Reuse dependencies when the lockfile matches |

The **manager download is 99.74% smaller**. Equicord, its dependencies, Node.js, pnpm and Equilotl are separate downloads. Builds still need disk space and memory for those tools. The manager streams downloads to disk, limits retained log text and checks for updates once at startup. It has no background service.

## Manage Equicord

| Action | What it does |
| --- | --- |
| Download Equicord / Update from GitHub | Gets the latest source from Equicord’s main branch and prepares dependencies. Preserves `src\userplugins`. Back up other local source edits before updating. |
| Build only | Builds the selected source without closing Discord or applying changes. |
| Build & Apply to Discord | Builds local source, downloading it first if missing, then applies it to the selected channel. Use Update from GitHub first to refresh existing source. |
| Uninject | Asks for confirmation, removes the modification and restarts Discord. Your source and user plugins stay in place. |
| Restart Discord | Restarts the chosen channel without rebuilding. |
| Cancel | Stops the current download or build process. Finish any file replacement already in progress before retrying. |

**Tools.** The manager looks for Node.js 22+ and pnpm. Missing tools go under `%LOCALAPPDATA%\EquicordManager\nodejs` without changing your system PATH. It checks the portable Node.js archive against the upstream SHA-256 list and Equilotl against the GitHub release digest. A newer Equilotl is picked up automatically, and the verified copy is reused when GitHub cannot be reached.

## User plugins

### Import a collection

1. Click **Bulk add** in the User plugins panel. Paste a parent folder path and click **Scan**, or choose **Browse**.
2. Review the immediate subfolders containing `index.ts` or `index.tsx` along with any shared helper folders (such as `_kit`) they import. New items are checked automatically, and selecting a plugin also selects any shared helper folders it imports. **New only** restores the new-item selection. **Select all** also checks already installed folders.
3. Click **Import selected**. Reinstalling existing folders requires one confirmation. Each existing folder is replaced only once its new copy is ready, so a cancelled or blocked import leaves the installed plugin in place. Skipped items are reported in the log.
4. When ready, use **Build & Apply to Discord** to load the changes. Importing alone leaves Discord running.

### Import a single plugin

Choose **Add plugin** to import a folder, ZIP or GitHub URL. A URL can specify a branch, for example `https://github.com/owner/repository/tree/branch`. Use **New plugin** for a starter `index.ts`. Filter the list, open a selected folder or remove a plugin after confirmation.

Only add plugins you trust. They run inside Discord after you build and apply. The list checks for an `index.ts` or `index.tsx` entry point and marks `_`-prefixed helper folders as shared libraries. Rebuild after changing your plugins.

## Build and test

From the repository root in PowerShell 7 on Windows with .NET Framework 4.8 installed, run

```powershell
.\build.ps1 -Test
```

The script uses the .NET Framework compiler and creates `dist\EquicordManager.exe`. You can also use `build_exe.bat`. No Python, package restore, Node.js or pnpm is needed to compile the manager itself.

Tests run in temporary directories. They cover the v1 settings format, plugin management, archive paths, update rollback, dependency preservation, channel selection, cancellation and the Windows interface. They leave Discord alone. GitHub Actions runs the checks and enforces a 100 KiB EXE size limit.
