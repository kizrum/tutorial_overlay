using System.Collections.Concurrent;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Text.Json.Nodes;

namespace TutorialOverlay;

/// <summary>Blocking dialogs: a titled window of the app in front of the step's targets, which window the lesson led to, and the dialog's frame on screen.</summary>
internal static partial class Engine
{
    /// <summary>
    /// A titled window of the same app is in front of the window the step's targets live in — typically a modal
    /// dialog ("Pattern 2 name"): clicks on the main window are swallowed by the app until it is closed.
    /// Context menus have no title and sequence targets inside the dialog are fine.
    /// </summary>
    private static string? BlockingDialog(Step s) => BlockingDialogWindow(s)?.title;

    // the card, the dialog frame and help all ask within one frame: work it out once per frame (and per step)
    private static (Step step, long tick, Blocker? value)? _dialogMemo;

    private static Blocker? BlockingDialogWindow(Step s)
    {
        long tick = Environment.TickCount64;
        if (_dialogMemo is { } dm && ReferenceEquals(dm.step, s) && tick - dm.tick < 25) return dm.value;
        var v = ComputeBlockingDialog(s);
        _dialogMemo = (s, tick, v);
        return v;
    }

    private static IntPtr _lastAppFgWindow;
    private static readonly Dictionary<string, string> SeenState = new();
    private static readonly Dictionary<string, string> RecordedState = new();   // --record: a picture when a mark's state changes

    /// <summary>The current step's targets as they are now (for --record): read without the lock, a moment's race is fine.</summary>
    internal static JsonArray MarkStates()
    {
        var arr = new JsonArray();
        try
        {
            if (_tut is { } t && t.Current is { } s)
            {
                arr.Add((JsonNode)new JsonObject { ["step"] = t.Index, ["title"] = s.Title, ["hint"] = s.Hint });
                foreach (var m in s.Targets.ToList())
                    arr.Add((JsonNode)new JsonObject
                    {
                        ["id"] = m.Id, ["name"] = m.Label, ["state"] = m.Visibility, ["satisfied"] = m.Satisfied,
                        ["at"] = m.Geo is { } g ? J.PtJson(g.A.P) : null, ["anchor"] = m.Anchor.Describe(),
                    });
            }
        }
        catch { }
        return arr;
    }   // verbose log: a mark's visibility as it changes

    /// <summary>
    /// The foreground window, except that a screenshot tool in front does not count: while the user snips the
    /// screen, the app's window that was in front before (a dialog, say) still is as far as the step is concerned.
    /// </summary>
    private static IntPtr AppForegroundWindow()
    {
        var fg = Native.GetForegroundWindow();
        if (fg == IntPtr.Zero) return fg;
        int pid = Native.ProcessId(fg);
        if (pid != 0 && CaptureTools.Contains(ProcName(pid)))
            return _lastAppFgWindow != IntPtr.Zero && Native.IsWindowVisible(_lastAppFgWindow) ? _lastAppFgWindow : fg;
        _lastAppFgWindow = fg;
        return fg;
    }

    /// <summary>A dialog found in the way on this step: it stays in the way while it is open, wherever focus goes.</summary>
    private static (Step step, IntPtr hwnd, bool modal)? _stickyDialog;

    private static Blocker? ComputeBlockingDialog(Step s)
    {
        // Blender hands focus to the window under the pointer: with the pointer off the dialog, the main window was
        // "in front" for a moment, the card dropped "close it first" and the target's mark came up behind the dialog
        if (_stickyDialog is { } sd && ReferenceEquals(sd.step, s))
        {
            var sfr = Native.FrameRect(sd.hwnd);
            // a modal dialog is in the way wherever focus goes; a window that only covered the app is out of the way
            // once the app is brought over it (the user clicked the app: what lay under that window is in reach again)
            if (Native.IsWindow(sd.hwnd) && Native.IsWindowVisible(sd.hwnd) && !Native.IsIconic(sd.hwnd) && (sd.modal || OnTop(sd.hwnd, sfr))
                && (!LessonsOwnWindow(sd.hwnd) || CoversATarget(s, sfr)))
                return new Blocker(sd.hwnd, CleanTitle(Native.WindowTitle(sd.hwnd)), sfr, sd.modal);
            _stickyDialog = null;
        }
        var found = ComputeBlockingDialogNow(s);
        if (found is { } f) _stickyDialog = (s, f.hwnd, f.modal);
        return found ?? InWindowBlocker(s) ?? CoveringWindow(s) ?? CoveringPanel(s);
    }

