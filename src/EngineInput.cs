using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;

namespace TutorialOverlay;

/// <summary>Input-driven features: point picking (calibration), drag &amp; drop, key chords, UIA state conditions.</summary>
internal static partial class Engine
{
    // =========================================================== input dispatch (input-consumer thread)

    private static (PointF pt, string button)? _down;

    public static void HandleInput(InputEvent e)
    {
        if (e.Source == InputSource.Probe) return;   // the hook watchdog's 1 px probe: nobody's input
        Events.InputBy = e.By;
        try { Dispatch(e); }
        finally { Events.InputBy = null; }
        if (e.Kind is InputKind.MouseDown or InputKind.KeyDown or InputKind.Wheel)
        {
            _lastInputBy = e.By;
            System.Threading.Interlocked.Exchange(ref _lastInputTick, Environment.TickCount64);
        }
    }

    // who pressed last (for "step_completed": the condition that met is checked on the frame loop, after the input)
    private static volatile string _lastInputBy = "user";
    private static long _lastInputTick;

    /// <summary>Who completed a step that completed "by itself" on the frame loop: whoever acted in the last few seconds.</summary>
    private static string RecentInputBy() =>
        Environment.TickCount64 - System.Threading.Interlocked.Read(ref _lastInputTick) < 5000 ? _lastInputBy : "app";

    private static void Dispatch(InputEvent e)
    {
        switch (e.Kind)
        {
            case InputKind.MouseDown:
                if (_pick != null && TryPick(e)) return;
                _down = (new PointF(e.X, e.Y), e.Button);
                if (!e.Swallowed) { MotionDown(new PointF(e.X, e.Y), e.Button); HandleClick(e); }
                break;
            case InputKind.MouseUp:
                if (_down is { } d && d.button == e.Button)
                {
                    var end = new PointF(e.X, e.Y);
                    float dist = (float)Math.Sqrt((end.X - d.pt.X) * (end.X - d.pt.X) + (end.Y - d.pt.Y) * (end.Y - d.pt.Y));
                    if (dist >= 10 * Native.ScaleAt(end)) HandleDrag(d.pt, end, e.Button);
                    MotionUp(end, e.Button);
                }
                _down = null;
                break;
            case InputKind.Move:
                MotionMove(new PointF(e.X, e.Y));
                break;
            case InputKind.Wheel:
                MotionWheel(e);
                break;
            case InputKind.KeyDown:
                HandleKey(e);
                break;
        }
    }

    // =========================================================== pick: "click the spot" calibration

    private sealed class PickSession
    {
        public readonly TaskCompletionSource<JsonObject> Tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public AnchorSpec? Anchor;
        public int Count = 1;
        public readonly JsonArray Points = new();
        public readonly List<PointF> Rel = new();
        public bool PassThrough;
        public string? Prompt;
    }

    private static volatile PickSession? _pick;

    /// <summary>Waits for the user to click 1..N points; the clicks are swallowed unless passThrough.</summary>
    public static async Task<JsonObject> Pick(JsonNode args, CancellationToken ct)
    {
        var s = new PickSession
        {
            Anchor = J.Has(args, "anchor") ? AnchorSpec.Parse(J.Get(args, "anchor"), _tut?.Defaults) : null,
            Count = Math.Clamp(J.Int(args, "count") ?? 1, 1, 20),
            PassThrough = J.Bool(args, "passThrough") ?? false,
            Prompt = J.Str(args, "prompt") ?? J.Str(args, "text"),
        };
        int timeout = Math.Clamp(J.Int(args, "timeoutMs") ?? 60000, 1000, 600000);
        lock (Sync)
        {
            _pick?.Tcs.TrySetResult(new JsonObject { ["cancelled"] = "superseded" });
            _pick = s;
            InputHook.SwallowNextClick = !s.PassThrough;
        }
        Events.Emit("pick_started", new() { ["count"] = s.Count, ["anchor"] = s.Anchor?.Describe() });
        using var reg = ct.Register(() => EndPick(s, "client gone"));
        var finished = await Task.WhenAny(s.Tcs.Task, Task.Delay(timeout, CancellationToken.None));
        if (finished != s.Tcs.Task) EndPick(s, "timeout");
        return await s.Tcs.Task;
    }

