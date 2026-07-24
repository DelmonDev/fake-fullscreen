"""
Borderless Forcer  —  v2.0
A premium Windows utility to force any window into borderless/fake-fullscreen mode.
Author: Delmon  |  Dark UI · No telemetry · Settings persist to JSON
"""
__version__ = "1.1.0"
GH_REPO = "DelmonDev/borderless-forcer"

# ──────────────────────────────────────────────────────────────────────────────
#  Standard library
# ──────────────────────────────────────────────────────────────────────────────
import sys
import os
import json
import threading
import urllib.request, urllib.error
import time
import ctypes
import ctypes.wintypes
import threading
import subprocess
import math
from pathlib import Path
from typing import Optional

# ──────────────────────────────────────────────────────────────────────────────
#  GUI
# ──────────────────────────────────────────────────────────────────────────────
import tkinter as tk
from tkinter import ttk, messagebox

# ──────────────────────────────────────────────────────────────────────────────
#  Win32  (pywin32)
# ──────────────────────────────────────────────────────────────────────────────
try:
    import win32gui
    import win32con
    import win32api
    import win32process
    WIN32 = True
except ImportError:
    WIN32 = False

# ──────────────────────────────────────────────────────────────────────────────
#  System tray  (pystray + Pillow)
# ──────────────────────────────────────────────────────────────────────────────
try:
    import pystray
    from PIL import Image, ImageDraw
    TRAY = True
except ImportError:
    TRAY = False

# ──────────────────────────────────────────────────────────────────────────────
#  Global hotkey  (keyboard)
# ──────────────────────────────────────────────────────────────────────────────
try:
    import keyboard as kb
    KEYBOARD = True
except ImportError:
    KEYBOARD = False

# ══════════════════════════════════════════════════════════════════════════════
#  DESIGN TOKENS
# ══════════════════════════════════════════════════════════════════════════════

C = {
    # Backgrounds
    "bg":        "#0D0D0D",
    "surface":   "#161616",
    "surface2":  "#1E1E1E",
    "surface3":  "#252525",
    "border":    "#2A2A2A",
    "border2":   "#333333",

    # Accent  — electric violet
    "accent":    "#7C6EFF",
    "accent_hi": "#9B8FFF",
    "accent_lo": "#4A3FCC",
    "accent_dim":"#232134",

    # Text
    "text":      "#E8E8E8",
    "muted":     "#6B6B6B",
    "muted2":    "#4A4A4A",
    "mono":      "#C3BAF7",

    # Semantic
    "success":   "#3ECF8E",
    "warning":   "#F5A623",
    "danger":    "#FF5F57",
    "info":      "#3B9EFF",

    # Traffic lights
    "tl_red":    "#FF5F57",
    "tl_yellow": "#FEBC2E",
    "tl_green":  "#28C840",
}

FONT_UI    = ("Segoe UI Variable",  9)
FONT_SMALL = ("Segoe UI Variable",  8)
FONT_MONO  = ("Cascadia Code",      9)
FONT_TITLE = ("Segoe UI Variable", 10, "bold")
FONT_H2    = ("Segoe UI Variable", 11, "bold")
FONT_H1    = ("Segoe UI Variable", 14, "bold")

SETTINGS_FILE = Path(__file__).with_name("borderless_forcer_settings.json")

DEFAULT_SETTINGS = {
    "profiles":      {},          # {title_substring: {w,h,x,y,mode,remove_border}}
    "last_profile":  None,
    "hotkey":        "ctrl+F10",
    "fake_fs_hotkey": "ctrl+F11",  # dedicated apply/exit fake fullscreen toggle
    "border":        False,
    "aspect_lock":   True,
    "monitor_index": 0,
    "keep_on_top":   False,
    "hide_taskbar":  False,
    "fake_fs_overlays": [],   # HWNDs kept ON TOP of the fake-fullscreen game
    "window_x":      100,
    "window_y":      100,
    "window_w":      960,
    "window_h":      640,
}

# ══════════════════════════════════════════════════════════════════════════════
#  WIN32 LAYER
# ══════════════════════════════════════════════════════════════════════════════

user32   = ctypes.windll.user32   if WIN32 else None
dwmapi   = ctypes.windll.dwmapi   if WIN32 else None
shell32  = ctypes.windll.shell32  if WIN32 else None
appbar   = ctypes.windll.shell32  if WIN32 else None

HWND_TOP       = 0
HWND_NOTOPMOST = -2
HWND_TOPMOST   = -1
HWND_BOTTOM    = 1

SWP_FLAGS      = 0x0040 | 0x0010 | 0x0020  # FRAMECHANGED | NOACTIVATE | NOOWNERZORDER

GWL_STYLE      = -16
GWL_EXSTYLE    = -20

WS_CAPTION     = 0x00C00000
WS_THICKFRAME  = 0x00040000
WS_MINIMIZEBOX = 0x00020000
WS_MAXIMIZEBOX = 0x00010000
WS_SYSMENU     = 0x00080000
WS_BORDER      = 0x00800000

WS_EX_APPWINDOW   = 0x00040000
WS_EX_TOOLWINDOW  = 0x00000080
WS_EX_LAYERED     = 0x00080000
WS_EX_TRANSPARENT = 0x00000020   # mouse hits pass through to whatever is below

SW_RESTORE  = 9
SW_MINIMIZE = 6

DWMWA_WINDOW_CORNER_PREFERENCE = 33
DWMWCP_ROUND = 2

ABM_SETSTATE   = 0x0000000A
ABS_AUTOHIDE   = 0x0000001
ABS_ALWAYSONTOP = 0x0000002


def _is_admin() -> bool:
    try:
        return ctypes.windll.shell32.IsUserAnAdmin()
    except Exception:
        return False


def _relaunch_as_admin():
    """Relaunch the current script elevated via UAC. Quotes every argument so
    paths with spaces work, sets proper ShellExecuteW argtypes, and exits the
    current (non-elevated) process only if the elevation actually launched."""
    if _is_admin():
        return
    try:
        params = " ".join(f'"{a}"' for a in sys.argv)
        s = ctypes.windll.shell32
        s.ShellExecuteW.argtypes = [
            ctypes.c_void_p, ctypes.c_wchar_p, ctypes.c_wchar_p,
            ctypes.c_wchar_p, ctypes.c_wchar_p, ctypes.c_int,
        ]
        s.ShellExecuteW.restype = ctypes.c_int
        rc = s.ShellExecuteW(None, "runas", sys.executable, params, None, 1)
        if rc <= 32:
            # Elevation failed / was cancelled — keep the current instance alive
            # so the UI still works (just without admin rights).
            return
    except Exception:
        return
    sys.exit(0)


_RELEASES_CACHE = None  # avoid hitting GH API on every settings save

def get_latest_version() -> tuple[str, bool]:
    """Query the GitHub releases API for the repo in GH_REPO.
    Returns (latest_tag, is_newer) or (__version__, False) on failure."""
    global _RELEASES_CACHE
    if _RELEASES_CACHE is not None:
        return _RELEASES_CACHE
    try:
        url = f"https://api.github.com/repos/{GH_REPO}/releases/latest"
        req = urllib.request.Request(url, headers={"User-Agent": "BorderlessForcer/1.0",
                                                    "Accept": "application/vnd.github+json"})
        with urllib.request.urlopen(req, timeout=5) as r:
            data = json.loads(r.read().decode())
        tag = data.get("tag_name", "").lstrip("v") or __version__
        is_newer = tag > __version__
        _RELEASES_CACHE = (tag, is_newer)
        return _RELEASES_CACHE
    except Exception:
        return __version__, False


def clear_version_cache():
    global _RELEASES_CACHE
    _RELEASES_CACHE = None


def _round_corners(hwnd):
    if dwmapi:
        try:
            pref = ctypes.c_int(DWMWCP_ROUND)
            dwmapi.DwmSetWindowAttribute(
                hwnd, DWMWA_WINDOW_CORNER_PREFERENCE,
                ctypes.byref(pref), ctypes.sizeof(pref)
            )
        except Exception:
            pass


# WINDOWCOMPOSITIONATTRIB rendering policy: hide the OS title bar visually while
# keeping WS_CAPTION present. This is the key to avoiding the white-flash-until-
# moved bug: with a real (non-overridden) caption, DWM paints the client area
# correctly on first show; we just tell DWM not to render the caption bar.
WCA_NCRENDERING_POLICY = 19
WVNRP_DISABLED = 2  # do NOT render the non-client (title) area

class _WINDOWCOMPOSITIONATTRIBDATA(ctypes.Structure):
    _fields_ = [
        ("Attrib", ctypes.c_int),
        ("pvData", ctypes.c_void_p),
        ("cbData", ctypes.c_size_t),
    ]

def _hide_caption(hwnd):
    """Hide the OS title bar visually but keep it in the style (so DWM still
    paints the client area and Alt+Tab/taskbar keep working)."""
    if not dwmapi:
        return
    try:
        policy = ctypes.c_int(WVNRP_DISABLED)
        data = _WINDOWCOMPOSITIONATTRIBDATA(
            WCA_NCRENDERING_POLICY,
            ctypes.byref(policy),
            ctypes.sizeof(policy),
        )
        dwmapi.SetWindowCompositionAttribute(hwnd, ctypes.byref(data))
    except Exception:
        pass


def _enable_shadow(hwnd):
    """Add a drop shadow via the window class style (CS_DROPSHADOW). This is the
    correct, clean way to add a shadow to a custom-chrome window — unlike
    DwmExtendFrameIntoClientArea which creates a glassy border glow."""
    if not user32:
        return
    try:
        GCL_STYLE = -26
        CS_DROPSHADOW = 0x00020000
        gcs = user32.GetClassLongW(hwnd, GCL_STYLE)
        user32.SetClassLongW(hwnd, GCL_STYLE, gcs | CS_DROPSHADOW)
    except Exception:
        pass


def enum_windows() -> list[dict]:
    """Return list of visible, titled windows."""
    results = []
    if not WIN32:
        # Demo data when running without pywin32
        for i, t in enumerate(["Steam", "CS2", "Discord", "Notepad", "Chrome"]):
            results.append({"hwnd": i + 1, "title": t, "pid": 1000 + i})
        return results

    def _cb(hwnd, _):
        if not win32gui.IsWindowVisible(hwnd):
            return True
        title = win32gui.GetWindowText(hwnd)
        if not title or title in ("Windows Input Experience", "Program Manager"):
            return True
        try:
            _, pid = win32process.GetWindowThreadProcessId(hwnd)
        except Exception:
            pid = 0
        results.append({"hwnd": hwnd, "title": title, "pid": pid})
        return True

    win32gui.EnumWindows(_cb, None)
    return sorted(results, key=lambda x: x["title"].lower())


def get_window_rect(hwnd) -> tuple[int, int, int, int]:
    if WIN32:
        try:
            r = win32gui.GetWindowRect(hwnd)
            return r  # (left, top, right, bottom)
        except Exception:
            pass
    return (0, 0, 1920, 1080)