    /// <summary>
    /// A window of the app lying over where a target of the step is covered, though not in front (Qt's tool window
    /// does not take the focus): the card names it and offers to close it, rather than "another window covers the spot".
    /// </summary>
    private static Blocker? CoveringWindow(Step s)
    {
        foreach (var m in s.Targets.Where(m => !m.Satisfied && m.Visibility == "occluded" && m.CoveredAt is not null))
        {
            var r = m.CoveredAt!.Value;
            var (root, rootPid, _) = Native.HitWindow(new PointF(r.X + r.Width / 2, r.Y + r.Height / 2));
            if (root == IntPtr.Zero || rootPid == Environment.ProcessId) continue;
            var proc = m.Anchor.Process ?? _tut?.Defaults.Process;
            if (proc == null || !Resolver.Pids(proc).Contains(rootPid)) continue;   // another app's window: not ours to close
            var title = CleanTitle(Native.WindowTitle(root));
            if (title.Length == 0) continue;
            var frame = Native.FrameRect(root);
            if (_tut?.Defaults is { Process: not null } d && AnchorNow(d, out _) is AnchorGeo main && main.Root != IntPtr.Zero)
            {
                if (root == main.Root) continue;
                var mf = Native.FrameRect(main.Root);
                if ((long)frame.Width * frame.Height >= (long)mf.Width * mf.Height * 0.6) continue;   // another big window, not a dialog
            }
            return new Blocker(root, title, frame, false);
        }
        return null;
    }

    /// <summary>
    /// A modal dialog drawn inside the window the step works in (WinUI's ContentDialog: Notepad's "Cannot find the
    /// file" at start, "Save changes?"): the app ignores everything else until it is answered, like a modal window.
    /// Not when the step's target is in it, nor when the lesson led to it (the previous step's click opened it).
    /// </summary>
    private static Blocker? InWindowBlocker(Step s)
    {
        var roots = s.Targets.Where(m => m.Geo != null && !m.Satisfied).Select(m => m.Geo!.A.Root).Where(r => r != IntPtr.Zero).ToHashSet();
        if (_tut?.Defaults is { Process: not null } d && AnchorNow(d, out _) is AnchorGeo main) roots.Add(main.Root);
        InWindowDialogs.Watch(roots);
        foreach (var root in roots)
        {
            if (!InWindowDialogs.Known(root))
            {
                // not looked at yet: the step's marks wait a moment rather than flash up under a dialog
                if ((DateTime.UtcNow - s.EnteredAt).TotalMilliseconds < PrepSettleMs) _dialogUndecided = s;
                continue;
            }
            if (InWindowDialogs.Get(root) is not { } f) continue;
            // the app's window covered by another one (the user switched away): no frame drawn over that one
            if (!OnTop(root, f.Frame)) continue;
            if (s.Targets.Any(m => !m.Satisfied && m.Geo != null && f.Frame.Contains(Point.Round(m.Geo.A.P)))) return null;
            // a target not found yet may well be in it ("OK" of the Settings dialog, read a moment after the step
            // began): "close it first" flashed up, and closing it — with Cancel — undid the lesson's work
            if (s.Targets.Any(m => !m.Satisfied && m.Geo == null && m.Visibility is "searching" or "resolving" or "")) return null;
            if (_tut is { } t && LedTo(t, f.Title, "", f.Since, WorkWindowTitles(t, IntPtr.Zero))) return null;
            // an earlier step was clicked in it since it opened ("Tick Dark mode" in Settings): the lesson works there
            if (_tut is { } t2 && t2.Steps.Take(t2.Index).SelectMany(x => x.Targets)
                    .Any(m => m.HitPoint is PointF hp && m.HitPointAt >= f.Since && f.Frame.Contains(Point.Round(hp)))) return null;
            return new Blocker(root, f.Title, f.Frame, modal: true, inWindow: true, dismiss: f.Close);
        }
        return null;
    }

