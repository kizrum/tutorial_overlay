using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Windows.Automation;
using UiaCondition = System.Windows.Automation.Condition;

namespace TutorialOverlay;

internal sealed record TopWindow(IntPtr Hwnd, int Pid, string Title, string Class, Rectangle Frame);

internal sealed record AnchorResult(bool Found, IntPtr Root, RectangleF? Rel, int[] Pids, string Reason, DateTime At, string? Value = null)
{
    public static AnchorResult Missing(string reason, int[] pids) => new(false, IntPtr.Zero, null, pids, reason, DateTime.UtcNow);
}

/// <summary>
/// Background (MTA) thread that resolves anchors to window handles and UIA rectangles.
/// UIA can be slow, so the UI thread never calls it: it reads the latest <see cref="AnchorResult"/>
/// and adds the window's *current* position, which keeps marks glued to a window being dragged.
/// </summary>
internal static class Resolver
{
    private sealed class Cached
    {
        public AutomationElement? Element;
        public IntPtr Root;
        public DateTime LastSearch;
        public DateTime NextSearch;
        public int Misses;
    }

    private static readonly ConcurrentDictionary<string, AnchorResult> Results = new();
    private static readonly Dictionary<string, Cached> Cache = new();
    private static volatile AnchorSpec[] _wanted = Array.Empty<AnchorSpec>();
    private static volatile string[] _watchedProcesses = Array.Empty<string>();
    private static readonly AutoResetEvent Wake = new(false);
    private static Thread? _thread;
    private static volatile bool _stop;
    private static readonly Dictionary<IntPtr, TopWindow> KnownWindows = new();
    private static bool _windowsBaseline;
    private static string _watchKey = "";
    private static readonly int OwnPid = Environment.ProcessId;

    /// <summary>
    /// The watched apps' secondary top-level windows (context menus, dialogs, detached plugin windows):
    /// everything but each process's largest window. The step card keeps out of their way.
    /// </summary>
    public static volatile TopWindow[] Popups = Array.Empty<TopWindow>();

    /// <summary>When each watched window was first seen (MinValue: already open when watching began).</summary>
    public static readonly System.Collections.Concurrent.ConcurrentDictionary<IntPtr, DateTime> Since = new();
    private const int FreshWindowSec = 10;

    public static void Start()
    {
        _thread = new Thread(Loop) { IsBackground = true, Name = "anchor-resolver" };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
        // windows are tracked on a thread of their own: a UIA call into a slow app (Chromium's tree while a menu
        // opens) can block the resolver for half a minute, and window_opened / the popups searched for text must
        // not wait for it
        new Thread(WindowLoop) { IsBackground = true, Name = "window-tracker" }.Start();
    }

    private static void WindowLoop()
    {
        while (!_stop)
        {
            try
            {
                var windows = EnumTopWindows();
                _recent = (windows, Environment.TickCount64);
                TrackWindows(windows, new Dictionary<string, int[]>(StringComparer.OrdinalIgnoreCase));
            }
            catch (Exception e) { Log.Warn("window tracker: " + e.Message); }
            Thread.Sleep(140);
        }
    }

    public static void Stop() { _stop = true; Wake.Set(); }

    public static void SetWanted(IEnumerable<AnchorSpec> anchors, IEnumerable<string> processes)
    {
        var list = anchors.Where(a => !a.IsScreen).GroupBy(a => a.Key).Select(g => g.First()).ToArray();
        bool changed = list.Length != _wanted.Length || list.Any(a => !Results.ContainsKey(a.Key));
        _wanted = list;
        _watchedProcesses = processes.Concat(list.Select(a => a.Process).OfType<string>())
            .Select(p => p.ToLowerInvariant()).Distinct().ToArray();
        if (changed) Wake.Set();
    }

    public static AnchorResult? Get(string key) => Results.TryGetValue(key, out var r) ? r : null;

    private static void Loop()
    {
        while (!_stop)
        {
            try { Cycle(); }
            catch (Exception e) { Log.Warn("resolver: " + e.Message); }
            Wake.WaitOne(140);
        }
    }

    private static readonly Dictionary<string, DateTime> LastFlip = new();

    private static readonly ConcurrentDictionary<string, (System.Threading.Tasks.Task<AnchorResult> task, long since)> InFlight = new();
    private const int CycleWaitMs = 300, NotAnsweringMs = 8000;

