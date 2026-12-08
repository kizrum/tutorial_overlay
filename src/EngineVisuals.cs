using System.Collections.Concurrent;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Text.Json.Nodes;

namespace TutorialOverlay;

/// <summary>Extra visuals of a step: group outlines, off-screen edge tabs, scroll hints, and the pixel checks of conditions.</summary>
internal static partial class Engine
{
    /// <summary>
    /// Targets of the step drawn as groups: those sharing a <c>group</c> name, two or more of them on screen and one at
    /// least not done yet. One outline goes round each group instead of a frame on each member.
    /// </summary>
    private static HashSet<Mark> GroupedTargets(Step step)
    {
        var res = new HashSet<Mark>();
        foreach (var gr in step.Targets.Where(m => m.Group != null && m.Geo != null).GroupBy(m => m.Group))
            if (gr.Count() >= 2 && gr.Any(m => !m.Satisfied)) res.UnionWith(gr);
        return res;
    }

    /// <summary>The shapes that outline a target (a ring, a frame, corners, a capsule) — a group's outline replaces them.</summary>
    private static bool IsOutline(Prim p) => p.Kind is PrimKind.Circle or PrimKind.Rect or PrimKind.Brackets or PrimKind.Pill;

    /// <summary>A dashed outline round each group's targets, the group's name on its top edge.</summary>
    private static void AddGroupVisuals(HashSet<Mark> grouped, Scene sc, List<RectangleF> avoid)
    {
        foreach (var gr in grouped.GroupBy(m => m.Group))
        {
            var first = gr.First();
            float s = first.Geo!.A.Scale;
            var box = gr.Select(m => m.Geo!.TargetBounds).Aggregate(RectangleF.Union);
            // more room on top, where the name sits across the line
            box = RectangleF.FromLTRB(box.Left - 8 * s, box.Top - 16 * s, box.Right + 8 * s, box.Bottom + 8 * s);
            var hull = new Prim
            {
                Kind = PrimKind.Hull, Rect = box, Radius = 12 * s, Width = 2 * s, Scale = s, Size = 12 * s,
                Color = first.AutoColor ?? Palette.Accent, Text = gr.Key,
            };
            sc.Prims.Add((hull, 1f));
            avoid.Add(hull.Extent());
        }
    }

    /// <summary>
    /// Targets off every monitor (a window dragged half off the screen): a tab on the nearest screen edge, on the line
    /// toward the target, pointing out, with "off screen" beside it. The card says what to do.
    /// </summary>
    private static void AddOffscreenVisuals(Step step, Scene sc, List<RectangleF> avoid)
    {
        var shown = new HashSet<(int, int)>();
        foreach (var m in step.Targets)
        {
            if (m.Satisfied || m.Visibility != "offscreen" || m.OffscreenAt is not PointF pt) continue;
            var tab = EdgeTabFor(pt, Native.WorkAreaAt(pt), Native.ScaleAt(pt));
            if (!shown.Add(((int)tab.Rect.X, (int)tab.Rect.Y))) continue;
            tab.Text = Settings.Current.Text.OffscreenTag;
            sc.Prims.Add((tab, 1f));
            avoid.Add(tab.Extent());
        }
    }

    /// <summary>The edge tab for a point <paramref name="pt"/> outside <paramref name="area"/>: on the edge it is furthest past.</summary>
    internal static Prim EdgeTabFor(PointF pt, RectangleF area, float s)
    {
        float over(float v) => Math.Max(0, v);
        float l = over(area.Left - pt.X), r = over(pt.X - area.Right), u = over(area.Top - pt.Y), d = over(pt.Y - area.Bottom);
        float m = 4 * s, len = 40 * s, depth = 28 * s;
        float cx = ClampIn(pt.X, area.Left + len, area.Right - len), cy = ClampIn(pt.Y, area.Top + len, area.Bottom - len);
        RectangleF rect; PointF dir;
        if (Math.Max(l, r) >= Math.Max(u, d))
        {
            dir = new PointF(r >= l ? 1 : -1, 0);
            rect = new RectangleF(r >= l ? area.Right - depth - m : area.Left + m, cy - len / 2, depth, len);
        }
        else
        {
            dir = new PointF(0, d >= u ? 1 : -1);
            rect = new RectangleF(cx - len / 2, d >= u ? area.Bottom - depth - m : area.Top + m, len, depth);
        }
        return new Prim { Kind = PrimKind.EdgeTab, Rect = rect, B = dir, Vertical = dir.X != 0, Color = Palette.Accent, Scale = s, Size = 12 * s };
    }

