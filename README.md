# Equicord Manager

A simple, user-friendly Windows desktop app to download, build, apply, uninject, and manage [Equicord](https://github.com/Equicord/Equicord) and its user plugins — with zero manual terminal setup.

## Download

Download the standalone Windows executable from the latest GitHub Release:

**[Download EquicordManager.exe (Latest Release)](https://github.com/thecloudyy/equicord-manager/releases/latest/download/EquicordManager.exe)**

Or browse all releases on the [Releases page](https://github.com/thecloudyy/equicord-manager/releases).

## Features

- **One-Click Build & Apply**: Automatically closes Discord, downloads Equicord if not already present, builds it, patches Discord (`auto`, `stable`, `ptb`, or `canary`), and starts Discord back up.
- **Zero-Setup Prerequisites**: Automatically downloads portable Node.js LTS and installs `pnpm` locally (no admin prompt required) if they aren't installed on your PC.
- **User Plugin Manager**: Add plugins from a local folder, a `.zip` archive, or a GitHub repository URL, create a starter plugin, filter/search, open folders, or remove plugins in one click.
- **Uninject & Restart Discord**: Easily unpatch Equicord or restart Discord directly from the UI.
- **Automatic Update Check**: Checks GitHub on startup and lets you update Equicord cleanly while preserving your `src/userplugins`.

## Run or Build from Source

```bash
pip install -r requirements.txt
python equicord_manager.py
```

To build `dist/EquicordManager.exe` yourself, run:

```bat
build_exe.bat
```