    private static Blocker? ComputeBlockingDialogNow(Step s)
    {
        var fg = AppForegroundWindow();
        if (fg == IntPtr.Zero) return null;
        // the lesson led to it (its Tools window), but it lies over a target of this step in another window: in the
        // way all the same — "another window covers the spot" left the user guessing which and what to do
        if (LessonsOwnWindow(fg) && !CoversATarget(s, Native.FrameRect(fg))) return null;
        // the window a target is looked for in is never in the way, even while its mark is out of sight for a moment
        if (s.Targets.Any(m => !m.Satisfied && Resolver.Get((m.Anchor.Find != null ? m.Anchor.WithoutFind() : m.Anchor).Key) is { Found: true } wr && wr.Root == fg))
            return null;
        var roots = s.Targets.Where(m => m.Geo != null && !m.Satisfied).Select(m => m.Geo!.A.Root).Where(r => r != IntPtr.Zero).ToHashSet();
        int[] pids = s.Targets.Where(m => m.Geo != null).SelectMany(m => m.Geo!.A.Pids).ToArray();
        if (roots.Count == 0 && _tut?.Defaults is { Process: not null } d && AnchorNow(d, out _) is AnchorGeo main0)
        {
            // a step without visible targets (e.g. "press F4"): compare against the app's main window
            roots.Add(main0.Root);
            pids = main0.Pids;
        }
        if (roots.Count == 0 || roots.Contains(fg)) return null;
        int pid = Native.ProcessId(fg);
        if (!pids.Contains(pid)) return null;
        // a sequence step that points into this very window is not "blocked" by it
        if (s.Targets.Any(m => !m.Satisfied && m.Geo?.A.Root == fg)) return null;
        var title = CleanTitle(Native.WindowTitle(fg));
        if (title.Length == 0) return null;
        var frame = Native.FrameRect(fg);
        var main = Native.FrameRect(roots.First());
        if ((long)frame.Width * frame.Height >= (long)main.Width * main.Height * 0.6) return null;   // another big window, not a dialog
        // a modal dialog (Windows disables the window it belongs to): the app ignores clicks until it is answered.
        // Any other window in front is in the way only when it covers a target (Blender's render window over the
        // viewport) or, before the lesson starts, when it lies over the app the lesson works in (Steam's "Special
        // Offers", popped up by itself at start): that is the preparation, step 1 begins once it is closed
        bool modal = !roots.All(Native.IsWindowEnabled);
        if (!modal)
        {
            bool coversTarget = CoversATarget(s, frame);
            var over = Rectangle.Intersect(frame, main);
            bool coversApp = _tut is { } tt && IsPrep(tt, s) && (long)over.Width * over.Height * 4 >= (long)frame.Width * frame.Height;
            if (!coversTarget && !coversApp) return null;
            // the step's first moments: the window a target lives in may not be resolved yet (it is never in the
            // way). Undecided, the step's marks wait too: they must not flash up and go again under "close it first"
            if (!coversTarget && (DateTime.UtcNow - s.EnteredAt).TotalMilliseconds < PrepSettleMs) { _dialogUndecided = s; return null; }
        }
        return new Blocker(fg, title, frame, modal);
    }

    /// <summary>An unfinished target of the step lies under <paramref name="frame"/>: where it is seen, or where it is covered.</summary>
    internal static bool CoversATarget(Step s, Rectangle frame) =>
        s.Targets.Where(m => !m.Satisfied)
            .Select(m => m.Geo is { } g && g.TargetBounds.Width > 0 && g.TargetBounds.Height > 0 ? g.TargetBounds : m.CoveredAt ?? RectangleF.Empty)
            .Any(r => r.Width > 0 && r.Height > 0 && r.IntersectsWith(frame));

    private const int PrepSettleMs = 600;
    private static Step? _dialogUndecided;

    private static bool DialogUndecided(Step s, DateTime now) => ReferenceEquals(_dialogUndecided, s) && (now - s.EnteredAt).TotalMilliseconds < PrepSettleMs;

    /// <summary>Before the lesson's first step has begun: nothing done on it yet.</summary>
    private static bool IsPrep(Tutorial t, Step s) => t.Index == 0 && ReferenceEquals(t.Current, s) && s.History.Count == 0 && !s.Targets.Any(m => m.Satisfied);

    /// <summary>Whether the screen shows <paramref name="hwnd"/> over its frame (our own windows looked through).</summary>
    private static bool OnTop(IntPtr hwnd, Rectangle frame) => OnTop(hwnd, new[]
    {
        new PointF(frame.X + frame.Width / 2f, frame.Y + frame.Height / 2f),
        new PointF(frame.X + frame.Width * 0.25f, frame.Y + frame.Height * 0.25f), new PointF(frame.X + frame.Width * 0.75f, frame.Y + frame.Height * 0.25f),
        new PointF(frame.X + frame.Width * 0.25f, frame.Y + frame.Height * 0.75f), new PointF(frame.X + frame.Width * 0.75f, frame.Y + frame.Height * 0.75f),
    });