    /// <summary>An arrow at the pane's edge plus a caption, for targets that scrolled out of view.</summary>
    /// <summary>
    /// The target scrolled out of its pane: a scroll wheel at the edge it went past, arrows running that way, a
    /// caption, and "≈ N notches" when we know how far it is (~60 px a notch at 100 %). Scrolled past it, the
    /// target is beyond the other edge and the hint turns round by itself. Nothing here is reported to the agent.
    /// </summary>
    private static void AddScrollVisuals(List<Mark> marks, Scene sc, List<RectangleF> avoid, int fgPid)
    {
        var shown = new HashSet<string>();
        foreach (var m in marks)
        {
            if (m.ScrollHint is not { } h || m.Satisfied) continue;
            if (h.dir is not ("up" or "down" or "left" or "right" or "any")) continue;
            // like the marks: nothing over another app the user switched to
            if (!m.Anchor.IsScreen && (m.HideInactive ?? _tut?.HideWhenInactive ?? HideWhenInactiveDefault)
                && !OnShellSurface(m.Anchor, m.Geo?.A.Root ?? IntPtr.Zero) && !AppActive(m.Geo?.A.Pids ?? Array.Empty<int>(), m.Anchor.Process, fgPid)) continue;
            if (!shown.Add(h.dir + h.view)) continue;        // one hint per pane and direction
            float s = Native.ScaleAt(h.toward);
            var at = ScrollHintPoint(h.dir, h.view, h.toward, s);
            var (text, notches) = ScrollHintText(h.dir, h.beyond, h.view, s);
            var wheel = new Prim { Kind = PrimKind.Wheel, A = at, Rect = Prim.WheelBox(at, s),
                                   Text = h.dir + "|" + (notches > 0 ? "≈" + notches : ""), Color = Palette.Accent, Scale = s };
            float px = 14 * s;
            var sz = Theme.Measure(text, Theme.Font(px), 300 * s);
            float w = sz.Width + 28 * s, hh = sz.Height + 16 * s;
            // the caption on the inner side of the wheel
            var box = h.dir switch
            {
                "any" => new RectangleF(at.X - 30 * s - w, at.Y - hh / 2, w, hh),
                "down" => new RectangleF(at.X - w / 2, at.Y - 44 * s - hh, w, hh),
                "up" => new RectangleF(at.X - w / 2, at.Y + 44 * s, w, hh),
                "right" => new RectangleF(at.X - 30 * s - w, at.Y - hh / 2, w, hh),
                _ => new RectangleF(at.X + 30 * s, at.Y - hh / 2, w, hh),
            };
            var label = new Prim { Kind = PrimKind.Label, Rect = box, Text = text, Size = px, Color = Palette.Accent, Scale = s, Radius = 8 * s };
            sc.Prims.Add((wheel, 1f));
            avoid.Add(wheel.Rect);
            // the mascot says it in its bubble: the caption would only repeat it
            if (_tut is { Mascot: true } && Settings.Current.Mascot) continue;
            sc.Prims.Add((label, 1f));
            avoid.Add(box);
        }
    }

    /// <summary>The area a find anchor is looked for in (the element, or its "within" part), on screen.</summary>
    /// <summary>A find anchor whose search area is a scrollable part (an element or a part of it), not a whole window.</summary>
    // a pane (a UIA path), or a part of a window big enough to be a list (an app's own browser); a strip such as
    // a menu bar or toolbar ("within" 300x60) does not scroll
    internal static bool ScrollsToFind(AnchorSpec a) => a.Find != null
        && (a.Path.Count > 0 || a.Find.Within is RectangleF w && Math.Min(w.Width, w.Height) >= 120);

    private static RectangleF? FindArea(AnchorSpec a)
    {
        if (a.Find == null) return null;
        var r = Resolver.Get(a.WithoutFind().Key);
        if (r is not { Found: true } || !Native.IsWindow(r.Root) || Native.IsIconic(r.Root)) return null;
        var frame = Native.FrameRect(r.Root);
        RectangleF b = r.Rel is RectangleF rel ? new RectangleF(frame.X + rel.X, frame.Y + rel.Y, rel.Width, rel.Height) : frame;
        var area = a.Find.Within is RectangleF w ? new RectangleF(b.X + w.X, b.Y + w.Y, w.Width, w.Height) : b;
        area.Intersect(b);
        if (area.Width < 40 || area.Height < 40) return null;
        // only where the user can scroll it now: its window in front and nothing over the area. Another window opened
        // by mistake (Blender's render window, a dialog) is what needs closing — a wheel drawn there sent them
        // scrolling something they could not even see
        var mid = new PointF(area.X + area.Width / 2, area.Y + area.Height / 2);
        if (Native.HitWindow(mid).root != r.Root || Native.GetForegroundWindow() != r.Root) return null;
        return area;
    }