def get_monitors() -> list[dict]:
    """Return list of monitor info dicts."""
    monitors = []
    if WIN32:
        try:
            MONITORINFO = ctypes.wintypes.RECT * 2

            def _cb(hmon, hdc, lprect, lparam):
                mi = ctypes.create_string_buffer(40)
                ctypes.cast(mi, ctypes.POINTER(ctypes.c_uint32))[0] = 40
                ctypes.windll.user32.GetMonitorInfoW(hmon, mi)
                # Parse MONITORINFO struct manually
                vals = ctypes.cast(mi, ctypes.POINTER(ctypes.c_int32))
                # cbSize=0, rcMonitor=(1-4), rcWork=(5-8), dwFlags=9
                x, y, r, b = vals[1], vals[2], vals[3], vals[4]
                wx, wy, wr, wb = vals[5], vals[6], vals[7], vals[8]
                flags = vals[9]
                monitors.append({
                    "x": x, "y": y,
                    "w": r - x, "h": b - y,
                    "wx": wx, "wy": wy,
                    "ww": wr - wx, "wh": wb - wy,
                    "primary": bool(flags & 1),
                })
                return True

            MonitorEnumProc = ctypes.WINFUNCTYPE(
                ctypes.c_bool, ctypes.wintypes.HMONITOR,
                ctypes.wintypes.HDC, ctypes.POINTER(ctypes.wintypes.RECT),
                ctypes.wintypes.LPARAM
            )
            ctypes.windll.user32.EnumDisplayMonitors(
                None, None, MonitorEnumProc(_cb), 0
            )
        except Exception:
            pass

    if not monitors:
        monitors.append({
            "x": 0, "y": 0, "w": 1920, "h": 1080,
            "wx": 0, "wy": 0, "ww": 1920, "wh": 1080,
            "primary": True,
        })
    return monitors


def apply_borderless(hwnd: int, w: int, h: int, x: int, y: int,
                     keep_border: bool = False) -> bool:
    """Strip window chrome and reposition. Returns True on success."""
    if not WIN32:
        return True
    try:
        # Restore if maximized
        ctypes.windll.user32.ShowWindow(hwnd, SW_RESTORE)
        time.sleep(0.05)

        style = win32gui.GetWindowLong(hwnd, GWL_STYLE)
        remove = WS_CAPTION | WS_THICKFRAME | WS_MINIMIZEBOX | WS_MAXIMIZEBOX | WS_SYSMENU
        if not keep_border:
            remove |= WS_BORDER
        style &= ~remove
        win32gui.SetWindowLong(hwnd, GWL_STYLE, style)

        ex = win32gui.GetWindowLong(hwnd, GWL_EXSTYLE)
        ex |= WS_EX_APPWINDOW
        ex &= ~WS_EX_TOOLWINDOW
        win32gui.SetWindowLong(hwnd, GWL_EXSTYLE, ex)

        # First pass — style change
        win32gui.SetWindowPos(
            hwnd, HWND_TOP, x, y, w, h,
            0x0040 | 0x0020  # SWP_FRAMECHANGED | SWP_NOOWNERZORDER
        )
        time.sleep(0.04)
        # Second pass — defeat DWM clamping
        win32gui.SetWindowPos(
            hwnd, HWND_TOP, x, y, w, h,
            0x0040 | 0x0010 | 0x0020  # + SWP_NOACTIVATE
        )
        return True
    except Exception as e:
        if "Access is denied" in str(e) or "5" in str(e):
            return False  # needs elevation
        raise


def set_topmost(hwnd: int, topmost: bool):
    if not WIN32:
        return
    flag = HWND_TOPMOST if topmost else HWND_NOTOPMOST
    # SWP_NOACTIVATE (0x0010) is required so re-pinning the game on top does NOT
    # steal keyboard focus. Without it, every tick that re-pins the game calls
    # SetWindowPos with HWND_TOPMOST and Windows re-activates the game, yanking
    # focus away from whatever you Alt+Tabbed to.
    win32gui.SetWindowPos(hwnd, flag, 0, 0, 0, 0, 0x0003 | 0x0010)  # NOMOVE|NOSIZE|NOACTIVATE


def is_window_valid(hwnd: int) -> bool:
    if not WIN32:
        return True
    try:
        return bool(win32gui.IsWindow(hwnd) and win32gui.IsWindowVisible(hwnd))
    except Exception:
        return False


def set_taskbar_autohide(hide: bool):
    """Toggle taskbar auto-hide via AppBar."""
    if not WIN32:
        return
    try:
        APPBARDATA = ctypes.create_string_buffer(36)
        # cbSize
        ctypes.cast(APPBARDATA, ctypes.POINTER(ctypes.c_uint32))[0] = 36
        state = ABS_AUTOHIDE if hide else 0
        ctypes.cast(APPBARDATA, ctypes.POINTER(ctypes.c_uint32))[9] = state
        shell32.SHAppBarMessage(ABM_SETSTATE, APPBARDATA)
    except Exception:
        pass


def get_foreground_hwnd() -> int:
    if WIN32:
        return win32gui.GetForegroundWindow()
    return 0


def _exe_for_pid(pid: int):
    """Best-effort resolve the executable path for a PID."""
    if not WIN32 or not pid:
        return None
    try:
        import win32con
        hproc = win32api.OpenProcess(
            win32con.PROCESS_QUERY_INFORMATION | win32con.PROCESS_VM_READ,
            False, pid,
        )
        exe = win32process.GetModuleFileNameEx(hproc, 0)
        win32api.CloseHandle(hproc)
        return exe
    except Exception:
        return None


def get_window_icon(hwnd: int, pid: int, size: int = 16):
    """Return a tkinter.PhotoImage for the window's application icon, or None."""
    if not WIN32:
        return None
    exe = _exe_for_pid(pid)
    if not exe:
        return None
    hbmp = None
    memdc = None
    screen_hdc = None
    large = small = ()
    try:
        import win32ui
        import win32con
        from PIL import Image, ImageTk

        large, small = win32gui.ExtractIconEx(exe, 0)
        hicon = (small[0] if small else (large[0] if large else None))
        if not hicon:
            return None
        screen_hdc = win32gui.GetDC(0)
        hdc = win32ui.CreateDCFromHandle(screen_hdc)
        hbmp = win32ui.CreateBitmap()
        hbmp.CreateCompatibleBitmap(hdc, size, size)
        memdc = hdc.CreateCompatibleDC()
        memdc.SelectObject(hbmp)
        win32gui.DrawIconEx(memdc.GetHandleOutput(), 0, 0, hicon,
                            size, size, 0, 0, win32con.DI_NORMAL)
        bmpinfo = hbmp.GetInfo()
        bmpstr = hbmp.GetBitmapBits(True)
        img = Image.frombuffer(
            "RGBA",
            (bmpinfo["bmWidth"], bmpinfo["bmHeight"]),
            bmpstr, "raw", "BGRA", 0, 1,
        )
        return ImageTk.PhotoImage(img)
    except Exception:
        return None
    finally:
        try:
            if hbmp is not None:
                win32gui.DeleteObject(hbmp.GetHandle())
        except Exception:
            pass
        try:
            if memdc is not None:
                memdc.DeleteDC()
        except Exception:
            pass
        try:
            if screen_hdc:
                win32gui.ReleaseDC(0, screen_hdc)
        except Exception:
            pass
        try:
            for h in list(large) + list(small):
                win32gui.DestroyIcon(h)
        except Exception:
            pass


# ══════════════════════════════════════════════════════════════════════════════
#  SETTINGS
# ══════════════════════════════════════════════════════════════════════════════

class Settings:
    def __init__(self):
        self._data = dict(DEFAULT_SETTINGS)
        self.load()

    def load(self):
        if SETTINGS_FILE.exists():
            try:
                with open(SETTINGS_FILE, "r", encoding="utf-8") as f:
                    saved = json.load(f)
                self._data.update(saved)
            except Exception:
                pass

    def save(self):
        try:
            with open(SETTINGS_FILE, "w", encoding="utf-8") as f:
                json.dump(self._data, f, indent=2, ensure_ascii=False)
        except Exception:
            pass

    def __getattr__(self, key):
        if key.startswith("_"):
            raise AttributeError(key)
        return self._data.get(key)

    def __setattr__(self, key, value):
        if key.startswith("_"):
            super().__setattr__(key, value)
        else:
            self._data[key] = value
            self.save()

    def get(self, key, default=None):
        return self._data.get(key, default)

    def set(self, key, value):
        self._data[key] = value
        self.save()


# ══════════════════════════════════════════════════════════════════════════════
#  FAKE FULLSCREEN BACKDROP
# ══════════════════════════════════════════════════════════════════════════════

class BlackBackdrop:
    """Full-screen black window that fills the letterbox/pillarbox bars behind
    the game. It is NOT topmost — it is parked DIRECTLY BENEATH the game window
    in the z-order, so it sits above the desktop (bars are truly black) but below
    the game (the game always covers its own bars). Because it is a normal window
    below the game, when you Alt+Tab away the bars stop covering anything and the
    other app shows normally; when you return to the game it is re-pinned beneath
    it, so the bars come back automatically. Clicking it exits fake fullscreen."""
    def __init__(self):
        self._win: Optional[tk.Toplevel] = None
        self._hwnd = 0
        self._active = False
        self._on_exit = None

    def show(self, monitor: dict, on_exit=None):
        if self._win:
            self.hide()
        self._on_exit = on_exit
        self._win = tk.Toplevel()
        self._win.configure(bg="#000000")
        self._win.overrideredirect(True)
        self._win.geometry(f"{monitor['w']}x{monitor['h']}+{monitor['x']}+{monitor['y']}")
        self._win.attributes("-topmost", False)
        self._win.update()
        if WIN32:
            hwnd = ctypes.windll.user32.GetParent(self._win.winfo_id()) or self._win.winfo_id()
            self._hwnd = hwnd
            ex = ctypes.windll.user32.GetWindowLongW(hwnd, GWL_EXSTYLE)
            ex |= WS_EX_TOOLWINDOW
            ctypes.windll.user32.SetWindowLongW(hwnd, GWL_EXSTYLE, ex)
            # Start at the bottom of the z-order; the caller re-parks us directly
            # beneath the game window once it is known/positioned.
            ctypes.windll.user32.SetWindowPos(
                hwnd, HWND_BOTTOM, 0, 0, 0, 0,
                0x0001 | 0x0002   # SWP_NOSIZE | SWP_NOMOVE
            )
        # NOTE: the black bars are NO LONGER click-to-exit. With reliable Alt+Tab
        # handling there's no trap, so accidental clicks shouldn't kill the
        # session. Exit via the toolbar "✕ Exit Fake Fullscreen" button or the
        # hotkey (toggle).
        self._active = True

    def place_below(self, target_hwnd: int):
        """Reposition in the z-order.
        target_hwnd != 0  -> park at the TOP of the normal band (just under any
                            topmost windows, above all other normal windows). Used
                            while the game is focused so the bars frame it.
        target_hwnd == 0  -> park at the BOTTOM of the z-order (above the desktop,
                            below every other window). Used when the game loses
                            focus (Alt+Tab) so the bars sit behind the other app
                            instead of covering it.
        NOTE: we deliberately do NOT insert relative to the game's hwnd directly —
        inserting beneath a TOPMOST window drags this backdrop into the topmost
        band, which would make the bars cling on top of everything. HWND_TOP keeps
        it in the normal band just beneath the topmost game."""
        if not (WIN32 and self._hwnd):
            return
        try:
            insert_after = HWND_TOP if target_hwnd else HWND_BOTTOM
            ctypes.windll.user32.SetWindowPos(
                self._hwnd, insert_after, 0, 0, 0, 0,
                0x0001 | 0x0002 | 0x0010   # NOSIZE | NOMOVE | NOACTIVATE
            )
        except Exception:
            pass

    def hide(self):
        self._active = False
        self._on_exit = None
        self._hwnd = 0
        if self._win:
            try:
                self._win.destroy()
            except Exception:
                pass
            self._win = None

    @property
    def active(self):
        return self._active


# ══════════════════════════════════════════════════════════════════════════════
#  ASPECT RATIO PREVIEW WIDGET
# ══════════════════════════════════════════════════════════════════════════════

