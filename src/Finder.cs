using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Linq;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Threading;
using System.Threading.Tasks;

namespace TutorialOverlay;

/// <summary>Where a template was last found, relative to its window's frame (so marks follow window moves).</summary>
/// <summary>Where a template / text was last found; PrevRel is the sighting before LastRel (which way it was moving).</summary>
/// <summary>Size: of the found text / template piece (what a shape without coordinates frames); kept while it is out of view.</summary>
internal sealed record FindResult(bool Found, PointF Rel, float Score, PointF? LastRel, DateTime At, PointF? PrevRel = null, DateTime LastSeenAt = default, bool Moving = false, string? Went = null, SizeF Size = default, IntPtr Root = default, RectangleF? Visible = null, RectangleF? Box = null,
                              PointF[]? Places = null, string? Closed = null, bool InkLeft = false, bool LooksLike = false,
                              IntPtr In = default,    // the window the anchor itself resolved to when it was searched
                              bool OtherPixels = false,  // where it stood shows something else now (a menu that closed): gone, not repainted
                              string? Why = null);       // why it is here: what found, held or moved it (the frame journal)

/// <summary>
/// Visual anchors: finds templates inside the anchor's element using the window's own pixels (PrintWindow),
/// a few times per second, on its own thread. That is what lets marks follow content that scrolls
/// (piano roll keys, playlist bars) in apps whose UIA only exposes big panels.
/// </summary>
internal static partial class Finder
{
    public static readonly ConcurrentDictionary<string, Template> Templates = new();
    private static readonly ConcurrentDictionary<string, FindResult> Results = new();
    /// <summary>A tooltip window: Windows' own, or a WinUI popup holding a ToolTip (asked once, remembered).</summary>
    private static bool IsToolTip(IntPtr h)
    {
        var cls = Native.ClassName(h);
        return cls == "tooltips_class32" || cls == "Microsoft.UI.Content.PopupWindowSiteBridge" && Engine.ToolTipWindow(h);
    }

    /// <summary>The biggest control measured around a text, and where (window-relative) it was.</summary>
    private static readonly ConcurrentDictionary<string, (PointF at, RectangleF box)> Boxes = new();
    /// <summary>What UI Automation said about the control under a text, and where (null box: it names none there — asked once per place).</summary>
    private static readonly ConcurrentDictionary<string, (PointF at, RectangleF? box)> UiaBoxes = new();
    /// <summary>Targets UIA named no control for yet: how often it was asked, and when last.</summary>
    private static readonly ConcurrentDictionary<string, (int tries, DateTime at)> UiaNoBox = new();
    /// <summary>The frame measured from pixels at a place, and since when it stands there.</summary>
    private static readonly ConcurrentDictionary<string, (PointF at, RectangleF? box, DateTime since)> Settled = new();
    private const int SettleMs = 700;
    private const int UiaNoBoxTries = 3, UiaNoBoxRetryMs = 400;
    // UIA's answer for the frame is waited for this long: a Chromium window once kept one call for 65 s, and the
    // validate that asked it timed out for the agent. While a call that took longer still runs, the window is not
    // asked again (its frames come from pixels); once it has answered, it is. Not a fixed rest: a Qt app's first
    // answer took over 1.5 s while it built its accessibility tree, and a 30 s rest framed from pixels until the
    // rest ran out — then the frame changed its size in place
    private const int UiaBoxWaitMs = 4000;
    private static readonly ConcurrentDictionary<IntPtr, (DateTime since, Task<RectangleF?> pending)> UiaSlow = new();
    private static readonly ConcurrentDictionary<string, DateTime> TextSearchedAt = new();
    /// <summary>The app is not in front (its marks are usually hidden): templates are looked for only this often.</summary>
    private const int TemplateIdleMs = 1000;
    /// <summary>What the template search last looked at and found: an unchanged picture needs no new search.</summary>
    private static readonly ConcurrentDictionary<string, (int hash, Template tpl, Rectangle area, FindResult res)> LastLook = new();
    /// <summary>OCR is ~10× the cost of template matching: text anchors are re-read less often.</summary>
    private const int TextIntervalMs = 1200, TextConfirmMs = 1500;
    private static volatile AnchorSpec[] _wanted = Array.Empty<AnchorSpec>();
    private static readonly AutoResetEvent Wake = new(false);
    private static volatile bool _stop;

    public static void Start()
    {
        new Thread(Loop) { IsBackground = true, Name = "template-finder" }.Start();
        new Thread(TrackLoop) { IsBackground = true, Name = "text-tracker", Priority = ThreadPriority.BelowNormal }.Start();
    }
    public static void Stop() { _stop = true; Wake.Set(); }

    public static void SetWanted(IEnumerable<AnchorSpec> anchors)
    {
        var list = anchors.Where(a => a.Find != null).GroupBy(a => a.Key).Select(g => g.First()).ToArray();
        bool changed = list.Length != _wanted.Length;
        _wanted = list;
        if (changed) Wake.Set();
    }

    public static FindResult? Get(string key) => Results.TryGetValue(key, out var r) ? r : null;

    // why the last search ended as it did (the finder's own thread): goes into the result for the frame journal
    [ThreadStatic] private static string? _why;
    private static void Why(string why) => _why = why;

    /// <summary>An anchor got a new key (pinned to its window): its last result, follower and frame go with it.</summary>
    public static void Carry(string from, string to)
    {
        if (Results.TryGetValue(from, out var r)) Results[to] = r;
        if (Tracks.TryGetValue(from, out var tr)) Tracks[to] = tr;
        if (Boxes.TryGetValue(from, out var b)) Boxes[to] = b;
        if (Settled.TryGetValue(from, out var sb)) Settled[to] = sb;
        if (UiaBoxes.TryGetValue(from, out var ub)) UiaBoxes[to] = ub;
        if (TextSearchedAt.TryGetValue(from, out var at)) TextSearchedAt[to] = at;
    }