    /// <summary>
    /// An anchor with a UIA path, resolved on a worker: an app that stops answering UI Automation (Steam while its
    /// menu is open, for half a minute) holds up only its own anchors, not the others. Null while the app is still
    /// being waited for; an anchor never answered within <see cref="NotAnsweringMs"/> is "not answering" (the card says so).
    /// </summary>
    private static AnchorResult? ResolveInCycle(AnchorSpec a, List<TopWindow> windows)
    {
        var job = InFlight.GetOrAdd(a.Key, _ => (System.Threading.Tasks.Task.Factory.StartNew(() =>
            Resolve(a, windows, new Dictionary<string, int[]>(StringComparer.OrdinalIgnoreCase), useCache: true),
            System.Threading.CancellationToken.None, System.Threading.Tasks.TaskCreationOptions.LongRunning,
            System.Threading.Tasks.TaskScheduler.Default), Environment.TickCount64));   // a thread of its own: a hung call must not starve the pool
        if (job.task.Wait(CycleWaitMs))
        {
            InFlight.TryRemove(a.Key, out _);
            if (job.task.IsFaulted) return AnchorResult.Missing("error: " + job.task.Exception?.InnerException?.Message, Array.Empty<int>());
            // a "not found" is as old as the walk that gave it: Steam's walk takes seconds, and one begun before its
            // menu opened ended after, looking fresh — the card said "can't find the element" over the open menu
            var res = job.task.Result;
            // (a miss repeated from the last walk, while searches back off, keeps that walk's older time)
            var began = DateTime.UtcNow.AddMilliseconds(job.since - Environment.TickCount64);
            return res.Found || res.At <= began ? res : res with { At = began };
        }
        // a slow app (Steam takes 2-4 s per walk) is not a silent one: what was found last stays until the answer
        // comes; only an anchor never answered for that long is "not answering"
        return Get(a.Key) == null && Environment.TickCount64 - job.since >= NotAnsweringMs ? AnchorResult.Missing("not answering", Array.Empty<int>()) : null;
    }

    private static void Cycle()
    {
        var wanted = _wanted;
        var pidCache = new Dictionary<string, int[]>(StringComparer.OrdinalIgnoreCase);
        var windows = EnumTopWindows();
        _recent = (windows, Environment.TickCount64);
        var liveKeys = new HashSet<string>();

        foreach (var a in wanted)
        {
            liveKeys.Add(a.Key);
            AnchorResult? got;
            try { got = a.Path.Count == 0 ? Resolve(a, windows, pidCache, useCache: true) : ResolveInCycle(a, windows); }
            catch (Exception e) { got = AnchorResult.Missing("error: " + e.Message, Array.Empty<int>()); }
            // still waiting on the app: keep what was known — unless that was a window gone since (the settings window
            // of the previous lesson, the main window of a Steam restarted): "closed" made the target missing for as
            // long as Steam's walk took, while the window it is in stood open. Until the answer: still looking
            if (got == null && Get(a.Key) is { Found: true } known && !Native.IsWindow(known.Root))
                got = AnchorResult.Missing("resolving", known.Pids);
            if (got == null) continue;
            var r = got;
            var prev = Get(a.Key);
            Results[a.Key] = r;
            // at most one found/lost per anchor in 3 s: scrolling a virtualised list back and forth makes elements
            // come and go many times, and every event lands in the agent's context
            if (prev != null && prev.Found != r.Found && (a.Path.Count > 0 || a.Window != null || a.Title != null)
                && (!LastFlip.TryGetValue(a.Key, out var at) || (DateTime.UtcNow - at).TotalSeconds >= 3))
            {
                LastFlip[a.Key] = DateTime.UtcNow;
                Events.Emit(r.Found ? "anchor_found" : "anchor_lost", new() { ["anchor"] = a.Describe(), ["reason"] = r.Reason });
            }
            if (a.Read != null && prev != null && r.Found && prev.Value != r.Value)
                Events.Emit("uia_changed", new() { ["anchor"] = a.Describe(), ["property"] = a.Read, ["value"] = r.Value, ["was"] = prev.Value });
        }
        foreach (var k in Results.Keys.Where(k => !liveKeys.Contains(k)).ToList()) Results.TryRemove(k, out _);
        lock (Cache) foreach (var k in Cache.Keys.Where(k => !liveKeys.Contains(k)).ToList()) Cache.Remove(k);

    }

    /// <summary>Emit window_opened / window_closed for top-level windows of watched processes.</summary>
    private static void TrackWindows(List<TopWindow> windows, Dictionary<string, int[]> pidCache)
    {
        var procs = _watchedProcesses;
        var key = string.Join(",", procs);
        if (key != _watchKey) { _watchKey = key; _windowsBaseline = false; KnownWindows.Clear(); Since.Clear(); }
        if (procs.Length == 0) { Popups = Array.Empty<TopWindow>(); return; }
        var pids = new Dictionary<int, string>();
        foreach (var p in procs) foreach (var pid in Pids(p, pidCache)) pids[pid] = p;
        var now = windows.Where(w => pids.ContainsKey(w.Pid) && w.Frame.Width > 1 && w.Frame.Height > 1).ToDictionary(w => w.Hwnd);
        if (_windowsBaseline)
        {
            foreach (var w in now.Values.Where(w => !KnownWindows.ContainsKey(w.Hwnd)))
                Events.Emit("window_opened", WinJson(w, pids[w.Pid]));
            foreach (var w in KnownWindows.Values.Where(w => !now.ContainsKey(w.Hwnd)))
                Events.Emit("window_closed", WinJson(w, pids.GetValueOrDefault(w.Pid, "?")));
        }
        foreach (var h in now.Keys) if (!Since.ContainsKey(h)) Since[h] = _windowsBaseline ? DateTime.UtcNow : DateTime.MinValue;
        foreach (var h in Since.Keys) if (!now.ContainsKey(h)) Since.TryRemove(h, out _);
        KnownWindows.Clear();
        foreach (var kv in now) KnownWindows[kv.Key] = kv.Value;
        _windowsBaseline = true;
        Popups = now.Values.GroupBy(w => w.Pid)
            .SelectMany(g => g.OrderByDescending(w => (long)w.Frame.Width * w.Frame.Height).Where((w, i) => i > 0 || Resolver.Lent(w.Hwnd, w.Pid)))
            .Where(w => !Native.IsIconic(w.Hwnd))
            .ToArray();
    }