class AspectPreview(tk.Canvas):
    """ASCII-style live preview of the game window within monitor bounds."""

    def __init__(self, parent, **kw):
        kw.setdefault("bg", C["surface"])
        kw.setdefault("highlightthickness", 0)
        kw.setdefault("width", 220)
        kw.setdefault("height", 100)
        super().__init__(parent, **kw)
        self._game_w = 2560
        self._game_h = 1080
        self._mon_w  = 1920
        self._mon_h  = 1080
        self.bind("<Configure>", lambda e: self._draw())

    def update_values(self, game_w, game_h, mon_w, mon_h):
        self._game_w = max(1, game_w)
        self._game_h = max(1, game_h)
        self._mon_w  = max(1, mon_w)
        self._mon_h  = max(1, mon_h)
        self._draw()

    def _draw(self):
        self.delete("all")
        cw = self.winfo_width()  or 220
        ch = self.winfo_height() or 100
        pad = 8

        # Monitor rect (full canvas minus padding)
        mw = cw - pad * 2
        mh = ch - pad * 2
        mx, my = pad, pad

        # Game rect — fit inside monitor while keeping aspect
        ga = self._game_w / self._game_h
        ma = self._mon_w  / self._mon_h
        if ga > ma:
            gw = mw
            gh = int(mw / ga)
        else:
            gh = mh
            gw = int(mh * ga)
        gx = mx + (mw - gw) // 2
        gy = my + (mh - gh) // 2

        # Draw monitor outline
        self.create_rectangle(mx, my, mx + mw, my + mh,
                              outline=C["border2"], fill=C["bg"], width=1)

        # Black bars (filled areas)
        if gx > mx:  # pillarboxes
            self.create_rectangle(mx, my, gx, my + mh, fill="#000000", outline="")
            self.create_rectangle(gx + gw, my, mx + mw, my + mh, fill="#000000", outline="")
        if gy > my:  # letterboxes
            self.create_rectangle(mx, my, mx + mw, gy, fill="#000000", outline="")
            self.create_rectangle(mx, gy + gh, mx + mw, my + mh, fill="#000000", outline="")

        # Game window
        self.create_rectangle(gx, gy, gx + gw, gy + gh,
                              fill=C["accent_dim"], outline=C["accent"], width=1)

        # Labels
        ratio = self._compute_ratio(self._game_w, self._game_h)
        self.create_text(gx + gw // 2, gy + gh // 2,
                         text=ratio, fill=C["accent"], font=FONT_SMALL, anchor="center")

        mon_ratio = self._compute_ratio(self._mon_w, self._mon_h)
        self.create_text(mx + 3, my + 3, text=f"Monitor {mon_ratio}",
                         fill=C["muted"], font=FONT_SMALL, anchor="nw")

    @staticmethod
    def _compute_ratio(w, h):
        g = math.gcd(w, h)
        rw, rh = w // g, h // g
        # Simplify common fractions
        for denom in [16, 21, 32, 4, 5, 3]:
            if abs(rw / rh - denom / 9) < 0.05:
                return f"{denom}:9"
            if abs(rw / rh - 16 / 10) < 0.05:
                return "16:10"
        return f"{rw}:{rh}" if max(rw, rh) < 50 else f"{w}×{h}"


# ══════════════════════════════════════════════════════════════════════════════
#  CUSTOM WIDGETS
# ══════════════════════════════════════════════════════════════════════════════

class DarkEntry(tk.Entry):
    def __init__(self, parent, **kw):
        kw.setdefault("bg", C["surface3"])
        kw.setdefault("fg", C["text"])
        kw.setdefault("insertbackground", C["accent"])
        kw.setdefault("relief", "flat")
        kw.setdefault("font", FONT_UI)
        kw.setdefault("bd", 0)
        super().__init__(parent, **kw)
        self.bind("<FocusIn>",  lambda e: self.config(bg=C["surface2"]))
        self.bind("<FocusOut>", lambda e: self.config(bg=C["surface3"]))


class DarkButton(tk.Label):
    """Flat button with hover + press states."""
    def __init__(self, parent, text="", command=None, style="normal", **kw):
        styles = {
            "normal":  {"bg": C["surface3"],  "fg": C["text"],    "hover": C["border2"]},
            "accent":  {"bg": C["accent"],     "fg": "#FFFFFF",    "hover": C["accent_hi"]},
            "danger":  {"bg": "#442523", "fg": C["danger"],  "hover": "#632E2B"},
            "success": {"bg": "#1B2E26", "fg": C["success"], "hover": "#214836"},
            "ghost":   {"bg": C["surface"],    "fg": C["muted"],   "hover": C["surface3"]},
        }
        s = styles.get(style, styles["normal"])
        self._bg    = s["bg"]
        self._hover = s["hover"]
        self._cmd   = command

        kw.setdefault("font", FONT_UI)
        kw.setdefault("cursor", "hand2")
        kw.setdefault("padx", 14)
        kw.setdefault("pady", 6)
        super().__init__(parent, text=text, bg=s["bg"], fg=s["fg"], **kw)
        self.bind("<Enter>",         self._on_enter)
        self.bind("<Leave>",         self._on_leave)
        self.bind("<Button-1>",      self._on_press)
        self.bind("<ButtonRelease-1>", self._on_release)

    def _on_enter(self, _):  self.config(bg=self._hover)
    def _on_leave(self, _):  self.config(bg=self._bg)
    def _on_press(self, _):  self.config(relief="sunken")
    def _on_release(self, e):
        self.config(relief="flat")
        if self._cmd:
            self._cmd()

    def configure(self, **kw):
        if "command" in kw:
            self._cmd = kw.pop("command")
        super().configure(**kw)


class Tooltip:
    def __init__(self, widget, text):
        self._w = widget
        self._text = text
        self._tip = None
        widget.bind("<Enter>", self._show)
        widget.bind("<Leave>", self._hide)

    def _show(self, e):
        x = self._w.winfo_rootx() + 20
        y = self._w.winfo_rooty() + self._w.winfo_height() + 4
        self._tip = tw = tk.Toplevel(self._w)
        tw.wm_overrideredirect(True)
        tw.wm_geometry(f"+{x}+{y}")
        lbl = tk.Label(tw, text=self._text,
                       bg=C["surface3"], fg=C["muted"],
                       font=FONT_SMALL, padx=8, pady=4,
                       relief="flat", bd=0)
        lbl.pack()

    def _hide(self, _):
        if self._tip:
            self._tip.destroy()
            self._tip = None


class Toggle(tk.Canvas):
    """Animated toggle switch."""
    def __init__(self, parent, variable: tk.BooleanVar, **kw):
        kw.setdefault("width", 36)
        kw.setdefault("height", 18)
        kw.setdefault("bg", C["surface2"])
        kw.setdefault("highlightthickness", 0)
        kw.setdefault("cursor", "hand2")
        super().__init__(parent, **kw)
        self._var = variable
        self._draw()
        variable.trace_add("write", lambda *_: self._draw())
        self.bind("<Button-1>", lambda _: variable.set(not variable.get()))

    def _draw(self):
        self.delete("all")
        on = self._var.get()
        track_c = C["accent"] if on else C["surface3"]
        knob_x  = 26 if on else 10
        self.create_rounded_rect(2, 2, 34, 16, 7, fill=track_c)
        self.create_oval(knob_x - 7, 2, knob_x + 7, 16,
                         fill=C["text"], outline="")

    def create_rounded_rect(self, x1, y1, x2, y2, r, **kw):
        pts = [
            x1+r, y1,  x2-r, y1,
            x2, y1,    x2, y1+r,
            x2, y2-r,  x2, y2,
            x2-r, y2,  x1+r, y2,
            x1, y2,    x1, y2-r,
            x1, y1+r,  x1, y1,
        ]
        return self.create_polygon(pts, smooth=True, **kw)


class SectionHeader(tk.Frame):
    def __init__(self, parent, title, **kw):
        super().__init__(parent, bg=C["surface"], **kw)
        tk.Label(self, text=title.upper(), bg=C["surface"],
                 fg=C["muted"], font=("Segoe UI Variable", 7, "bold"),
                 padx=0, pady=2).pack(side="left")
        tk.Frame(self, bg=C["border"], height=1).pack(
            side="left", fill="x", expand=True, padx=(8, 0), pady=6)


# ══════════════════════════════════════════════════════════════════════════════
#  WINDOW LIST ITEM
# ══════════════════════════════════════════════════════════════════════════════

class WindowItem(tk.Frame):
    def __init__(self, parent, data: dict, on_select, selected=False, icon=None):
        super().__init__(parent, bg=C["surface2"] if selected else C["surface"],
                         cursor="hand2")
        self._data  = data
        self._cb    = on_select
        self._sel   = selected
        self._icon  = icon
        self._build()
        for w in self.winfo_children():
            w.bind("<Button-1>", self._click)
        self.bind("<Button-1>", self._click)

    def _build(self):
        accent_bar = tk.Frame(self, bg=C["accent"] if self._sel else C["surface"],
                              width=3)
        accent_bar.pack(side="left", fill="y")

        if self._icon:
            icon_lbl = tk.Label(self, image=self._icon, bg=self["bg"], bd=0)
            icon_lbl.pack(side="left", padx=(8, 0))
            icon_lbl.bind("<Button-1>", self._click)

        body = tk.Frame(self, bg=self["bg"])
        body.pack(side="left", fill="both", expand=True, padx=10, pady=8)

        title = self._data["title"]
        short = (title[:42] + "…") if len(title) > 44 else title
        self._title_lbl = tk.Label(body, text=short, bg=self["bg"], fg=C["text"],
                                   font=FONT_UI, anchor="w")
        self._title_lbl.pack(fill="x")
        self._title_lbl.bind("<Button-1>", self._click)
        self._pid_lbl = tk.Label(
            body, text=f"PID {self._data['pid']}  ·  HWND {self._data['hwnd']}",
            bg=self["bg"], fg=C["muted"], font=FONT_SMALL, anchor="w")
        self._pid_lbl.pack(fill="x")
        self._pid_lbl.bind("<Button-1>", self._click)

    def set_data(self, data: dict):
        """Update the displayed title/pid without rebuilding the widget."""
        self._data = data
        title = data["title"]
        short = (title[:42] + "…") if len(title) > 44 else title
        try:
            self._title_lbl.config(text=short)
            self._pid_lbl.config(
                text=f"PID {data['pid']}  ·  HWND {data['hwnd']}")
        except Exception:
            pass

    def _click(self, _):
        self._cb(self._data)

    def set_selected(self, sel: bool):
        self._sel = sel
        bg = C["surface2"] if sel else C["surface"]
        self.config(bg=bg)
        for w in self.winfo_children():
            w.config(bg=bg)
            for ww in w.winfo_children():
                try:
                    ww.config(bg=bg)
                except Exception:
                    pass
        # Rebuild to update accent bar
        for w in self.winfo_children():
            w.destroy()
        self._build()
        for w in self.winfo_children():
            w.bind("<Button-1>", self._click)
        self.bind("<Button-1>", self._click)


# ══════════════════════════════════════════════════════════════════════════════
#  STATUS BAR
# ══════════════════════════════════════════════════════════════════════════════

