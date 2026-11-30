# FakeFullscreen

Force any window into a borderless fake fullscreen at the aspect ratio you choose, with black
letterbox bars filling the rest of the monitor — so games without native ultrawide support can
still run at 21:9 while everything behind them stays hidden.

Rewritten in C# / WPF (.NET 8). The original Python version lives on the
[`old-version`](../../tree/old-version) branch.

## What it does

- **Lists every open window** with its icon and process name, filterable.
- **Applies a chosen aspect ratio** — 32:9, 21.5:9 (3440×1440), 21:9 (true 2560×1080), 16:9, 16:10, 3:2,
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
- **Stretch to fill** — instead of letterboxing, switch the monitor to a real display mode of the
  chosen ratio while applied, so the GPU stretches the game across the whole panel. The desktop
  mode comes back on restore.
- **Focus resolution** — per game, switch the monitor to a chosen display mode (e.g. `1920x1440`)
  whenever that game holds focus, and back to the desktop mode when it loses it. Works without
  Apply, since borderless games follow the desktop resolution on their own. **Hold** keeps the mode
  until the game closes instead of switching on every Alt+Tab; **Refresh** sends the game
  Alt+Enter twice after a switch so its UI re-fits the new size.
- **Per-game display colour** (AMD Radeon) — saturation, brightness, contrast, hue and
  temperature through the AMD driver, VibranceGUI-style: the game's colour is on the display while
  it is focused, the desktop colour everywhere else. Values past the driver's normal maximum are
  allowed and shown in red.
- **Alt+Enter windowing** — Alt+Enter in a managed game drops the borderless handling and leaves a
  normal, movable window (made by FakeFullscreen for games that ignore Alt+Enter while borderless)
  without dropping the game's resolution. Alt+Enter again goes back to fake fullscreen.
- **Per-game profiles** — ratio, alignment, backdrop, stretch, focus resolution, colour and the
  full overlay layout (position, click-through, opacity) are saved per executable and replayed
  automatically. Flip a profile to **Auto** and it applies itself the moment the game takes focus.
  Profiles export and import as JSON.
- **Profile editor** — select a profile to edit it in place: process name, ratio, position,
  backdrop, stretch, Auto, focus resolution (picked from the modes the display really offers, with
  **Rescan** after adding a custom resolution) and Hold / Refresh. Changes save immediately.
  **New** makes a profile without the game running, named after the window selected in the list;
  **Duplicate** copies one to another game.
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
   Or build the profile by hand: **Profiles → New**, type the process name (`cod` for `cod.exe`)
   or pick a running game, then set ratio, focus resolution and the rest; colour is set in
   **Color**.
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
- **Stretch** and **focus resolution** need GPU scaling set to *Full panel* in the driver, and the
  desktop mode should be your panel's native resolution.
- A borderless game that covers the monitor normally bypasses the desktop compositor
  ("independent flip"), which makes the driver letterbox stretched modes and skip colour changes.
  FakeFullscreen parks an invisible 2×2 px click-through window on the game's corner to keep it
  composited.
- **Display colour** needs a Radeon GPU (`atiadlxx.dll` from the AMD driver); the Color tab says
  so when it is missing.
- If the app ever starts while the display is still in a low boot mode, its window is pulled
  back on-screen when it is shown or the resolution changes.
- Settings and profiles live in `%LOCALAPPDATA%\FakeFullscreen\settings.json`.
- Under tiling window managers (GlazeWM and friends) add an ignore rule for the `FakeFullscreen`
  process so it does not manage the app or its backdrop. While hidden in the tray the window is
  tagged as a tool window so the manager does not resurrect it.
- Native libraries load from System32 only and `schtasks.exe` is called by full path, so files
  planted next to a portable copy cannot run inside the elevated process.

## License

MIT