    private static System.Text.Json.Nodes.JsonObject WinJson(TopWindow w, string proc) => new()
    {
        ["hwnd"] = $"0x{w.Hwnd.ToInt64():X}", ["title"] = w.Title, ["class"] = w.Class, ["process"] = proc, ["rect"] = J.RectJson(w.Frame),
    };

    // ---------------- resolution ----------------

    private static readonly Dictionary<string, (int[] pids, long at)> PidCache = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Process lists are re-read at most this often (enumerating all processes is the costly part of a cycle).</summary>
    private const int PidTtlMs = 1000;

    public static int[] Pids(string process, Dictionary<string, int[]>? cache = null)
    {
        if (cache != null && cache.TryGetValue(process, out var c)) return c;
        long now = Environment.TickCount64;
        int[] res;
        lock (PidCache)
            if (PidCache.TryGetValue(process, out var pc) && now - pc.at < PidTtlMs && pc.pids.All(AliveCheap))
            {
                if (cache != null) cache[process] = pc.pids;
                return pc.pids;
            }
        try
        {
            var ps = Process.GetProcessesByName(process);
            res = ps.Select(p => p.Id).ToArray();
            foreach (var p in ps) p.Dispose();
            if (res.Length > 0) res = res.Concat(BrowserHelpersOf(res)).ToArray();
        }
        catch { res = Array.Empty<int>(); }
        lock (PidCache)
        {
            if (PidCache.Count > 64) PidCache.Clear();
            PidCache[process] = (res, now);
        }
        if (cache != null) cache[process] = res;
        return res;
    }

    /// <summary>
    /// Processes an embedded browser starts to draw an app's pages. A WebView2 app's drop-down list, its page and its
    /// accessibility tree are msedgewebview2.exe's: a click on the list was not the app's, and never counted.
    /// </summary>
    private static readonly string[] BrowserHelpers = { "msedgewebview2", "QtWebEngineProcess", "CefSharp.BrowserSubprocess" };

    /// <summary>The embedded-browser processes <paramref name="apps"/> started (directly or through each other).</summary>
    private static IEnumerable<int> BrowserHelpersOf(int[] apps)
    {
        var found = new List<int>();
        foreach (var name in BrowserHelpers)
        {
            Process[] ps;
            try { ps = Process.GetProcessesByName(name); } catch { continue; }
            foreach (var p in ps)
            {
                if (Native.SameAppProcessAny(p.Id, apps)) found.Add(p.Id);
                p.Dispose();
            }
        }
        return found;
    }

    /// <summary>
    /// A window owned by another process's window: a popup the app's embedded browser draws for it (a drop-down
    /// list of a WebView2 page). Never the main window of its own process, even when it is that process's biggest.
    /// </summary>
    public static bool Lent(IntPtr hwnd, int pid) =>
        Native.GetWindow(hwnd, Native.GW_OWNER) is var o && o != IntPtr.Zero && Native.ProcessId(o) != pid;

    /// <summary>A cached PID still names a live process with that id (a closed app must not linger for a second).</summary>
    private static bool AliveCheap(int pid) => Native.ProcessAlive(pid);

    public static List<TopWindow> EnumTopWindows()
    {
        var list = new List<TopWindow>();
        Native.EnumWindows((h, _) =>
        {
            try
            {
                if (!Native.IsWindowVisible(h) || Native.IsCloaked(h)) return true;
                int pid = Native.ProcessId(h);
                if (pid == OwnPid) return true;
                var cls = Native.ClassName(h);
                // a menu's drop shadow is a window of the app's process: a text "found" in it framed the whole menu
                if (cls == "SysShadow") return true;
                list.Add(new TopWindow(h, pid, Native.WindowTitle(h), cls, Native.FrameRect(h)));
            }
            catch { }
            return true;
        }, IntPtr.Zero);
        return list;
    }

    private static volatile Tuple<List<TopWindow>, long>? _recentBox;
    private static (List<TopWindow> list, long at)? _recent
    {
        set => _recentBox = value is { } v ? Tuple.Create(v.list, v.at) : null;
    }

    /// <summary>
    /// The top-level windows as the resolver last saw them, if that is at most <paramref name="maxAgeMs"/> old
    /// (it walks them every ~140 ms anyway); otherwise walked again now. Read-only: callers share the list.
    /// </summary>
    public static IReadOnlyList<TopWindow> RecentWindows(int maxAgeMs)
    {
        long now = Environment.TickCount64;
        if (_recentBox is { } r && now - r.Item2 <= maxAgeMs) return r.Item1;
        var list = EnumTopWindows();
        _recent = (list, now);
        return list;
    }