    private static bool OnTop(IntPtr hwnd, IEnumerable<PointF> spots)
    {
        bool any = false;
        foreach (var p in spots)
        {
            var hit = Native.HitWindow(p);
            if (hit.rootPid == Environment.ProcessId) continue;
            any = true;
            if (hit.root == hwnd) return true;
        }
        return !any;
    }

    /// <summary>The close button of a window in the way, when the overlay has found it and it is in sight.</summary>
    private static RectangleF? CloseSpot(Blocker d) => d.inWindow ? d.dismiss :
        DialogClose.For(d.hwnd, d.frame) is RectangleF r && OnTop(d.hwnd, new[] { new PointF(r.X + r.Width / 2, r.Y + r.Height / 2) }) ? r : null;

    /// <summary>
    /// A window the lesson itself led to: a target of this or an earlier step lives in it (find.in, written or pinned —
    /// the settings the steps OPTIONS → Audio settings → Theme opened), the step's own condition names it, or the
    /// previous step's click opened it. It is never "a dialog to answer first", even on a step with no target of its
    /// own: asking to close it would undo what the lesson just did. A dialog open before the lesson, or one that
    /// popped up by itself ("Save changes?"), still is.
    /// </summary>
    private static bool LessonsOwnWindow(IntPtr hwnd)
    {
        if (_tut is not { } t) return false;
        // a target of this or an earlier step was shown in it: the lesson works there. Explorer's folder window is
        // small beside the desktop, the biggest window of its process, and passed for a dialog over it
        if (t.MarkedWindows.Contains(hwnd)) return true;
        return LedTo(t, CleanTitle(Native.WindowTitle(hwnd)), Native.ClassName(hwnd),
                     Resolver.Since.TryGetValue(hwnd, out var opened) ? opened : null, WorkWindowTitles(t, hwnd));
    }

    /// <summary>
    /// Titles of the windows the lesson already works in, other than <paramref name="except"/>: where its targets were
    /// shown and where their windows resolve now, the app's main window too.
    /// </summary>
    private static List<string> WorkWindowTitles(Tutorial t, IntPtr except)
    {
        var hwnds = new HashSet<IntPtr>(t.MarkedWindows);
        foreach (var m in t.Steps.Take(t.Index + 1).SelectMany(s => s.Targets))
            if (Resolver.Get((m.Anchor.Find != null ? m.Anchor.WithoutFind() : m.Anchor).Key) is { Found: true } r) hwnds.Add(r.Root);
        if (t.Defaults.Process != null && Resolver.Get(t.Defaults.Key) is { Found: true } main) hwnds.Add(main.Root);
        hwnds.Remove(except);
        hwnds.Remove(IntPtr.Zero);
        return hwnds.Where(Native.IsWindow).Select(h => CleanTitle(Native.WindowTitle(h))).Where(x => x.Length > 0).ToList();
    }

    /// <summary>
    /// <see cref="LessonsOwnWindow"/> by the window's title, class and when it opened (no screen: tests).
    /// <paramref name="others"/>: titles of the windows the lesson already works in. A name one of them answers to is
    /// that window's, not this one's: window "Steam" is Steam's main window, not "Add Non-Steam Game" over it.
    /// </summary>
    internal static bool LedTo(Tutorial t, string title, string cls, DateTime? opened, IReadOnlyCollection<string>? others = null)
    {
        bool Elsewhere(string name) => others != null && others.Any(o => o.Contains(name, StringComparison.OrdinalIgnoreCase));
        if (t.Index < 0 || t.Current is not { } cur) return false;
        // a target of this or an earlier step lives in it
        if (t.Steps.Take(t.Index + 1).SelectMany(s => s.Targets)
            .Any(m => m.Anchor.Find is { HasIn: true, InMain: false } f && f.InMatches(title, cls))) return true;
        // the step itself is about it ("type a name in Preset name", until it disappears)
        bool Names(AnchorSpec? a) => a != null && title.Length > 0
            && (a.Window != null && a.Window != t.Defaults.Window && title.Contains(a.Window, StringComparison.OrdinalIgnoreCase) && !Elsewhere(a.Window)
                || a.Title != null && title.Contains(a.Title, StringComparison.OrdinalIgnoreCase) && !Elsewhere(a.Title)
                || a.WindowClass != null && cls.Equals(a.WindowClass, StringComparison.OrdinalIgnoreCase));
        if (cur.Until.Any(c => Names(c.Anchor))) return true;
        // a target of this or an earlier step is anchored in it by its title ("window": "Save as")
        if (t.Steps.Take(t.Index + 1).SelectMany(s => s.Targets).Any(m => Names(m.Anchor))) return true;
        if (opened is not DateTime at) return false;
        bool RightAfter(Step s) => s.CompletedAt is DateTime done
                                   && at >= done.AddMilliseconds(-1000) && at <= done.AddMilliseconds(Finder.OpenedBeforeStepMs);
        // this step's own keys opened it as it was done (Ctrl+S → "Save as"): the ✓ moment, or the lesson waits for
        // the steps that go on in it
        if (cur.CompletedAt >= cur.EnteredAt && RightAfter(cur)) return true;
        if (t.Index == 0) return false;
        // the previous step's click opened it (Save preset… → Preset name): the lesson led there
        if (at <= cur.EnteredAt.AddMilliseconds(500) && at >= cur.EnteredAt.AddMilliseconds(-Finder.OpenedBeforeStepMs)) return true;
        // or the previous step's keys or click did, and this step came long after (appended once the window was
        // seen). Closing it would undo what the lesson just did
        return RightAfter(t.Steps[t.Index - 1]);
    }

