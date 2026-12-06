using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Zoo;

/// <summary>
/// The zoo's report of what is on screen, for the autopilot's observer (testapps/README.md "Truth"): a file rewritten
/// about ten times a second, {"t": unix ms, "known": [names the app vouches for], "items": [{"name", "rect": [x, y, w, h]}]}
/// in physical screen pixels. A name in "known" but not in "items" is not on screen now. Shared by the .NET apps
/// (the Python ones have truth.py, the C++ one its own).
/// </summary>
internal sealed class TruthFile
{
    public static readonly string[] Names = new[]
    {
        "File", "Exit", "View", "Show panel", "Hide panel", "Settings", "Tools", "Notice", "Apply", "Name box",
        "Enable sound", "Small", "Large", "Low", "Medium", "High", "General", "Advanced", "Right-click here", "Copy",
        "Paste", "Delete", "Documents", "Report.txt", "Notes.txt", "Pictures", "Photo.png", "Dark mode", "OK", "Cancel", "Close",
    }.Concat(Enumerable.Range(1, 30).Select(i => "Item " + i)).ToArray();

    private readonly string _path;
    private readonly HashSet<string> _known = new(Names);
    private readonly HashSet<string> _unvouched = new();

    private TruthFile(string path, string[] unknown)
    {
        _path = path;
        _known.ExceptWith(unknown);
        _unvouched.UnionWith(unknown);
    }

    /// <summary>The file named after --truth, or none. unknown: names the app cannot vouch for (shown by a part it
    /// does not see into: a web page's native drop-down list).</summary>
    public static TruthFile? From(string[] args, params string[] unknown)
    {
        int i = Array.IndexOf(args, "--truth");
        return i >= 0 && i + 1 < args.Length ? new TruthFile(args[i + 1], unknown) : null;
    }

    /// <summary>What a person sees now: (name, x, y, w, h) in physical screen px.</summary>
    public void Write(IEnumerable<(string name, double x, double y, double w, double h)> items)
    {
        var list = new List<object>();
        foreach (var (raw, x, y, w, h) in items)
        {
            var name = (raw ?? "").Replace("&", "").Replace("_", "").Trim();
            if (name.Length == 0 || w <= 0 || h <= 0) continue;
            if (!_unvouched.Contains(name)) _known.Add(name);
            list.Add(new { name, rect = new[] { (int)Math.Round(x), (int)Math.Round(y), (int)Math.Round(w), (int)Math.Round(h) } });
        }
        var json = JsonSerializer.Serialize(new { t = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), known = _known.OrderBy(n => n), items = list });
        try
        {
            File.WriteAllText(_path + ".tmp", json);
            File.Move(_path + ".tmp", _path, overwrite: true);
        }
        catch (IOException) { }          // the reader has it open this moment: the next write gets through
        catch (UnauthorizedAccessException) { }
    }

    // ---------------------------------------------------------------- whose window is on top at a point

    private delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc f, IntPtr l);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr h, uint flags);
    [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT p);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr h, int attr, out RECT r, int size);

    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int L, T, R, B; }
    [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }

    private static readonly uint Pid = (uint)Environment.ProcessId;

    /// <summary>The app's own top-level window that is on top at a screen point (its dialogs, tool windows and open
    /// menus stand over its main window), or zero. Windows of other programs are not counted.</summary>
    public static IntPtr TopOwnWindowAt(int x, int y)
    {
        IntPtr found = IntPtr.Zero;
        EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h) || IsIconic(h)) return true;
            GetWindowThreadProcessId(h, out var pid);
            if (pid != Pid) return true;
            // the frame a person sees, not the invisible resize border round it
            if (DwmGetWindowAttribute(h, 9, out var r, Marshal.SizeOf<RECT>()) != 0) GetWindowRect(h, out r);
            if (x >= r.L && x < r.R && y >= r.T && y < r.B) { found = h; return false; }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    /// <summary>Is the window holding h the one on top at (x, y)?</summary>
    public static bool OnTop(IntPtr h, double x, double y)
    {
        var top = TopOwnWindowAt((int)x, (int)y);
        return top != IntPtr.Zero && GetAncestor(top, 2) == GetAncestor(h, 2);
    }
}