    private static void EndPick(PickSession s, string? cancelled)
    {
        lock (Sync)
        {
            if (_pick != s) return;
            _pick = null;
            InputHook.SwallowNextClick = false;
        }
        var res = new JsonObject { ["points"] = s.Points.DeepClone() };
        if (cancelled != null) res["cancelled"] = cancelled;
        if (s.Rel.Count >= 2)
        {
            // two clicks on neighbouring cells give a grid step directly
            var a = s.Rel[0]; var b = s.Rel[^1];
            res["gridHint"] = new JsonObject
            {
                ["from"] = J.PtJson(a), ["step"] = J.PtJson(new PointF((b.X - a.X) / Math.Max(1, s.Rel.Count - 1), (b.Y - a.Y) / Math.Max(1, s.Rel.Count - 1))),
                ["note"] = "if the clicks were consecutive cells of one row; use as grid {from, step}",
            };
        }
        Events.Emit("pick_finished", new() { ["points"] = s.Points.Count, ["cancelled"] = cancelled });
        s.Tcs.TrySetResult(res);
    }

    private static bool TryPick(InputEvent e)
    {
        var s = _pick;
        if (s == null) return false;
        var pt = new PointF(e.X, e.Y);
        var (_, rootPid, childPid) = Native.HitWindow(pt);
        if (rootPid == OwnPid || childPid == OwnPid)
        {
            InputHook.SwallowNextClick = !s.PassThrough;   // a click on our own card doesn't count
            return true;
        }
        JsonObject info;
        try { info = PointInfo(pt, s.Anchor, out var rel); if (rel is PointF r) s.Rel.Add(r); }
        catch (Exception ex) { info = new JsonObject { ["x"] = e.X, ["y"] = e.Y, ["error"] = ex.Message }; }
        info["button"] = e.Button;
        s.Points.Add(info);
        Events.Emit("pick", new() { ["index"] = s.Points.Count, ["x"] = e.X, ["y"] = e.Y, ["rel"] = info["rel"]?.DeepClone() });
        if (s.Points.Count >= s.Count) EndPick(s, null);
        else InputHook.SwallowNextClick = !s.PassThrough;
        return !s.PassThrough;   // a passed-through click still acts as a normal click
    }

    /// <summary>Everything an agent needs to anchor something at this point.</summary>
    private static JsonObject PointInfo(PointF pt, AnchorSpec? anchor, out PointF? rel)
    {
        rel = null;
        var (root, rootPid, _) = Native.HitWindow(pt);
        var frame = Native.FrameRect(root);
        var color = ScreenCapture.Sample(pt, 1);
        var o = new JsonObject
        {
            ["x"] = (int)pt.X, ["y"] = (int)pt.Y,
            ["process"] = ProcName(rootPid),
            ["window"] = new JsonObject { ["hwnd"] = $"0x{root.ToInt64():X}", ["title"] = Native.WindowTitle(root), ["class"] = Native.ClassName(root), ["frame"] = J.RectJson(frame) },
            ["relToWindow"] = J.PtJson(new PointF(pt.X - frame.X, pt.Y - frame.Y)),
            ["color"] = $"#{color.R:X2}{color.G:X2}{color.B:X2}",
            ["rgb"] = new JsonArray(color.R, color.G, color.B),
        };
        if (anchor != null)
        {
            AnchorGeo? ag;
            lock (Sync) ag = AnchorNow(anchor, out _);
            if (ag == null)
            {
                var r = Resolver.ResolveNow(anchor);
                if (r.Found)
                {
                    var f = Native.FrameRect(r.Root);
                    RectangleF b = r.Rel is RectangleF rr ? new RectangleF(f.X + rr.X, f.Y + rr.Y, rr.Width, rr.Height) : f;
                    var origin = anchor.OriginOf(b);
                    ag = new AnchorGeo { Bounds = b, P = new PointF(origin.X + anchor.Dx, origin.Y + anchor.Dy) };
                }
            }
            if (ag != null)
            {
                rel = new PointF(pt.X - ag.P.X, pt.Y - ag.P.Y);
                o["rel"] = J.PtJson(rel.Value);
                if (ag.Bounds is RectangleF ab) { o["anchorBounds"] = J.RectJson(ab); o["relToBounds"] = J.PtJson(new PointF(pt.X - ab.X, pt.Y - ab.Y)); }
            }
            else o["anchorError"] = "anchor not found";
        }

        // the UIA element under the point, with a few ancestors for context
        try
        {
            var el = AutomationElement.FromPoint(new System.Windows.Point(pt.X, pt.Y));
            var chain = new JsonArray();
            var walker = TreeWalker.ControlViewWalker;
            AutomationElement? cur = el;
            for (int i = 0; i < 4 && cur != null; i++)
            {
                var info = Resolver.Read(cur, cached: false);
                if (info == null) break;
                var node = new JsonObject { ["role"] = info.Role, ["name"] = info.Name };
                if (info.AutomationId.Length > 0) node["automationId"] = info.AutomationId;
                if (info.ClassName.Length > 0) node["className"] = info.ClassName;
                if (info.Rect is RectangleF er)
                {
                    node["rect"] = J.RectJson(er);
                    node["offsetInElement"] = J.PtJson(new PointF(pt.X - er.X, pt.Y - er.Y));
                }
                chain.Add(node);
                try { cur = walker.GetParent(cur); } catch (Exception ex) when (Resolver.IsGone(ex)) { cur = null; }
                if (cur != null && cur == AutomationElement.RootElement) break;
            }
            o["element"] = chain.Count > 0 ? chain[0]!.DeepClone() : null;
            o["ancestors"] = chain;
            // a ready-made anchor: nearest named ancestor + offset
            var named = chain.OfType<JsonObject>().FirstOrDefault(n => (J.Str(n, "name") ?? "").Length > 0 && J.Get(n, "rect") != null);
            if (named != null)
                o["suggestedAnchor"] = new JsonObject
                {
                    ["process"] = ProcName(rootPid),
                    ["element"] = new JsonObject { ["name"] = J.Str(named, "name"), ["role"] = J.Str(named, "role") },
                    ["offset"] = named["offsetInElement"]!.DeepClone(),
                };
        }
        catch (Exception ex) when (Resolver.IsGone(ex) || ex is InvalidOperationException) { }
        return o;
    }

