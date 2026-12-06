"""The zoo's report of what is on screen (for the autopilot's observer, testapps/README.md "Truth"): a file rewritten
about ten times a second, {"t": unix ms, "known": [names the app vouches for], "items": [{"name", "rect": [x, y, w, h]}]}
in physical screen pixels. A name in "known" but not in "items" is not on screen now — hidden, scrolled away, covered
by a box of the app's own. Shared by the Python apps; Windows' own menus are read here too (Tk draws none itself)."""
import ctypes
import json
import os
import time
from ctypes import wintypes

user32 = ctypes.WinDLL("user32", use_last_error=True)
MN_GETHMENU = 0x01E1
# 64-bit handles: without the types ctypes cuts them to an int
user32.SendMessageW.restype = ctypes.c_ssize_t
user32.SendMessageW.argtypes = (wintypes.HWND, wintypes.UINT, wintypes.WPARAM, wintypes.LPARAM)
user32.GetMenu.restype = ctypes.c_void_p
user32.GetMenu.argtypes = (wintypes.HWND,)
user32.GetMenuItemCount.argtypes = (ctypes.c_void_p,)
user32.GetMenuStringW.argtypes = (ctypes.c_void_p, wintypes.UINT, wintypes.LPWSTR, ctypes.c_int, wintypes.UINT)
user32.GetMenuItemRect.argtypes = (wintypes.HWND, ctypes.c_void_p, wintypes.UINT, ctypes.POINTER(wintypes.RECT))
user32.GetClassNameW.argtypes = (wintypes.HWND, wintypes.LPWSTR, ctypes.c_int)
user32.IsWindowVisible.argtypes = (wintypes.HWND,)
user32.GetWindowThreadProcessId.argtypes = (wintypes.HWND, ctypes.POINTER(wintypes.DWORD))
user32.ClientToScreen.argtypes = (wintypes.HWND, ctypes.POINTER(wintypes.POINT))


class Truth:
    def __init__(self, path, known):
        self.path = path
        self.known = set(known)

    def write(self, items):
        """items: (name, (x, y, w, h)) pairs, physical screen px, only what a person can see now."""
        out = []
        for name, r in items:
            name = (name or "").replace("&", "").strip()
            if not name or r is None or r[2] <= 0 or r[3] <= 0:
                continue
            self.known.add(name)
            out.append({"name": name, "rect": [int(round(v)) for v in r]})
        data = json.dumps({"t": int(time.time() * 1000), "known": sorted(self.known), "items": out})
        tmp = self.path + ".tmp"
        try:
            with open(tmp, "w", encoding="utf-8") as f:
                f.write(data)
            os.replace(tmp, self.path)
        except OSError:
            pass   # the reader has it open this moment: the next write gets through


def truth_path(args):
    """The file named after --truth, or None."""
    if "--truth" in args:
        i = args.index("--truth")
        if i + 1 < len(args):
            return args[i + 1]
    return None


def client_origin(hwnd):
    """Where a window's inside starts on screen, physical px."""
    p = wintypes.POINT(0, 0)
    user32.ClientToScreen(hwnd, ctypes.byref(p))
    return p.x, p.y


def _menu_items(hwnd, hmenu, labels=None):
    """labels: count -> the item names of the app's menu with that many items, for menus whose items have no text of
    their own (Tk draws its items itself: owner-drawn, no string for Windows to give)."""
    out = []
    n = user32.GetMenuItemCount(hmenu)
    buf = ctypes.create_unicode_buffer(256)
    for i in range(max(0, n)):
        if user32.GetMenuStringW(hmenu, i, buf, 256, 0x400) <= 0:   # MF_BYPOSITION
            known = (labels or {}).get(n)
            if not known or i >= len(known) or not known[i]:
                continue
            buf.value = known[i]
        r = wintypes.RECT()
        if user32.GetMenuItemRect(hwnd, hmenu, i, ctypes.byref(r)):
            out.append((buf.value.split("\t")[0], (r.left, r.top, r.right - r.left, r.bottom - r.top)))
    return out


def native_menus(menubar_hwnd=None, labels=None):
    """Windows' own menus of this process: the menu bar of a window, and every menu open now (#32768 windows)."""
    out = []
    if menubar_hwnd:
        bar = user32.GetMenu(menubar_hwnd)
        if bar:
            out += _menu_items(menubar_hwnd, bar)
    pid = os.getpid()
    found = []

    @ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HWND, wintypes.LPARAM)
    def each(h, _):
        cls = ctypes.create_unicode_buffer(32)
        user32.GetClassNameW(h, cls, 32)
        if cls.value == "#32768" and user32.IsWindowVisible(h):
            p = wintypes.DWORD()
            user32.GetWindowThreadProcessId(h, ctypes.byref(p))
            if p.value == pid:
                found.append(h)
        return True
    user32.EnumWindows(each, 0)
    for h in found:
        m = user32.SendMessageW(h, MN_GETHMENU, 0, 0)
        if m:
            out += _menu_items(None, m, labels)
    return out
