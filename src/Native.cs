using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;

namespace TutorialOverlay;

/// <summary>Win32 interop. Everything here works in physical pixels (process is Per-Monitor-V2 aware).</summary>
internal static class Native
{
    public const int WS_POPUP = unchecked((int)0x80000000);
    public const int WS_EX_LAYERED = 0x00080000;
    public const int WS_EX_TRANSPARENT = 0x00000020;
    public const int WS_EX_TOOLWINDOW = 0x00000080;
    public const int WS_EX_NOACTIVATE = 0x08000000;
    public const int WS_EX_TOPMOST = 0x00000008;

    public const int WH_MOUSE_LL = 14;
    public const int WM_LBUTTONDOWN = 0x0201, WM_RBUTTONDOWN = 0x0204, WM_MBUTTONDOWN = 0x0207;
    public const int WM_MOUSEACTIVATE = 0x0021, MA_NOACTIVATE = 3;
    public const int WM_HOTKEY = 0x0312;
    public const int WM_QUIT = 0x0012;
    public const int LLMHF_INJECTED = 0x01;

    public const uint GA_ROOT = 2, GA_ROOTOWNER = 3;
    public const int GWL_STYLE = -16, WS_CAPTION = 0x00C00000;
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] public static extern int GetWindowLong(IntPtr hwnd, int index);
    public const int SW_HIDE = 0, SW_SHOWNOACTIVATE = 4;
    public const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOACTIVATE = 0x10, SWP_SHOWWINDOW = 0x40, SWP_NOCOPYBITS = 0x100;
    public static readonly IntPtr HWND_TOPMOST = new(-1);

    public const int SM_XVIRTUALSCREEN = 76, SM_YVIRTUALSCREEN = 77, SM_CXVIRTUALSCREEN = 78, SM_CYVIRTUALSCREEN = 79;
    public const int ULW_ALPHA = 2;
    public const byte AC_SRC_OVER = 0, AC_SRC_ALPHA = 1;
    public const uint WDA_EXCLUDEFROMCAPTURE = 0x11;
    public const int DWMWA_EXTENDED_FRAME_BOUNDS = 9, DWMWA_CLOAKED = 14, DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    public const uint MONITOR_DEFAULTTONEAREST = 2;
    public const uint MOD_ALT = 1, MOD_CONTROL = 2, MOD_SHIFT = 4, MOD_WIN = 8, MOD_NOREPEAT = 0x4000;
    public static readonly IntPtr DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = new(-4);

    [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; public POINT(int x, int y) { X = x; Y = y; } }
    [StructLayout(LayoutKind.Sequential)] public struct SIZE { public int cx, cy; public SIZE(int w, int h) { cx = w; cy = h; } }
    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left, Top, Right, Bottom;
        public Rectangle ToRectangle() => Rectangle.FromLTRB(Left, Top, Right, Bottom);
    }
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }
    [StructLayout(LayoutKind.Sequential)]
    public struct MSLLHOOKSTRUCT { public POINT pt; public uint mouseData, flags, time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)]
    public struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public POINT pt; }
    [StructLayout(LayoutKind.Sequential)]
    public struct BITMAPINFOHEADER
    {
        public int biSize, biWidth, biHeight; public short biPlanes, biBitCount;
        public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
    }
    [StructLayout(LayoutKind.Sequential)]
    public struct MONITORINFO { public int cbSize; public RECT rcMonitor, rcWork; public uint dwFlags; }

    public delegate IntPtr LowLevelProc(int nCode, IntPtr wParam, IntPtr lParam);
    public delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)] public static extern IntPtr SetWindowsHookEx(int idHook, LowLevelProc fn, IntPtr hMod, uint threadId);
    [DllImport("user32.dll")] public static extern bool UnhookWindowsHookEx(IntPtr hhk);
    [DllImport("user32.dll")] public static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] public static extern int GetMessage(out MSG msg, IntPtr hwnd, uint min, uint max);
    [DllImport("user32.dll")] public static extern bool PostThreadMessage(uint threadId, uint msg, IntPtr w, IntPtr l);
    [DllImport("kernel32.dll")] public static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll")] public static extern IntPtr GetStdHandle(int which);
    [DllImport("kernel32.dll")] public static extern uint GetFileType(IntPtr h);
    [DllImport("kernel32.dll")] public static extern bool AttachConsole(int pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr GetModuleHandle(string? name);

    [DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(POINT pt);
    [DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out int pid);
    [DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);
    public const uint GW_OWNER = 4;
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hwnd, out RECT r);
    [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr hwnd, out RECT r);
    [DllImport("user32.dll")] public static extern bool ClientToScreen(IntPtr hwnd, ref POINT p);
    [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool IsWindowEnabled(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumWindowsProc fn, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr hwnd, StringBuilder sb, int max);
    [DllImport("user32.dll")] public static extern int GetWindowTextLength(IntPtr hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr hwnd, StringBuilder sb, int max);
    [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] public static extern short GetAsyncKeyState(int vk);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();

    [StructLayout(LayoutKind.Sequential)] private struct LASTINPUTINFO { public uint cbSize, dwTime; }
    [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LASTINPUTINFO info);

    /// <summary>The tick (Environment.TickCount) of the user's last input on any device; false if Windows does not say.</summary>
    public static bool LastInputTick(out int tick)
    {
        var li = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        bool ok = GetLastInputInfo(ref li);
        tick = (int)li.dwTime;
        return ok;
    }

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize,
        IntPtr hdcSrc, ref POINT pptSrc, int crKey, ref BLENDFUNCTION pblend, int dwFlags);
    /// <summary>
    /// Shows <paramref name="bmp"/> (32-bit, with alpha) as the layered window's content, at <paramref name="rect"/>:
    /// the place, the size and the picture change together, so no frame ever shows one without the other.
    /// </summary>
    public static void PresentLayered(IntPtr hwnd, Bitmap bmp, Rectangle rect)
    {
        var screen = GetDC(IntPtr.Zero);
        var mem = CreateCompatibleDC(screen);
        var hbmp = bmp.GetHbitmap(Color.FromArgb(0));
        var old = SelectObject(mem, hbmp);
        try
        {
            var dst = new POINT(rect.X, rect.Y);
            var size = new SIZE(rect.Width, rect.Height);
            var src = new POINT(0, 0);
            var blend = new BLENDFUNCTION { BlendOp = AC_SRC_OVER, SourceConstantAlpha = 255, AlphaFormat = AC_SRC_ALPHA };
            UpdateLayeredWindow(hwnd, screen, ref dst, ref size, mem, ref src, 0, ref blend, ULW_ALPHA);
        }
        finally
        {
            SelectObject(mem, old);
            DeleteObject(hbmp);
            DeleteDC(mem);
            ReleaseDC(IntPtr.Zero, screen);
        }
    }

    [DllImport("user32.dll")] private static extern IntPtr BeginDeferWindowPos(int n);
    [DllImport("user32.dll")] private static extern IntPtr DeferWindowPos(IntPtr hdwp, IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern bool EndDeferWindowPos(IntPtr hdwp);

    /// <summary>
    /// Puts windows on top of the topmost band, the last one highest, as one change: the screen never shows an
    /// in-between order (raising them one call at a time briefly had the marks' canvas above the step card).
    /// </summary>
    public static void RaiseTogether(IReadOnlyList<(IntPtr hwnd, uint flags)> bottomToTop)
    {
        const uint f = SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE;
        var hdwp = BeginDeferWindowPos(bottomToTop.Count);
        foreach (var (h, extra) in bottomToTop)
        {
            if (hdwp == IntPtr.Zero) break;
            hdwp = DeferWindowPos(hdwp, h, HWND_TOPMOST, 0, 0, 0, 0, f | extra);
        }
        if (hdwp != IntPtr.Zero && EndDeferWindowPos(hdwp)) return;
        // the batch failed (a window went meanwhile): one at a time, still bottom to top
        foreach (var (h, extra) in bottomToTop) SetWindowPos(h, HWND_TOPMOST, 0, 0, 0, 0, f | extra);
    }

    [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hwnd, int cmd);
    [DllImport("user32.dll")] public static extern int GetSystemMetrics(int idx);
    [DllImport("user32.dll")] public static extern bool RegisterHotKey(IntPtr hwnd, int id, uint mods, uint vk);
    [DllImport("user32.dll")] public static extern bool UnregisterHotKey(IntPtr hwnd, int id);
    [DllImport("user32.dll")] public static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);
    [DllImport("user32.dll")] public static extern IntPtr MonitorFromPoint(POINT pt, uint flags);
    [DllImport("user32.dll")] public static extern bool GetMonitorInfo(IntPtr hmon, ref MONITORINFO mi);
    [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr ctx);
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("shcore.dll")] public static extern int GetDpiForMonitor(IntPtr hmon, int type, out uint dpiX, out uint dpiY);

    [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] public static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] public static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFOHEADER bmi, uint usage, out IntPtr bits, IntPtr section, uint offset);

    [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out RECT value, int size);
    [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out int value, int size);
    [DllImport("dwmapi.dll")] public static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    // ---- helpers ----

    public static string WindowTitle(IntPtr h)
    {
        int n = GetWindowTextLength(h);
        if (n <= 0) return "";
        var sb = new StringBuilder(n + 1);
        GetWindowText(h, sb, sb.Capacity);
        return sb.ToString();
    }

    public static string ClassName(IntPtr h)
    {
        var sb = new StringBuilder(256);
        GetClassName(h, sb, sb.Capacity);
        return sb.ToString();
    }

    public static int ProcessId(IntPtr h) { GetWindowThreadProcessId(h, out int pid); return pid; }

    public static bool IsCloaked(IntPtr h) =>
        DwmGetWindowAttribute(h, DWMWA_CLOAKED, out int c, 4) == 0 && c != 0;

    /// <summary>Visible frame (without the invisible resize borders of Win10/11).</summary>
    public static Rectangle FrameRect(IntPtr h)
    {
        if (DwmGetWindowAttribute(h, DWMWA_EXTENDED_FRAME_BOUNDS, out RECT r, Marshal.SizeOf<RECT>()) == 0 && r.Right > r.Left)
            return r.ToRectangle();
        GetWindowRect(h, out r);
        return r.ToRectangle();
    }

    public static Rectangle ClientScreenRect(IntPtr h)
    {
        GetClientRect(h, out RECT r);
        var p = new POINT(0, 0);
        ClientToScreen(h, ref p);
        return new Rectangle(p.X, p.Y, r.Right - r.Left, r.Bottom - r.Top);
    }

    public static Rectangle VirtualScreen() => new(
        GetSystemMetrics(SM_XVIRTUALSCREEN), GetSystemMetrics(SM_YVIRTUALSCREEN),
        GetSystemMetrics(SM_CXVIRTUALSCREEN), GetSystemMetrics(SM_CYVIRTUALSCREEN));

    public static IntPtr MonitorAt(PointF p) => MonitorFromPoint(new POINT((int)p.X, (int)p.Y), MONITOR_DEFAULTTONEAREST);

    public static float ScaleAt(PointF p)
    {
        try
        {
            if (GetDpiForMonitor(MonitorAt(p), 0, out uint dx, out _) == 0 && dx > 0) return dx / 96f;
        }
        catch { }
        return 1f;
    }

    public static Rectangle WorkAreaAt(PointF p)
    {
        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        GetMonitorInfo(MonitorAt(p), ref mi);
        return mi.rcWork.ToRectangle();
    }

    public static Rectangle MonitorRectAt(PointF p)
    {
        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        GetMonitorInfo(MonitorAt(p), ref mi);
        return mi.rcMonitor.ToRectangle();
    }

    /// <summary>Process id of the top-level window under a screen point (and of the child window itself).</summary>
    public static (IntPtr root, int rootPid, int childPid) HitWindow(PointF p)
    {
        var h = WindowFromPoint(new POINT((int)Math.Round(p.X), (int)Math.Round(p.Y)));
        if (h == IntPtr.Zero) return (IntPtr.Zero, 0, 0);
        var root = GetAncestor(h, GA_ROOT);
        if (root == IntPtr.Zero) root = h;
        return (root, ProcessId(root), ProcessId(h));
    }

    // ---- power throttling: Windows 11 slows background threads ("efficiency mode", EcoQoS); a low-level hook that
    // answers late is removed without notice, so the hook thread opts out (it sleeps in GetMessage: it costs nothing).

    [StructLayout(LayoutKind.Sequential)]
    private struct POWER_THROTTLING_STATE { public uint Version, ControlMask, StateMask; }

    [DllImport("kernel32.dll")] private static extern bool SetThreadInformation(IntPtr thread, int cls, ref POWER_THROTTLING_STATE info, int size);
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentThread();

    private const int ThreadPowerThrottling = 3;
    private const uint THROTTLING_EXECUTION_SPEED = 0x1;

    /// <summary>Opts the calling thread out of power throttling.</summary>
    public static void NoPowerThrottlingForThisThread()
    {
        var s = new POWER_THROTTLING_STATE { Version = 1, ControlMask = THROTTLING_EXECUTION_SPEED, StateMask = 0 };
        if (!SetThreadInformation(GetCurrentThread(), ThreadPowerThrottling, ref s, Marshal.SizeOf<POWER_THROTTLING_STATE>()))
            Log.Debug("power throttling opt-out (thread) not applied: " + Marshal.GetLastWin32Error());
    }

    // ---- integrity levels: UIPI keeps a process from hooking or automating windows of a higher one

    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] private static extern bool TerminateProcess(IntPtr process, uint exitCode);

    /// <summary>
    /// Ends this process at once, without unloading its libraries. A normal exit unloads UI Automation, which may
    /// wait for an app that no longer answers: the server had said "exit", removed its icon and its server.json,
    /// and then stayed in memory for good.
    /// </summary>
    public static void EndNow(int code) => TerminateProcess(GetCurrentProcess(), (uint)code);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool GetTokenInformation(IntPtr token, int cls, IntPtr info, int len, out int needed);
    [DllImport("advapi32.dll")] private static extern IntPtr GetSidSubAuthorityCount(IntPtr sid);
    [DllImport("advapi32.dll")] private static extern IntPtr GetSidSubAuthority(IntPtr sid, uint index);

    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000, TOKEN_QUERY = 0x0008;
    private const int TokenIntegrityLevel = 25, ERROR_ACCESS_DENIED = 5;

    [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(IntPtr h, uint ms);
    private const uint SYNCHRONIZE = 0x00100000, WAIT_TIMEOUT = 0x102;

    /// <summary>The process is still running (two cheap system calls, no process list).</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_BASIC_INFORMATION
    {
        public IntPtr ExitStatus, PebBaseAddress, AffinityMask, BasePriority, UniqueProcessId, InheritedFromUniqueProcessId;
    }
    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(IntPtr process, int infoClass, ref PROCESS_BASIC_INFORMATION info, int size, out int returned);
    private static readonly Dictionary<int, int> ParentPids = new();

    /// <summary>The process that started <paramref name="pid"/> (0 when unknown). Kept: a parent does not change.</summary>
    public static int ParentPid(int pid)
    {
        lock (ParentPids) if (ParentPids.TryGetValue(pid, out var known)) return known;
        int parent = 0;
        var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h != IntPtr.Zero)
            try
            {
                var info = new PROCESS_BASIC_INFORMATION();
                if (NtQueryInformationProcess(h, 0, ref info, Marshal.SizeOf<PROCESS_BASIC_INFORMATION>(), out _) == 0)
                    parent = (int)info.InheritedFromUniqueProcessId;
            }
            finally { CloseHandle(h); }
        lock (ParentPids)
        {
            if (ParentPids.Count > 512) ParentPids.Clear();
            ParentPids[pid] = parent;
        }
        return parent;
    }

    /// <summary>
    /// <paramref name="pid"/> is <paramref name="app"/> or a process it started (up to three levels down): the page of
    /// an app built on WebView2 or Electron is drawn by its own child processes.
    /// </summary>
    public static bool SameAppProcess(int pid, int app) => SameAppProcessAny(pid, new[] { app });

    /// <summary><see cref="SameAppProcess"/> for an app that runs as several processes.</summary>
    public static bool SameAppProcessAny(int pid, int[] apps)
    {
        for (int i = 0; i < 4 && pid > 4; i++, pid = ParentPid(pid))
            if (Array.IndexOf(apps, pid) >= 0) return true;
        return false;
    }

    public static bool ProcessAlive(int pid)
    {
        var h = OpenProcess(SYNCHRONIZE, false, pid);
        if (h == IntPtr.Zero) return Marshal.GetLastWin32Error() == ERROR_ACCESS_DENIED;   // exists, just not ours to open
        try { return WaitForSingleObject(h, 0) == WAIT_TIMEOUT; }
        finally { CloseHandle(h); }
    }

    private static int? _ownLevel;
    private static readonly Dictionary<int, (bool above, long at)> AboveCache = new();

    /// <summary>Integrity level RID of a process (0x2000 medium, 0x3000 high = "as administrator"); -1 = may not look, null = unknown.</summary>
    private static int? IntegrityLevel(IntPtr process)
    {
        if (!OpenProcessToken(process, TOKEN_QUERY, out var token))
            return Marshal.GetLastWin32Error() == ERROR_ACCESS_DENIED ? -1 : null;
        try
        {
            GetTokenInformation(token, TokenIntegrityLevel, IntPtr.Zero, 0, out int len);
            if (len <= 0) return null;
            var buf = Marshal.AllocHGlobal(len);
            try
            {
                if (!GetTokenInformation(token, TokenIntegrityLevel, buf, len, out _)) return null;
                var sid = Marshal.ReadIntPtr(buf);   // TOKEN_MANDATORY_LABEL.Label.Sid
                int count = Marshal.ReadByte(GetSidSubAuthorityCount(sid));
                return count == 0 ? null : Marshal.ReadInt32(GetSidSubAuthority(sid, (uint)(count - 1)));
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        finally { CloseHandle(token); }
    }

    /// <summary>
    /// The process runs at a higher integrity level than we do (typically "Run as administrator" while we do not):
    /// our input hooks see none of its input and UI Automation sees little of it. Cached for 10 s per PID.
    /// </summary>
    public static bool IsAboveUs(int pid)
    {
        if (pid <= 0 || pid == Environment.ProcessId) return false;
        long now = Environment.TickCount64;
        lock (AboveCache)
            if (AboveCache.TryGetValue(pid, out var c) && now - c.at < 10000) return c.above;
        _ownLevel ??= IntegrityLevel(GetCurrentProcess()) ?? 0x2000;
        bool above = false;
        var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) above = Marshal.GetLastWin32Error() == ERROR_ACCESS_DENIED && _ownLevel < 0x3000;
        else
        {
            try
            {
                var lvl = IntegrityLevel(h);
                above = lvl == -1 ? _ownLevel < 0x3000 : lvl is int l && l > _ownLevel;
            }
            finally { CloseHandle(h); }
        }
        lock (AboveCache)
        {
            if (AboveCache.Count > 256) AboveCache.Clear();
            AboveCache[pid] = (above, now);
        }
        return above;
    }
}