    /// <summary>Top-level windows matching an anchor's process / window title / class / top-level title (no UIA).</summary>
    public static HashSet<IntPtr> MatchingWindows(AnchorSpec a, IReadOnlyList<TopWindow>? windows = null)
    {
        int[]? pids = a.Process != null ? Pids(a.Process) : null;
        var set = new HashSet<IntPtr>();
        foreach (var w in windows ?? EnumTopWindows())
        {
            if (pids != null && !pids.Contains(w.Pid)) continue;
            if (a.Hwnd is long h && w.Hwnd != (IntPtr)h) continue;
            if (a.WindowClass != null && !w.Class.Contains(a.WindowClass, StringComparison.OrdinalIgnoreCase)) continue;
            if (a.Window != null && !w.Title.Contains(a.Window, StringComparison.OrdinalIgnoreCase)) continue;
            if (a.Title != null && !w.Title.Contains(a.Title, StringComparison.OrdinalIgnoreCase)) continue;
            if (w.Frame.Width <= 1 || w.Frame.Height <= 1) continue;
            set.Add(w.Hwnd);
        }
        return set;
    }

    /// <summary>One-shot synchronous resolution (screenshot / describe) without touching the cache.</summary>
    public static AnchorResult ResolveNow(AnchorSpec a) => Resolve(a, EnumTopWindows(), new(StringComparer.OrdinalIgnoreCase), useCache: false);

    private static readonly ConcurrentDictionary<string, System.Threading.Tasks.Task<AnchorResult>> Slow = new();

    /// <summary>
    /// <see cref="ResolveNow"/>, but given up after <paramref name="ms"/>: an app can stop answering UI Automation for
    /// a long time (Steam while its menu is open: 30 s and more per call). The call keeps running on its own thread;
    /// asking again for the same anchor waits for that one instead of starting another.
    /// </summary>
    public static AnchorResult ResolveWithin(AnchorSpec a, int ms)
    {
        var task = Slow.GetOrAdd(a.Key, _ =>
        {
            var tcs = new System.Threading.Tasks.TaskCompletionSource<AnchorResult>();
            var th = new Thread(() =>
            {
                try { tcs.SetResult(ResolveNow(a)); }
                catch (Exception e) { tcs.SetResult(AnchorResult.Missing("error: " + e.Message, Array.Empty<int>())); }
            }) { IsBackground = true, Name = "resolve-bounded" };
            th.SetApartmentState(ApartmentState.MTA);
            th.Start();
            return tcs.Task;
        });
        if (task.Wait(ms)) { Slow.TryRemove(new KeyValuePair<string, System.Threading.Tasks.Task<AnchorResult>>(a.Key, task)); return task.Result; }
        return AnchorResult.Missing($"the app did not answer UI Automation within {ms / 1000.0:0.#} s (busy: a menu or dialog open?) — validate again", Array.Empty<int>());
    }

    private static AnchorResult Resolve(AnchorSpec a, List<TopWindow> all, Dictionary<string, int[]> pidCache, bool useCache)
    {
        int[] pids = a.Process != null ? Pids(a.Process, pidCache) : Array.Empty<int>();
        if (a.Process != null && pids.Length == 0) return AnchorResult.Missing("process not running", pids);

        IEnumerable<TopWindow> cands = all;
        if (a.Hwnd is long hv) cands = cands.Where(w => w.Hwnd == (IntPtr)hv);
        if (a.Process != null) cands = cands.Where(w => pids.Contains(w.Pid));
        if (a.WindowClass != null) cands = cands.Where(w => w.Class.Contains(a.WindowClass, StringComparison.OrdinalIgnoreCase));
        if (a.Window != null) cands = cands.Where(w => w.Title.Contains(a.Window, StringComparison.OrdinalIgnoreCase));
        var wins = cands.Where(w => w.Frame.Width > 1 && w.Frame.Height > 1)
                        .OrderByDescending(w => (long)w.Frame.Width * w.Frame.Height).ToList();
        if (a.Process == null && a.Hwnd == null && wins.Count > 0)
            pids = wins.Select(w => w.Pid).Distinct().ToArray();
        // minimized windows are not "visible" for EnumTopWindows purposes but still exist: keep them as candidates
        if (wins.Count == 0 && a.Hwnd is long hv2 && Native.IsWindow((IntPtr)hv2))
            wins.Add(new TopWindow((IntPtr)hv2, Native.ProcessId((IntPtr)hv2), Native.WindowTitle((IntPtr)hv2), Native.ClassName((IntPtr)hv2), Native.FrameRect((IntPtr)hv2)));

        if (a.Title != null)
        {
            // "window or pane": a top-level window title, or (apps that draw their own UI) a Window/Pane element name
            var top = wins.FirstOrDefault(w => w.Title.Contains(a.Title, StringComparison.OrdinalIgnoreCase));
            if (top != null && a.Path.Count == 0)
                return new AnchorResult(true, top.Hwnd, null, pids.Length > 0 ? pids : new[] { top.Pid }, "window", DateTime.UtcNow, WindowValue(a, top));
            // the window itself, not a control named like it: the biggest (FL Studio has two panes of each name)
            var paneSpec = new List<ElementSpec> { new() { Name = a.Title, Role = "Window|Pane", Pick = "largest" } };
            paneSpec.AddRange(a.Path);
            return ResolvePath(a, paneSpec, a.Process == null ? wins.Where(w => w.Title.Length >= 0).ToList() : wins, pids, useCache);
        }

        if (a.Path.Count == 0)
        {
            if (wins.Count == 0) return AnchorResult.Missing(a.Window != null ? "window not found" : "no visible window", pids);
            var w = wins[0];
            return new AnchorResult(true, w.Hwnd, null, pids.Length > 0 ? pids : new[] { w.Pid }, "window", DateTime.UtcNow, WindowValue(a, w));
        }
        if (wins.Count == 0) return AnchorResult.Missing("no visible window", pids);
        // an element is looked for in a window that has just opened first (a menu, a dialog: what the user is looking
        // at), then from the biggest. A menu popup searched after a big main window waited for that window's whole UIA
        // tree (Steam: seconds), and the menu item was reported missing meanwhile
        var fresh = DateTime.UtcNow.AddSeconds(-FreshWindowSec);
        // the newest first: the main window shown a moment before its menu is fresh too
        var order = wins.OrderByDescending(w => Since.TryGetValue(w.Hwnd, out var opened) && opened >= fresh ? opened : DateTime.MinValue).ToList();
        return ResolvePath(a, a.Path, order, pids, useCache);
    }