    private static void AddPickVisuals(Scene sc, List<RectangleF> avoid)
    {
        var s = _pick;
        if (s == null) return;
        Native.GetCursorPos(out var cp);
        var p = new PointF(cp.X, cp.Y);
        float k = Native.ScaleAt(p);
        var t = Settings.Current.Text;
        sc.Prims.Add((new Prim { Kind = PrimKind.Circle, A = p, R = 14 * k, Color = Palette.Accent, Width = 2.5f * k, Scale = k }, 1f));
        string title = s.Count > 1 ? string.Format(t.PickCount, s.Points.Count + 1, s.Count) : t.PickTitle;
        string body = s.Prompt ?? t.PickText;
        float px = 14 * k, maxW = 300 * k;
        var bs = Theme.Measure(body, Theme.Font(px), maxW);
        var ts = Theme.Measure(title, Theme.Font(px * 1.05f, true), maxW);
        float w = Math.Max(bs.Width, ts.Width) + 24 * k + 30 * k, h = Math.Max(40 * k, bs.Height + ts.Height + 19 * k);
        var mon = Native.MonitorRectAt(p);
        float x = p.X + 26 * k, y = p.Y + 26 * k;
        if (x + w > mon.Right) x = p.X - 26 * k - w;
        if (y + h > mon.Bottom) y = p.Y - 26 * k - h;
        var box = new RectangleF(x, y, w, h);
        sc.Prims.Add((new Prim { Kind = PrimKind.Info, Rect = box, Title = title, Text = body, Size = px, Color = Palette.Accent, Scale = k, Radius = 8 * k }, 1f));
        avoid.Add(box);
    }

    // =========================================================== drag & drop

    /// <summary>
    /// The list or pane a region named by a text in it stands for (scroll "in" {find: "Item 3"}): the scrollable element
    /// under the text, relative to its window — found once, and kept when the text itself scrolls away. Null: none.
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<ScreenRegion, (IntPtr root, RectangleF rel)?> ScrollAreas = new();