    /// <summary>Window titles may carry control or invisible characters (FL Studio's do): spaces instead, once.</summary>
    private static string CleanTitle(string title)
    {
        var sb = new System.Text.StringBuilder(title.Length);
        foreach (var ch in title)
        {
            var cat = char.GetUnicodeCategory(ch);
            bool junk = char.IsControl(ch) || cat is System.Globalization.UnicodeCategory.Format or System.Globalization.UnicodeCategory.PrivateUse
                        or System.Globalization.UnicodeCategory.Surrogate or System.Globalization.UnicodeCategory.OtherNotAssigned;
            char c = junk || char.IsWhiteSpace(ch) ? ' ' : ch;
            if (c == ' ' && (sb.Length == 0 || sb[^1] == ' ')) continue;
            sb.Append(c);
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// A window in the way is the step's action for now, marked by the same rules as any target (docs/tutorials.md,
    /// "Which mark for what"): the window is framed whole — a rectangle round it says which window — and its close
    /// button, when found, is framed at its own size like every button: what to press. Both in the accent colour,
    /// "do this now"; nothing of it is yellow — yellow means "careful, not that", never what to press.
    /// </summary>
    private static void AddDialogVisuals(Step s, Scene sc, List<RectangleF> avoid)
    {
        if (BlockingDialogWindow(s) is not { } d) return;
        var center = new PointF(d.frame.X + d.frame.Width / 2f, d.frame.Y + d.frame.Height / 2f);
        float k = Native.ScaleAt(center);
        var close = CloseSpot(d);
        var r = (RectangleF)d.frame;
        r.Inflate(6 * k, 6 * k);
        sc.Prims.Add((new Prim { Kind = PrimKind.Rect, Rect = r, Color = Palette.Accent, Width = 3f * k, Radius = 8 * k, Scale = k, Glow = close == null }, 1f));
        avoid.Add(r);
        if (close is RectangleF c)
        {
            c.Inflate(3 * k, 3 * k);   // as 'auto' frames a button: its own box, pad 3
            sc.Prims.Add((new Prim { Kind = PrimKind.Rect, Rect = c, Color = Palette.Accent, Width = 3.5f * k, Radius = 8 * k, Scale = k, Glow = true }, 1f));
            avoid.Add(c);
        }
        // the mascot stands by the dialog and says this itself; a caption of its own only when there is no mascot
        if (_tut is { Mascot: true } && Settings.Current.Mascot) return;
        var text = close != null ? Settings.Current.Text.DialogCloseMark : Settings.Current.Text.DialogMark;
        float px = 15 * k;
        var sz = Theme.Measure(text, Theme.Font(px), 360 * k);
        float w = sz.Width + 24 * k + 4 * k, h = sz.Height + 16 * k;
        var mon = Native.MonitorRectAt(center);
        float x = Math.Clamp(center.X - w / 2, mon.Left + 4 * k, mon.Right - w - 4 * k);
        float y = r.Top - 10 * k - h;
        if (y < mon.Top + 4 * k) y = r.Bottom + 10 * k;
        var box = new RectangleF(x, y, w, h);
        sc.Prims.Add((new Prim { Kind = PrimKind.Label, Rect = box, Text = text, Size = px, Color = Palette.Accent, Scale = k, Radius = 8 * k }, 1f));
        avoid.Add(box);
    }
}