    /// <summary>Where the wheel stands: just inside the edge the target went past, in line with the target.</summary>
    private static PointF ScrollHintPoint(string dir, RectangleF view, PointF toward, float s) => dir switch
    {
        "any" => new PointF(view.Right - 60 * s, view.Y + view.Height / 2),
        "down" => new PointF(toward.X, view.Bottom - 46 * s),
        "up" => new PointF(toward.X, view.Top + 46 * s),
        "right" => new PointF(view.Right - 30 * s, toward.Y),
        _ => new PointF(view.Left + 30 * s, toward.Y),
    };

    private static (string text, int notches) ScrollHintText(string dir, float beyond, RectangleF view, float s)
    {
        var loc = Settings.Current.Text;
        if (dir == "any") return (loc.ScrollFind, 0);
        string text = dir switch { "up" => loc.ScrollUp, "down" => loc.ScrollDown, "left" => loc.ScrollLeft, _ => loc.ScrollRight };
        // bring it in a little past the edge, not just to it
        int notches = beyond < 0 ? 0 : Math.Clamp((int)Math.Ceiling((beyond + Math.Min(view.Height, view.Width) * 0.15f) / (60 * s)), 1, 99);
        return (notches > 0 ? $"{text} · ≈{notches}" : text, notches);
    }

    private static bool OnAnyMonitor(PointF p) => Native.VirtualScreen().Contains((int)p.X, (int)p.Y)
        && Native.MonitorRectAt(p).Contains((int)p.X, (int)p.Y);

    /// <summary>
    /// Is the anchor's own window what is actually on screen at <paramref name="p"/>? Another app's window
    /// on top (or one of the app's own floating windows / menus covering a mark that belongs elsewhere)
    /// hides the mark instead of making it float over unrelated UI.
    /// </summary>
    /// <param name="target">the target's own rectangle when known (a found text's, not its window's)</param>
    private static bool ShowsAnchorWindow(PointF p, AnchorGeo ag, RectangleF? target = null)
    {
        var (root, rootPid, childPid) = Native.HitWindow(p);
        if (root == IntPtr.Zero) return false;
        if (rootPid == OwnPid) return true;
        if (root == ag.Root) return true;
        if (CaptureTools.Contains(ProcName(rootPid))) return true;
        // or a popup another process draws for the app, owned by its window (a web page's drop-down in WebView2)
        if (ag.Pids.Contains(rootPid) || ag.Pids.Contains(childPid)
            || Native.GetWindow(root, Native.GW_OWNER) is var owner && owner != IntPtr.Zero && ag.Pids.Contains(Native.ProcessId(owner)))
        {
            var cls = Native.ClassName(root);
            // (asked of WinUI's popups only: a search inside any popup loaded slow apps' UI Automation — Steam's menus)
            if (cls.Contains("tooltip", StringComparison.OrdinalIgnoreCase)
                || cls == "Microsoft.UI.Content.PopupWindowSiteBridge" && ToolTipPopup(root)) return true;
            if (ShowsAppPopup(root, ag, target)) return true;
        }
        return false;
    }

    private static readonly ConcurrentDictionary<IntPtr, (bool tip, long at)> ToolTipPopups = new();

    /// <summary>
    /// A popup of the app that is a tooltip, though its class does not say so: WinUI draws tooltips in the same
    /// PopupHost windows as its menus. A tooltip over the target is no window in the way — the card told the user to
    /// close "PopupHost", a hint that goes by itself. Asked of UI Automation once per window, off the frame thread;
    /// until it answers, the popup counts as covering.
    /// </summary>
    private static bool ToolTipPopup(IntPtr popup)
    {
        long now = Environment.TickCount64;
        // a "no" is asked again soon: a popup asked as it opened had no tooltip in its tree yet (WinUI's "F8" hint for a
        // keyboard accelerator), and the "no" stood 4 s — the card told the user to close "PopupHost"
        if (ToolTipPopups.TryGetValue(popup, out var known) && now - known.at < (known.tip ? 4000 : NoTipAgainMs)) return known.tip;
        if (ToolTipAsking.TryAdd(popup, 0))
            System.Threading.Tasks.Task.Run(() => { try { ToolTipWindow(popup, fresh: true); } finally { ToolTipAsking.TryRemove(popup, out _); } });
        return known.tip;
    }

    private static readonly ConcurrentDictionary<IntPtr, byte> ToolTipAsking = new();