    /// <summary>
    /// The box a text sits in, from the window's own pixels: along the gap between its row and the next (list rows have
    /// background between them) out to the left and right edges, then up and down where nothing is written to the top
    /// and bottom ones. Null when that is no box (too small, or most of the window).
    /// </summary>
    internal static RectangleF? PanelAround(IntPtr root, PointF p)
    {
        var f = Native.FrameRect(root);
        using var bmp = ScreenCapture.CaptureWindow(root, f, 0);
        if (bmp == null) return null;
        var r = PanelAround(bmp, new Point((int)p.X - f.X, (int)p.Y - f.Y), Native.ScaleAt(p));
        return r is Rectangle b ? new RectangleF(b.X + f.X, b.Y + f.Y, b.Width, b.Height) : null;
    }

    internal static Rectangle? PanelAround(Bitmap bmp, Point p, float scale)
    {
        int w = bmp.Width, h = bmp.Height;
        if (p.X < 2 || p.Y < 2 || p.X >= w - 2 || p.Y >= h - 2) return null;
        bool Same(Color a, Color b) => Math.Abs(a.R - b.R) <= 10 && Math.Abs(a.G - b.G) <= 10 && Math.Abs(a.B - b.B) <= 10;
        // the gap between rows: of the rows near the text, the one whose colour runs furthest either side of it (a
        // word, even a bold one, is narrower than the box it is in)
        int reach = (int)(40 * scale);
        int gy = -1, left = p.X, right = p.X;
        Color bg = default;
        for (int y = Math.Max(1, p.Y - reach); y < Math.Min(h - 1, p.Y + reach); y++)
        {
            var c = bmp.GetPixel(p.X, y);
            int l = p.X, r = p.X;
            while (l > 0 && Same(bmp.GetPixel(l - 1, y), c)) l--;
            while (r < w - 1 && Same(bmp.GetPixel(r + 1, y), c)) r++;
            if (l == 0 || r == w - 1) continue;   // reaches the window's edge: its own background, not a box in it
            if (r - l > right - left) { gy = y; bg = c; left = l; right = r; }
        }
        if (gy < 0) return null;
        // up and down: of the columns along that gap, the one whose background runs furthest (right of the words in a
        // list, or its left margin): a list whose words start at its very edge has no margin to go down
        int top = gy, bottom = gy;
        for (int x = left; x <= right; x += Math.Max(1, (int)(3 * scale)))
        {
            int t = gy, b = gy;
            while (t > 0 && Same(bmp.GetPixel(x, t - 1), bg)) t--;
            while (b < h - 1 && Same(bmp.GetPixel(x, b + 1), bg)) b++;
            if (b - t > bottom - top) { top = t; bottom = b; }
        }
        var box = Rectangle.FromLTRB(left, top, right + 1, bottom + 1);
        if (!box.Contains(p) || box.Width < 40 * scale || box.Height < 40 * scale) return null;
        if ((long)box.Width * box.Height >= (long)w * h * 6 / 10) return null;   // the window's own background
        return box;
    }