class StatusBar(tk.Frame):
    def __init__(self, parent):
        super().__init__(parent, bg=C["surface"], height=28)
        self._lbl = tk.Label(self, text="Ready", bg=C["surface"],
                             fg=C["muted"], font=FONT_SMALL, padx=12)
        self._lbl.pack(side="left", pady=4)
        self._right = tk.Label(self, text="", bg=C["surface"],
                               fg=C["muted2"], font=FONT_SMALL, padx=12)
        self._right.pack(side="right", pady=4)
        self._job = None

    def show(self, msg: str, color: str = None, duration: int = 4000):
        if self._job:
            self._lbl.after_cancel(self._job)
        self._lbl.config(text=msg, fg=color or C["text"])
        self._job = self._lbl.after(duration, lambda: self._lbl.config(
            text="Ready", fg=C["muted"]))

    def set_right(self, msg: str):
        self._right.config(text=msg)


# ══════════════════════════════════════════════════════════════════════════════
#  PROFILE MANAGER DIALOG
# ══════════════════════════════════════════════════════════════════════════════

class ProfileDialog(tk.Toplevel):
    def __init__(self, parent, settings: Settings, on_load):
        super().__init__(parent)
        self._s = settings
        self._on_load = on_load
        self.title("Profiles")
        self.configure(bg=C["bg"])
        self.resizable(False, False)
        self.geometry("400x360")
        self._build()

    def _build(self):
        tk.Label(self, text="Saved Profiles", bg=C["bg"], fg=C["text"],
                 font=FONT_H2, pady=16).pack()

        self._list_frame = tk.Frame(self, bg=C["surface"])
        self._list_frame.pack(fill="both", expand=True, padx=16, pady=(0, 8))
        self._refresh()

        btns = tk.Frame(self, bg=C["bg"])
        btns.pack(fill="x", padx=16, pady=8)
        DarkButton(btns, "Close", self.destroy, style="ghost").pack(side="right")

    def _refresh(self):
        for w in self._list_frame.winfo_children():
            w.destroy()
        profiles = self._s.get("profiles", {})
        if not profiles:
            tk.Label(self._list_frame, text="No profiles saved yet.",
                     bg=C["surface"], fg=C["muted"], font=FONT_UI,
                     pady=24).pack()
            return
        for name, data in profiles.items():
            row = tk.Frame(self._list_frame, bg=C["surface2"])
            row.pack(fill="x", pady=1)
            tk.Label(row, text=name, bg=C["surface2"], fg=C["text"],
                     font=FONT_UI, padx=10, pady=8, anchor="w").pack(side="left", fill="x", expand=True)
            mode = data.get("mode", "borderless")
            tk.Label(row, text=mode, bg=C["surface2"], fg=C["accent"],
                     font=FONT_SMALL, padx=8).pack(side="left")
            n = name  # capture
            DarkButton(row, "Load",    lambda n=n: self._load(n),   style="ghost", padx=8, pady=6).pack(side="left")
            DarkButton(row, "Delete",  lambda n=n: self._delete(n), style="danger", padx=8, pady=6).pack(side="left")

    def _load(self, name):
        self._on_load(name)
        self.destroy()

    def _delete(self, name):
        profiles = self._s.get("profiles", {})
        profiles.pop(name, None)
        self._s.set("profiles", profiles)
        self._refresh()


# ══════════════════════════════════════════════════════════════════════════════
#  MAIN APPLICATION
# ══════════════════════════════════════════════════════════════════════════════