    private static void Loop()
    {
        while (!_stop)
        {
            foreach (var a in _wanted)
            {
                if (a.Find!.Text != null)
                {
                    var now = DateTime.UtcNow;
                    // followed by the tracker, OCR only confirms it now and then; lost, it looks for it a bit more often
                    var g = Get(a.Key);
                    // ... but often while a list is wheeled: rows look alike, and the tracker may take "Item 26" for
                    // "Item 25" as the list slides — the frame stood a row or more off for a second (a web page's list)
                    int every = Tracks.ContainsKey(a.Key) && g is { Found: true }
                                ? (now - WheelAt).TotalMilliseconds < WheelSettleMs ? 350 : TextConfirmMs
                              : g is { Found: false } && (now - g.LastSeenAt).TotalSeconds < 4 ? 350   // just lost: look again soon
                              // a step just began: its menu may still be fading in — the read after that finds it
                              : g is not { Found: true } && now >= StepSince && (now - StepSince).TotalSeconds < 3 ? 350
                              : TextIntervalMs;
                    if (TextSearchedAt.TryGetValue(a.Key, out var at) && (now - at).TotalMilliseconds < every) continue;
                    // the app is not in front: its marks are hidden anyway — no reading until it is
                    if (!AppInFront(a)) continue;
                    TextSearchedAt[a.Key] = now;
                }
                else if (!AppInFront(a))
                {
                    // a template: every pass while its app is in front; behind another app only now and then (its
                    // marks are usually hidden then, but stay shown with hideWhenInactive: false)
                    var now = DateTime.UtcNow;
                    if (TextSearchedAt.TryGetValue(a.Key, out var at) && (now - at).TotalMilliseconds < TemplateIdleMs) continue;
                    TextSearchedAt[a.Key] = now;
                }
                // which window it was read in: an app restarted since (a new main window) makes the old spot a
                // guess about a window that is gone — it must not count as "visible" in the new one
                try
                {
                    var inRoot = Resolver.Get(a.WithoutFind().Key) is { Found: true } wr ? wr.Root : IntPtr.Zero;
                    var prevRes = Get(a.Key);
                    if (prevRes is { In: var was } && was != IntPtr.Zero && was != inRoot) prevRes = null;
                    _why = null;
                    var res = Search(a, prevRes);
                    Results[a.Key] = res with { In = inRoot, Why = ReferenceEquals(res, prevRes) ? prevRes?.Why : _why ?? res.Why ?? (res.Found ? "found" : "not found") };
                }
                catch (Exception e) { Log.Debug("finder: " + e.Message); }
            }
            // spots framed at their own size: re-measured now and then while their app is in front
            foreach (var a in _measured)
            {
                if (!AppInFront(a)) continue;
                if (Measured.TryGetValue(MeasureKey(a), out var mm) && (DateTime.UtcNow - mm.at).TotalMilliseconds < MeasureEveryMs) continue;
                try { MeasureSpot(a); } catch (Exception e) { Log.Debug("measure: " + e.Message); }
            }
            var keys = _wanted.Select(a => a.Key).ToHashSet();
            foreach (var k in LastLook.Keys.Where(k => !keys.Contains(k)).ToList()) LastLook.TryRemove(k, out _);
            Wake.WaitOne(_wanted.Length == 0 ? 500 : 180);
        }
    }

    /// <summary>
    /// Synchronous search (template tool, screenshots). A text named only by its app ({process, find:{text}}) is
    /// also looked for in the app's menus and dialogs, topmost first: a path written ahead ("OPTIONS → General
    /// settings") names menu items without knowing their window. Root in the result: the window it was found in
    /// (default: the anchor's own). Where it was found last time is read first.
    /// </summary>
    public static FindResult Search(AnchorSpec a, FindResult? prev)
    {
        if (a.Find?.Text == null || a.Process == null || a.Window != null || a.Title != null || a.WindowClass != null || a.Hwnd != null || a.Path.Count > 0)
            return SearchIn(a, prev);
        var pids = Resolver.Pids(a.Process);
        if (a.Find.HasIn) return SearchInItsWindow(a, prev, pids);
        // the app's windows but its largest per process (as Resolver.Popups, but also for an app no lesson watches:
        // validate before the start)
        var popups = Resolver.RecentWindows(400)
            .Where(w => pids.Contains(w.Pid) && w.Frame.Width > 1 && w.Frame.Height > 1 && !Native.IsIconic(w.Hwnd))
            .GroupBy(w => w.Pid)
            .SelectMany(g => g.OrderByDescending(w => (long)w.Frame.Width * w.Frame.Height).Where((w, i) => i > 0 || Resolver.Lent(w.Hwnd, w.Pid)))
            .Where(w => Native.IsWindowVisible(w.Hwnd)).Select(w => w.Hwnd).ToList();
        // a popup another process draws for the app, owned by its window: a web page's drop-down in WebView2 is a
        // window of the browser's process. Shown only while open, so it is where the user is looking
        // (the browser's process counts as the app's own, but its only window is no main window to skip)
        var lent = OwnedByTheApp(pids);
        popups.AddRange(lent.Where(h => !popups.Contains(h)));
        if (popups.Count == 0)
        {
            // where it was seen in a menu that has closed says nothing about the main window: carried over, that spot
            // was "past the window's edge" and the card asked to scroll. A miss still belongs to the closed menu
            var only = SearchIn(a, prev is { Root: var r0 } && r0 == IntPtr.Zero ? prev : null);
            return !only.Found && prev is { Root: var seen } && seen != IntPtr.Zero ? only with { Root = seen } : only;
        }
        // a menu or dialog opened during this step (by the click the step asks for, or the one that ended the
        // previous step) comes first: that is where the user is looking. Then the main window, and only then a dialog
        // that was already open — its "Options" heading is not the menu bar's OPTIONS
        var fromStep = StepSince.AddMilliseconds(-StepGraceMs);
        bool Fresh(IntPtr h) => lent.Contains(h) || Resolver.Since.TryGetValue(h, out var at) && at >= fromStep;
        // a tooltip repeats the target's name ("Advanced" over the Advanced tab) but is nothing to click: the frame
        // went onto it, and out with it as it closed
        popups.RemoveAll(IsToolTip);
        var fresh = popups.Where(Fresh).ToList();
        var stale = popups.Where(h => !Fresh(h)).ToList();
        // the window the previous step's target was in (the settings, for the step after its Theme tab): the lesson
        // goes on there before the main window is read — else "Options" in it went to the menu bar's OPTIONS
        if (ContinueIn is { } ci)
        {
            var cont = stale.Where(h => ci.InMatches(Native.WindowTitle(h), Native.ClassName(h))).ToList();
            foreach (var h in cont) { stale.Remove(h); fresh.Add(h); }
        }
        if (prev is { Found: true, Root: var was } && was != IntPtr.Zero && fresh.Remove(was)) fresh.Insert(0, was);
        string W(IntPtr h) => $"0x{h.ToInt64():X} \"{Native.WindowTitle(h)}\"";
        if (Log.Verbose)
            Log.Debug($"find text \"{a.Find.TextShown}\": order fresh [{string.Join(", ", fresh.Select(W))}] → main → stale [{string.Join(", ", stale.Select(W))}]" +
                      $" (step since {StepSince:HH:mm:ss.fff}, opened: {string.Join(", ", popups.Select(h => Resolver.Since.TryGetValue(h, out var t) ? $"{t:HH:mm:ss.fff}" : "?"))})");
        // a window searched again keeps what was found in it a moment ago (held through a tooltip over the words)
        FindResult? PrevIn(IntPtr h) => prev is { Root: var pr } && pr == h ? prev : null;
        foreach (var h in fresh)
        {
            var r = SearchIn(a.WithHwnd(h), PrevIn(h), a.Key);
            if (r.Found) { if (Log.Verbose) Log.Debug($"  found in fresh {W(h)}"); return r with { Root = h }; }
        }
        var main = SearchIn(a, prev is { Root: var pr } && pr == IntPtr.Zero ? prev : null);
        if (main.Found) { if (Log.Verbose) Log.Debug("  found in main"); return main; }
        if (Log.Verbose) Log.Debug("  not in main");
        foreach (var h in stale)
        {
            var r = SearchIn(a.WithHwnd(h), PrevIn(h), a.Key);
            if (r.Found) { if (Log.Verbose) Log.Debug($"  found in stale {W(h)}"); return r with { Root = h }; }
        }
        var miss = main;
        // last seen in a menu: a miss still belongs to that window (its last position is relative to it)
        return prev is { Root: var seenIn } && seenIn != IntPtr.Zero && miss.Root == IntPtr.Zero ? miss with { Root = seenIn } : miss;
    }

    /// <summary>Visible windows of other processes owned by a window of <paramref name="pids"/>.</summary>
    internal static List<IntPtr> OwnedByTheApp(int[] pids) =>
        Resolver.RecentWindows(400)
            .Where(w => w.Frame.Width > 1 && w.Frame.Height > 1
                        && Native.GetWindow(w.Hwnd, Native.GW_OWNER) is var o && o != IntPtr.Zero
                        && Native.ProcessId(o) is var op && op != w.Pid && pids.Contains(op)
                        && Native.IsWindowVisible(w.Hwnd))
            .Select(w => w.Hwnd).ToList();

