using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Linq;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Threading;

namespace TutorialOverlay;

/// <summary>Where a template was last found, relative to its window's frame (so marks follow window moves).</summary>
/// <summary>Where a template / text was last found; PrevRel is the sighting before LastRel (which way it was moving).</summary>
/// <summary>Size: of the found text / template piece (what a shape without coordinates frames); kept while it is out of view.</summary>
internal sealed record FindResult(bool Found, PointF Rel, float Score, PointF? LastRel, DateTime At, PointF? PrevRel = null, DateTime LastSeenAt = default, bool Moving = false, string? Went = null, SizeF Size = default, IntPtr Root = default, RectangleF? Visible = null, RectangleF? Box = null,
                              PointF[]? Places = null, string? Closed = null, bool InkLeft = false, bool LooksLike = false,
                              IntPtr In = default);   // the window the anchor itself resolved to when it was searched

/// <summary>
/// Visual anchors: finds templates inside the anchor's element using the window's own pixels (PrintWindow),
/// a few times per second, on its own thread. That is what lets marks follow content that scrolls
/// (piano roll keys, playlist bars) in apps whose UIA only exposes big panels.
/// </summary>
internal static partial class Finder
{
    public static readonly ConcurrentDictionary<string, Template> Templates = new();
    private static readonly ConcurrentDictionary<string, FindResult> Results = new();
    /// <summary>The biggest control measured around a text, and where (window-relative) it was.</summary>
    private static readonly ConcurrentDictionary<string, (PointF at, RectangleF box)> Boxes = new();
    /// <summary>What UI Automation said about the control under a text, and where (null box: it names none there — asked once per place).</summary>
    private static readonly ConcurrentDictionary<string, (PointF at, RectangleF? box)> UiaBoxes = new();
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

