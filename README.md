# Borderless Forcer

A Windows utility that force-applies borderless fullscreen (or a letterboxed/pillarboxed "fake fullscreen") to any game window. Features a custom dark UI, on‑top overlays, click-through support, and a tray icon.

## Features

- **Borderless** — strip the OS caption frame from any window while keeping it in the taskbar / Alt+Tab.
- **Fake Fullscreen** — center a game at its native resolution on a chosen monitor, fill the leftover letterbox/pillarbox with a true-black backdrop, and keep the game pinned on top. The bars and overlay windows reappear automatically on Alt+Tab return (no reapply needed).
- **On-Top Overlays** — pin selected windows (e.g. a progress tracker) above the game during fake fullscreen, and make them click-through so you can still interact with the game.
- **Configurable hotkey** — dedicated `ctrl+F11` toggle for apply/exit fake fullscreen, plus a generic `ctrl+F10` re‑apply hotkey.
- **Tray icon** — minimize to tray, continue applying from the tray menu.

## Requirements

- Windows 10 / 11
- Python 3.10+
- Dependencies listed in `requirements.txt`

## Quick Start

```bash
pip install -r requirements.txt
python borderless_forcer.pyw
```

The app auto‑elevates to Administrator on first launch (required for most game windows).

## Building a standalone executable

```cmd
build.bat
```

Produces `dist\BorderlessForcer.exe`.

## Version

Current: `__version__` (embedded in `borderless_forcer.pyw`).  
Check for updates via the app's status bar on startup or run:

```bash
gh release list -R <owner>/borderless-forcer
```

## License

MIT