    /// <summary>
    /// A text whose window is known (find.in): looked for there only. Not open → not found, Closed = its title ("" for
    /// a menu without one; the card says to open it) — the same words elsewhere are another thing, and a mark there sends the user wrong.
    /// </summary>
    private static FindResult SearchInItsWindow(AnchorSpec a, FindResult? prev, int[] pids)
    {
        var f = a.Find!;
        if (f.InMain) return SearchIn(a, prev is { Root: var pr } && pr == IntPtr.Zero ? prev : null);
        var mine = Resolver.RecentWindows(400)
            .Where(w => pids.Contains(w.Pid) && w.Frame.Width > 1 && w.Frame.Height > 1 && !Native.IsIconic(w.Hwnd))
            .GroupBy(w => w.Pid)
            .SelectMany(g => g.OrderByDescending(w => (long)w.Frame.Width * w.Frame.Height).Where((w, i) => i > 0 || Resolver.Lent(w.Hwnd, w.Pid)))   // not the main window
            .Where(w => Native.IsWindowVisible(w.Hwnd) && f.InMatches(Native.WindowTitle(w.Hwnd), w.Class))
            .Select(w => w.Hwnd).ToList();
        if (prev is { Found: true, Root: var was } && mine.Remove(was)) mine.Insert(0, was);
        if (Log.Verbose) Log.Debug($"find text \"{f.TextShown}\" in {f.InShown}: {mine.Count} such window(s) open");
        FindResult? missHere = null;
        foreach (var h in mine)
        {
            bool same = h == (prev?.Root ?? IntPtr.Zero);
            var r = SearchIn(a.WithHwnd(h), same ? prev : null, a.Key);
            if (r.Found) return r with { Root = h };
            // the window it was seen in: its miss knows when it was last seen and whether its letters are still
            // there (a list item hovered white on blue) — a bare "not found" lost that and the mark vanished at once
            if (same && prev != null) missHere = r with { Root = h };
        }
        if (missHere != null) return missHere;
        PointF? last = prev?.Found == true ? prev.Rel : prev?.LastRel;
        return new FindResult(false, default, 1, mine.Count > 0 ? last : null, DateTime.UtcNow, Root: mine.Count > 0 ? prev?.Root ?? IntPtr.Zero : IntPtr.Zero,
                              Closed: mine.Count == 0 ? f.InTitle ?? "" : null);
    }

    private static HashSet<string> ClickableRoles => TargetChoice.ClickableRoles;

    /// <summary>
    /// The UIA control of the app under the words (screen coordinates), when it is a clickable one that holds them
    /// and is not much bigger — a menu item, a tab; not the page or the list they are in. Null for apps without UIA
    /// names (FL Studio, games): their box is measured from pixels.
    /// </summary>
    private static RectangleF? UiaControlAt(PointF p, RectangleF words, IntPtr root, IReadOnlyList<string>? texts = null)
    {
        if (UiaSlow.TryGetValue(root, out var slow))
        {
            if (!slow.pending.IsCompleted) return null;
            UiaSlow.TryRemove(root, out _);
            Log.Info($"uia box: 0x{root.ToInt64():X} answered again (the slow call ended after {(DateTime.UtcNow - slow.since).TotalSeconds:0} s at most)");
        }
        var ask = Task.Run(() => UiaControlAtNow(p, words, root, texts));
        if (ask.Wait(UiaBoxWaitMs)) return ask.Result;
        UiaSlow[root] = (DateTime.UtcNow, ask);
        Log.Info($"uia box: no answer from 0x{root.ToInt64():X} in {UiaBoxWaitMs} ms — its frames come from pixels until it answers");
        return null;
    }

    private static RectangleF? UiaControlAtNow(PointF p, RectangleF words, IntPtr root, IReadOnlyList<string>? texts)
    {
        try
        {
            int pid = Native.ProcessId(root);
            var el = System.Windows.Automation.AutomationElement.FromPoint(new System.Windows.Point(p.X, p.Y));
            if (el == null && Log.Verbose) Log.Debug("  uia box: nothing at the words");
            var walker = System.Windows.Automation.TreeWalker.ControlViewWalker;
            // a web page's clickable row is often a plain element (a div: "Group") — no role says it is a control,
            // but one of a control's size that holds the words is the row the frame should hug
            RectangleF? plain = null;
            for (int i = 0; i < 3 && el != null; i++)
            {
                // our own mark, card or mascot over the words (the frame drawn there a moment ago): the app's window
                // is asked instead. Another app over them: nothing to learn here
                // a WebView2 or Electron page is the app's child process's: its buttons are the app's own
                if (el.Current.ProcessId != pid && !Native.SameAppProcess(el.Current.ProcessId, pid))
                {
                    if (el.Current.ProcessId == Environment.ProcessId) return ClickableIn(root, words);
                    if (Log.Verbose) Log.Debug($"  uia box: the element at the words is another process's ({el.Current.ProcessId})");
                    return null;
                }
                var info = Resolver.Read(el, cached: false);
                if (info?.Rect is not RectangleF er)
                {
                    if (Log.Verbose) Log.Debug($"  uia box: the element at the words has no rectangle ({info?.Role ?? "unreadable"})");
                    return null;
                }
                if (Log.Verbose) Log.Debug($"  uia box: {info.Role} \"{info.Name}\" {Rectangle.Round(er)} around the words {Rectangle.Round(words)}");
                var held = RectangleF.Inflate(er, 2, 2);
                if (!held.Contains(words))
                {
                    // a text element tighter than OCR's box round its words: the control holding it is further up
                    if (er.IntersectsWith(words) && er.Width * er.Height <= words.Width * words.Height * 1.5f) { el = walker.GetParent(el); continue; }
                    return null;
                }
                bool controlSized = er.Width <= Math.Max(words.Width * 8, words.Width + 400) && er.Height <= words.Height * 5;
                if (ClickableRoles.Contains(info.Role))
                {
                    // a named control that is not named by the words is a neighbour: Steam's menu rows are taller than
                    // the step between them, and Chromium's hit-test answered "Restore Game Backup..." at "Settings"
                    // as often as "Settings" — the frame jumped a row and the click went there
                    if (Mismatch(info.Name, texts))
                    {
                        if (Log.Verbose) Log.Debug($"  uia box: {info.Role} \"{info.Name}\" is not what the words say: a neighbour");
                        return null;
                    }
                    return controlSized ? er : null;
                }
                if (plain == null && controlSized && info.Role is "Group" or "Custom"
                    && er.Height >= words.Height * 1.4f && (er.Width >= words.Width * 1.4f || er.Height >= words.Height * 2)) plain = er;
                // hit-testing stops at some hosts (a WinUI 3 popup answers only its PopupHost pane): in a small one,
                // the clickable item that holds the words is looked for among its descendants — a menu is a short list
                if (er.Width * er.Height <= 700_000)
                {
                    RectangleF? best = null;
                    foreach (System.Windows.Automation.AutomationElement d in el.FindAll(System.Windows.Automation.TreeScope.Descendants, System.Windows.Automation.Condition.TrueCondition))
                    {
                        var di = Resolver.Read(d, cached: false);
                        if (di?.Rect is not RectangleF dr || !ClickableRoles.Contains(di.Role) || !RectangleF.Inflate(dr, 2, 2).Contains(words)) continue;
                        if (dr.Width > Math.Max(words.Width * 8, words.Width + 400) || dr.Height > words.Height * 5) continue;
                        if (Mismatch(di.Name, texts)) continue;
                        if (best is not RectangleF b || dr.Width * dr.Height < b.Width * b.Height) best = dr;
                    }
                    if (Log.Verbose) Log.Debug($"  uia box: in {info.Role} \"{info.Name}\": {(best is RectangleF bb ? Rectangle.Round(bb).ToString() : "no clickable item holds the words")}");
                    // the words themselves (WPF's menu header is a Text inside its MenuItem): its parent is the control
                    if (best != null) return best;
                }
                // a WinUI 3 window's hit-test stops at its XAML host, a pane as big as the window: the button is
                // looked for among the window's own items instead ("Pane" was all UIA said at "Tools")
                // Only a pane: a web page's document (Steam, a Chromium app) is no host that stops the hit-test, and
                // walking all of it took a minute
                else if (i == 0 && info.Role == "Pane") return ClickableIn(root, words, texts) ?? ClickableUnder(el, words, texts);
                el = walker.GetParent(el);
            }
            if (plain != null && Log.Verbose) Log.Debug($"  uia box: a plain element of a control's size holds the words: {Rectangle.Round(plain.Value)}");
            return plain;
        }
        catch (Exception e) when (Resolver.IsGone(e) || e is InvalidOperationException || e is System.Runtime.InteropServices.COMException)
        {
            if (Log.Verbose) Log.Debug($"  uia box: {e.GetType().Name}: {e.Message}");
        }
        return null;
    }

