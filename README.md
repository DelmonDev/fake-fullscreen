# Borderless Forcer

Force any window into a borderless fake fullscreen at the aspect ratio you choose, with black
letterbox bars filling the rest of the monitor — so games without native ultrawide support can
still run at 21:9 while everything behind them stays hidden.

Rewritten in C# / WPF (.NET 8). The original Python version lives on the
[`old-version`](../../tree/old-version) branch.

## What it does

- **Lists every open window** with its icon and process name, filterable.
- **Applies a chosen aspect ratio** — 32:9, 21:9 (true 2560×1080), 3440×1440, 16:9, 16:10, 3:2,
  4:3, 5:4, 1:1, or a custom `W:H` — by stripping the window border, resizing to the largest
  rectangle of that ratio that fits, and centering it (or aligning it top / bottom).
- **Draws a black backdrop** across the rest of the monitor so the desktop never shows through the
  letterbox bars. The backdrop only renders while the game is focused, so alt-tabbing away hides it
  instantly and nothing ever steals focus.
- **Keeps overlays on top** — pin any other window (chat, loot tracker, notes) above the game, each
  with its own **click-through** (mouse input passes straight to the game underneath), **opacity**
  slider, and one-click **snap** into the top or bottom letterbox bar.
- **Floating CT pill** — a small draggable button that sits over the letterbox bars, nearly
  invisible until hovered, that toggles click-through for every overlay in one click.
- **Per-game profiles** — ratio, alignment, backdrop and the full overlay layout (position,
  click-through, opacity) are saved per executable and replayed automatically. Flip a profile to
  **Auto** and it applies itself the moment the game takes focus. Profiles export and import as JSON.
- **Global hotkey** (default `Ctrl+Alt+F`, rebindable) toggles fake fullscreen on whatever window is
  focused, so you never have to alt-tab out of the game. A **panic hotkey**
  (`Ctrl+Alt+Shift+R`) restores the game and every overlay at once.
- **Tray integration** — minimize to tray, restore or exit from the tray menu, optional launch at
  login and start-minimized.

## Download

Grab the self-contained executable from the
[latest release](../../releases/latest) — no .NET runtime required, just run it.

## Requirements

- Windows 10 or 11 (x64)
- .NET 8 SDK to build from source — the released binary is self-contained and needs nothing

## Build

```
dotnet build -c Release
```

The executable lands in `bin/Release/net8.0-windows/`.

For a portable single-file build that runs without .NET installed:

```
dotnet publish -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish
```

## Usage

1. Set the game to **windowed** mode in its own settings — exclusive fullscreen windows cannot be
   resized by any external tool.
2. Pick the window from the list, choose a ratio and position, then hit **Apply** (or double-click
   the row). A profile is saved automatically.
3. In future sessions just press `Ctrl+Alt+F` while the game is focused, or turn on **Auto** for
   that profile and it happens by itself.
4. **Restore** — the button, the tray menu, or the hotkey again — puts the window back exactly as it
   was.

The app requests administrator rights so it can manipulate elevated games. Autostart is registered
as a scheduled task (rather than a Run key) so it can start elevated without a UAC prompt.

### Notes

- **Keep applied** re-strips the border and re-applies the position once a second, but only when the
  game has undone it — some games re-add their title bar on alt-tab or resolution changes.
- Original window style, position and size are saved to disk before any change, so a crash never
  leaves a window mangled; the next launch restores it.
- Settings and profiles live in `%LOCALAPPDATA%\FakeFullscreen\settings.json`.
- Under tiling window managers (GlazeWM and friends) add an ignore rule for the `FakeFullscreen`
  process so it does not manage the app or its backdrop.

## License

MIT