    /// <summary>How long "not a tooltip" stands before the popup is asked again.</summary>
    private const int NoTipAgainMs = 500;

    /// <summary>
    /// A WinUI popup that is a tooltip (asked now, on the caller's thread; remembered for the frame loop). The tooltip
    /// sits a few levels down: PopupHost › InputSite › Popup › ToolTip — so the chain of first children is walked,
    /// each level's children looked at, never a search of all inside (the app's UI Automation serves one at a time).
    /// </summary>
    internal static bool ToolTipWindow(IntPtr popup, bool fresh = false)
    {
        // remembered briefly either way: WinUI hands the same PopupHost window to a menu, then to a tooltip
        if (!fresh && ToolTipPopups.TryGetValue(popup, out var known) && Environment.TickCount64 - known.at < (known.tip ? 1500 : NoTipAgainMs)) return known.tip;
        bool tip = false;
        try
        {
            var el = System.Windows.Automation.AutomationElement.FromHandle(popup);
            var isTip = new System.Windows.Automation.PropertyCondition(System.Windows.Automation.AutomationElement.ControlTypeProperty, System.Windows.Automation.ControlType.ToolTip);
            var walker = System.Windows.Automation.TreeWalker.RawViewWalker;
            for (int depth = 0; el != null && depth < 4 && !tip; depth++)
            {
                tip = el.Current.ControlType == System.Windows.Automation.ControlType.ToolTip
                      || el.FindFirst(System.Windows.Automation.TreeScope.Children, isTip) != null;
                el = walker.GetFirstChild(el);
            }
        }
        catch { }
        ToolTipPopups[popup] = (tip, Environment.TickCount64);
        if (tip) Log.Debug($"popup 0x{popup.ToInt64():X} is a tooltip: not in the way, not where a target is");
        foreach (var k in ToolTipPopups.Keys.Where(k => !Native.IsWindow(k)).ToList()) ToolTipPopups.TryRemove(k, out _);
        return tip;
    }

    /// <summary>
    /// The window over the target is the app's own menu or flyout, and the target is in it. Modern apps (WinUI 3:
    /// Notepad, Paint, Terminal…) list a menu's items in the main window's UI Automation tree but draw them in a popup
    /// window of their own (Microsoft.UI.Content.PopupWindowSiteBridge), so the main window is the anchor's root and
    /// the popup is what lies over the item. Such a popup is owned by the anchor's window, has no caption, and the
    /// target lies wholly inside it. A dialog over the target (it has a caption) still occludes it.
    /// Windows' own menus (#32768) and a drop-down's list (ComboLBox) have no owner at all, Tk's menus another one:
    /// they belong to the app by the thread that made them, the one its window runs on.
    /// </summary>
    private static bool ShowsAppPopup(IntPtr popup, AnchorGeo ag, RectangleF? target)
    {
        // a text found in the window has the window as its anchor's bounds: the text's own rectangle is what counts
        if ((target ?? ag.Bounds) is not RectangleF b || ag.Root == IntPtr.Zero) return false;
        bool owned = Native.GetAncestor(popup, Native.GA_ROOTOWNER) == Native.GetAncestor(ag.Root, Native.GA_ROOTOWNER);
        if (!owned && !PopupOfTheAppsThread(popup, ag.Root)) return false;
        int style = Native.GetWindowLong(popup, Native.GWL_STYLE);
        // a drop-down's list can be a child of the desktop rather than a popup
        if ((owned && (style & Native.WS_POPUP) == 0) || (style & Native.WS_CAPTION) == Native.WS_CAPTION) return false;
        RectangleF fr = Native.FrameRect(popup);
        if (b.Left >= fr.Left - 2 && b.Top >= fr.Top - 2 && b.Right <= fr.Right + 2 && b.Bottom <= fr.Bottom + 2) return true;
        // a row as wide as its list (a drop-down's item, framed with a margin) reaches past the popup's edge a little:
        // its middle inside and most of it in the popup is still the popup's own
        var cut = RectangleF.Intersect(b, fr);
        return fr.Contains(new PointF(b.X + b.Width / 2, b.Y + b.Height / 2)) && cut.Width * cut.Height >= 0.6f * b.Width * b.Height;
    }

    /// <summary>
    /// The target's own rectangle for <see cref="ShowsAnchorWindow"/>: its frame when it has one, else a small square
    /// round where it is clicked (a found text with no shapes has an empty TargetBounds at 0,0).
    /// </summary>
    private static RectangleF OwnRect(MarkGeo geo)
    {
        if (geo.TargetBounds.Width > 0 && geo.TargetBounds.Height > 0) return geo.TargetBounds;
        if (geo.Bounds.Width > 0 && geo.Bounds.Height > 0) return geo.Bounds;
        float r = 6 * geo.A.Scale;
        return new RectangleF(geo.Center.X - r, geo.Center.Y - r, 2 * r, 2 * r);
    }