    private static AnchorResult ResolvePath(AnchorSpec a, List<ElementSpec> path, List<TopWindow> wins, int[] pids, bool useCache)
    {
        Cached? c = null;
        if (useCache)
        {
            lock (Cache)
                if (!Cache.TryGetValue(a.Key, out c)) Cache[a.Key] = c = new Cached();
            // fast path: re-read the cached element's rectangle (one cross-process call)
            if (c.Element != null && Native.IsWindow(c.Root) && DateTime.UtcNow - c.LastSearch < TimeSpan.FromSeconds(2))
            {
                var rect = SafeRect(c.Element, cached: false);
                bool hidden = false;
                try { hidden = c.Element.Current.IsOffscreen; } catch (Exception ex) when (IsGone(ex) || ex is InvalidOperationException) { rect = null; }
                if (!hidden && rect is RectangleF r && r.Width > 0 && r.Height > 0)
                    return Found(c.Root, r, pids, a.Read != null ? ReadProperty(c.Element, a.Read) : null);
                c.Element = null;
            }
            if (c.Element == null && DateTime.UtcNow < c.NextSearch)
                return Get(a.Key) is { Found: false } prev ? prev with { Pids = pids } : AnchorResult.Missing("searching", pids);
        }

        foreach (var w in wins)
        {
            var el = FindPath(w.Hwnd, path, out var rect, out var note);
            if (el != null && rect is RectangleF r)
            {
                if (c != null) { c.Element = el; c.Root = w.Hwnd; c.LastSearch = DateTime.UtcNow; c.Misses = 0; }
                if (note != null) Notes[a.Key] = note; else Notes.TryRemove(a.Key, out _);
                return Found(w.Hwnd, r, pids, a.Read != null ? ReadProperty(el, a.Read) : null);
            }
        }
        if (c != null)
        {
            c.Misses++;
            c.NextSearch = DateTime.UtcNow.AddMilliseconds(Math.Min(250 * c.Misses, 1500));
        }
        // a minimised UWP app (Calculator) has no UI Automation tree at all: its element is missing because the
        // window is down, and the card must say "restore it", not "can't find the element"
        if (wins.FirstOrDefault(w => Native.IsIconic(w.Hwnd)) is { Hwnd: not 0 } down)
            return new AnchorResult(false, down.Hwnd, null, pids, "minimized", DateTime.UtcNow);
        return AnchorResult.Missing("element not found", pids);
    }

    private static AnchorResult Found(IntPtr root, RectangleF screenRect, int[] pids, string? value)
    {
        var frame = Native.FrameRect(root);
        var rel = new RectangleF(screenRect.X - frame.X, screenRect.Y - frame.Y, screenRect.Width, screenRect.Height);
        return new AnchorResult(true, root, rel, pids.Length > 0 ? pids : new[] { Native.ProcessId(root) }, "element", DateTime.UtcNow, value);
    }

    private static string? WindowValue(AnchorSpec a, TopWindow w) => a.Read switch
    {
        "name" or "title" => w.Title,
        "enabled" => "true",
        _ => null,
    };