class BorderlessForcer(tk.Tk):

    # ── init ─────────────────────────────────────────────────────────────────

    def __init__(self):
        super().__init__()
        self._s          = Settings()
        self._backdrop   = BlackBackdrop()
        self._windows    = []
        self._sel_hwnd   = None
        self._sel_title  = ""
        self._monitors   = get_monitors()
        self._window_items: dict[int, WindowItem] = {}
        self._keep_top_job  = None
        self._scan_running  = True
        self._list_sig      = None   # signature of last rendered list
        self._icon_cache:   dict     = {}   # pid -> PhotoImage | None
        self._list_pressed  = False  # mouse button held on the list
        self._fake_fs_active     = False
        self._fake_fs_top_job    = None
        self._fake_fs_watch_job  = None
        self._overlay_hwnds      = list(self._s.fake_fs_overlays or [])  # windows pinned above the game
        self._overlay_items: dict[int, WindowItem] = {}

        self._mode_var       = tk.StringVar(value="borderless")
        self._border_var     = tk.BooleanVar(value=bool(self._s.border))
        self._keep_top_var   = tk.BooleanVar(value=bool(self._s.keep_on_top))
        self._hide_tb_var    = tk.BooleanVar(value=bool(self._s.hide_taskbar))
        self._aspect_var     = tk.BooleanVar(value=bool(self._s.aspect_lock))
        self._monitor_var    = tk.IntVar(value=int(self._s.monitor_index or 0))

        self._w_var = tk.StringVar(value="1920")
        self._h_var = tk.StringVar(value="1080")
        self._x_var = tk.StringVar(value="0")
        self._y_var = tk.StringVar(value="0")
        self._hotkey_var   = tk.StringVar(value=self._s.hotkey or "ctrl+F10")
        self._fake_fs_hotkey_var = tk.StringVar(value=self._s.fake_fs_hotkey or "ctrl+F11")
        self._search_var   = tk.StringVar()

        self._setup_window()
        self._build_ui()
        self._setup_tray()
        self._setup_hotkey()
        self._start_scan()

        # Load last profile if any
        if self._s.last_profile:
            self._load_profile(self._s.last_profile)

        self.protocol("WM_DELETE_WINDOW", self._on_close_btn)
        self._update_monitor_size_hint()
        # Check for newer release in background (non-blocking)
        self.after(3000, self._check_version_on_start)

    # ── window setup ─────────────────────────────────────────────────────────

    def _setup_window(self):
        self.title("Borderless Forcer")
        self.configure(bg=C["bg"])
        # NOTE: We do NOT call overrideredirect(True) here — that flag removes the
        # window from the taskbar AND the Alt+Tab switcher (it sets a tool-window-like
        # style). Instead we strip only the OS caption chrome ourselves, so the custom
        # title bar shows while the window stays a normal top-level window that is
        # visible in Alt+Tab and the taskbar.

        x = self._s.window_x or 100
        y = self._s.window_y or 100
        w = self._s.window_w or 960
        h = self._s.window_h or 640
        self.geometry(f"{w}x{h}+{x}+{y}")
        self.minsize(820, 540)

        # DWM shadow + rounded corners + hide the OS caption (without stripping
        # WS_CAPTION, which would leave the client area unpainted -> white flash
        # until the window is first moved). Keeping the caption lets DWM paint
        # correctly on first show; we only suppress its *rendering* via
        # SetWindowCompositionAttribute so our custom title bar shows instead.
        if WIN32:
            self.update_idletasks()
            hwnd = self.winfo_id()
            # Do NOT remove WS_CAPTION/WS_THICKFRAME here — that breaks DWM
            # client-area painting (white flash). Keep the window a normal
            # top-level app (taskbar + Alt+Tab) and just hide the caption visually.
            ex = win32gui.GetWindowLong(hwnd, GWL_EXSTYLE)
            ex |= WS_EX_APPWINDOW
            ex &= ~WS_EX_TOOLWINDOW
            win32gui.SetWindowLong(hwnd, GWL_EXSTYLE, ex)
            # Re-apply geometry and force a non-client area rebuild
            win32gui.SetWindowPos(
                hwnd, 0, x, y, w, h,
                0x0040 | 0x0010 | 0x0020   # FRAMECHANGED | NOACTIVATE | NOOWNERZORDER
            )
            _hide_caption(hwnd)
            _round_corners(hwnd)
            # Clean drop shadow (not DwmExtendFrameIntoClientArea, which adds a
            # glassy border glow instead of a proper shadow).
            _enable_shadow(hwnd)

    # ── UI build ─────────────────────────────────────────────────────────────

    def _build_ui(self):
        self._build_titlebar()
        body = tk.Frame(self, bg=C["bg"])
        body.pack(fill="both", expand=True)
        self._build_sidebar(body)
        self._build_main(body)
        self._status = StatusBar(self)
        self._status.pack(fill="x", side="bottom")

    def _build_titlebar(self):
        tb = tk.Frame(self, bg=C["surface"], height=38)
        tb.pack(fill="x", side="top")
        tb.pack_propagate(False)

        # Traffic lights
        tl = tk.Frame(tb, bg=C["surface"])
        tl.pack(side="left", padx=12, pady=8)
        for color, tip, cmd in [
            (C["tl_red"],    "Close to tray",    self._on_close_btn),
            (C["tl_yellow"], "Minimize to tray",  self._minimize_to_tray),
            (C["tl_green"],  "Apply to foreground", self._apply_foreground),
        ]:
            dot = tk.Canvas(tl, width=14, height=14, bg=C["surface"],
                            highlightthickness=0, cursor="hand2")
            dot.create_oval(2, 2, 12, 12, fill=color, outline="")
            dot.pack(side="left", padx=3)
            Tooltip(dot, tip)
            dot.bind("<Button-1>", lambda e, c=cmd: c())

        # Title
        tk.Label(tb, text="⬡  BORDERLESS FORCER", bg=C["surface"],
                 fg=C["muted"], font=("Segoe UI Variable", 8, "bold")).pack(side="left", padx=8)

        # Drag
        tb.bind("<Button-1>",        self._drag_start)
        tb.bind("<B1-Motion>",       self._drag_move)

        # Right controls
        right = tk.Frame(tb, bg=C["surface"])
        right.pack(side="right", padx=8)
        DarkButton(right, "Profiles", self._show_profiles, style="ghost",
                   padx=10, pady=4).pack(side="left", padx=2)
        DarkButton(right, "⚙", self._show_settings, style="ghost",
                   padx=10, pady=4).pack(side="left", padx=2)

        self._tb = tb
        self._drag_x = 0
        self._drag_y = 0

    def _drag_start(self, e):
        self._drag_x = e.x_root - self.winfo_x()
        self._drag_y = e.y_root - self.winfo_y()

    def _drag_move(self, e):
        self.geometry(f"+{e.x_root - self._drag_x}+{e.y_root - self._drag_y}")

    def _build_sidebar(self, parent):
        sb = tk.Frame(parent, bg=C["surface"], width=260)
        sb.pack(side="left", fill="y")
        sb.pack_propagate(False)

        # Search
        search_frame = tk.Frame(sb, bg=C["surface2"])
        search_frame.pack(fill="x", padx=10, pady=10)
        tk.Label(search_frame, text="⌕", bg=C["surface2"], fg=C["muted"],
                 font=("Segoe UI Variable", 11), padx=6).pack(side="left")
        se = DarkEntry(search_frame, textvariable=self._search_var,
                       bg=C["surface2"])
        se.pack(side="left", fill="x", expand=True, pady=4, padx=(0, 6))
        se.insert(0, "Filter windows…")
        se.bind("<FocusIn>", self._search_focus_in)
        se.bind("<FocusOut>", self._search_focus_out)
        self._search_entry = se
        self._search_var.trace_add("write", lambda *_: self._filter_windows())

        # Window count label
        self._count_lbl = tk.Label(sb, text="", bg=C["surface"],
                                   fg=C["muted"], font=FONT_SMALL, padx=10)
        self._count_lbl.pack(anchor="w")

        # Scrollable list
        list_outer = tk.Frame(sb, bg=C["surface"])
        list_outer.pack(fill="both", expand=True)

        canvas = tk.Canvas(list_outer, bg=C["surface"], highlightthickness=0,
                           bd=0)
        scrollbar = tk.Scrollbar(list_outer, orient="vertical",
                                  command=canvas.yview, bg=C["surface"],
                                  troughcolor=C["surface"], bd=0,
                                  highlightthickness=0, width=6)
        canvas.configure(yscrollcommand=scrollbar.set)
        scrollbar.pack(side="right", fill="y")
        canvas.pack(side="left", fill="both", expand=True)

        self._win_list = tk.Frame(canvas, bg=C["surface"])
        self._win_list_id = canvas.create_window((0, 0), window=self._win_list,
                                                  anchor="nw")
        self._win_list.bind("<Configure>",
            lambda e: canvas.configure(scrollregion=canvas.bbox("all")))
        canvas.bind("<Configure>",
            lambda e: canvas.itemconfig(self._win_list_id, width=e.width))

        # Mouse wheel scroll
        def _wheel(e):
            canvas.yview_scroll(int(-1 * (e.delta / 120)), "units")
        canvas.bind("<MouseWheel>", _wheel)
        self._win_list.bind("<MouseWheel>", _wheel)
        self._list_canvas = canvas

        # Don't rebuild the list while the user is pressing on it
        for _w in (canvas, self._win_list):
            _w.bind("<ButtonPress-1>",   lambda e: self._set_list_pressed(True))
            _w.bind("<ButtonRelease-1>", lambda e: self._set_list_pressed(False))

        # Refresh button
        DarkButton(sb, "⟳  Refresh", self._force_scan, style="ghost",
                   padx=12, pady=6).pack(pady=8)

    def _build_main(self, parent):
        main = tk.Frame(parent, bg=C["bg"])
        main.pack(side="left", fill="both", expand=True)

        # ── Selected window info ────────────────────────────────────────────
        info_bar = tk.Frame(main, bg=C["surface"], height=50)
        info_bar.pack(fill="x")
        info_bar.pack_propagate(False)

        self._sel_label = tk.Label(info_bar, text="No window selected",
                                   bg=C["surface"], fg=C["muted"],
                                   font=FONT_H2, padx=16, anchor="w")
        self._sel_label.pack(side="left", fill="both", expand=True)

        self._hwnd_label = tk.Label(info_bar, text="",
                                    bg=C["surface"], fg=C["muted2"],
                                    font=FONT_MONO, padx=16)
        self._hwnd_label.pack(side="right")

        # ── Hotkey bar (always visible, inline editable) ─────────────────────
        hk_frame = tk.Frame(main, bg=C["surface"])
        hk_frame.pack(fill="x", pady=(0, 1))

        def _make_hk_entry(container, label, var, save_fn):
            """Compact row: text label + entry + small 'Set' button."""
            btn_font = ("Segoe UI", 8, "bold")
            row = tk.Frame(container, bg=C["surface"])
            row.pack(side="left", padx=(16, 0))
            tk.Label(row, text=label, bg=C["surface"], fg=C["muted2"],
                     font=FONT_SMALL).pack(side="left")
            ent = tk.Entry(row, textvariable=var, width=14,
                           bg=C["surface2"], fg=C["text"],
                           insertbackground=C["text"],
                           font=FONT_SMALL, relief="flat", bd=0)
            ent.pack(side="left", padx=(4, 0), ipady=2)
            def _save():
                save_fn()
            btn = tk.Label(row, text="Set", bg=C["surface"], fg=C["accent"],
                           font=btn_font, cursor="hand2", padx=4, pady=2)
            btn.pack(side="left", padx=(2, 0))
            btn.bind("<Button-1>", lambda e: _save())
            btn.bind("<Enter>", lambda e: btn.configure(fg=C["accent_hi"]))
            btn.bind("<Leave>", lambda e: btn.configure(fg=C["accent"]))
        _make_hk_entry(hk_frame, "Re-apply:", self._hotkey_var,
                        self._update_hotkey)
        _make_hk_entry(hk_frame, "Fake FS:",  self._fake_fs_hotkey_var,
                        self._update_fake_fs_hotkey)

        # Refresh the hotkey entries from settings on first display

        # ── Mode tabs ───────────────────────────────────────────────────────
        tab_bar = tk.Frame(main, bg=C["surface"])
        tab_bar.pack(fill="x")

        self._tab_frames: dict[str, tk.Frame] = {}
        self._tab_btns:   dict[str, tk.Label] = {}

        for mode, label in [("borderless", "Borderless"),
                             ("fake_fs",    "Fake Fullscreen"),
                             ("restore",    "Restore")]:
            btn = tk.Label(tab_bar, text=label, bg=C["surface"],
                           fg=C["muted"], font=FONT_UI, padx=20, pady=10,
                           cursor="hand2")
            btn.pack(side="left")
            btn.bind("<Button-1>", lambda e, m=mode: self._switch_tab(m))
            self._tab_btns[mode] = btn

        content = tk.Frame(main, bg=C["bg"])
        content.pack(fill="both", expand=True, padx=0, pady=0)

        self._build_tab_borderless(content)
        self._build_tab_fake_fs(content)
        self._build_tab_restore(content)
        self._switch_tab("borderless")

    def _build_tab_borderless(self, parent):
        f = tk.Frame(parent, bg=C["bg"])
        self._tab_frames["borderless"] = f

        wrap = tk.Frame(f, bg=C["bg"])
        wrap.pack(fill="both", expand=True, padx=24, pady=16)

        # Size & Position
        SectionHeader(wrap, "Size & Position").pack(fill="x", pady=(0, 8))

        grid = tk.Frame(wrap, bg=C["bg"])
        grid.pack(fill="x")

        fields = [
            ("W",  self._w_var, "Width in pixels"),
            ("H",  self._h_var, "Height in pixels"),
            ("X",  self._x_var, "Left offset (0 = left edge)"),
            ("Y",  self._y_var, "Top offset (0 = top edge)"),
        ]
        for col, (label, var, tip) in enumerate(fields):
            cell = tk.Frame(grid, bg=C["bg"])
            cell.grid(row=0, column=col, padx=(0, 12), sticky="w")
            tk.Label(cell, text=label, bg=C["bg"], fg=C["muted"],
                     font=FONT_SMALL).pack(anchor="w", pady=(0, 2))
            e = DarkEntry(cell, textvariable=var, width=8)
            e.pack()
            Tooltip(e, tip)
            e.bind("<KeyRelease>", lambda ev: self._on_size_changed())

        # Preset buttons
        preset_row = tk.Frame(wrap, bg=C["bg"])
        preset_row.pack(fill="x", pady=(10, 0))
        tk.Label(preset_row, text="Presets:", bg=C["bg"], fg=C["muted"],
                 font=FONT_SMALL).pack(side="left", padx=(0, 8))
        for label, w, h in [("1080p", 1920, 1080), ("1440p", 2560, 1440),
                              ("4K", 3840, 2160), ("21:9", 2560, 1080),
                              ("32:9", 3840, 1080)]:
            DarkButton(preset_row, label,
                       lambda w=w, h=h: self._set_preset(w, h),
                       style="ghost", padx=8, pady=3).pack(side="left", padx=2)

        # Fill monitor button
        DarkButton(preset_row, "Fill Monitor",
                   self._fill_monitor, style="ghost", padx=8, pady=3).pack(
                   side="left", padx=(8, 2))

        # Options
        SectionHeader(wrap, "Options").pack(fill="x", pady=(18, 8))

        opt_grid = tk.Frame(wrap, bg=C["bg"])
        opt_grid.pack(fill="x")

        for col, (label, var, tip) in enumerate([
            ("Keep thin border",  self._border_var,   "Keeps a 1px border around the window"),
            ("Keep window on top", self._keep_top_var, "Re-asserts HWND_TOP every second"),
        ]):
            cell = tk.Frame(opt_grid, bg=C["bg"])
            cell.grid(row=0, column=col, padx=(0, 24), pady=4, sticky="w")
            Toggle(cell, var).pack(side="left")
            lbl = tk.Label(cell, text=label, bg=C["bg"], fg=C["text"],
                           font=FONT_UI)
            lbl.pack(side="left", padx=(8, 0))
            Tooltip(lbl, tip)

        # Monitor selection
        if len(self._monitors) > 1:
            SectionHeader(wrap, "Monitor").pack(fill="x", pady=(18, 8))
            mon_row = tk.Frame(wrap, bg=C["bg"])
            mon_row.pack(fill="x")
            for i, m in enumerate(self._monitors):
                lbl = f"Display {i+1}  {m['w']}×{m['h']}"
                if m["primary"]:
                    lbl += "  (Primary)"
                rb = tk.Radiobutton(mon_row, text=lbl, variable=self._monitor_var,
                                    value=i, bg=C["bg"], fg=C["text"],
                                    selectcolor=C["accent"], activebackground=C["bg"],
                                    font=FONT_UI, cursor="hand2",
                                    command=self._update_monitor_size_hint)
                rb.pack(side="left", padx=(0, 16))

        # Save / Apply
        SectionHeader(wrap, "Actions").pack(fill="x", pady=(18, 8))
        act_row = tk.Frame(wrap, bg=C["bg"])
        act_row.pack(fill="x")

        DarkButton(act_row, "▶  Apply Borderless",
                   self._apply_borderless, style="accent",
                   padx=18, pady=8).pack(side="left")
        DarkButton(act_row, "💾  Save Profile",
                   self._save_profile, style="normal",
                   padx=14, pady=8).pack(side="left", padx=(10, 0))
        DarkButton(act_row, "Apply to Foreground",
                   self._apply_foreground, style="ghost",
                   padx=14, pady=8).pack(side="right")

    def _build_tab_fake_fs(self, parent):
        f = tk.Frame(parent, bg=C["bg"])
        self._tab_frames["fake_fs"] = f

        wrap = tk.Frame(f, bg=C["bg"])
        wrap.pack(fill="both", expand=True, padx=24, pady=16)

        # Left column
        left = tk.Frame(wrap, bg=C["bg"])
        left.pack(side="left", fill="both", expand=True)

        SectionHeader(left, "Game Render Resolution").pack(fill="x", pady=(0, 8))

        hint = tk.Label(left,
            text="⚠  Set the game to Windowed mode at your target\n"
                 "   resolution before clicking Apply.",
            bg=C["bg"], fg=C["warning"], font=FONT_SMALL, justify="left")
        hint.pack(anchor="w", pady=(0, 10))

        dim_row = tk.Frame(left, bg=C["bg"])
        dim_row.pack(fill="x")
        for label, var in [("W", self._w_var), ("H", self._h_var)]:
            cell = tk.Frame(dim_row, bg=C["bg"])
            cell.pack(side="left", padx=(0, 16))
            tk.Label(cell, text=label, bg=C["bg"], fg=C["muted"],
                     font=FONT_SMALL).pack(anchor="w")
            e = DarkEntry(cell, textvariable=var, width=8)
            e.pack()
            e.bind("<KeyRelease>", lambda ev: self._update_preview())

        # Common aspect presets
        preset_row = tk.Frame(left, bg=C["bg"])
        preset_row.pack(fill="x", pady=(10, 0))
        tk.Label(preset_row, text="Quick aspect:", bg=C["bg"], fg=C["muted"],
                 font=FONT_SMALL).pack(side="left", padx=(0, 6))
        for label, w, h in [("16:9", 1920, 1080), ("21:9", 2560, 1080),
                              ("32:9", 3840, 1080), ("4:3", 1440, 1080),
                              ("16:10", 1920, 1200)]:
            DarkButton(preset_row, label,
                       lambda w=w, h=h: [self._w_var.set(str(w)),
                                         self._h_var.set(str(h)),
                                         self._update_preview()],
                       style="ghost", padx=6, pady=2).pack(side="left", padx=1)

        # Options
        SectionHeader(left, "Options").pack(fill="x", pady=(18, 8))
        opts = [
            ("Hide taskbar while active", self._hide_tb_var,
             "Auto-hides the Windows taskbar for a true fullscreen feel"),
            ("Keep game on top",          self._keep_top_var,
             "Re-asserts z-order every second (for aggressive engines)"),
        ]
        for label, var, tip in opts:
            row = tk.Frame(left, bg=C["bg"])
            row.pack(fill="x", pady=3)
            Toggle(row, var).pack(side="left")
            lbl = tk.Label(row, text=label, bg=C["bg"], fg=C["text"],
                           font=FONT_UI)
            lbl.pack(side="left", padx=(8, 0))
            Tooltip(lbl, tip)

        # Monitor selection for fake FS
        SectionHeader(left, "Target Monitor").pack(fill="x", pady=(18, 8))
        mon_row = tk.Frame(left, bg=C["bg"])
        mon_row.pack(fill="x")
        for i, m in enumerate(self._monitors):
            lbl = f"Display {i+1}  {m['w']}×{m['h']}"
            if m["primary"]:
                lbl += "  ★"
            rb = tk.Radiobutton(mon_row, text=lbl, variable=self._monitor_var,
                                value=i, bg=C["bg"], fg=C["text"],
                                selectcolor=C["accent"], activebackground=C["bg"],
                                font=FONT_UI, cursor="hand2",
                                command=self._update_preview)
            rb.pack(side="left", padx=(0, 12))

        # On-top overlays (windows pinned ABOVE the fake-fullscreen game)
        SectionHeader(left, "On-Top Overlays").pack(fill="x", pady=(18, 8))
        ov_hint = tk.Label(left,
            text="Pick windows to keep ABOVE the game (e.g. a progress tracker "
                 "you place inside the black bars). They re-pin on top whenever "
                 "the game is focused and drop when you Alt+Tab away.",
            bg=C["bg"], fg=C["muted"], font=FONT_SMALL, justify="left",
            wraplength=420)
        ov_hint.pack(anchor="w", pady=(0, 6))
        ov_frame = tk.Frame(left, bg=C["bg"], relief="sunken", bd=1,
                            height=120)
        ov_frame.pack(fill="x")
        ov_frame.pack_propagate(False)
        self._overlay_canvas = tk.Canvas(ov_frame, bg=C["surface"],
                                         highlightthickness=0, bd=0)
        ov_scroll = tk.Scrollbar(ov_frame, orient="vertical",
                              command=self._overlay_canvas.yview)
        self._overlay_canvas.configure(yscrollcommand=ov_scroll.set)
        self._overlay_canvas.pack(side="left", fill="both", expand=True)
        ov_scroll.pack(side="right", fill="y")
        self._overlay_list = tk.Frame(self._overlay_canvas, bg=C["surface"])
        self._overlay_canvas.create_window((0, 0), window=self._overlay_list,
                                           anchor="nw")
        self._overlay_list.bind("<Configure>",
            lambda e: self._overlay_canvas.configure(
                scrollregion=self._overlay_canvas.bbox("all")))
        ov_btn_row = tk.Frame(left, bg=C["bg"])
        ov_btn_row.pack(fill="x", pady=(6, 0))
        DarkButton(ov_btn_row, "↻  Refresh windows",
                   self._refresh_overlays, style="ghost",
                   padx=10, pady=4).pack(side="left")
        DarkButton(ov_btn_row, "−  Clear",
                   self._clear_overlays, style="ghost",
                   padx=10, pady=4).pack(side="left", padx=6)
        self._refresh_overlays()

        # Actions
        SectionHeader(left, "Actions").pack(fill="x", pady=(18, 8))
        act_row = tk.Frame(left, bg=C["bg"])
        act_row.pack(fill="x")
        DarkButton(act_row, "▶  Apply Fake Fullscreen",
                   self._apply_fake_fs, style="accent",
                   padx=18, pady=8).pack(side="left")
        DarkButton(act_row, "✕  Exit Fake Fullscreen",
                   self._exit_fake_fs, style="danger",
                   padx=14, pady=8).pack(side="left", padx=10)

        # Right column: preview
        right = tk.Frame(wrap, bg=C["bg"], width=240)
        right.pack(side="right", fill="y", padx=(24, 0))
        right.pack_propagate(False)

        SectionHeader(right, "Live Preview").pack(fill="x", pady=(0, 8))
        self._preview = AspectPreview(right, width=220, height=130)
        self._preview.pack(pady=4)

        self._preview_info = tk.Label(right, text="", bg=C["bg"],
                                      fg=C["mono"], font=FONT_MONO, justify="left")
        self._preview_info.pack(anchor="w", pady=4)

        self._update_preview()

    def _build_tab_restore(self, parent):
        f = tk.Frame(parent, bg=C["bg"])
        self._tab_frames["restore"] = f

        wrap = tk.Frame(f, bg=C["bg"])
        wrap.pack(fill="both", expand=True, padx=24, pady=16)

        SectionHeader(wrap, "Restore Window").pack(fill="x", pady=(0, 12))

        tk.Label(wrap,
            text="Restores the original window style (caption, borders, etc.).\n"
                 "Some games may need a restart to fully reset.",
            bg=C["bg"], fg=C["muted"], font=FONT_UI, justify="left").pack(anchor="w")

        DarkButton(wrap, "↩  Restore Selected Window",
                   self._restore_window, style="normal",
                   padx=18, pady=8).pack(anchor="w", pady=16)

        SectionHeader(wrap, "Hotkey").pack(fill="x", pady=(18, 8))

        hotkey_row = tk.Frame(wrap, bg=C["bg"])
        hotkey_row.pack(fill="x")
        tk.Label(hotkey_row, text="Re-apply hotkey:", bg=C["bg"],
                 fg=C["text"], font=FONT_UI).pack(side="left", padx=(0, 8))
        he = DarkEntry(hotkey_row, textvariable=self._hotkey_var, width=14)
        he.pack(side="left")
        DarkButton(hotkey_row, "Set", self._update_hotkey,
                   style="ghost", padx=10, pady=4).pack(side="left", padx=6)
        tk.Label(hotkey_row, text="Re-applies the last action to the foreground window",
                 bg=C["bg"], fg=C["muted2"], font=FONT_SMALL).pack(side="left", padx=8)

        # Dedicated Fake Fullscreen apply/exit toggle
        fs_hotkey_row = tk.Frame(wrap, bg=C["bg"])
        fs_hotkey_row.pack(fill="x", pady=(8, 0))
        tk.Label(fs_hotkey_row, text="Fake FS hotkey:",
                 bg=C["bg"], fg=C["text"], font=FONT_UI).pack(side="left", padx=(0, 8))
        fs_he = DarkEntry(fs_hotkey_row, textvariable=self._fake_fs_hotkey_var, width=14)
        fs_he.pack(side="left")
        DarkButton(fs_hotkey_row, "Set", self._update_fake_fs_hotkey,
                   style="ghost", padx=10, pady=4).pack(side="left", padx=6)
        tk.Label(fs_hotkey_row,
                 text="Toggles fake fullscreen on the selected window (apply / exit)",
                 bg=C["bg"], fg=C["muted2"], font=FONT_SMALL).pack(side="left", padx=8)

        SectionHeader(wrap, "Admin").pack(fill="x", pady=(18, 8))
        admin_row = tk.Frame(wrap, bg=C["bg"])
        admin_row.pack(fill="x")
        is_admin = _is_admin()
        status = "✓ Running as Administrator" if is_admin else "⚠ Standard user — some windows may require elevation"
        color  = C["success"] if is_admin else C["warning"]
        tk.Label(admin_row, text=status, bg=C["bg"], fg=color, font=FONT_UI).pack(side="left")
        if not is_admin:
            DarkButton(admin_row, "Relaunch as Admin",
                       _relaunch_as_admin, style="ghost",
                       padx=10, pady=4).pack(side="left", padx=12)

    # ── Tabs ─────────────────────────────────────────────────────────────────

    def _switch_tab(self, mode: str):
        self._mode_var.set(mode)
        for m, frame in self._tab_frames.items():
            frame.pack_forget()
        self._tab_frames[mode].pack(fill="both", expand=True)

        for m, btn in self._tab_btns.items():
            if m == mode:
                btn.config(fg=C["accent"],
                           font=("Segoe UI Variable", 9, "bold"))
                # Underline via a thin accent bar below
                btn.config(relief="flat")
            else:
                btn.config(fg=C["muted"],
                           font=FONT_UI, relief="flat")

        if mode == "fake_fs":
            self._update_preview()

    # ── Window scanning ───────────────────────────────────────────────────────

    def _start_scan(self):
        def _loop():
            while self._scan_running:
                windows = enum_windows()
                self.after(0, self._update_window_list, windows)
                time.sleep(1.5)

        t = threading.Thread(target=_loop, daemon=True)
        t.start()

    def _force_scan(self):
        windows = enum_windows()
        self._update_window_list(windows)
        self._status.show("Window list refreshed", C["success"])

    def _update_window_list(self, windows: list[dict]):
        self._windows = windows
        self._filter_windows()

    def _filter_windows(self):
        query = self._search_var.get().strip().lower()
        if query in ("filter windows…", ""):
            filtered = self._windows
        else:
            filtered = [w for w in self._windows
                        if query in w["title"].lower()]

        # Only rebuild when the visible set actually changed — the old code
        # destroyed the entire list every 1.5s, which tore down the very widget
        # the user was clicking and made selection flaky.
        sig = tuple((w["hwnd"], w["title"]) for w in filtered)
        if sig == self._list_sig:
            return
        if self._list_pressed:
            # Never tear down the list while a mouse button is held on it.
            return
        self._list_sig = sig

        present = {w["hwnd"] for w in filtered}
        # Drop items that disappeared
        for hwnd, item in list(self._window_items.items()):
            if hwnd not in present:
                try:
                    item.destroy()
                except Exception:
                    pass
                del self._window_items[hwnd]

        # Add new items / refresh existing ones in place
        for data in filtered:
            hwnd = data["hwnd"]
            sel = (hwnd == self._sel_hwnd)
            if hwnd in self._window_items:
                item = self._window_items[hwnd]
                item.set_data(data)
                if item._sel != sel:
                    item.set_selected(sel)
            else:
                icon = self._get_icon(data)
                item = WindowItem(self._win_list, data, self._on_window_select,
                                  selected=sel, icon=icon)
                item.pack(fill="x", pady=1)
                self._window_items[hwnd] = item

        self._count_lbl.config(text=f"{len(filtered)} windows")

    def _set_list_pressed(self, down: bool):
        self._list_pressed = down

    def _get_icon(self, data: dict):
        pid = data.get("pid")
        if pid in self._icon_cache:
            return self._icon_cache[pid]
        try:
            icon = get_window_icon(data["hwnd"], pid, size=16)
        except Exception:
            icon = None
        self._icon_cache[pid] = icon
        return icon

    def _on_window_select(self, data: dict):
        prev = self._sel_hwnd
        self._sel_hwnd   = data["hwnd"]
        self._sel_title  = data["title"]

        # Update highlight
        if prev and prev in self._window_items:
            self._window_items[prev].set_selected(False)
        if self._sel_hwnd in self._window_items:
            self._window_items[self._sel_hwnd].set_selected(True)

        self._sel_label.config(text=self._sel_title, fg=C["text"])
        self._hwnd_label.config(text=f"HWND {self._sel_hwnd}")

        # Auto-fill profile if we have one
        self._auto_load_profile(self._sel_title)
        self._status.show(f"Selected: {self._sel_title}", C["info"])

    def _search_focus_in(self, e):
        if self._search_entry.get() == "Filter windows…":
            self._search_entry.delete(0, "end")
            self._search_var.set("")

    def _search_focus_out(self, e):
        if not self._search_entry.get():
            self._search_entry.insert(0, "Filter windows…")

    # ── Size helpers ──────────────────────────────────────────────────────────

    def _set_preset(self, w: int, h: int):
        self._w_var.set(str(w))
        self._h_var.set(str(h))
        self._on_size_changed()

    def _fill_monitor(self):
        m = self._get_monitor()
        self._w_var.set(str(m["w"]))
        self._h_var.set(str(m["h"]))
        self._x_var.set(str(m["x"]))
        self._y_var.set(str(m["y"]))
        self._on_size_changed()

    def _on_size_changed(self):
        self._update_preview()

    def _get_monitor(self) -> dict:
        idx = self._monitor_var.get()
        if 0 <= idx < len(self._monitors):
            return self._monitors[idx]
        return self._monitors[0]

    def _update_monitor_size_hint(self):
        m = self._get_monitor()
        self._status.set_right(
            f"Monitor {self._monitor_var.get()+1}  {m['w']}×{m['h']}"
        )

    def _update_preview(self):
        try:
            gw = int(self._w_var.get() or 1920)
            gh = int(self._h_var.get() or 1080)
        except ValueError:
            return
        m = self._get_monitor()
        self._preview.update_values(gw, gh, m["w"], m["h"])

        # Compute fit dimensions for info label
        ga = gw / max(gh, 1)
        ma = m["w"] / max(m["h"], 1)
        if ga > ma:
            fw = m["w"]
            fh = int(m["w"] / ga)
        else:
            fh = m["h"]
            fw = int(m["h"] * ga)
        fx = m["x"] + (m["w"] - fw) // 2
        fy = m["y"] + (m["h"] - fh) // 2
        bar_h = (m["h"] - fh) // 2
        bar_w = (m["w"] - fw) // 2

        info = (
            f"Game window : {fw}×{fh}\n"
            f"Position    : {fx},{fy}\n"
            f"Bars        : "
            f"{'±'+str(bar_h)+'px top/bottom' if bar_h else '±'+str(bar_w)+'px left/right'}"
        )
        self._preview_info.config(text=info)

    def _get_size_pos(self) -> tuple[int, int, int, int]:
        m = self._get_monitor()
        try:
            w = int(self._w_var.get())
            h = int(self._h_var.get())
            x = int(self._x_var.get())
            y = int(self._y_var.get())
        except ValueError:
            w, h, x, y = m["w"], m["h"], m["x"], m["y"]
        return w, h, x, y

    # ── Core actions ──────────────────────────────────────────────────────────

    def _refresh_overlays(self):
        """Rebuild the on-top overlay picker from the current window list."""
        for w in self._overlay_list.winfo_children():
            w.destroy()
        self._overlay_items.clear()
        try:
            wins = enum_windows()
        except Exception:
            wins = []
        if not wins:
            tk.Label(self._overlay_list, text="(no windows found)",
                     bg=C["surface"], fg=C["muted"], font=FONT_SMALL).pack(
                         anchor="w", padx=10, pady=8)
            return
        for data in wins:
            hwnd = data["hwnd"]
            sel = hwnd in self._overlay_hwnds
            item = WindowItem(self._overlay_list, data,
                              self._toggle_overlay, selected=sel)
            item.pack(fill="x", pady=1, padx=2)
            self._overlay_items[hwnd] = item

    def _toggle_overlay(self, data: dict):
        hwnd = data["hwnd"]
        if hwnd in self._overlay_hwnds:
            self._overlay_hwnds.remove(hwnd)
        else:
            self._overlay_hwnds.append(hwnd)
        # Update the clicked item's selected styling
        item = self._overlay_items.get(hwnd)
        if item:
            item.set_selected(hwnd in self._overlay_hwnds)
        # Immediately apply z-order so the change is visible if fake FS is live
        if self._fake_fs_active and self._sel_hwnd:
            self._apply_overlay_zorder()
        self._s.set("fake_fs_overlays", list(self._overlay_hwnds))

    def _clear_overlays(self):
        self._overlay_hwnds.clear()
        for item in self._overlay_items.values():
            item.set_selected(False)
        self._s.set("fake_fs_overlays", [])

    def _apply_overlay_zorder(self):
        """Pin each chosen overlay ABOVE the game when the game is focused, or
        drop them to normal when the game is not focused."""
        focused = self._sel_hwnd and get_foreground_hwnd() == self._sel_hwnd
        live = [h for h in self._overlay_hwnds if is_window_valid(h)]
        for h in live:
            set_topmost(h, focused)

    def _enable_overlay_clickthrough(self):
        """Make the chosen overlay windows click-through while fake fullscreen is
        active (so clicks fall through to the game). We save each window's original
        extended style so it can be restored on exit."""
        self._overlay_orig_ex: dict[int, int] = {}
        if not WIN32:
            return
        for h in [x for x in self._overlay_hwnds if is_window_valid(x)]:
            try:
                ex = ctypes.windll.user32.GetWindowLongW(h, GWL_EXSTYLE)
                self._overlay_orig_ex[h] = ex
                # WS_EX_LAYERED is required for WS_EX_TRANSPARENT to take effect.
                ctypes.windll.user32.SetWindowLongW(
                    h, GWL_EXSTYLE, ex | WS_EX_LAYERED | WS_EX_TRANSPARENT)
                # Force Windows to re-apply the style change immediately.
                ctypes.windll.user32.SetWindowPos(
                    h, 0, 0, 0, 0, 0,
                    0x0020 | 0x0001 | 0x0002 | 0x0004 | 0x0010
                    # FRAMECHANGED | NOMOVE | NOSIZE | NOZORDER | NOACTIVATE
                )
            except Exception:
                pass

    def _restore_overlay_styles(self):
        """Restore the original extended style of every overlay window so it
        becomes clickable/normal again after fake fullscreen ends. The
        SetWindowPos(FRAMECHANGED) nudge is REQUIRED — without it Windows caches
        the old exstyle and the window stays click-through."""
        if not WIN32:
            return
        for h, ex in getattr(self, "_overlay_orig_ex", {}).items():
            try:
                if is_window_valid(h):
                    ctypes.windll.user32.SetWindowLongW(h, GWL_EXSTYLE, ex)
                    ctypes.windll.user32.SetWindowPos(
                        h, 0, 0, 0, 0, 0,
                        0x0020 | 0x0001 | 0x0002 | 0x0004 | 0x0010
                        # FRAMECHANGED | NOMOVE | NOSIZE | NOZORDER | NOACTIVATE
                    )
            except Exception:
                pass
        self._overlay_orig_ex = {}

    def _apply_borderless(self):
        if not self._sel_hwnd:
            self._status.show("No window selected", C["warning"])
            return
        if not is_window_valid(self._sel_hwnd):
            self._status.show("Window no longer exists", C["danger"])
            return

        w, h, x, y = self._get_size_pos()
        ok = apply_borderless(self._sel_hwnd, w, h, x, y, self._border_var.get())

        if ok is False:
            # Access denied — try elevating
            self._status.show("Access denied — relaunching as admin…", C["warning"])
            self.after(1000, _relaunch_as_admin)
            return

        self._status.show(
            f"Applied borderless to '{self._sel_title}'  ({w}×{h} @ {x},{y})",
            C["success"]
        )
        if self._keep_top_var.get():
            self._start_keep_on_top()

    def _apply_fake_fs(self):
        if not self._sel_hwnd:
            self._status.show("No window selected", C["warning"])
            return
        if not is_window_valid(self._sel_hwnd):
            self._status.show("Window no longer exists", C["danger"])
            return

        try:
            gw = int(self._w_var.get())
            gh = int(self._h_var.get())
        except ValueError:
            self._status.show("Invalid dimensions", C["danger"])
            return

        m = self._get_monitor()

        # Compute fitted rect
        ga = gw / max(gh, 1)
        ma = m["w"] / max(m["h"], 1)
        if ga > ma:
            fw = m["w"]
            fh = int(m["w"] / ga)
        else:
            fh = m["h"]
            fw = int(m["h"] * ga)
        fx = m["x"] + (m["w"] - fw) // 2
        fy = m["y"] + (m["h"] - fh) // 2

        # Show black backdrop — NOT topmost. We park it DIRECTLY BENEATH the game
        # window so it sits above the desktop (true black bars) but below the game
        # (the game always covers its own bars).
        self._backdrop.show(
            m, on_exit=lambda: self.after(0, self._exit_fake_fs))
        self.after(60)  # let backdrop render

        # Apply borderless at computed size
        apply_borderless(self._sel_hwnd, fw, fh, fx, fy, False)
        # Park the backdrop directly beneath the game so the bars frame it and
        # reappear correctly whenever the game is (re)focused.
        self._backdrop.place_below(self._sel_hwnd)
        set_topmost(self._sel_hwnd, True)

        # Make the chosen overlay windows click-through so clicks fall through to
        # the game while they stay visible on top.
        self._enable_overlay_clickthrough()

        if self._hide_tb_var.get():
            set_taskbar_autohide(True)

        # Keep the game pinned on top for the duration of fake fullscreen
        self._fake_fs_active = True
        self._start_fake_fs_top()
        self._start_fake_fs_watch()

        self._status.show(
            f"Fake fullscreen active — game {fw}×{fh}, monitor {m['w']}×{m['h']}  "
            f"(exit via toolbar button or hotkey)",
            C["success"]
        )

    # ── Fake fullscreen keep-on-top + watchdog ──────────────────────────────

    def _start_fake_fs_top(self):
        self._stop_fake_fs_top()
        self._assert_fake_fs_top()

    def _assert_fake_fs_top(self):
        if not self._fake_fs_active:
            return
        if self._sel_hwnd and is_window_valid(self._sel_hwnd):
            fg = get_foreground_hwnd()
            if fg == self._sel_hwnd:
                # Game is focused: pin it on top AND re-park the backdrop directly
                # beneath it, so the black bars frame the game and come back even
                # after an Alt+Tab round-trip.
                set_topmost(self._sel_hwnd, True)
                self._backdrop.place_below(self._sel_hwnd)
                # Chosen overlays ride ABOVE the game so they stay visible inside
                # the black bars while gaming.
                self._apply_overlay_zorder()
            else:
                # Game lost focus (Alt+Tab): drop it to a normal z-order so it gets
                # hidden behind whatever you switched to, push the backdrop to the
                # bottom so it stops framing the other window, and drop the
                # overlays too so they don't cling on top of the other app.
                set_topmost(self._sel_hwnd, False)
                self._backdrop.place_below(0)
                self._apply_overlay_zorder()
        self._fake_fs_top_job = self.after(500, self._assert_fake_fs_top)

    def _stop_fake_fs_top(self):
        if self._fake_fs_top_job:
            self.after_cancel(self._fake_fs_top_job)
            self._fake_fs_top_job = None

    def _start_fake_fs_watch(self):
        if self._fake_fs_watch_job:
            return

        def _check():
            if not self._fake_fs_active:
                self._fake_fs_watch_job = None
                return
            if not (self._sel_hwnd and is_window_valid(self._sel_hwnd)):
                # Game window is gone — clean up automatically
                self.after(0, self._exit_fake_fs)
                self._fake_fs_watch_job = None
                return
            self._fake_fs_watch_job = self.after(1000, _check)

        self._fake_fs_watch_job = self.after(1000, _check)

    def _exit_fake_fs(self):
        if not self._fake_fs_active and not self._backdrop.active:
            return
        self._fake_fs_active = False
        self._stop_fake_fs_top()
        if self._fake_fs_watch_job:
            self.after_cancel(self._fake_fs_watch_job)
            self._fake_fs_watch_job = None
        self._backdrop.hide()
        self._restore_overlay_styles()  # undo click-through so overlays work normally again
        self._stop_keep_on_top()
        if self._hide_tb_var.get():
            set_taskbar_autohide(False)
        if self._sel_hwnd and is_window_valid(self._sel_hwnd):
            set_topmost(self._sel_hwnd, False)
        self._status.show("Fake fullscreen exited", C["info"])

    def _restore_window(self):
        if not self._sel_hwnd:
            self._status.show("No window selected", C["warning"])
            return
        if not WIN32:
            self._status.show("Demo mode — restore skipped", C["info"])
            return
        try:
            # Restore WS_CAPTION | WS_THICKFRAME
            style = win32gui.GetWindowLong(self._sel_hwnd, GWL_STYLE)
            style |= WS_CAPTION | WS_THICKFRAME | WS_SYSMENU | WS_MINIMIZEBOX | WS_MAXIMIZEBOX
            win32gui.SetWindowLong(self._sel_hwnd, GWL_STYLE, style)
            win32gui.SetWindowPos(
                self._sel_hwnd, HWND_NOTOPMOST, 100, 100, 1280, 720,
                0x0040 | 0x0020
            )
            self._status.show(f"Restored '{self._sel_title}'", C["success"])
        except Exception as e:
            self._status.show(f"Restore failed: {e}", C["danger"])

    def _apply_foreground(self):
        hwnd = get_foreground_hwnd()
        if not hwnd or hwnd == self.winfo_id():
            self._status.show("No foreground window detected", C["warning"])
            return
        # Temporarily select it
        title = ""
        if WIN32:
            try:
                title = win32gui.GetWindowText(hwnd)
            except Exception:
                pass
        self._sel_hwnd  = hwnd
        self._sel_title = title or f"HWND {hwnd}"
        self._sel_label.config(text=self._sel_title, fg=C["text"])
        self._hwnd_label.config(text=f"HWND {hwnd}")

        # Hotkey acts as a toggle: if fake fullscreen is already running, a tap
        # exits it instead of re-applying.
        if self._fake_fs_active:
            self._exit_fake_fs()
            return

        mode = self._mode_var.get()
        if mode == "fake_fs":
            self._apply_fake_fs()
        else:
            self._apply_borderless()

    # ── Keep on top ───────────────────────────────────────────────────────────

    def _start_keep_on_top(self):
        self._stop_keep_on_top()
        self._assert_top()

    def _assert_top(self):
        if not self._keep_top_var.get():
            return
        if self._sel_hwnd and is_window_valid(self._sel_hwnd):
            set_topmost(self._sel_hwnd, True)
            if self._backdrop.active:
                # Ensure backdrop stays below game
                pass
        self._keep_top_job = self.after(1000, self._assert_top)

    def _stop_keep_on_top(self):
        if self._keep_top_job:
            self.after_cancel(self._keep_top_job)
            self._keep_top_job = None

    # ── Profiles ──────────────────────────────────────────────────────────────

    def _save_profile(self):
        if not self._sel_title:
            self._status.show("Select a window first", C["warning"])
            return
        profiles = self._s.get("profiles", {})
        profiles[self._sel_title] = {
            "w":    self._w_var.get(),
            "h":    self._h_var.get(),
            "x":    self._x_var.get(),
            "y":    self._y_var.get(),
            "mode": self._mode_var.get(),
            "border": self._border_var.get(),
            "monitor": self._monitor_var.get(),
        }
        self._s.set("profiles", profiles)
        self._s.set("last_profile", self._sel_title)
        self._status.show(f"Profile saved: '{self._sel_title}'", C["success"])

    def _auto_load_profile(self, title: str):
        profiles = self._s.get("profiles", {})
        # Exact match first, then substring
        match = profiles.get(title)
        if not match:
            for key, data in profiles.items():
                if key.lower() in title.lower() or title.lower() in key.lower():
                    match = data
                    break
        if match:
            self._apply_profile_data(match)
            self._status.show(f"Profile loaded for '{title}'", C["accent"])

    def _load_profile(self, name: str):
        profiles = self._s.get("profiles", {})
        data = profiles.get(name)
        if data:
            self._apply_profile_data(data)
            self._status.show(f"Profile loaded: '{name}'", C["success"])

    def _apply_profile_data(self, data: dict):
        self._w_var.set(str(data.get("w", 1920)))
        self._h_var.set(str(data.get("h", 1080)))
        self._x_var.set(str(data.get("x", 0)))
        self._y_var.set(str(data.get("y", 0)))
        mode = data.get("mode", "borderless")
        self._mode_var.set(mode)
        self._switch_tab(mode)
        self._border_var.set(bool(data.get("border", False)))
        idx = data.get("monitor", 0)
        if 0 <= idx < len(self._monitors):
            self._monitor_var.set(idx)
        self._update_preview()

    def _show_profiles(self):
        ProfileDialog(self, self._s, self._load_profile)

    # ── Hotkey ────────────────────────────────────────────────────────────────

    def _toggle_fake_fs(self):
        """Dedicated hotkey: apply fake fullscreen to the selected window, or exit
        it if already running. Works regardless of which tab is active."""
        if self._fake_fs_active:
            self._exit_fake_fs()
            return
        if not self._sel_hwnd:
            self._status.show("Select a window first (or focus it + use the re-apply hotkey)",
                              C["warning"])
            return
        if not is_window_valid(self._sel_hwnd):
            self._status.show("Selected window no longer exists", C["danger"])
            return
        self._apply_fake_fs()

    def _setup_hotkey(self):
        if not KEYBOARD:
            return
        try:
            kb.add_hotkey(self._hotkey_var.get(),
                          lambda: self.after(0, self._apply_foreground))
        except Exception:
            pass
        try:
            kb.add_hotkey(self._fake_fs_hotkey_var.get(),
                          lambda: self.after(0, self._toggle_fake_fs))
        except Exception:
            pass

    def _update_hotkey(self):
        if not KEYBOARD:
            self._status.show("'keyboard' module not installed", C["warning"])
            return
        try:
            kb.unhook_all_hotkeys()
        except Exception:
            pass
        hk = self._hotkey_var.get().strip()
        try:
            kb.add_hotkey(hk, lambda: self.after(0, self._apply_foreground))
            self._s.set("hotkey", hk)
            self._status.show(f"Hotkey set: {hk}", C["success"])
        except Exception as e:
            self._status.show(f"Invalid hotkey: {e}", C["danger"])

    def _update_fake_fs_hotkey(self):
        if not KEYBOARD:
            self._status.show("'keyboard' module not installed", C["warning"])
            return
        try:
            kb.unhook_all_hotkeys()
        except Exception:
            pass
        hk = self._fake_fs_hotkey_var.get().strip()
        try:
            kb.add_hotkey(self._hotkey_var.get().strip(),
                          lambda: self.after(0, self._apply_foreground))
            kb.add_hotkey(hk, lambda: self.after(0, self._toggle_fake_fs))
            self._s.set("fake_fs_hotkey", hk)
            self._status.show(f"Fake FS hotkey set: {hk}", C["success"])
        except Exception as e:
            self._status.show(f"Invalid hotkey: {e}", C["danger"])

    # ── Settings dialog ───────────────────────────────────────────────────────

    def _show_settings(self):
        win = tk.Toplevel(self)
        win.title("Settings")
        win.configure(bg=C["bg"])
        win.geometry("340x220")
        win.resizable(False, False)

        wrap = tk.Frame(win, bg=C["bg"])
        wrap.pack(fill="both", expand=True, padx=20, pady=16)

        tk.Label(wrap, text="Settings", bg=C["bg"], fg=C["text"],
                 font=FONT_H2, pady=0).pack(anchor="w")

        rows = [
            ("Launch at startup",   tk.BooleanVar(value=False),  None),
        ]
        tk.Label(wrap, text="Coming in next build",
                 bg=C["bg"], fg=C["muted"], font=FONT_SMALL).pack(
                 anchor="w", pady=(12, 0))

        DarkButton(wrap, "Clear all profiles",
                   lambda: [self._s.set("profiles", {}),
                             self._status.show("Profiles cleared", C["warning"])],
                   style="danger", padx=12, pady=6).pack(anchor="w", pady=8)

        DarkButton(wrap, "Open settings file",
                   lambda: os.startfile(SETTINGS_FILE) if SETTINGS_FILE.exists() else None,
                   style="ghost", padx=12, pady=6).pack(anchor="w")

    # ── Tray ──────────────────────────────────────────────────────────────────

    def _setup_tray(self):
        if not TRAY:
            return
        img = Image.new("RGBA", (64, 64), (0, 0, 0, 0))
        d   = ImageDraw.Draw(img)
        d.rectangle([8, 8, 56, 56], fill=(124, 110, 255, 255))
        d.rectangle([14, 14, 50, 50], fill=(13, 13, 13, 255))

        menu = pystray.Menu(
            pystray.MenuItem("Show",              lambda: self.after(0, self._show_from_tray)),
            pystray.MenuItem("Apply to foreground", lambda: self.after(0, self._apply_foreground)),
            pystray.Menu.SEPARATOR,
            pystray.MenuItem("Exit",              lambda: self.after(0, self._quit)),
        )
        self._tray = pystray.Icon("BorderlessForcer", img,
                                   "Borderless Forcer", menu)
        threading.Thread(target=self._tray.run, daemon=True).start()

    def _minimize_to_tray(self):
        self.withdraw()
        if TRAY:
            self._tray.notify("Borderless Forcer is running in the tray.")

    def _show_from_tray(self):
        self.deiconify()
        self.lift()

    def _on_close_btn(self):
        self._minimize_to_tray()

    def _quit(self):
        self._save_state()
        self._scan_running = False
        self._exit_fake_fs()
        if TRAY:
            try:
                self._tray.stop()
            except Exception:
                pass
        self.destroy()

    def _save_state(self):
        self._s.set("window_x", self.winfo_x())
        self._s.set("window_y", self.winfo_y())
        self._s.set("window_w", self.winfo_width())
        self._s.set("window_h", self.winfo_height())
        self._s.set("border",       self._border_var.get())
        self._s.set("keep_on_top",  self._keep_top_var.get())
        self._s.set("hide_taskbar", self._hide_tb_var.get())
        self._s.set("fake_fs_overlays", list(self._overlay_hwnds))
        self._s.set("monitor_index",self._monitor_var.get())
        self._s.set("hotkey",       self._hotkey_var.get())
        self._s.set("fake_fs_hotkey", self._fake_fs_hotkey_var.get())

    def _check_version_on_start(self):
        """Check GitHub for a newer release and show a statusbar message."""
        def _do_check():
            try:
                tag, newer = get_latest_version()
                if newer:
                    msg = f"✔  Update available: v{tag}  |  Current: v{__version__}"
                    color = C["success"]
                else:
                    msg = f"v{__version__} — up to date"
                    color = C["muted"]
            except Exception:
                msg = f"v{__version__}"
                color = C["muted"]
            self.after(0, lambda: self._status.show(msg, color))
        threading.Thread(target=_do_check, daemon=True).start()


# ══════════════════════════════════════════════════════════════════════════════
#  ENTRY POINT
# ══════════════════════════════════════════════════════════════════════════════

def main():
    # Auto-elevate to Administrator on launch (required to force most game
    # windows). The elevated child re-runs this script; the non-elevated parent
    # exits. If elevation is cancelled/fails we still run, just without admin.
    if not _is_admin():
        _relaunch_as_admin()
        return
    app = BorderlessForcer()
    app.mainloop()


if __name__ == "__main__":
    main()