    /// <summary>An anchor got a new key (pinned to its window): its last result, follower and frame go with it.</summary>
    public static void Carry(string from, string to)
    {
        if (Results.TryGetValue(from, out var r)) Results[to] = r;
        if (Tracks.TryGetValue(from, out var tr)) Tracks[to] = tr;
        if (Boxes.TryGetValue(from, out var b)) Boxes[to] = b;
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
                    int every = Tracks.ContainsKey(a.Key) && g is { Found: true } ? TextConfirmMs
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
                    Results[a.Key] = Search(a, prevRes) with { In = inRoot };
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
            .SelectMany(g => g.OrderByDescending(w => (long)w.Frame.Width * w.Frame.Height).Skip(1))
            .Where(w => Native.IsWindowVisible(w.Hwnd)).Select(w => w.Hwnd).ToList();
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
        bool Fresh(IntPtr h) => Resolver.Since.TryGetValue(h, out var at) && at >= fromStep;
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
            var r = SearchIn(a.WithHwnd(h), PrevIn(h));
            if (r.Found) { if (Log.Verbose) Log.Debug($"  found in fresh {W(h)}"); return r with { Root = h }; }
        }
        var main = SearchIn(a, prev is { Root: var pr } && pr == IntPtr.Zero ? prev : null);
        if (main.Found) { if (Log.Verbose) Log.Debug("  found in main"); return main; }
        if (Log.Verbose) Log.Debug("  not in main");
        foreach (var h in stale)
        {
            var r = SearchIn(a.WithHwnd(h), PrevIn(h));
            if (r.Found) { if (Log.Verbose) Log.Debug($"  found in stale {W(h)}"); return r with { Root = h }; }
        }
        var miss = main;
        // last seen in a menu: a miss still belongs to that window (its last position is relative to it)
        return prev is { Root: var seenIn } && seenIn != IntPtr.Zero && miss.Root == IntPtr.Zero ? miss with { Root = seenIn } : miss;
    }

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
            .SelectMany(g => g.OrderByDescending(w => (long)w.Frame.Width * w.Frame.Height).Skip(1))   // not the main window
            .Where(w => Native.IsWindowVisible(w.Hwnd) && f.InMatches(Native.WindowTitle(w.Hwnd), w.Class))
            .Select(w => w.Hwnd).ToList();
        if (prev is { Found: true, Root: var was } && mine.Remove(was)) mine.Insert(0, was);
        if (Log.Verbose) Log.Debug($"find text \"{f.TextShown}\" in {f.InShown}: {mine.Count} such window(s) open");
        foreach (var h in mine)
        {
            var r = SearchIn(a.WithHwnd(h), h == (prev?.Root ?? IntPtr.Zero) ? prev : null);
            if (r.Found) return r with { Root = h };
        }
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
    private static RectangleF? UiaControlAt(PointF p, RectangleF words, IntPtr root)
    {
        try
        {
            int pid = Native.ProcessId(root);
            var el = System.Windows.Automation.AutomationElement.FromPoint(new System.Windows.Point(p.X, p.Y));
            var walker = System.Windows.Automation.TreeWalker.ControlViewWalker;
            for (int i = 0; i < 3 && el != null; i++)
            {
                // our own card or mascot over the words, or another app: nothing to learn here
                if (el.Current.ProcessId != pid) { if (Log.Verbose) Log.Debug($"  uia box: the element at the words is another process's ({el.Current.ProcessId})"); return null; }
                var info = Resolver.Read(el, cached: false);
                if (info?.Rect is not RectangleF er) return null;
                if (Log.Verbose) Log.Debug($"  uia box: {info.Role} \"{info.Name}\" {Rectangle.Round(er)} around the words {Rectangle.Round(words)}");
                var held = RectangleF.Inflate(er, 2, 2);
                if (!held.Contains(words)) return null;
                if (ClickableRoles.Contains(info.Role))
                    return er.Width <= Math.Max(words.Width * 8, words.Width + 400) && er.Height <= words.Height * 5 ? er : null;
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
                        if (best is not RectangleF b || dr.Width * dr.Height < b.Width * b.Height) best = dr;
                    }
                    if (Log.Verbose) Log.Debug($"  uia box: in {info.Role} \"{info.Name}\": {(best is RectangleF bb ? Rectangle.Round(bb).ToString() : "no clickable item holds the words")}");
                    return best;
                }
                el = walker.GetParent(el);
            }
        }
        catch (Exception e) when (Resolver.IsGone(e) || e is InvalidOperationException || e is System.Runtime.InteropServices.COMException) { }
        return null;
    }

    /// <summary>A window this young is not read yet: menus slide and fade in for about this long.</summary>
    private const int OpeningMs = 400;

    /// <summary>How long a text found a moment ago stays put through reads that miss it.</summary>
    private const int HoldMs = 1200;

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

    private static FindResult SearchIn(AnchorSpec a, FindResult? prev)
    {
        var f = a.Find!;
        PointF? last = prev?.Found == true ? prev.Rel : prev?.LastRel;
        PointF? before = prev?.Found == true ? prev.LastRel : prev?.PrevRel;
        DateTime seenAt = prev?.Found == true ? prev.At : prev?.LastSeenAt ?? default;
        // was it moving (scrolled) just before it went missing? then it went off; still, it is just unreadable
        Tracks.TryGetValue(a.Key, out var pt);
        string? went = prev?.Found == true ? pt?.Went() : prev?.Went;
        bool moving = prev?.Found == true ? pt != null && pt.Scrolling || went != null
                                          : prev?.Moving ?? false;
        FindResult Miss() => new(false, default, 1, last, DateTime.UtcNow, before, seenAt, moving, went, prev?.Size ?? default);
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
        Track? followed = f.Text != null && prev is { Found: true } && Tracks.TryGetValue(a.Key, out var tk) ? tk : null;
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
            var found = FindIn(shot, f, out var read, followed != null ? 1_000_000f : WholeAreaBudget);
            if (followed != null && found.Count == 0)
            {
                // not in the band around where it was followed to: read the whole area before calling it gone
                Tracks.TryRemove(a.Key, out _);
                followed = null;
                readArea = area;
                shot.Dispose();
                shotAt = DateTime.UtcNow;
                shot = ScreenCapture.CaptureWindowOrScreen(r.Root, Rectangle.Round(readArea));
                if (shot == null) return Miss();
                found = FindIn(shot, f, out read, WholeAreaBudget);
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
                    return prev;
                if (found.Count <= f.Nth)
                {
                    Tracks.TryRemove(a.Key, out var lostTrack);
                    // the same word still where it stood, only drawn differently (a new theme, hovered, pressed): the
                    // mark may wait there. Other words there (the header under a menu that closed) or none: it may not
                    bool sameWord = false;
                    if (prev is { Found: true } && lostTrack != null)
                    {
                        var was1 = new PointF(frame.X + prev.Rel.X - readArea.X, frame.Y + prev.Rel.Y - readArea.Y);
                        sameWord = SameShape(shot, new Point((int)Math.Round(was1.X - lostTrack.W / 2f), (int)Math.Round(was1.Y - lostTrack.H / 2f)), lostTrack);
                    }
                    // words that nearly spell it are read in the area: it is likely there, only misread — scrolling
                    // would not bring it, so no wheel says to
                    bool looksLike = f.Texts.Any(t => Ocr.Resembles(read, t));
                    return Miss() with { InkLeft = sameWord || prev?.InkLeft == true && !prev.Found, LooksLike = looksLike };
                }
                // it stood still and now reads only far away: its own place turned unreadable (a list item got
                // selected, white on blue) while the same words show elsewhere ("Counter-Strike 2 Update" in the news
                // beside Steam's library list). Read the old place closer; still nothing, but words there: the mark
                // stays. It moves only when the old place is empty or the content scrolled
                if (prev is { Found: true } && !moving && prev.Size.Width > 0 && f.Nth == 0)
                {
                    var was0 = new PointF(frame.X + prev.Rel.X - readArea.X, frame.Y + prev.Rel.Y - readArea.Y);
                    float lh = Math.Max(prev.Size.Height, 8);
                    if (!found.Any(x => Math.Abs(x.Rect.X + x.Rect.Width / 2 - was0.X) + Math.Abs(x.Rect.Y + x.Rect.Height / 2 - was0.Y) < lh * 3))
                    {
                        var oldRect = new RectangleF(was0.X - prev.Size.Width / 2, was0.Y - lh / 2, prev.Size.Width, lh);
                        if (ReadAround(shot, oldRect, f) is RectangleF again)
                        {
                            if (Log.Verbose) Log.Debug($"find text \"{f.TextShown}\": read again where it stood (the far copies are others)");
                            found = new List<TextMatch> { new(f.Text!, again, 0) };
                        }
                        else if (HasInk(shot, oldRect))
                        {
                            if (Log.Verbose) Log.Debug($"find text \"{f.TextShown}\": unreadable where it stood, words still there — the mark stays");
                            return prev;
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
            var c = new PointF(readArea.X + m.X + m.Width / 2, readArea.Y + m.Y + m.Height / 2);
            // the tracker moved it since this shot was taken: its position is newer than ours
            if (Tracks.TryGetValue(a.Key, out var live) && live.MovedAt > shotAt && prev is { Found: true }) return prev;
            StartTracking(a.Key, shot, m, readArea, area, r.Root);
            // the control the words sit on (a tab, a drop-down with its arrow): what is framed and clicked,
            // relative to the words' centre so it moves with them while they are followed
            RectangleF? box = null;
            try
            {
                var tr = Rectangle.Round(m);
                if (Icons.ControlBox(Template.GrayFull(shot), shot.Width, shot.Height, tr) is Rectangle cb)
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
            if (!uiaKnown)
            {
                var words = new RectangleF(readArea.X + m.X, readArea.Y + m.Y, m.Width, m.Height);
                var ub = UiaControlAt(c, words, r.Root);
                UiaBoxes[a.Key] = (new PointF(c.X - frame.X, c.Y - frame.Y), ub is RectangleF u ? new RectangleF(u.X - c.X, u.Y - c.Y, u.Width, u.Height) : null);
                asked = UiaBoxes[a.Key];
            }
            // the item UIA names is the control: a pixel measure of a menu still fading in (narrower) never wins over it
            if (asked.box is RectangleF uiaBox) box = uiaBox;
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
                box = kept.box;
            if (box is RectangleF keep) Boxes[a.Key] = (here0, keep);
            // every occurrence of this read (relative to the window frame, reading order): validate warns when a text
            // the author did not pin with index / within is on screen more than once — the mark may land on the wrong one
            var places = followed == null && found.Count > 1
                ? found.Select(x => new PointF(readArea.X + x.Rect.X + x.Rect.Width / 2 - frame.X, readArea.Y + x.Rect.Y + x.Rect.Height / 2 - frame.Y)).ToArray()
                : null;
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