    /// <summary>
    /// A control's name that says something else than the words read on it: neither holds the other (a name with
    /// the shortcut, "Settings  Ctrl+,", still holds "Settings"). No name, or no words given: no mismatch.
    /// </summary>
    internal static bool Mismatch(string? name, IReadOnlyList<string>? texts)
    {
        if (texts == null || texts.Count == 0 || string.IsNullOrWhiteSpace(name)) return false;
        static string Norm(string s) => new string(s.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
        var n = Norm(name);
        if (n.Length == 0) return false;
        foreach (var t in texts)
        {
            var w = Norm(t);
            if (w.Length == 0 || n.Contains(w) || w.Contains(n)) return false;
        }
        return true;
    }

    /// <summary>
    /// The smallest clickable item under a host pane that holds the words: a WinUI 3 window's XAML content is not
    /// reached by walking the tree from the window (three items, then nothing), only by asking the pane for its
    /// descendants. Only for a pane — a web page's document is asked nothing of the kind (Steam: a minute).
    /// </summary>
    private static RectangleF? ClickableUnder(System.Windows.Automation.AutomationElement pane, RectangleF words, IReadOnlyList<string>? texts)
    {
        RectangleF? best = null;
        int seen = 0;
        try
        {
            foreach (System.Windows.Automation.AutomationElement d in pane.FindAll(System.Windows.Automation.TreeScope.Descendants, System.Windows.Automation.Condition.TrueCondition))
            {
                seen++;
                var di = Resolver.Read(d, cached: false);
                if (di?.Rect is not RectangleF dr || !ClickableRoles.Contains(di.Role) || !RectangleF.Inflate(dr, 2, 2).Contains(words)) continue;
                if (dr.Width > Math.Max(words.Width * 8, words.Width + 400) || dr.Height > words.Height * 5) continue;
                if (Mismatch(di.Name, texts)) continue;
                if (best is not RectangleF b || dr.Width * dr.Height < b.Width * b.Height) best = dr;
            }
        }
        catch (Exception e) when (Resolver.IsGone(e) || e is InvalidOperationException || e is System.Runtime.InteropServices.COMException) { }
        if (Log.Verbose) Log.Debug($"  uia box: under the pane ({seen} items): {(best is RectangleF bb ? Rectangle.Round(bb).ToString() : "no clickable item holds the words")}");
        return best;
    }

    /// <summary>How long looking through a window's items for the one under the words may take.</summary>
    private const int ClickableInMs = 400;

    /// <summary>
    /// The smallest clickable item of <paramref name="root"/> that holds the words, of a control's size. Only branches
    /// whose box holds the words are entered, and the walk stops after <see cref="ClickableInMs"/>: a big web page
    /// (Steam's store) has thousands of elements, and asking each one across processes held the search for a minute.
    /// </summary>
    private static RectangleF? ClickableIn(IntPtr root, RectangleF words, IReadOnlyList<string>? texts = null)
    {
        RectangleF? best = null;
        var walker = System.Windows.Automation.TreeWalker.ControlViewWalker;
        var until = Environment.TickCount64 + ClickableInMs;
        int seen = 0;
        bool cut = false;
        var stack = new Stack<System.Windows.Automation.AutomationElement>();
        stack.Push(System.Windows.Automation.AutomationElement.FromHandle(root));
        while (stack.Count > 0)
        {
            if (Environment.TickCount64 > until) { cut = true; break; }
            var e = stack.Pop();
            for (var d = walker.GetFirstChild(e); d != null; d = walker.GetNextSibling(d))
            {
                seen++;
                var di = Resolver.Read(d, cached: false);
                // a branch that does not hold the words holds no item that does (an empty box: entered, unknown)
                if (di?.Rect is not RectangleF dr) { stack.Push(d); continue; }
                if (!RectangleF.Inflate(dr, 2, 2).Contains(words)) continue;
                stack.Push(d);
                if (!ClickableRoles.Contains(di.Role)) continue;
                if (dr.Width > Math.Max(words.Width * 8, words.Width + 400) || dr.Height > words.Height * 5) continue;
                if (Mismatch(di.Name, texts)) continue;
                if (best is not RectangleF b || dr.Width * dr.Height < b.Width * b.Height) best = dr;
                if (Environment.TickCount64 > until) { cut = true; break; }
            }
        }
        if (Log.Verbose) Log.Debug($"  uia box: in the window ({seen} items{(cut ? ", cut short" : "")}): {(best is RectangleF bb ? Rectangle.Round(bb).ToString() : "no clickable item holds the words")}");
        return best;
    }

    /// <summary>A window this young is not read yet: menus slide and fade in for about this long.</summary>
    private const int OpeningMs = 400;

    /// <summary>How long a text found a moment ago stays put through reads that miss it.</summary>
    private const int HoldMs = 1200;
    /// <summary>When the mouse wheel last turned anywhere (set by the input hook).</summary>
    public static DateTime WheelAt;
    /// <summary>How long after a wheel notch the content may still be moving.</summary>
    private const int WheelSettleMs = 3000;
    // windows whose UI Automation has named a control under found words: worth asking again after a wheel
    private static readonly ConcurrentDictionary<IntPtr, byte> UiaGaveBoxes = new();
    // windows where asking again after a wheel found no row, how many times running: three, and their rows are
    // taken as not in UI Automation at all
    private static readonly ConcurrentDictionary<IntPtr, int> UiaNoLateRows = new();
    /// <summary>A first sighting skipped while its row was not in the UI Automation tree yet (text key → when).</summary>
    private static readonly ConcurrentDictionary<string, DateTime> UiaDeferred = new();

    /// <summary>The window the previous step's target lives in (its find.in), read right after the step's new windows.</summary>
    public static volatile FindSpec? ContinueIn;

    /// <summary>When the current step began (MaxValue: no lesson running — then the main window comes first).</summary>
    public static DateTime StepSince = DateTime.MaxValue;
    /// <summary>
    /// A window opened this long before the step began still counts as the step's own: the click that ended the
    /// previous step opened it. Not for a step gone back to — the windows later steps opened (the settings dialog
    /// with its own "Options") are not where this step's target is (its menu bar's OPTIONS).
    /// </summary>
    public static int StepGraceMs = OpenedBeforeStepMs;
    internal const int OpenedBeforeStepMs = 5000;

    /// <summary>How long before a step's start a window may have opened and still be the step's own.</summary>
    internal static int GraceFor(bool wentBack) => wentBack ? 0 : OpenedBeforeStepMs;

    private static FindResult SearchIn(AnchorSpec a, FindResult? prev, string? trackKey = null)
    {
        var f = a.Find!;
        // the follower is the target's own (searched in one of several windows, the anchor names a window by its
        // handle): under that handle's key it belonged to no target, was dropped at once, and a menu item or a list
        // row was never followed — hovered white on blue, it was simply "gone"
        string tk = trackKey ?? a.Key;
        PointF? last = prev?.Found == true ? prev.Rel : prev?.LastRel;
        PointF? before = prev?.Found == true ? prev.LastRel : prev?.PrevRel;
        DateTime seenAt = prev?.Found == true ? prev.At : prev?.LastSeenAt ?? default;
        // was it moving (scrolled) just before it went missing? then it went off; still, it is just unreadable
        Tracks.TryGetValue(tk, out var pt);
        string? went = prev?.Found == true ? pt?.Went() : prev?.Went;
        bool moving = prev?.Found == true ? pt != null && pt.Scrolling || went != null
                                          : prev?.Moving ?? false;
        // the control measured round it goes along: a mark held where it stood (hovered, unreadable) keeps its size
        // instead of shrinking to the words
        FindResult Miss() => new(false, default, 1, last, DateTime.UtcNow, before, seenAt, moving, went, prev?.Size ?? default, Box: prev?.Box);
        Template? tpl = null;
        if (f.Text == null && !TemplateStore.TryGet(f.Template, out tpl)) return Miss();
        var r = Resolver.Get(a.WithoutFind().Key) ?? Resolver.ResolveNow(a.WithoutFind());
        if (!r.Found || Native.IsIconic(r.Root)) return Miss();
        // a window that has just opened may still be sliding in (WinUI menus): words read there now are where they
        // pass through, not where they stop — the mark (and the mascot pointing at it) framed them mid-slide, then
        // jumped. The read after this one (350 ms in a step's first seconds) finds them in place
        if (Resolver.Since.TryGetValue(r.Root, out var opened) && opened != DateTime.MinValue
            && (DateTime.UtcNow - opened).TotalMilliseconds < OpeningMs) return Miss();
        var frame = Native.FrameRect(r.Root);
        RectangleF b = r.Rel is RectangleF rel ? new RectangleF(frame.X + rel.X, frame.Y + rel.Y, rel.Width, rel.Height) : frame;
        // search area: the element, or a part of it ("within" is relative to the element's top-left)
        RectangleF area = f.Within is RectangleF w ? new RectangleF(b.X + w.X, b.Y + w.Y, w.Width, w.Height) : b;
        area.Intersect(b);
        if (tpl != null && (area.Width < tpl.W * 2 || area.Height < tpl.H * 2)) return Miss();
        if (area.Width < 4 || area.Height < 4) return Miss();
        // a text the tracker follows only needs confirming: read a band around it, not the whole area
        Track? followed = f.Text != null && prev is { Found: true } && Tracks.TryGetValue(tk, out var ft) && ft.Root == r.Root ? ft : null;
        var readArea = area;
        if (followed != null)
        {
            float pad = followed.H * 5 + 60;
            readArea = RectangleF.Intersect(new RectangleF(area.X, followed.Screen.Y - pad, area.Width, followed.H + 2 * pad), area);
            if (readArea.Height < followed.H) readArea = area;
        }
        var shotAt = DateTime.UtcNow;
        var shot = ScreenCapture.CaptureWindowOrScreen(r.Root, Rectangle.Round(readArea));
        if (shot == null) { if (Log.Verbose) Log.Debug($"  no picture of 0x{r.Root.ToInt64():X} {Rectangle.Round(readArea)}"); return Miss(); }
        if (Log.Verbose && f.Text != null) Log.Debug($"  reading 0x{r.Root.ToInt64():X} {shot.Width}x{shot.Height}{(followed != null ? " (band around the followed text)" : "")}");
        try
        {
        if (tpl == null)
        {
            Track? bandTrack = null;
            // seen as a caption of its own (the list row "Item 25"): the same words inside a longer line elsewhere
            // ("Status: Item 25" under the toolbar) are not it. The row scrolled out of the list, and the mark went to
            // the status line — then stayed there when the status turned to "Item 23". Applied to each read as it is
            // made: applied later, a band that held only the status line looked like a find, came out empty, and the
            // finder threw — the mark froze where the row had been
            bool captioned = !f.NthGiven && Captioned.TryGetValue(a.Key, out bool wasCaption) && wasCaption;
            List<TextMatch> OwnCaption(List<TextMatch> all, List<OcrLine> lines)
            {
                if (!captioned || all.Count == 0) return all;
                // ... except where the caption itself stood: the same words in their own place, only read together
                // with their neighbours this time (Steam's menu bar, "Steam View Friends Games Help" as one line) —
                // dropped, "Steam" was "not visible" with the menu in plain view
                PointF? stood0 = prev?.Found == true ? prev.Rel : prev?.LastRel;
                // and with no place known at all (a step that begins): the filter keeps a mark from jumping from where
                // the caption was to a line elsewhere — with nowhere it was, there is nothing to jump from
                if (stood0 == null) return all;
                bool AtItsPlace(TextMatch x) => stood0 is PointF sp
                    && Math.Abs(readArea.X + x.Rect.X + x.Rect.Width / 2 - (frame.X + sp.X)) <= Math.Max(12, x.Rect.Height * 1.5f)
                    && Math.Abs(readArea.Y + x.Rect.Y + x.Rect.Height / 2 - (frame.Y + sp.Y)) <= Math.Max(8, x.Rect.Height);
                var own = all.Where(x => Caption(x, lines, f) || AtItsPlace(x)).ToList();
                if (own.Count < all.Count && Log.Verbose)
                    Log.Debug($"find text \"{f.TextShown}\": seen as a caption of its own, not taken inside a longer line: "
                              + string.Join(" | ", all.Except(own).Select(x => x.Text)));
                return own;
            }
            var found = OwnCaption(FindIn(shot, f, out var read, followed != null ? 1_000_000f : WholeAreaBudget), read);
            if (followed != null && found.Count == 0)
            {
                // not in the band around where it was followed to: read the whole area before calling it gone.
                // The track stays known below: hovered, a list item turns white on blue and is read nowhere — its
                // ink is still where it stood, and the mark must wait there instead of vanishing under the pointer
                Tracks.TryRemove(tk, out bandTrack);
                followed = null;
                readArea = area;
                shot.Dispose();
                shotAt = DateTime.UtcNow;
                shot = ScreenCapture.CaptureWindowOrScreen(r.Root, Rectangle.Round(readArea));
                if (shot == null) return Miss();
                found = OwnCaption(FindIn(shot, f, out read, WholeAreaBudget), read);
            }
            // not read: maybe typed into a text box, whose caret glues to the last letter ("Robo|" for "Robot") — what
            // the box holds is asked of UI Automation, where the app tells it
            string note = "";
            if (found.Count <= f.Nth && f.TextMatch != "regex" && TypedIn(a.Key, r.Root, f, readArea) is RectangleF typedBox)
            {
                found = new List<TextMatch> { new(f.Text!, typedBox, 0) };
                note = ", typed into a text box (UIA)";
            }
            RectangleF m;
            if (followed != null)
            {
                // confirming: the occurrence nearest to where it is being followed
                var fc = new PointF(followed.Screen.X + followed.W / 2f - readArea.X, followed.Screen.Y + followed.H / 2f - readArea.Y);
                m = found.OrderBy(x => Math.Abs(x.Rect.X + x.Rect.Width / 2 - fc.X) + Math.Abs(x.Rect.Y + x.Rect.Height / 2 - fc.Y)).First().Rect;
            }
            else
            {
                // one read that missed it (a highlighted tab read as "In бате" once) is not a reason to drop or move
                // the mark: what was found a moment ago stays for a little while
                if (found.Count <= f.Nth && prev is { Found: true } && !moving && (DateTime.UtcNow - prev.At).TotalMilliseconds < HoldMs)
                {
                    Why("held: one read missed it");
                    return prev with { Why = _why };
                }
                if (found.Count <= f.Nth)
                {
                    // searched in several windows: only the follower of this one is given up here
                    Track? lostTrack = Tracks.TryGetValue(tk, out var cur0) && cur0.Root == r.Root && Tracks.TryRemove(tk, out _) ? cur0 : bandTrack;
                    if (lostTrack != null) LostTracks[tk] = lostTrack;
                    // the follower may have given it up a moment ago (repainted, it matched nowhere): its letters are kept
                    lostTrack ??= LostTracks.TryGetValue(tk, out var given) && given.Root == r.Root ? given : null;
                    // the same word still where it stood, only drawn differently (a new theme, hovered, pressed): the
                    // mark may wait there. Other words there (the header under a menu that closed) or none: it may not
                    bool sameWord = false;
                    PointF? stood = prev?.Found == true ? prev.Rel : prev?.LastRel;
                    if (stood is PointF st && lostTrack != null)
                    {
                        var was1 = new PointF(frame.X + st.X - readArea.X, frame.Y + st.Y - readArea.Y);
                        var at = new Point((int)Math.Round(was1.X - lostTrack.W / 2f), (int)Math.Round(was1.Y - lostTrack.H / 2f));
                        sameWord = SameShape(shot, at, lostTrack);
                        // the shape of "Item 22" is all but that of "Item 25": where OCR reads another number at that
                        // spot, it is another item of a numbered list — the list scrolled, the mark may not wait there
                        if (sameWord && Ocr.OtherNumberAt(read, new RectangleF(at.X, at.Y, lostTrack.W, lostTrack.H), f.Texts) is string other)
                        {
                            sameWord = false;
                            if (Log.Verbose) Log.Debug($"find text \"{f.TextShown}\": \"{other}\" stands where it stood: another number");
                        }
                    }
                    // words that nearly spell it are read in the area: it is likely there, only misread — scrolling
                    // would not bring it, so no wheel says to
                    bool looksLike = f.Texts.Any(t => Ocr.Resembles(read, t));
                    if (Log.Verbose) Log.Debug($"find text \"{f.TextShown}\": not read; {(lostTrack == null ? "no letters kept" : stood == null ? "no place known" : sameWord ? "the same letters still where it stood" : "other pixels where it stood")}");
                    Why(lostTrack == null ? "not read; no letters kept" : stood == null ? "not read; no place known" : sameWord ? "not read; the same letters still where it stood" : "not read; other pixels where it stood");
                    return Miss() with { InkLeft = sameWord || prev?.InkLeft == true && !prev.Found, LooksLike = looksLike,
                                         OtherPixels = lostTrack != null && stood != null && !sameWord };
                }
                // it stood still and now reads only far away: its own place turned unreadable (a list item got
                // selected, white on blue) while the same words show elsewhere ("Counter-Strike 2 Update" in the news
                // beside Steam's library list). Read the old place closer; still nothing, but words there: the mark
                // stays. It moves only when the old place is empty or the content scrolled
                // A wheel turned a moment ago: the content scrolled. A list that eases into place (Qt) keeps moving
                // after the last notch, and "Item 28" now sits where "Item 25" stood. Its words are not this
                // target's, so the mark follows the read
                bool wheeled = (DateTime.UtcNow - WheelAt).TotalMilliseconds < WheelSettleMs;
                if (prev is { Found: true } && !moving && !wheeled && prev.Size.Width > 0 && f.Nth == 0)
                {
                    var was0 = new PointF(frame.X + prev.Rel.X - readArea.X, frame.Y + prev.Rel.Y - readArea.Y);
                    float lh = Math.Max(prev.Size.Height, 8);
                    if (!found.Any(x => Math.Abs(x.Rect.X + x.Rect.Width / 2 - was0.X) + Math.Abs(x.Rect.Y + x.Rect.Height / 2 - was0.Y) < lh * 3))
                    {
                        var oldRect = new RectangleF(was0.X - prev.Size.Width / 2, was0.Y - lh / 2, prev.Size.Width, lh);
                        if (ReadAround(shot, oldRect, f) is RectangleF again)
                        {
                            if (Log.Verbose) Log.Debug($"find text \"{f.TextShown}\": read again where it stood (the far copies are others)");
                            note = ", read again where it stood";
                            found = new List<TextMatch> { new(f.Text!, again, 0) };
                        }
                        // another number read there ("Item 28" where "Item 25" stood): the list moved on after the
                        // wheel stopped (Qt eases on for over a second) — another item, not this one unreadable
                        else if (Ocr.OtherNumberAt(read, oldRect, f.Texts) is string other)
                        {
                            if (Log.Verbose) Log.Debug($"find text \"{f.TextShown}\": \"{other}\" stands where it stood: another number, the read is followed");
                            note = $", moved: \"{other}\" stands where it stood";
                        }
                        else if (HasInk(shot, oldRect))
                        {
                            if (Log.Verbose) Log.Debug($"find text \"{f.TextShown}\": unreadable where it stood, words still there — the mark stays");
                            Why("held: unreadable where it stood, words still there");
                            return prev with { Why = _why };
                        }
                    }
                }
                m = found[f.Nth].Rect;
                // seen a moment ago: the same occurrence, not whichever comes first in this read (the page's heading
                // "In Game" above the tab "In Game")
                if (prev is { Found: true } && found.Count > 1)
                {
                    var was = new PointF(frame.X + prev.Rel.X - readArea.X, frame.Y + prev.Rel.Y - readArea.Y);
                    var near = found.OrderBy(x => Math.Abs(x.Rect.X + x.Rect.Width / 2 - was.X) + Math.Abs(x.Rect.Y + x.Rect.Height / 2 - was.Y)).First();
                    if (Math.Abs(near.Rect.X + near.Rect.Width / 2 - was.X) + Math.Abs(near.Rect.Y + near.Rect.Height / 2 - was.Y) < near.Rect.Height * 3)
                        m = near.Rect;
                }
            }
            if (found.FirstOrDefault(x => x.Rect == m) is { Text: not null } chosen && f.TextMatch != "regex")
                Captioned[a.Key] = Caption(chosen, read, f);
            var c = new PointF(readArea.X + m.X + m.Width / 2, readArea.Y + m.Y + m.Height / 2);
            // the tracker moved it since this shot was taken: its position is newer than ours
            if (Tracks.TryGetValue(tk, out var live) && live.MovedAt > shotAt && prev is { Found: true }) return prev;
            string readHow = followed != null ? "OCR confirmed it in the band" : "OCR read it";
            StartTracking(tk, shot, m, readArea, area, r.Root);
            // the control the words sit on (a tab, a drop-down with its arrow): what is framed and clicked,
            // relative to the words' centre so it moves with them while they are followed
            RectangleF? box = null;
            string frameBy = "the words";
            try
            {
                var tr = Rectangle.Round(m);
                var gray = Template.GrayFull(shot);
                Rectangle? cbox = Icons.ControlBox(gray, shot.Width, shot.Height, tr);
                // one of a list's rows: the row, selected or not — a flat row has no edges and the frame hugged the
                // words, then grew to the row once its blue bar gave it some (UI Automation, below, still wins)
                if (ListRow(gray, shot.Width, shot.Height, m, read) is Rectangle row)
                {
                    if (Log.Verbose && cbox != row) Log.Debug($"  list row: {row} round the words {Rectangle.Round(m)} (pixels measured {cbox?.ToString() ?? "none"})");
                    cbox = row;
                    frameBy = "a list row";
                }
                else if (cbox != null) frameBy = "pixels";
                if (cbox is Rectangle cb)
                    box = new RectangleF(cb.X - (m.X + m.Width / 2), cb.Y - (m.Y + m.Height / 2), cb.Width, cb.Height);
            }
            catch { }
            // first found here: ask UI Automation for the control under the words. A flat menu row has no box of its
            // own until the pointer lights it up, so from pixels the frame first hugged the words and then jumped to
            // the whole item; UIA knows the item's rectangle at once. Kept like a measured box (below), so it is
            // asked once per place, not on every read
            float near0 = Math.Max(4, m.Height * 0.9f);
            bool Here(PointF at) => Math.Abs(at.X - (c.X - frame.X)) <= near0 && Math.Abs(at.Y - (c.Y - frame.Y)) <= near0;
            bool uiaKnown = UiaBoxes.TryGetValue(a.Key, out var asked) && Here(asked.at);
            bool uiaKnownBefore = uiaKnown;
            // UIA had nothing here: asked again a little later, a few times. A Chromium page (WebView2, Electron)
            // builds its accessibility tree only when first asked — the first answer is the bare page; the frame
            // drawn round the words grew later, when a hover made the button show its edges
            if (uiaKnown && asked.box == null && UiaNoBox.TryGetValue(a.Key, out var no) && no.tries < UiaNoBoxTries
                && (DateTime.UtcNow - no.at).TotalMilliseconds > UiaNoBoxRetryMs)
                uiaKnown = false;
            if (!uiaKnown)
            {
                var words = new RectangleF(readArea.X + m.X, readArea.Y + m.Y, m.Width, m.Height);
                var ub = UiaControlAt(c, words, r.Root, f.Texts);
                // just scrolled: a browser's accessibility tree trails the page a moment (the row "Item 25" answered
                // where it stood a notch before) — asked again before the frame is drawn, not a read later, when the
                // frame had already been drawn round the words and then grew to the row
                // A virtualised list (WinUI's ListView) adds the row to its tree up to most of a second after the
                // wheel: one more ask was not enough, the frame hugged the words and grew to the row 300 ms later.
                // Only a window whose UI Automation has given a control before is asked more: Tk's list has no rows
                // there at all, and each read waited for nothing — drawn 0.7 s late, where the row had been
                // (Tk names its buttons, not its list's rows: a window where the asking found no row is asked once)
                int tries = UiaGaveBoxes.ContainsKey(r.Root) && UiaNoLateRows.GetValueOrDefault(r.Root) < 3 ? 4 : 1;
                int asks = 0;
                for (; ub == null && asks < tries && (DateTime.UtcNow - WheelAt).TotalMilliseconds < WheelSettleMs + 600; asks++)
                {
                    Thread.Sleep(150);
                    ub = UiaControlAt(c, words, r.Root, f.Texts);
                }
                if (ub != null) UiaGaveBoxes[r.Root] = 0;
                // the asking took a while, and the list went on easing meanwhile: the tracker's place is newer than
                // this shot's — the frame went back to where the row had been for half a second
                if (asks > 0 && Tracks.TryGetValue(tk, out var moved) && moved.MovedAt > shotAt && prev is { Found: true }) return prev;
                if (tries > 1 && asks == tries && ub == null) UiaNoLateRows.AddOrUpdate(r.Root, 1, (_, n) => n + 1);
                else if (asks > 1 && ub != null) UiaNoLateRows.TryRemove(r.Root, out _);
                // the wheel turned again while UI Automation was asked, or just before the shot (the app had not
                // repainted yet: Tk's list, shot 48 ms after a notch): the words are no longer where this shot saw
                // them — the frame was drawn a row below "Item 25", 700 ms late
                if (asks > 0 && WheelAt > shotAt.AddMilliseconds(-300)) return prev is { Found: true } ? prev : Miss();
                // still no row, and nothing drawn yet: this sighting is skipped once, so the next read (a few hundred
                // ms on) asks again. WinUI's list added "Item 25" to its tree 1.3 s after the words showed; the frame
                // was drawn round the words and grew to the row 300 ms later. Once in 3 s: a caption with no row of
                // its own waits one read, no more
                if (tries > 1 && asks == tries && ub == null && prev is not { Found: true }
                    && !(UiaDeferred.TryGetValue(a.Key, out var dz) && (DateTime.UtcNow - dz).TotalMilliseconds < 3000))
                {
                    UiaDeferred[a.Key] = DateTime.UtcNow;
                    Log.Debug($"  uia box: no row under \"{f.Text}\" yet after {asks} asks — not drawn round the words, asked again next read");
                    return Miss();
                }
                UiaBoxes[a.Key] = (new PointF(c.X - frame.X, c.Y - frame.Y), ub is RectangleF u ? new RectangleF(u.X - c.X, u.Y - c.Y, u.Width, u.Height) : null);
                if (ub == null) UiaNoBox[a.Key] = (UiaNoBox.TryGetValue(a.Key, out var n0) && uiaKnownBefore ? n0.tries + 1 : 1, DateTime.UtcNow);
                else UiaNoBox.TryRemove(a.Key, out _);
                asked = UiaBoxes[a.Key];
            }
            // the item UIA names is the control: a pixel measure of a menu still fading in (narrower) never wins over it
            if (asked.box is RectangleF uiaBox) { box = uiaBox; frameBy = "UIA"; }
            // the same place as a moment ago: the frame keeps the biggest control measured there. Hovered, a tab
            // shows its box; left alone it is a flat row — the frame must not jump between the two
            // (remembered per place, so it also outlives a moment the word was not seen)
            var here0 = new PointF(c.X - frame.X, c.Y - frame.Y);
            // OCR places the same words a few pixels apart from one read to the next (up to most of a line): within
            // a line's height of where it was, it is the same place — the mark does not twitch with every read
            // (scrolling is followed by the tracker, which moves it for real)
            float same = Math.Max(4, m.Height * 0.9f);
            if (prev is { Found: true } && Math.Abs(prev.Rel.X - here0.X) <= same && Math.Abs(prev.Rel.Y - here0.Y) <= same)
                here0 = prev.Rel;
            if (asked.box == null && Boxes.TryGetValue(a.Key, out var kept) && Math.Abs(kept.at.X - here0.X) <= same && Math.Abs(kept.at.Y - here0.Y) <= same
                && (box is not RectangleF nb || nb.Width * nb.Height < kept.box.Width * kept.box.Height))
            {
                box = kept.box;
                frameBy = "the biggest box kept at this place";
            }
            // measured from pixels only: the frame settles in its first moments at a place and then keeps its size.
            // A flat button or menu title has no edges until the pointer lights it up — the frame that hugged the
            // words grew as the hand reached it, half the time (the drop-down list's rows, "View" of a drawn menu)
            if (asked.box == null)
            {
                if (Settled.TryGetValue(a.Key, out var st) && Math.Abs(st.at.X - here0.X) <= same && Math.Abs(st.at.Y - here0.Y) <= same)
                {
                    if ((DateTime.UtcNow - st.since).TotalMilliseconds > SettleMs) { box = st.box; frameBy = "the settled box at this place"; }
                    else Settled[a.Key] = (st.at, box, st.since);
                }
                else Settled[a.Key] = (here0, box, DateTime.UtcNow);
            }
            else Settled.TryRemove(a.Key, out _);
            if (box is RectangleF keep) Boxes[a.Key] = (here0, keep);
            // every occurrence of this read (relative to the window frame, reading order): validate warns when a text
            // the author did not pin with index / within is on screen more than once — the mark may land on the wrong one
            var places = followed == null && found.Count > 1
                ? found.Select(x => new PointF(readArea.X + x.Rect.X + x.Rect.Width / 2 - frame.X, readArea.Y + x.Rect.Y + x.Rect.Height / 2 - frame.Y)).ToArray()
                : null;
            Why($"{readHow}{note}; framed by {frameBy}");
            return new FindResult(true, here0, 0, last, DateTime.UtcNow, Size: m.Size, Box: box, Places: places);
        }
        // where it was a moment ago, first: a search around it costs a few milliseconds, the whole window ~200 ms —
        // and a template target is looked for on every pass while its app is in front
        if (prev is { Found: true } && prev.Root == IntPtr.Zero && f.Nth == 0)
        {
            var was = new PointF(frame.X + prev.Rel.X - area.X, frame.Y + prev.Rel.Y - area.Y);
            var near = Rectangle.Intersect(Rectangle.Round(new RectangleF(was.X - tpl.FW - 48, was.Y - tpl.FH - 48, 2 * tpl.FW + 96, 2 * tpl.FH + 96)),
                                           new Rectangle(0, 0, shot.Width, shot.Height));
            if (near.Width >= tpl.FW + 2 && near.Height >= tpl.FH + 2)
            {
                using var part = shot.Clone(near, shot.PixelFormat);
                var pimg = Template.Gray(part, out int pw, out int ph);
                var (px, py, ps) = Match(pimg, pw, ph, tpl, Template.GrayFull(part), part.Width, part.Height);
                if (Log.Verbose) Log.Debug($"template {f.Template}: near the last spot, score {ps:0.000}");
                if (ps <= f.MaxScore)
                {
                    var hitNear = new PointF(area.X + near.X + px + tpl.FW / 2f, area.Y + near.Y + py + tpl.FH / 2f);
                    return new FindResult(true, new PointF(hitNear.X - frame.X, hitNear.Y - frame.Y), ps, last, DateTime.UtcNow, Size: new SizeF(tpl.FW, tpl.FH),
                                          Visible: TemplateThing(a.Key, VisibleOfTemplate(part, new Point(px + tpl.FW / 2, py + tpl.FH / 2), area.X + near.X - frame.X, area.Y + near.Y - frame.Y, tpl.FW, tpl.FH, new PointF(hitNear.X - frame.X, hitNear.Y - frame.Y)), new PointF(hitNear.X - frame.X, hitNear.Y - frame.Y), tpl));
                }
            }
        }
        // one of several look-alikes (a mixer strip): the n-th good match in reading order, like a text's index
        if (f.Nth > 0)
        {
            var good = MatchRanked(shot, tpl, f.Nth + 12).Where(c => c.score <= f.MaxScore)
                .OrderBy(c => Math.Round(c.y / 8.0)).ThenBy(c => c.x).ToList();
            if (good.Count <= f.Nth) return Miss();
            var g = good[f.Nth];
            var hitN = new PointF(area.X + g.x + tpl.FW / 2f, area.Y + g.y + tpl.FH / 2f);
            return new FindResult(true, new PointF(hitN.X - frame.X, hitN.Y - frame.Y), g.score, last, DateTime.UtcNow, Size: new SizeF(tpl.FW, tpl.FH),
                                  Visible: TemplateThing(a.Key, VisibleOfTemplate(shot, new Point(g.x + tpl.FW / 2, g.y + tpl.FH / 2), area.X - frame.X, area.Y - frame.Y, tpl.FW, tpl.FH, new PointF(hitN.X - frame.X, hitN.Y - frame.Y)), new PointF(hitN.X - frame.X, hitN.Y - frame.Y), tpl));
        }
        var img = Template.Gray(shot, out int iw, out int ih);
        // the same picture of the same place (relative to the window) as last time: the answer is the same too
        var hc = new HashCode();
        hc.AddBytes(img);
        int hash = hc.ToHashCode();
        var place = new Rectangle((int)Math.Round(area.X - frame.X), (int)Math.Round(area.Y - frame.Y), shot.Width, shot.Height);
        if (LastLook.TryGetValue(a.Key, out var look) && look.hash == hash && ReferenceEquals(look.tpl, tpl) && look.area == place)
            return look.res.Found ? look.res with { LastRel = last, At = DateTime.UtcNow } : Miss();
        long fullAt = Environment.TickCount64;
        var (bx, by, score) = Match(img, iw, ih, tpl, Template.GrayFull(shot), shot.Width, shot.Height);
        // a near tie between two places means the picture fits both (a strip captured while selected, and another
        // strip selected now): a mark there could be on the wrong one, so it counts as not found
        if (score <= f.MaxScore && Ambiguous(shot, tpl, bx, by, score, f.MaxScore))
        {
            if (Log.Verbose) Log.Debug($"template {f.Template}: two places fit almost equally — not trusted");
            score = 1;
        }
        if (Log.Verbose) Log.Debug($"template {f.Template}: whole area {shot.Width}x{shot.Height} in {Environment.TickCount64 - fullAt} ms, score {score:0.000}");
        FindResult res;
        if (score > f.MaxScore) res = Miss();
        else
        {
            // the centre of the match (full-size pixels), like a found text's: a ring without coordinates lands on it,
            // and a piece cut from the very edge of its pane does not count as "scrolled past the edge"
            var hit = new PointF(area.X + bx + tpl.FW / 2f, area.Y + by + tpl.FH / 2f);
            res = new FindResult(true, new PointF(hit.X - frame.X, hit.Y - frame.Y), score, last, DateTime.UtcNow, Size: new SizeF(tpl.FW, tpl.FH),
                                 Visible: TemplateThing(a.Key, VisibleOfTemplate(shot, new Point(bx + tpl.FW / 2, by + tpl.FH / 2), area.X - frame.X, area.Y - frame.Y, tpl.FW, tpl.FH, new PointF(hit.X - frame.X, hit.Y - frame.Y)), new PointF(hit.X - frame.X, hit.Y - frame.Y), tpl));
        }
        LastLook[a.Key] = (hash, tpl, place, res);
        return res;
        }
        finally { shot?.Dispose(); }
    }
}