    /// <summary>
    /// UIA state for "uia" conditions. Toggle/expand states are normalised to on/off/indeterminate and
    /// expanded/collapsed; booleans to true/false. Null when the element has no such pattern.
    /// </summary>
    public static string? ReadProperty(AutomationElement el, string prop)
    {
        try
        {
            switch (prop)
            {
                case "name" or "title": return el.Current.Name;
                case "enabled": return el.Current.IsEnabled ? "true" : "false";
                case "focused": return el.Current.HasKeyboardFocus ? "true" : "false";
                case "offscreen": return el.Current.IsOffscreen ? "true" : "false";
                case "value":
                    if (el.TryGetCurrentPattern(ValuePattern.Pattern, out var vp)) return ((ValuePattern)vp).Current.Value;
                    if (el.TryGetCurrentPattern(RangeValuePattern.Pattern, out var rp))
                        return ((RangeValuePattern)rp).Current.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    return null;
                case "toggle" or "checked":
                    if (!el.TryGetCurrentPattern(TogglePattern.Pattern, out var tp)) return null;
                    return ((TogglePattern)tp).Current.ToggleState switch { ToggleState.On => "on", ToggleState.Off => "off", _ => "indeterminate" };
                case "selected":
                    return el.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var sp) ? (((SelectionItemPattern)sp).Current.IsSelected ? "true" : "false") : null;
                case "expanded":
                    if (!el.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var ep)) return null;
                    return ((ExpandCollapsePattern)ep).Current.ExpandCollapseState is ExpandCollapseState.Expanded or ExpandCollapseState.PartiallyExpanded ? "expanded" : "collapsed";
                case "text":
                    if (el.TryGetCurrentPattern(TextPattern.Pattern, out var txp)) return ((TextPattern)txp).DocumentRange.GetText(4000);
                    if (el.TryGetCurrentPattern(ValuePattern.Pattern, out var vp2)) return ((ValuePattern)vp2).Current.Value;
                    return el.Current.Name;
                default: return null;
            }
        }
        catch (Exception ex) when (IsGone(ex) || ex is InvalidOperationException)
        {
            return null;
        }
    }

    // ---------------- UI Automation ----------------

    public static CacheRequest NewCacheRequest()
    {
        var cr = new CacheRequest { TreeScope = TreeScope.Element };
        cr.Add(AutomationElement.NameProperty);
        cr.Add(AutomationElement.BoundingRectangleProperty);
        cr.Add(AutomationElement.ControlTypeProperty);
        cr.Add(AutomationElement.AutomationIdProperty);
        cr.Add(AutomationElement.ClassNameProperty);
        cr.Add(AutomationElement.IsOffscreenProperty);
        return cr;
    }

    public sealed record ElInfo(string Name, string Role, string AutomationId, string ClassName, RectangleF? Rect, bool Offscreen = false);

    /// <summary>Reads element properties; null if the element vanished meanwhile.</summary>
    public static ElInfo? Read(AutomationElement e, bool cached)
    {
        try
        {
            var info = cached ? e.Cached : e.Current;
            bool off = false;
            try { off = info.IsOffscreen; } catch (InvalidOperationException) { }
            return new ElInfo(info.Name ?? "", RoleName(info.ControlType), info.AutomationId ?? "", info.ClassName ?? "", ToRect(info.BoundingRectangle), off);
        }
        catch (Exception ex) when (IsGone(ex))
        {
            if (cached) return Read(e, false);
            return null;
        }
        catch (InvalidOperationException) when (cached)
        {
            return Read(e, false);  // property was not cached
        }
    }

    private static RectangleF? SafeRect(AutomationElement e, bool cached)
    {
        try { return ToRect(cached ? e.Cached.BoundingRectangle : e.Current.BoundingRectangle); }
        catch (Exception ex) when (IsGone(ex) || ex is InvalidOperationException) { return null; }
    }

    public static bool IsGone(Exception ex) => ex is ElementNotAvailableException or System.Runtime.InteropServices.COMException
        or TimeoutException or ArgumentException or UnauthorizedAccessException;

    public static string RoleName(ControlType? ct)
    {
        if (ct == null) return "";
        var n = ct.ProgrammaticName ?? "";
        return n.StartsWith("ControlType.") ? n[12..] : n;
    }

    public static RectangleF? ToRect(System.Windows.Rect r)
    {
        if (r.IsEmpty || double.IsInfinity(r.Width) || double.IsNaN(r.Width) || r.Width <= 0 || r.Height <= 0) return null;
        return new RectangleF((float)r.X, (float)r.Y, (float)r.Width, (float)r.Height);
    }

    private static readonly Dictionary<string, ControlType> RoleMap = BuildRoles();

    private static Dictionary<string, ControlType> BuildRoles()
    {
        var d = new Dictionary<string, ControlType>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in typeof(ControlType).GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static))
            if (f.GetValue(null) is ControlType ct) d[f.Name] = ct;
        return d;
    }

    private static UiaCondition BuildCondition(ElementSpec s)
    {
        var parts = new List<UiaCondition>();
        if (s.Role != null)
        {
            var roles = s.Role.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(r => RoleMap.TryGetValue(r, out var ct) ? ct : null).OfType<ControlType>()
                .Select(ct => (UiaCondition)new PropertyCondition(AutomationElement.ControlTypeProperty, ct)).ToArray();
            if (roles.Length == 1) parts.Add(roles[0]);
            else if (roles.Length > 1) parts.Add(new OrCondition(roles));
        }
        if (s.AutomationId != null) parts.Add(new PropertyCondition(AutomationElement.AutomationIdProperty, s.AutomationId));
        if (s.Name != null && s.NameExact) parts.Add(new PropertyCondition(AutomationElement.NameProperty, s.Name, PropertyConditionFlags.IgnoreCase));
        if (s.ClassName != null) parts.Add(new PropertyCondition(AutomationElement.ClassNameProperty, s.ClassName));
        return parts.Count switch { 0 => UiaCondition.TrueCondition, 1 => parts[0], _ => new AndCondition(parts.ToArray()) };
    }

    /// <summary>The test FindOne applies to each candidate (inspect counts look-alikes with it, so its indexes agree).</summary>
    internal static bool Matches(ElementSpec s, ElInfo i)
    {
        if (i.Rect == null || i.Offscreen) return false;   // apps like FL hide closed windows instead of destroying them
        if (s.Name != null && !(s.NameExact ? i.Name.Equals(s.Name, StringComparison.OrdinalIgnoreCase)
                                            : i.Name.Contains(s.Name, StringComparison.OrdinalIgnoreCase))) return false;
        if (s.Role != null && !s.Role.Split('|').Any(r => r.Trim().Equals(i.Role, StringComparison.OrdinalIgnoreCase))) return false;
        if (s.AutomationId != null && !i.AutomationId.Equals(s.AutomationId, StringComparison.Ordinal)) return false;
        if (s.ClassName != null && !i.ClassName.Contains(s.ClassName, StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    public static AutomationElement? FindPath(IntPtr hwnd, List<ElementSpec> path, out RectangleF? rect) => FindPath(hwnd, path, out rect, out _);

    /// <param name="note">what validate should tell the author about the choice: several look-alikes, another role</param>
    public static AutomationElement? FindPath(IntPtr hwnd, List<ElementSpec> path, out RectangleF? rect, out string? note)
    {
        rect = null;
        note = null;
        AutomationElement? cur;
        try { cur = AutomationElement.FromHandle(hwnd); }
        catch (Exception ex) when (IsGone(ex) || ex is InvalidOperationException) { return null; }
        var window = (RectangleF)Native.FrameRect(hwnd);
        foreach (var seg in path)
        {
            var found = FindOne(cur!, seg, window, out var segNote);
            if (found == null) return null;
            cur = found.Value.el;
            rect = found.Value.rect;
            if (segNote != null) note = segNote;
        }
        return cur;
    }

    /// <summary>Notes on how an element anchor was chosen (anchor key → note), for validate.</summary>
    private static readonly ConcurrentDictionary<string, string> Notes = new();

    public static string? NoteOf(string key) => Notes.TryGetValue(key, out var n) ? n : null;

    private static (AutomationElement el, RectangleF rect)? FindOne(AutomationElement root, ElementSpec s, RectangleF window, out string? note)
    {
        note = null;
        var all = FindAll(root, s);
        // (roles listed with "|" are the author's own list of what fits: no other role is guessed then)
        if (all.Count == 0 && s.Role != null && !s.Role.Contains('|') && (s.Name != null || s.AutomationId != null) && s.Index == null)
        {
            // the role is what the author expected, not what this app's toolkit reports (a dialog's Open button is a
            // Button in one and a Pane in another): the one control of that name is meant, whatever its role
            var loose = new ElementSpec { Name = s.Name, NameExact = s.NameExact, AutomationId = s.AutomationId, ClassName = s.ClassName, Pick = s.Pick };
            var any = FindAll(root, loose);
            if (any.Count == 0) return null;
            var (i, alike) = Choose(any, window);
            if (alike != 1 || TargetChoice.KindOf(Cand(any[i]), window, ScaleOf(window)) != TargetChoice.Kind.Control) return null;
            note = $"role: it is a {any[i].role}, not a {s.Role}";
            return (any[i].el, any[i].rect);
        }
        if (all.Count == 0) return null;
        if (s.Index is int idx) return idx >= 0 && idx < all.Count ? (all[idx].el, all[idx].rect) : null;
        if (s.Pick != null)
        {
            var p = s.Pick switch
            {
                "first" => all[0],
                "last" => all[^1],
                "smallest" => all.OrderBy(m => m.rect.Width * m.rect.Height).First(),
                _ => all.OrderByDescending(m => m.rect.Width * m.rect.Height).First(),
            };
            return (p.el, p.rect);
        }
        var (chosen, same) = Choose(all, window);
        if (same > 1) note = $"repeated: {same} elements match; the first control is taken — pin one with index (inspect numbers them)";
        // until 0.8 the largest was taken: say where the choice is now another, so a lesson that relied on it is found
        var largest = all.OrderByDescending(m => m.rect.Width * m.rect.Height).First();
        if (!ReferenceEquals(largest.el, all[chosen].el))
            Log.Info($"element {s.Describe()}: {all.Count} match, took {all[chosen].role} {Rectangle.Round(all[chosen].rect)}, not the largest {largest.role} {Rectangle.Round(largest.rect)}");
        return (all[chosen].el, all[chosen].rect);
    }

    private static float ScaleOf(RectangleF window) => Native.ScaleAt(new PointF(window.X + window.Width / 2, window.Y + window.Height / 2));

    private static TargetChoice.Cand Cand((AutomationElement el, RectangleF rect, string role) m) => new(m.role, m.rect, Acts(m.el));

    private static (int chosen, int alike) Choose(List<(AutomationElement el, RectangleF rect, string role)> all, RectangleF window)
        => all.Count == 1 ? (0, 1) : TargetChoice.Choose(all.Select(Cand).ToList(), window, ScaleOf(window));

    /// <summary>UI Automation says the element can be pressed, toggled, picked or opened (asked only of look-alikes).</summary>
    internal static bool Acts(AutomationElement e)
    {
        try
        {
            foreach (var p in new[]
                     {
                         AutomationElement.IsInvokePatternAvailableProperty, AutomationElement.IsTogglePatternAvailableProperty,
                         AutomationElement.IsSelectionItemPatternAvailableProperty, AutomationElement.IsExpandCollapsePatternAvailableProperty,
                     })
                if (e.GetCurrentPropertyValue(p) is true) return true;
        }
        catch (Exception ex) when (IsGone(ex) || ex is InvalidOperationException) { }
        return false;
    }

    /// <summary>Every visible element under <paramref name="root"/> that <paramref name="s"/> describes, in tree order.</summary>
    private static List<(AutomationElement el, RectangleF rect, string role)> FindAll(AutomationElement root, ElementSpec s)
    {
        var matches = new List<(AutomationElement el, RectangleF rect, string role)>();
        var cr = NewCacheRequest();
        bool viaFindAll = false;
        string? threw = null;
        // A page that changes all the time (Steam's store, its carousel turning) makes the provider throw in the middle
        // of a search when one of its elements goes. Asked again it usually answers; the walk below stops after 6000
        // elements, before the menu bar of such a page — Steam's "Steam" menu was "not found" for a whole minute
        for (int attempt = 0; attempt < 3 && !viaFindAll; attempt++)
        {
            try
            {
                AutomationElementCollection coll;
                using (cr.Activate()) coll = root.FindAll(TreeScope.Descendants, BuildCondition(s));
                viaFindAll = true;
                foreach (AutomationElement e in coll)
                {
                    var info = Read(e, cached: true);  // each element may vanish independently
                    if (info != null && Matches(s, info)) matches.Add((e, info.Rect!.Value, info.Role));
                }
            }
            catch (Exception ex) when (IsGone(ex) || ex is InvalidOperationException)
            {
                threw = ex.GetType().Name;
                if (!viaFindAll) matches.Clear();
            }
        }
        if (!viaFindAll)
        {
            // provider threw on every try: walk manually, guarding every node
            int seen = Walk(root, cr, 30, 6000, (e, info, _) => { if (Matches(s, info)) matches.Add((e, info.Rect!.Value, info.Role)); return true; });
            if (Log.Verbose) Log.Debug($"element {s.Describe()}: the search threw 3 times ({threw}); walked {seen} element(s), {matches.Count} match");
        }
        return matches;
    }

    /// <summary>
    /// Depth-first (pre-order) walk of the control view; every node access is individually guarded.
    /// Each node's children come in one cross-process call with their properties (2-2.5× faster than asking
    /// sibling by sibling on Chrome / VS Code trees); a provider that fails that call is walked sibling by sibling.
    /// </summary>
    public static int Walk(AutomationElement root, CacheRequest cr, int maxDepth, int maxNodes,
        Func<AutomationElement, ElInfo, int, bool> visit)
    {
        var walker = TreeWalker.ControlViewWalker;
        var withChildren = NewCacheRequest();
        withChildren.TreeScope = TreeScope.Element | TreeScope.Children;
        int count = 0;
        bool stop = false;

        void Children(AutomationElement el, int depth)
        {
            if (depth >= maxDepth || stop) return;
            AutomationElementCollection? kids = null;
            try { kids = el.GetUpdatedCache(withChildren).CachedChildren; }
            catch (Exception ex) when (IsGone(ex) || ex is InvalidOperationException) { }
            if (kids != null)
            {
                foreach (AutomationElement kid in kids)
                {
                    if (stop) return;
                    if (++count > maxNodes) { stop = true; return; }
                    var info = Read(kid, cached: true);
                    if (info == null) continue;
                    if (!visit(kid, info, depth + 1)) { stop = true; return; }
                    Children(kid, depth + 1);
                }
                return;
            }
            AutomationElement? child;
            try { child = walker.GetFirstChild(el, cr); }
            catch (Exception ex) when (IsGone(ex) || ex is InvalidOperationException) { return; }
            while (child != null && !stop)
            {
                if (++count > maxNodes) { stop = true; return; }
                var info = Read(child, cached: true);
                if (info != null)
                {
                    if (!visit(child, info, depth + 1)) { stop = true; return; }
                    Children(child, depth + 1);
                }
                try { child = walker.GetNextSibling(child, cr); }
                catch (Exception ex) when (IsGone(ex) || ex is InvalidOperationException) { child = null; }
            }
        }

        Children(root, 0);
        return Math.Min(count, maxNodes);
    }
}