    private static (bool circle, PointF c, float r, RectangleF rect, AnchorGeo ag)? RegionGeo(ScreenRegion reg)
    {
        bool byText = reg.Rect == null && reg.Radius == null && reg.Anchor.Find != null && !reg.Anchor.IsScreen;
        if (byText && ScrollAreas.TryGetValue(reg, out var known) && known is { } k && Native.IsWindow(k.root))
        {
            var f = Native.FrameRect(k.root);
            var r = new RectangleF(f.X + k.rel.X, f.Y + k.rel.Y, k.rel.Width, k.rel.Height);
            var kag = AnchorNow(reg.Anchor, out _) ?? new AnchorGeo
            {
                P = new PointF(r.X + r.Width / 2, r.Y + r.Height / 2), Root = k.root, Scale = Native.ScaleAt(r.Location),
                Pids = reg.Anchor.Process != null ? Resolver.Pids(reg.Anchor.Process) : new[] { Native.ProcessId(k.root) },
            };
            return (false, new PointF(r.X + r.Width / 2, r.Y + r.Height / 2), 0, r, kag);
        }
        var ag = AnchorNow(reg.Anchor, out _);
        if (ag == null) return null;
        // a text found in the window has the window as its bounds: a frame over the whole window, not the list
        if (byText && ag.Root != IntPtr.Zero && ScrollAreas.TryAdd(reg, null))
        {
            var (p, root) = (ag.P, ag.Root);
            Task.Run(() =>
            {
                try
                {
                    // looked for in the app's own window: a point hit-test lands on our drawings over it
                    var win = AutomationElement.FromHandle(root);
                    var f = Native.FrameRect(root);
                    var found = win.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.IsScrollPatternAvailableProperty, true));
                    System.Windows.Rect best = System.Windows.Rect.Empty;
                    foreach (AutomationElement el in found)
                    {
                        var b = el.Current.BoundingRectangle;
                        if (b.IsEmpty || !b.Contains(new System.Windows.Point(p.X, p.Y))) continue;
                        if (b.Width * b.Height >= 0.8 * f.Width * f.Height) continue;   // the window itself: no list
                        if (best.IsEmpty || b.Width * b.Height < best.Width * best.Height) best = b;
                    }
                    if (!best.IsEmpty)
                    {
                        ScrollAreas[reg] = (root, new RectangleF((float)best.X - f.X, (float)best.Y - f.Y, (float)best.Width, (float)best.Height));
                        Log.Info($"scroll area of \"{reg.Anchor.Find!.TextShown}\": {best}");
                        _stepVersion++;
                    }
                    else if (PanelAround(root, p) is RectangleF panel)
                    {
                        // nothing scrollable in UI Automation (Tk, an app that draws itself): the box the text sits in
                        ScrollAreas[reg] = (root, new RectangleF(panel.X - f.X, panel.Y - f.Y, panel.Width, panel.Height));
                        Log.Info($"scroll area of \"{reg.Anchor.Find!.TextShown}\": the box round it {panel}");
                        _stepVersion++;
                    }
                    else Log.Info($"scroll area of \"{reg.Anchor.Find!.TextShown}\": no scrollable element or box under it");
                }
                catch (Exception e) { Log.Debug("scroll area: " + e.Message); }
            });
        }
        if (reg.Rect is RectangleF rr)
        {
            var r = new RectangleF(ag.P.X + rr.X, ag.P.Y + rr.Y, rr.Width, rr.Height);
            return (false, new PointF(r.X + r.Width / 2, r.Y + r.Height / 2), 0, r, ag);
        }
        if (reg.Radius is float rad || ag.Bounds == null) return (true, ag.P, (reg.Radius ?? 24) * (reg.Radius == null ? ag.Scale : 1), RectangleF.Empty, ag);
        var b = ag.Bounds.Value;
        return (false, new PointF(b.X + b.Width / 2, b.Y + b.Height / 2), 0, b, ag);
    }

    private static bool InRegion(ScreenRegion reg, PointF p)
    {
        var g = RegionGeo(reg);
        if (g == null) return false;
        var v = g.Value;
        if (v.circle) return (p.X - v.c.X) * (p.X - v.c.X) + (p.Y - v.c.Y) * (p.Y - v.c.Y) <= v.r * v.r;
        var r = v.rect; r.Inflate(4 * v.ag.Scale, 4 * v.ag.Scale);
        return r.Contains(p);
    }

    private static void HandleDrag(PointF from, PointF to, string button)
    {
        lock (Sync)
        {
            var t = _tut;
            var step = t is { State: TutorialState.Running, AdvanceAt: null } ? t.Current : null;
            var drags = step?.Until.Where(c => c.Type == "drag").ToList();
            if (step == null || drags == null || drags.Count == 0) return;
            bool any = false;
            foreach (var c in drags)
            {
                if (c.Met || (c.Button != "any" && c.Button != button)) continue;
                if (InRegion(c.From!, from) && InRegion(c.To!, to))
                {
                    if (!DragHoldOk(c))
                    {
                        Events.Emit("drag", new() { ["step"] = t!.Index, ["matched"] = false, ["reason"] = "released_key", ["hold"] = string.Join("+", c.HoldNames) });
                        continue;
                    }
                    c.Met = true;
                    any = true;
                    Events.Emit("drag", new() { ["step"] = t!.Index, ["matched"] = true, ["from"] = J.PtJson(from), ["to"] = J.PtJson(to), ["button"] = button });
                }
            }
            if (!any)
            {
                // only report drags inside the tutorial's app (never other apps' activity)
                var (_, rootPid, _) = Native.HitWindow(from);
                if (t!.Defaults.Process != null && ProcName(rootPid).Equals(t.Defaults.Process, StringComparison.OrdinalIgnoreCase))
                    Events.Emit("drag", new()
                    {
                        ["step"] = t.Index, ["matched"] = false, ["from"] = J.PtJson(from), ["to"] = J.PtJson(to), ["button"] = button,
                        ["startedInFrom"] = drags.Any(c => InRegion(c.From!, from)), ["endedInTo"] = drags.Any(c => InRegion(c.To!, to)),
                    });
            }
        }
    }

    /// <summary>Shows drag conditions: a ring/frame on the source, a frame on the drop zone and an arrow between.</summary>
    private static void AddDragVisuals(Step step, Scene sc, List<RectangleF> avoid, int fgPid)
    {
        foreach (var c in step.Until.Where(c => c.Type == "drag" && c.Show && !c.Met))
        {
            var f = RegionGeo(c.From!);
            var to = RegionGeo(c.To!);
            if (f == null || to == null) continue;
            var fv = f.Value; var tv = to.Value;
            bool hideInactive = _tut?.HideWhenInactive ?? HideWhenInactiveDefault;
            if (hideInactive && !c.From!.Anchor.IsScreen && !AppActive(fv.ag.Pids, c.From.Anchor.Process, fgPid)) continue;
            if (!c.From!.Anchor.IsScreen && !ShowsAnchorWindow(fv.c, fv.ag)) continue;
            float s = fv.ag.Scale;
            var blue = Palette.Named["blue"];
            Prim RegionPrim((bool circle, PointF c, float r, RectangleF rect, AnchorGeo ag) g, Color col) => g.circle
                ? new Prim { Kind = PrimKind.Circle, A = g.c, R = g.r, Color = col, Width = 3 * s, Scale = s }
                : new Prim { Kind = PrimKind.Rect, Rect = g.rect, Color = col, Width = 3 * s, Radius = 8 * s, Scale = s };
            var fp = RegionPrim(fv, blue);
            var tp = RegionPrim(tv, Palette.Success);
            var arrow = DragArrow(fv.circle, fv.c, fv.r, fv.rect, tv.circle, tv.c, tv.r, tv.rect, s);
            arrow.Color = blue;
            foreach (var p in new[] { fp, tp, arrow }) { sc.Prims.Add((p, 1f)); avoid.Add(p.Extent()); }
        }
    }

    /// <summary>
    /// The arrow of a drag: straight from the source's edge to the drop zone's edge when there is room between
    /// them for an arrow one can read; when the two are close or overlap (a short drag, big zones), a bow beside
    /// them — out of the source's side, over to the drop zone's — so it never shrinks to a blob or hides under a frame.
    /// </summary>
    internal static Prim DragArrow(bool fCircle, PointF fc, float fr, RectangleF frect, bool tCircle, PointF tc, float tr, RectangleF trect, float s)
    {
        float gap = 6 * s, minArrow = 40 * s;
        float dx = tc.X - fc.X, dy = tc.Y - fc.Y, len = (float)Math.Sqrt(dx * dx + dy * dy);
        // a drag in place has no direction of its own: show it left to right
        float ux = len < 0.5f ? 1 : dx / len, uy = len < 0.5f ? 0 : dy / len;
        float fe = EdgeAlong(fCircle, fr, frect, ux, uy), te = EdgeAlong(tCircle, tr, trect, ux, uy);
        var arrow = new Prim { Kind = PrimKind.Arrow, Width = 4 * s, Scale = s };
        if (len - fe - te - 2 * gap >= minArrow)
        {
            arrow.A = new PointF(fc.X + ux * (fe + gap), fc.Y + uy * (fe + gap));
            arrow.B = new PointF(tc.X - ux * (te + gap), tc.Y - uy * (te + gap));
            return arrow;
        }
        // beside them: on the side of the drag's line that faces up (the left of a drag to the right)
        float nx = uy, ny = -ux;
        if (ny > 0 || (ny == 0 && nx > 0)) { nx = -nx; ny = -ny; }
        float fn = EdgeAlong(fCircle, fr, frect, nx, ny), tn = EdgeAlong(tCircle, tr, trect, nx, ny);
        var a = new PointF(fc.X + nx * (fn + gap), fc.Y + ny * (fn + gap));
        var b = new PointF(tc.X + nx * (tn + gap), tc.Y + ny * (tn + gap));
        // too short to read as an arrow: spread both ends along the drag, around their middle
        float along = (b.X - a.X) * ux + (b.Y - a.Y) * uy, minBow = 56 * s;
        if (along < minBow)
        {
            float push = (minBow - along) / 2;
            a = new PointF(a.X - ux * push, a.Y - uy * push);
            b = new PointF(b.X + ux * push, b.Y + uy * push);
        }
        float ab = (float)Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Y - a.Y) * (b.Y - a.Y));
        // bow away from the zones: + is the left of tail→tip, which is the chosen side when it faces the same way
        bool left = (b.Y - a.Y) * nx - (b.X - a.X) * ny >= 0;
        // a high bow, so the tip comes down onto the drop zone; a thinner line keeps the head in proportion
        float bow = Math.Max(18 * s, ab * 0.42f);
        arrow.A = a; arrow.B = b; arrow.Bend = left ? bow : -bow; arrow.Width = 3 * s;
        return arrow;
    }

    /// <summary>How far from a zone's centre its edge is in direction (x, y) (a unit vector).</summary>
    private static float EdgeAlong(bool circle, float r, RectangleF rect, float x, float y)
    {
        if (circle) return r;
        float hx = Math.Abs(x) < 1e-4f ? float.MaxValue : rect.Width / 2 / Math.Abs(x);
        float hy = Math.Abs(y) < 1e-4f ? float.MaxValue : rect.Height / 2 / Math.Abs(y);
        return Math.Min(hx, hy);
    }

    // =========================================================== keys

    private static void HandleKey(InputEvent e)
    {
        NoteInput();
        if (e.Vk == 0x1B && _pick is PickSession ps) { EndPick(ps, "esc"); return; }
        lock (Sync)
        {
            var t = _tut;
            var step = t is { State: TutorialState.Running, AdvanceAt: null } ? t.Current : null;
            if (step == null) return;
            int fgPid = ForegroundPid();
            foreach (var c in step.Until.Where(c => c.Type == "key" && !c.Met))
            {
                var proc = c.Anchor?.Process ?? t!.Defaults.Process;
                if (proc != null && !ProcName(fgPid).Equals(proc, StringComparison.OrdinalIgnoreCase)) continue;
                var hit = c.Keys.FirstOrDefault(k => k.Vk == e.Vk && k.Mods == e.Mods);
                if (hit.Vk == 0) continue;
                c.Met = true;
                // only the expected chord is ever reported — other keystrokes are not recorded anywhere
                Events.Emit("key_matched", new() { ["step"] = t!.Index, ["keys"] = hit.ToString() });
            }
        }
    }

    private static bool WantsKeys(Step? step) => _pick != null || (step != null && step.Until.Any(c => c.Type == "key" && !c.Met));

    // =========================================================== UIA state conditions

    private static void EvalUia(Condition c)
    {
        var r = Resolver.Get(c.Anchor!.Key);
        if (r == null || r.Reason == "searching") return;
        string? v = c.Property == "exists" ? (r.Found ? "true" : "false") : r.Found ? r.Value : null;
        bool ok;
        if (c.EqualsText != null) ok = v != null && v.Equals(c.EqualsText, StringComparison.OrdinalIgnoreCase);
        else if (c.ContainsText != null) ok = v != null && v.Contains(c.ContainsText, StringComparison.OrdinalIgnoreCase);
        else if (c.Matches != null)
        {
            try { ok = v != null && Regex.IsMatch(v, c.Matches, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(50)); }
            catch (Exception) { ok = false; }
        }
        else ok = v != null && v.Length > 0 && v.ToLowerInvariant() is not ("false" or "off" or "0" or "collapsed" or "indeterminate");
        c.Met = ok ^ c.Not;
    }

    private static IEnumerable<AnchorSpec> InputAnchors(Step? step)
    {
        if (_pick?.Anchor is AnchorSpec pa) yield return pa;
        if (step == null) yield break;
        foreach (var c in step.Until)
        {
            if (c.From != null) yield return c.From.Anchor;
            if (c.To != null) yield return c.To.Anchor;
            // a scroll condition's area: without it the area never resolved — no wheel hint, and every wheel turn
            // counted as "outside the area"
            if (c.Area != null) yield return c.Area.Anchor;
        }
    }
}