    /// <summary>
    /// A popup made by the thread the app's window runs on, whatever owns it: Windows' menus and a drop-down's list
    /// have no owner, Tk's menus belong to a hidden window of its own. A dialog has a caption and is told apart by it.
    /// </summary>
    internal static bool PopupOfTheAppsThread(IntPtr popup, IntPtr appWindow)
    {
        uint tp = Native.GetWindowThreadProcessId(popup, out _), ta = Native.GetWindowThreadProcessId(appWindow, out _);
        return tp != 0 && tp == ta;
    }

    private static (PointF pt, AnchorGeo ag)? ProbePoint(Mark m)
    {
        var chk = m.Check!;
        AnchorGeo? ag = chk.Anchor == null ? m.Geo!.A : AnchorNow(chk.Anchor, out _);
        if (ag == null) return null;
        var pt = chk.At is PointF at ? new PointF(ag.P.X + at.X, ag.P.Y + at.Y) : m.Geo!.Center;
        return (pt, ag);
    }

    private static IEnumerable<(PointF p, int r)> ConditionProbes(Step s)
    {
        foreach (var c in s.Until.Where(c => c.Type == "pixel" && c.Pixel?.Anchor != null))
        {
            var ag = AnchorNow(c.Pixel!.Anchor!, out _);
            if (ag == null) continue;
            yield return (c.Pixel.At is PointF pa ? new PointF(ag.P.X + pa.X, ag.P.Y + pa.Y) : ag.P, c.Pixel.Radius);
        }
    }

    /// <summary>Whether the mark's probe can be read now: not already being read, and the app itself is under it.</summary>
    private static bool CanSample(Mark m, PointF pt, AnchorGeo ag)
    {
        if (m.CheckSampling) return false;
        if (!m.Anchor.IsScreen && !ShowsAnchorWindow(pt, ag)) return false;   // covered: don't conclude anything
        return Native.HitWindow(pt).rootPid != OwnPid;  // under our card / a button: can't see the app there
    }

    /// <summary>
    /// Reads the screen at the marks' probes off the UI thread and outside <see cref="Sync"/> (a screen read waits
    /// for the compositor; clicks and tool calls must not wait for it), then judges the colours under the lock.
    /// All the probes due in one frame share one screen read: a step with a row of 18 cells used to read the screen
    /// 18 times every 150 ms, and those reads, each synchronised with the compositor, made the mouse, the mascot and
    /// the clicks lag.
    /// </summary>
    private static void RunPixelChecks(List<(Mark m, PointF pt)> due)
    {
        var batch = due.Select(d => (d.m, d.pt, chk: d.m.Check!, epoch: d.m.Epoch)).ToList();
        foreach (var b in batch) b.m.CheckSampling = true;
        System.Threading.Tasks.Task.Run(() =>
        {
            var colors = new Color[batch.Count];
            try
            {
                foreach (var grp in Enumerable.Range(0, batch.Count).GroupBy(i => batch[i].chk.Radius))
                {
                    var idx = grp.ToList();
                    var read = ScreenCapture.SampleMany(idx.Select(i => batch[i].pt).ToList(), grp.Key);
                    for (int k = 0; k < idx.Count; k++) colors[idx[k]] = read[k];
                }
            }
            catch (Exception e)
            {
                Log.Debug("pixel checks: " + e.Message);
                lock (Sync) foreach (var b in batch) if (b.m.Epoch == b.epoch) b.m.CheckSampling = false;
                return;
            }
            lock (Sync)
            {
                for (int i = 0; i < batch.Count; i++)
                {
                    var (m, pt, chk, epoch) = batch[i];
                    // the step was left or entered again meanwhile: this reading belongs to the old visit
                    if (m.Epoch != epoch) continue;
                    m.CheckSampling = false;
                    if (!ReferenceEquals(m.Check, chk)) continue;
                    var color = colors[i];
                    bool ok = chk.Evaluate(color);
                    if (m.CheckOk == ok) continue;
                    bool first = m.CheckOk == null;
                    m.CheckOk = ok;
                    Events.Emit("check_changed", new()
                    {
                        ["mark"] = m.Id, ["ok"] = ok, ["initial"] = first, ["color"] = $"#{color.R:X2}{color.G:X2}{color.B:X2}",
                        ["at"] = J.PtJson(pt), ["step"] = _tut?.Index,
                    });
                }
            }
        });
    }
}
