using System.Collections.Concurrent;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Text.Json.Nodes;

namespace TutorialOverlay;

/// <summary>Per-frame work on the UI thread: Tick, the foreground app, resolving anchors and computing each mark.</summary>
internal static partial class Engine
{
    // =========================================================== per-frame (UI thread)

    public sealed class Frame
    {
        public Scene? Scene;
        public bool Changed;
        public List<ButtonGeo> Buttons = new();
        public CardModel Card = new();
        public MascotInput? Mascot;
    }

    public static Frame Tick()
    {
        var now = DateTime.UtcNow;
        var f = new Frame();
        lock (Sync)
        {
            var t = _tut;
            var step = t is { State: TutorialState.Running } ? t.Current : null;
            var marks = (step?.Targets ?? Enumerable.Empty<Mark>()).Concat(Free).ToList();

            // what the resolver should keep fresh
            var anchors = marks.Select(m => m.Anchor)
                .Concat(marks.Where(m => m.Opens != null).Select(m => m.Opens!))
                .Concat(marks.Where(m => m.Check?.Anchor != null).Select(m => m.Check!.Anchor!))
                .Concat(step?.Until.Select(c => c.Anchor ?? c.Pixel?.Anchor).OfType<AnchorSpec>() ?? Enumerable.Empty<AnchorSpec>())
                // the tutorial's main window stays resolved so the card can pick the right monitor
                .Concat(t is { Active: true } && t.Defaults.Process != null ? new[] { t.Defaults } : Array.Empty<AnchorSpec>())
                .Concat(InputAnchors(step))
                .Concat(NextMenuItems(t, step).Select(m => m.Anchor))
                .Concat(marks.Where(m => m.StandInWanted && m.StandIn != null).Select(m => m.StandIn!));
            MarkCount = marks.Count;
            var anchorList = anchors.ToList();
            Finder.SetWanted(anchorList);
            Finder.SetMeasured(marks.Where(m => !m.Anchor.IsScreen && m.Anchor.Find == null && m.Anchor.HasPoint && m.Shapes.Any(x => x.FitsTarget)).Select(m => m.Anchor));
            Resolver.SetWanted(anchorList.Select(a => a.Find != null ? a.WithoutFind() : a),
                t is { Active: true } && t.Defaults.Process != null ? new[] { t.Defaults.Process } : Array.Empty<string>());

            InputHook.KeysWanted = WantsKeys(step);
            InputHook.MotionWanted = WantsMotion(step);
            var hold = HoldKeys(step);
            if (!hold.SequenceEqual(InputHook.HoldWatched)) InputHook.HoldWatched = hold;
            int fgPid = ForegroundPid();
            if (step != null && t != null && !step.Review) PinToOpenedWindow(step, t);
            foreach (var m in marks) ComputeMark(m, step != null && step.Targets.Contains(m) ? t : null, fgPid, now);
            if (step != null && t is { State: TutorialState.Running, AdvanceAt: null } && ReferenceEquals(t.Current, step)) BackIfContainerGone(t, step, now);
            if (step != null && t is { State: TutorialState.Running, AdvanceAt: null } && ReferenceEquals(t.Current, step)) OpenedWithoutClick(t, step);
            if (Recorder.Enabled)
                foreach (var m in marks)
                    if (!RecordedState.TryGetValue(m.Id, out var was) || was != m.Visibility)
                    {
                        RecordedState[m.Id] = m.Visibility;
                        Recorder.Note($"mark-{m.Id}-{m.Visibility}", new JsonObject { ["mark"] = m.Id, ["state"] = m.Visibility, ["was"] = was });
                    }
            if (Log.Verbose)
                foreach (var m in marks)
                {
                    var g = m.Geo;
                    string state = m.Visibility + (g != null ? $" @{g.A.P.X:0},{g.A.P.Y:0}" + (g.A.Visible is RectangleF v ? $" box {v.Width:0}x{v.Height:0}" : "") : "");
                    if (!SeenState.TryGetValue(m.Id, out var was) || was != state) { SeenState[m.Id] = state; Log.Debug($"mark {m.Id}: {state}"); }
                }
            if (step is { Sequence: true }) ApplySequence(step, now);
            // a window the app waits on (or, before the lesson starts, one over the app) comes first: the step's own
            // marks wait until it is gone; step 1 does not begin under "close this window first"
            bool inTheWay = step != null && (BlockingDialogWindow(step) != null || DialogUndecided(step, now));
            if (!inTheWay) WatchMissing(t, step, now);
            var visible = marks.Where(m => m.Geo != null).ToList();
            Declutter(visible);

            bool sampleNow = (now - _lastPixel).TotalMilliseconds >= 150;
            if (sampleNow) _lastPixel = now;
            var probes = new List<(PointF p, int r)>();
            var due = new List<(Mark m, PointF pt)>();
            foreach (var m in visible.Where(m => m.Check != null))
            {
                if (ProbePoint(m) is not { } pp) continue;
                probes.Add((pp.pt, m.Check!.Radius));
                // only after the canvas has shown this mark (with its probe hole) — otherwise the probe can
                // still see whatever we drew there a moment ago
                bool rendered = m.ShownAt is DateTime sa && (now - sa).TotalMilliseconds > 120;
                if (sampleNow && rendered && CanSample(m, pp.pt, pp.ag)) due.Add((m, pp.pt));
            }
            if (due.Count > 0) RunPixelChecks(due);

            // compose the canvas
            var sc = new Scene { Pulse = Animate ? 0.5f + 0.5f * (float)Math.Sin(now.Ticks / (double)TimeSpan.TicksPerMillisecond / 1600.0 * Math.PI * 2) : 1f };
            float dim = 0;
            // with the mascot on, a step's highlight appears when it has arrived (appeared, or stopped walking)
            bool holdTargets = step != null && (inTheWay || HoldForMascot(t!, step, now));
            var grouped = holdTargets || step == null ? new HashSet<Mark>() : GroupedTargets(step);
            foreach (var m in visible)
            {
                var g = m.Geo!;
                if (holdTargets && !m.Satisfied && step!.Targets.Contains(m))
                {
                    m.ShownAt = null;
                    f.Card.Avoid.Add(g.Bounds);
                    continue;
                }
                if (m.ShownAt == null) m.ShownAt = now;
                float alpha = Animate ? (float)Math.Clamp((now - m.ShownAt.Value).TotalMilliseconds / 180.0, 0, 1) : 1f;
                if (!m.Satisfied)
                {
                    // in a group the common outline stands for each one's own frame
                    foreach (var p in g.Prims) if (!(grouped.Contains(m) && IsOutline(p))) sc.Prims.Add((p, alpha));
                    foreach (var b in g.Buttons) f.Buttons.Add(b);
                    foreach (var h in g.Hits) sc.Holes.Add(h);
                    dim = Math.Max(dim, g.Dim);
                    if (step != null && step.Targets.Contains(m)) dim = Math.Max(dim, step.Dim ?? t!.Dim ?? 0);
                    sc.HoleScale = g.A.Scale;
                }
                else
                {
                    foreach (var p in g.DonePrims) sc.Prims.Add((p, 1f));
                }
                f.Card.Avoid.Add(g.Bounds);
            }
            foreach (var m in marks.Where(m => m.Geo == null)) m.ShownAt = null;
            JournalFrames(marks, step, t, holdTargets);
            if (grouped.Count > 0) AddGroupVisuals(grouped, sc, f.Card.Avoid);
            if (step != null && !holdTargets) AddOffscreenVisuals(step, sc, f.Card.Avoid);
            if (step != null && !inTheWay) AddDragVisuals(step, sc, f.Card.Avoid, fgPid);
            if (step != null && !inTheWay && t!.AdvanceAt == null) AddMotionVisuals(step, sc, f.Card.Avoid, fgPid);
            if (step != null && t!.AdvanceAt == null) AddDialogVisuals(step, sc, f.Card.Avoid);
            CheckOpens(marks, step, now);
            AddPickVisuals(sc, f.Card.Avoid);
            // the user's circling, shown back while the help is fresh: it has done its job once seen, and left on
            // screen until a slow agent answers it covered the very menu the user was asking about
            if (step?.Sketch is { } sketch && (now - step.SketchAt).TotalSeconds < SketchShownSeconds) AddSketchVisuals(sketch, sc, f.Card.Avoid);
            // a dialog the app waits on comes first: scrolling the pane behind it does nothing until it is answered
            // a step that asks to scroll until its target shows, with the mascot on: the mascot points at where to
            // scroll and says so; a wheel of the step's own and a two-way "somewhere here" wheel beside it only
            // contradict each other
            if ((step == null || BlockingDialogWindow(step) == null) && !(step != null && MascotLeadsScroll(t!, step)))
                AddScrollVisuals(marks, sc, f.Card.Avoid, fgPid);
            // after a miss, as the mascot points again, the target flashes once
            if (step?.MissPulseAt is DateTime mpa && now >= mpa)
            {
                step.MissPulseAt = null;
                PingTargets(step, now, 1.6f);
            }
            if (step?.HighlightUntil is DateTime hu)
            {
                if (now < hu)
                {
                    dim = Math.Max(dim, 0.55f);
                    if (now >= step.NextPing)
                    {
                        step.NextPing = now.AddMilliseconds(700);
                        PingTargets(step, now, 2.2f);
                    }
                }
                else step.HighlightUntil = null;
            }
            sc.Dim = dim;
            sc.Probes.AddRange(probes);
            if (step != null) sc.Probes.AddRange(ConditionProbes(step));
            if (_pick != null && Native.GetCursorPos(out var cur)) sc.Probes.Add((new PointF(cur.X, cur.Y), 1));
            if (dim > 0) sc.Pulse = 1f;    // keep full-screen frames static
            Ripples.RemoveAll(r => (now - r.T0).TotalMilliseconds > Ripple.DurationMs);
            sc.Ripples.AddRange(Ripples);
            f.Scene = sc;

            if (t is { Active: true }) EvaluateTutorial(t, now, fgPid);
            BuildCard(f.Card, _tut, fgPid);
            f.Mascot = MascotFor(_tut, f.Card);

            var sig = Signature(sc);
            f.Changed = sig != _lastSignature || sc.Ripples.Count > 0;
            _lastSignature = sig;
        }
        return f;
    }

    private static string Signature(Scene sc)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append((int)(sc.Dim * 100)).Append('|').Append((int)(sc.Pulse * Renderer.PulseSteps)).Append('|');
        // moving parts (the dot running along a path, the wheel's arrows) need every frame
        if (sc.Prims.Any(x => x.prim.Kind is PrimKind.Path or PrimKind.Wheel)) sb.Append(DateTime.UtcNow.Ticks / (TimeSpan.TicksPerMillisecond * 33)).Append('|');
        foreach (var (p, a) in sc.Prims)
            sb.Append((int)p.Kind).Append(',').Append((int)p.A.X).Append(',').Append((int)p.A.Y).Append(',').Append((int)p.B.X).Append(',').Append((int)p.B.Y)
              .Append(',').Append((int)p.R).Append(',').Append((int)p.Rect.X).Append(',').Append((int)p.Rect.Y).Append(',').Append((int)p.Rect.Width)
              .Append(',').Append((int)p.Rect.Height).Append(',').Append((int)(a * 20)).Append(p.On ? '1' : '0').Append(p.Text).Append(';');
        foreach (var h in sc.Holes) sb.Append((int)h.C.X).Append(',').Append((int)h.Rect.X).Append(';');
        return sb.ToString();
    }

    /// <summary>Screenshot / recording tools: their windows neither take the user "out of the app" nor cover marks.</summary>
    private static readonly HashSet<string> CaptureTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "ScreenClippingHost", "SnippingTool", "ScreenSketch", "ShareX", "Greenshot", "Lightshot", "Snagit32", "SnagitEditor",
        "obs64", "obs32", "flameshot", "PicPick", "Monosnap",
    };

    private static int _lastAppFgPid;

    private static int ForegroundPid()
    {
        var fg = Native.GetForegroundWindow();
        int pid = fg == IntPtr.Zero ? 0 : Native.ProcessId(fg);
        if (pid != 0 && CaptureTools.Contains(ProcName(pid))) return _lastAppFgPid;
        // the card's own line to type in (or the screen being marked) has the keyboard: the user is still in the
        // lesson's app — hiding the card for it closed the line the moment it opened
        if (pid == OwnPid && Native.WindowTitle(fg) is "TutorialOverlay question" or "TutorialOverlay sketch") return _lastAppFgPid;
        _lastAppFgPid = pid;
        return pid;
    }

    public static string ProcName(int pid)
    {
        long now = Environment.TickCount64;
        lock (ProcNames)
        {
            if (ProcNames.TryGetValue(pid, out var c) && now - c.at < ProcNameTtlMs) return c.name;
            string n;
            try { using var p = Process.GetProcessById(pid); n = p.ProcessName; } catch { n = ""; }
            if (ProcNames.Count > 512)
                foreach (var k in ProcNames.Where(kv => now - kv.Value.at >= ProcNameTtlMs).Select(kv => kv.Key).ToList()) ProcNames.Remove(k);
            ProcNames[pid] = (n, now);
            return n;
        }
    }

    /// <summary>Windows' own UI the user passes through: Start menu, search, notification centre, quick settings.</summary>
    private static readonly HashSet<string> ShellHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "StartMenuExperienceHost", "SearchHost", "SearchApp", "ShellExperienceHost", "ShellHost",
    };

    private static readonly HashSet<string> ShellSurfaces = new(StringComparer.OrdinalIgnoreCase) { "Shell_TrayWnd", "Shell_SecondaryTrayWnd" };

    /// <summary>The taskbar: part of the desktop, always visible, never "the app in front".</summary>
    private static bool OnShellSurface(AnchorSpec a, IntPtr root) =>
        (a.WindowClass != null && ShellSurfaces.Contains(a.WindowClass)) || (root != IntPtr.Zero && ShellSurfaces.Contains(Native.ClassName(root)));

    /// <summary>Is the user currently working in this app? (foreground window belongs to it)</summary>
    private static bool AppActive(int[] pids, string? process, int fgPid)
    {
        if (fgPid == 0) return false;
        if (pids.Contains(fgPid)) return true;
        return process != null && ProcName(fgPid).Equals(process, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Is the user in one of the apps this step is about? (the tutorial's app, any target's app, the window a
    /// click should open, condition anchors). A step whose click opens another program keeps running there.
    /// </summary>
    private static bool StepActive(Tutorial t, Step s, int fgPid)
    {
        var procs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (t.Defaults.Process != null) procs.Add(t.Defaults.Process);
        foreach (var m in s.Targets)
        {
            // the taskbar is always on screen: a step pointing at it is "on" whatever app is in front
            if (!m.Satisfied && OnShellSurface(m.Anchor, m.Geo?.A.Root ?? IntPtr.Zero)) return true;
            if (m.Anchor.Process != null) procs.Add(m.Anchor.Process);
            if (m.Opens != null)
            {
                if (m.Opens.Process == null && m.OpensArmedAt != null) return true;   // "any process" while waiting
                if (m.Opens.Process != null) procs.Add(m.Opens.Process);
            }
        }
        foreach (var c in s.Until)
            foreach (var a in new[] { c.Anchor, c.Pixel?.Anchor, c.From?.Anchor, c.To?.Anchor })
                if (a?.Process != null) procs.Add(a.Process);
        if (procs.Count == 0) return true;
        if (fgPid == 0) return false;
        var fg = ProcName(fgPid);
        // the Start menu, search or the notification centre is in front: the user is on the way to (or back from)
        // the program the step is about — launching it from Start is part of the tutorial, not leaving it
        return procs.Contains(fg) || ShellHosts.Contains(fg);
    }

    private const int OpensWindowsMaxAgeMs = 300;

    /// <summary>Armed "opens" targets: satisfied by a NEW matching window, or a pane that was absent at click time.</summary>
    private static void CheckOpens(List<Mark> marks, Step? step, DateTime now)
    {
        foreach (var m in marks.Where(m => m.OpensArmedAt != null))
        {
            var a = m.Opens!;
            bool opened = false;
            string? what = null;
            if (a.Path.Count > 0 || a.Title != null)
            {
                var r = Resolver.Get(a.Key);
                if (r is { Found: true } && !m.OpensPresentBefore) { opened = true; what = Native.WindowTitle(r.Root); }
            }
            if (!opened && a.Path.Count == 0)
            {
                // the resolver's window list (a few frames old at most) instead of walking every window each frame
                var fresh = Resolver.MatchingWindows(a, Resolver.RecentWindows(OpensWindowsMaxAgeMs)).Where(h => m.OpensBefore == null || !m.OpensBefore.Contains(h)).ToList();
                if (fresh.Count > 0) { opened = true; what = Native.WindowTitle(fresh[0]); }
            }
            if (opened)
            {
                m.OpensArmedAt = null;
                m.Dismissed = true;
                if (step != null && step.Targets.Contains(m)) step.History.Push((m, false));
                Events.Emit("opened", new() { ["mark"] = m.Id, ["name"] = m.Label, ["window"] = what, ["expected"] = a.Describe(), ["step"] = _tut?.Index });
            }
            else if ((now - m.OpensArmedAt!.Value).TotalMilliseconds > m.OpensTimeoutMs)
            {
                m.OpensArmedAt = null;
                NoteNoEffect(m);
                Events.Emit("no_effect", new() { ["mark"] = m.Id, ["name"] = m.Label, ["expected"] = a.Describe(), ["step"] = _tut?.Index, ["waitedMs"] = m.OpensTimeoutMs });
            }
        }
    }

    private static readonly ConcurrentDictionary<string, (PointF rel, DateTime at)> HeldFinds = new();
    private static readonly ConcurrentDictionary<string, ConcurrentDictionary<(float, float), byte>> FindOffsets = new();

    /// <summary>
    /// Where a found text or icon is taken to be: where it was a moment ago while the user's hand rests on its mark.
    /// Pointing changes what the app shows there — a hovered sphere lights up and no longer looks like its picture,
    /// a field's tooltip shows the same words just below — and a search then finds a neighbour or the tooltip: the
    /// mark jumped from under the hand and back (Blender's shading spheres, the Location X / Y / Z fields). Kept
    /// relative to the window, so a window that moves still takes its marks along. Every mark on the anchor counts
    /// (three fields counted from one caption hold together).
    /// </summary>
    private const float HoldReach = 160;

    private static PointF HoldUnderHand(AnchorSpec a, PointF hit, RectangleF frame, float s)
    {
        var offsets = FindOffsets.GetOrAdd(a.Key, _ => new());
        offsets.TryAdd((a.Dx, a.Dy), 0);
        var rel = new PointF(hit.X - frame.X, hit.Y - frame.Y);
        if (HeldFinds.TryGetValue(a.Key, out var was) && (DateTime.UtcNow - was.at).TotalSeconds < 30
            && (Math.Abs(was.rel.X - rel.X) > 3 || Math.Abs(was.rel.Y - rel.Y) > 3)
            // a neighbour or a tooltip is near; words found far off are elsewhere for real (a button the click
            // covered with a dialog, its title reading the same): held at the button, the mark framed the backdrop
            && Math.Abs(was.rel.X - rel.X) + Math.Abs(was.rel.Y - rel.Y) <= HoldReach * s
            && Native.GetCursorPos(out var cur))
        {
            var old = new PointF(frame.X + was.rel.X, frame.Y + was.rel.Y);
            float reach = 24 * s;
            bool under = offsets.Keys.Any(o => Math.Abs(cur.X - (old.X + o.Item1)) <= reach && Math.Abs(cur.Y - (old.Y + o.Item2)) <= reach);
            if (under) return old;
        }
        HeldFinds[a.Key] = (rel, DateTime.UtcNow);
        return hit;
    }

    public static AnchorGeo? AnchorNow(AnchorSpec a, out string reason)
    {
        reason = "ok";
        if (a.IsScreen)
        {
            var p = new PointF(a.Dx, a.Dy);
            return new AnchorGeo { P = p, Scale = Native.ScaleAt(p) };
        }
        var r = Resolver.Get(a.Find != null ? a.WithoutFind().Key : a.Key);
        if (r == null) { reason = "resolving"; return null; }
        if (!r.Found)
        {
            // down with its window (see Resolver): restored, it gets the same pause to repaint as any other
            if (r.Reason == "minimized" && r.Root != IntPtr.Zero) MinimisedRoots[r.Root] = 0;
            reason = r.Reason;
            return null;
        }
        var root = r.Root;
        if (!Native.IsWindow(root)) { reason = "closed"; return null; }
        if (Native.IsIconic(root)) { reason = "minimized"; MinimisedRoots[root] = 0; return null; }
        if (MinimisedRoots.TryRemove(root, out _)) RestoredAt[root] = DateTime.UtcNow;
        if (!Native.IsWindowVisible(root) || Native.IsCloaked(root)) { reason = "hidden"; return null; }
        var frame = Native.FrameRect(root);
        RectangleF bounds = r.Rel is RectangleF rel
            ? new RectangleF(frame.X + rel.X, frame.Y + rel.Y, rel.Width, rel.Height)
            : a.Client ? Native.ClientScreenRect(root) : frame;
        var o = a.OriginOf(bounds);
        var geo = new AnchorGeo
        {
            Bounds = bounds, P = new PointF(o.X + a.Dx, o.Y + a.Dy), Root = root, Pids = r.Pids,
            Scale = Native.ScaleAt(new PointF(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2)),
        };
        if (a.Path.Count > 0 && a.HasPoint) geo.View = bounds;   // a point inside a pane: it can scroll out of view
        // a spot (an offset): the visible thing there, as last measured, is what an "auto" shape frames
        if (a.Find == null && a.HasPoint && Finder.VisibleAtSpot(a) is RectangleF spot)
            geo.Visible = new RectangleF(frame.X + spot.X, frame.Y + spot.Y, spot.Width, spot.Height);
        if (a.Find != null)
        {
            var fr = Finder.Get(a.Key);
            if (fr == null) { reason = "searching"; return null; }
            // found long ago, by an earlier step with the same target ("Apply" pressed minutes before): not a sight of
            // it now. Shown at once, the mark flashed up under the notice that now covers it, and a quick hand pressed it
            if (fr.Found && (DateTime.UtcNow - fr.At).TotalMilliseconds > StaleFindMs && _tut?.Current is { } cs && fr.At < cs.EnteredAt) { reason = "searching"; return null; }
            // read in a window that is gone (the app was restarted): not yet searched in this one
            if (fr.In != IntPtr.Zero && fr.In != root && fr.Root == IntPtr.Zero) { reason = "searching"; return null; }
            // its window (find.in) is not open: nothing to scroll, nowhere to point — the card says to open it
            if (fr.Closed is string closedIn) { reason = "closed:" + closedIn; return null; }
            // found in one of the app's menus / dialogs (an anchor naming only the app): the mark belongs to that window
            if (fr.Root != IntPtr.Zero && fr.Root != root)
            {
                if (!Native.IsWindow(fr.Root) || !Native.IsWindowVisible(fr.Root)) { reason = "closed"; return null; }
                root = fr.Root;
                frame = Native.FrameRect(root);
                bounds = frame;
                o = a.OriginOf(bounds);
                geo.Root = root;
                geo.Bounds = bounds;
            }
            PointF? seen = fr.Found ? fr.Rel : fr.LastRel;
            if (seen is not PointF m) { reason = a.Find.Text != null ? "text not visible" : "template not visible"; return null; }
            var hit = new PointF(frame.X + m.X, frame.Y + m.Y);
            var held = HoldUnderHand(a, hit, frame, geo.Scale);
            float hdx = held.X - hit.X, hdy = held.Y - hit.Y;
            hit = held;
            // the found piece itself (hit is its centre): what a shape without coordinates frames
            if (fr.Size.Width > 0 && fr.Size.Height > 0)
                geo.Found = new RectangleF(hit.X - fr.Size.Width / 2, hit.Y - fr.Size.Height / 2, fr.Size.Width, fr.Size.Height);
            if (fr.Found && fr.Visible is RectangleF vis) geo.Visible = new RectangleF(frame.X + vis.X + hdx, frame.Y + vis.Y + hdy, vis.Width, vis.Height);
            else if (fr.Box is RectangleF bx) geo.Visible = new RectangleF(hit.X + bx.X, hit.Y + bx.Y, bx.Width, bx.Height);
            float px = a.Find.Axis == "y" ? o.X : hit.X, py = a.Find.Axis == "x" ? o.Y : hit.Y;
            geo.P = new PointF(px + a.Dx, py + a.Dy);
            // an offset that leads off the found piece (a spot in the 3D view, counted from a caption): the target is
            // that spot, not the caption — framing and hitting the caption made a click on the spot a miss
            if (geo.Visible is RectangleF fv && !fv.Contains(geo.P)) geo.Visible = null;
            // the area searched is the area it can scroll out of — unless the offset leads out of it: a bar on a
            // track counted from its number on the ruler lives in the whole pane, not in the ruler's thin strip (judged
            // by the strip, it was "scrolled away" and the frame threw on a strip too thin for a hint)
            var searched = a.Find.Within is RectangleF fw ? new RectangleF(bounds.X + fw.X, bounds.Y + fw.Y, fw.Width, fw.Height) : bounds;
            geo.View = searched.Contains(geo.P) ? searched : bounds;
            geo.FromLastKnown = !fr.Found;
            if (!fr.Found && fr.LastRel is PointF lr)
            {
                double gone = (DateTime.UtcNow - fr.LastSeenAt).TotalSeconds;
                if (fr.Moving)
                {
                    // lost while scrolling: a whole-area read is under way. Show nothing (rather than a guess)
                    // until it has had its chance; after that it really is off, the way it was moving
                    if (gone < 0.9) { reason = "searching"; return null; }
                    // a pinned copy (sticky header) that went: the way the content scrolled; else the way it moved
                    geo.GoneDir = fr.Went ?? GoneDirection(lr, fr.PrevRel, frame, geo.View.Value, true);
                }
                else
                {
                    // a still text by the top or bottom edge may have scrolled out — inside a pane or a list. Looked
                    // for in a whole window, the edge is the window's own: its button bar does not scroll, and
                    // "scroll down" drew the wheel hint and the mascot over the very button ("Save preset…")
                    // a pane is an element of its own: a part cut out with find.within is often just where a menu
                    // or a row of buttons is, and a menu closing is not a scroll ("Render Image" asked to scroll up)
                    bool pane = ScrollsToFind(a) && a.Path.Count > 0;
                    geo.GoneDir = pane ? GoneDirection(lr, fr.PrevRel, frame, geo.View.Value, false) : null;
                    // it was still and is now unreadable (selected, hovered, repainted in a new theme): not scrolled
                    // away, so keep the mark where it was — in a whole window for longer, nothing there moves it
                    // longer only while words are still there (a repainted button); a closed menu leaves background
                    // other pixels where it stood (the menu closed, its rows gone): only a blink's grace — a frame
                    // left glowing for 3 s where the menu had been, after a click beside it
                    double keep = fr.OtherPixels ? OtherPixelsGraceS : pane || !fr.InkLeft ? 3 : 20;
                    if (geo.GoneDir == null && gone < keep) geo.FromLastKnown = false;
                }
            }
        }
        return geo;
    }

    private const int StandInAfterMs = 1000;
    private const int KeepWhileResolvingMs = 600;
    private const int RepaintAfterRestoreMs = 800;
    // windows seen minimised, and when each came back from the taskbar
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<IntPtr, byte> MinimisedRoots = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<IntPtr, DateTime> RestoredAt = new();

    /// <summary>
    /// The mark's window came back from the taskbar a moment ago. Looked up by both windows: the text may be read in
    /// another window of the app than the one the anchor names (Tk: the frame's window is not the top-level one the
    /// restore was seen on), and the hold missed it — the frame blinked out 155 ms after the restore.
    /// </summary>
    private static bool JustRestored(AnchorSpec a, IntPtr frameRoot, DateTime now)
    {
        bool Recent(IntPtr h) => h != IntPtr.Zero && RestoredAt.TryGetValue(h, out var back) && (now - back).TotalMilliseconds < RepaintAfterRestoreMs;
        if (Recent(frameRoot)) return true;
        return !a.IsScreen && Resolver.Get(a.Find != null ? a.WithoutFind().Key : a.Key) is { Found: true } r && Recent(r.Root);
    }
    /// <summary>A text found by an earlier step longer ago than this is looked for again before it is shown.</summary>
    private const int StaleFindMs = 10_000;

    // roles whose name is the caption drawn on them: the words on screen are the element. Not a check box, a combo box
    // or an edit: their name is a label beside them, and a mark on the label is not on the control
    private static readonly HashSet<string> CaptionRoles = new(StringComparer.OrdinalIgnoreCase)
        { "Button", "MenuItem", "TabItem", "Text", "Hyperlink", "ListItem", "TreeItem", "SplitButton", "HeaderItem", "DataItem" };

    /// <summary>
    /// The element by its caption, for while UI Automation does not answer: an app with a big tree (Steam's library,
    /// a Chromium page) takes seconds per search, and the user would wait on a step without a mark. Only an element
    /// named exactly, with a caption role, no offset and no pane path (a title); null otherwise.
    /// </summary>
    internal static AnchorSpec? TextStandIn(AnchorSpec a)
    {
        if (a.IsScreen || a.Find != null || a.Path.Count == 0 || a.HasPoint || a.Title != null || a.Read != null) return null;
        var seg = a.Path[^1];
        if (!seg.NameExact || seg.Name is not string name || seg.Role == null || !CaptionRoles.Contains(seg.Role)) return null;
        if (seg.Index is > 0 || seg.AutomationId != null || seg.ClassName != null) return null;
        name = name.Trim();
        if (name.Length is < 2 or > 60 || !name.Any(char.IsLetter)) return null;
        var c = a.WithoutFind();
        c.Path = new List<ElementSpec>();
        // a Latin caption is read with the English recogniser: a Russian one reads "Cube" as "Сиве"
        bool latin = name.All(ch => ch < 0x370);
        c.Find = new FindSpec { Text = name, Texts = new List<string> { name }, TextMatch = "exact", Lang = latin ? "en-US" : null };
        return c;
    }

    /// <summary>
    /// The mark's geometry by its caption while its UIA search has not answered for a second; null when not (yet).
    /// The caption must be on screen exactly once: two of them and the mark could stand on the wrong one.
    /// </summary>
    private static AnchorGeo? ViaCaption(Mark m, string reason, DateTime now)
    {
        if (reason is not ("resolving" or "not answering")) { m.PendingSince = null; m.StandInWanted = false; return null; }
        if (!m.StandInBuilt) { m.StandInBuilt = true; m.StandIn = TextStandIn(m.Anchor); }
        if (m.StandIn == null) return null;
        m.PendingSince ??= now;
        if ((now - m.PendingSince.Value).TotalMilliseconds < StandInAfterMs) return null;
        m.StandInWanted = true;
        if (Finder.Get(m.StandIn.Key) is not { Found: true } fr || fr.Places is { Length: > 1 }) return null;
        var g = AnchorNow(m.StandIn, out _);
        return g is { FromLastKnown: false } ? g : null;
    }

    /// <summary>Math.Clamp that takes an area narrower than its margins (a thin strip): its middle, never a throw.</summary>
    internal static float ClampIn(float v, float lo, float hi) => lo > hi ? (lo + hi) / 2 : Math.Clamp(v, lo, hi);

    /// <summary>
    /// An element "not found" by a UIA walk begun before the step, or before the app's window that opened around it
    /// (a menu): it says nothing about that window yet. Steam's walk takes seconds and its menu opened in the middle
    /// of one: the mark was "not found" for the whole step, and the card said "can't find the element" over it.
    /// Such a miss is still looking: the card says nothing and the caption frames the target meanwhile.
    /// </summary>
    private static bool StaleMiss(AnchorSpec a, Tutorial? t, Step? s)
    {
        if (t == null || s == null || a.Find != null || a.Path.Count == 0 || Resolver.Get(a.Key) is not { Found: false } r) return false;
        if (r.At < s.EnteredAt) return true;
        if ((a.Process ?? t.Defaults.Process) is not string proc) return false;
        var pids = Resolver.Pids(proc);
        var newest = Resolver.Since.Where(kv => kv.Value != DateTime.MinValue && kv.Value >= s.EnteredAt.AddMilliseconds(-Finder.OpenedBeforeStepMs)
                                                && Native.IsWindow(kv.Key) && pids.Contains(Native.ProcessId(kv.Key)))
                                   .Select(kv => kv.Value).DefaultIfEmpty(DateTime.MinValue).Max();
        return r.At < newest.AddMilliseconds(400);
    }

    private static void ComputeMark(Mark m, Tutorial? t, int fgPid, DateTime now)
    {
        var ag = AnchorNow(m.Anchor, out var reason);
        if (ag == null && IsMissing(reason) && t?.Current is { } cs && cs.Targets.Contains(m) && StaleMiss(m.Anchor, t, cs)) reason = "resolving";
        // the element answered after its caption had framed it (UIA slow): the mark stays on the caption, which lies
        // on the element — growing to the element's whole box was a jump the user saw (Steam's "Interface" tab)
        if (ag != null && m.ViaStandIn && m.StandIn != null && AnchorNow(m.StandIn, out _) is { FromLastKnown: false } cap
            && ag.Bounds is RectangleF eb && eb.Contains(cap.P))
            ag = cap;
        else if (ag == null && ViaCaption(m, reason, now) is AnchorGeo cg)
        {
            if (!m.ViaStandIn) Log.Info($"mark {m.Id}: UI Automation is slow, framed by its caption \"{m.StandIn!.Find!.Text}\" meanwhile");
            m.ViaStandIn = true;
            ag = cg;
        }
        else if (ag != null) { m.ViaStandIn = false; m.PendingSince = null; m.StandInWanted = false; }
        else m.ViaStandIn = false;
        // A drawn mark whose search went back to "resolving" for a moment (Steam: the slow UIA answer came in while the
        // caption framed it, and the next look began again): the frame stays where it is for a short while. Dropping it
        // drew a blink of 150 ms at the very same place.
        if (ag == null && m.Geo != null && m.Visibility == "visible" && reason is ("resolving" or "not answering"))
        {
            m.ShakySince ??= now;
            if ((now - m.ShakySince.Value).TotalMilliseconds < KeepWhileResolvingMs) return;
        }
        else if (ag != null) m.ShakySince = null;
        // a window just brought back from the taskbar paints itself again over a moment (Tk: a few hundred ms): the
        // first reads find other pixels where the words stood, and the frame went out for 400 ms and came back
        if (ag == null && m.Geo?.A is { } was && m.Visibility == "visible" && reason is "text not visible" or "template not visible"
            && JustRestored(m.Anchor, was.Root, now))
            return;
        // nor does a read of it then move the frame: the window's content stands where it stood before the taskbar,
        // and a half-painted Tk window read "Name box" 22 px aside for 300 ms — the frame twitched there and back
        if (ag != null && m.Geo?.A is { } stood && m.Visibility == "visible" && ag.Root == stood.Root
            && (Math.Abs(ag.P.X - stood.P.X) > 3 || Math.Abs(ag.P.Y - stood.P.Y) > 3) && JustRestored(m.Anchor, stood.Root, now))
            return;
        // a text not read yet because its app is not in front (the finder reads only the app in front): "inactive",
        // so the card says to bring the app forward. "Searching" left the user (and the card) waiting for nothing
        if (ag == null && reason == "searching" && m.Anchor.Find != null && !m.Anchor.IsScreen
            && (m.HideInactive ?? t?.HideWhenInactive ?? HideWhenInactiveDefault)
            && Resolver.Get(m.Anchor.WithoutFind().Key) is { Found: true } wr && wr.Pids.Length > 0
            && !OnShellSurface(m.Anchor, wr.Root) && !AppActive(wr.Pids, m.Anchor.Process, fgPid))
            reason = "inactive";
        if (ag == null)
        {
            m.Geo = null;
            m.Visibility = reason;
            // a text/template not seen yet: which way is unknown, but where to scroll is — the area it is looked for in.
            // Only inside a named element or part (a list, a panel): a text looked for in a whole app is usually in a
            // menu or dialog not open yet, and a wheel in the window's corner would send the user the wrong way
            // Not when words that nearly spell it are read there: it is on screen, misread, and a wheel would send the
            // user scrolling away from it
            m.ScrollHint = reason is "text not visible" or "template not visible" && ScrollsToFind(m.Anchor)
                           && Finder.Get(m.Anchor.Key)?.LooksLike != true && FindArea(m.Anchor) is RectangleF fa
                ? ("any", fa, new PointF(fa.X + fa.Width / 2, fa.Y + fa.Height / 2), -1) : null;
            return;
        }
        if (!m.Anchor.IsScreen && ag.Pids.Length > 0 && Native.IsAboveUs(Native.ProcessId(ag.Root)))
        {
            // the app runs as administrator and we do not: its clicks never reach our hooks
            m.Geo = null;
            m.Visibility = "elevated";
            m.ScrollHint = null;
            return;
        }
        if (!m.Anchor.IsScreen)
        {
            bool hideInactive = m.HideInactive ?? t?.HideWhenInactive ?? HideWhenInactiveDefault;
            if (hideInactive && !OnShellSurface(m.Anchor, ag.Root) && !AppActive(ag.Pids, m.Anchor.Process, fgPid)) { m.Geo = null; m.Visibility = "inactive"; return; }
        }
        var geo = Layout.Build(m, ag, m.Satisfied);
        m.ScrollHint = null;
        // not seen for a while and gone nowhere we know of: not on screen now. No mark at its old place (the item of
        // a menu that closed) and no scroll hint either — the card says it cannot see it
        if (ag.FromLastKnown && ag.GoneDir == null && m.Anchor.Find != null)
        {
            // (a window just back from the taskbar is still painting: the follower lost the words there for a read —
            // WinUI's frame went out for 63 ms 250 ms after the restore. It stays, as above)
            if (m.Visibility == "visible" && m.Geo != null && JustRestored(m.Anchor, ag.Root, now)) return;
            m.HiddenAt = OwnRect(geo);
            m.Geo = null;
            m.Visibility = m.Anchor.Find.Text != null ? "text not visible" : "template not visible";
            return;
        }
        // Out of view only if the point clicked (the anchor point) is out too: a frame drawn to one side of its point
        // (a bar in the playlist, from the point to the right) can reach past the pane's edge while the point itself,
        // where the user clicks, is in plain view. Judging by the frame alone hid such a target behind a scroll hint
        // and its clicks went uncounted.
        if (ag.View is RectangleF view && OutsideView(geo.Center, view, ag.Scale, ag.FromLastKnown) is string seenDir
            && (ag.FromLastKnown || OutsideView(ag.P, view, ag.Scale, false) != null)
            // known only by where it was last seen: a scroll hint needs evidence that it went somewhere (it was moving,
            // or the content scrolled past it). Without that it is just not on screen now — a menu that closed, a
            // window opened over it — and "scroll here" sent the user scrolling for an item in a closed menu
            && (ag.FromLastKnown ? ag.GoneDir : seenDir) is string dir0)
        {
            string dir = dir0 == "unknown" ? "any" : dir0;      // not seen and no idea which way: just "scroll here"
            // the target scrolled out of the pane: point at the edge it went past
            var toward = new PointF(ClampIn(geo.Center.X, view.Left + 40 * ag.Scale, view.Right - 40 * ag.Scale),
                                    ClampIn(geo.Center.Y, view.Top + 40 * ag.Scale, view.Bottom - 40 * ag.Scale));
            // how far past the edge it is, when we know where it is (UIA rect, or a text/template seen before)
            float beyond = dir switch
            {
                "down" => geo.Center.Y - view.Bottom, "up" => view.Top - geo.Center.Y,
                "right" => geo.Center.X - view.Right, "left" => view.Left - geo.Center.X,
                _ => -1,
            };
            // a text/template out of view is only known by where it was last seen — no distance from that
            m.ScrollHint = (dir, view, toward, ag.FromLastKnown ? -1 : Math.Max(0, beyond));
            m.Geo = null;
            m.Visibility = "scroll-" + dir0;
            return;
        }
        if (!m.Anchor.IsScreen)
        {
            if (!OnAnyMonitor(geo.Center)) { m.OffscreenAt = geo.Center; m.Geo = null; m.Visibility = "offscreen"; return; }
            if (!ShowsAnchorWindow(geo.Center, ag, OwnRect(geo))) { m.CoveredAt = OwnRect(geo); m.Geo = null; m.Visibility = "occluded"; return; }
        }
        if (m.AutoColor == null && Settings.Current.AutoColor && !m.Anchor.IsScreen)
        {
            // one colour for the whole lesson, picked against the app's window the first time a mark shows
            var st = t?.Current;
            m.AutoColor = t?.MarkColor ?? st?.AutoColor ?? PickContrast(geo, ag.Root);
            if (t != null) t.MarkColor ??= m.AutoColor;
            if (st != null) st.AutoColor ??= m.AutoColor;
            geo = Layout.Build(m, ag, m.Satisfied);
        }
        m.Geo = geo;
        m.Visibility = "visible";
        m.CoveredAt = null;
        m.HiddenAt = null;
        if (t != null && ag.Root != IntPtr.Zero) t.MarkedWindows.Add(ag.Root);
    }

    /// <summary>
    /// Samples the app's window (a grid over all of it) once per lesson; without a window, the ring round the target.
    /// The whole window, not the target's surroundings: what is round a frame depends on how big the frame came out.
    /// </summary>
    /// <summary>How long a mark stays where its text stood once other pixels show there (a repaint's blink).</summary>
    private const double OtherPixelsGraceS = 0.4;

    private static Color PickContrast(MarkGeo geo, IntPtr root)
    {
        var points = new List<PointF>();
        var fr = root != IntPtr.Zero && Native.IsWindow(root) ? Native.FrameRect(root) : Rectangle.Empty;
        if (fr.Width > 40 && fr.Height > 40)
        {
            for (int gy = 0; gy < 7; gy++)
                for (int gx = 0; gx < 7; gx++)
                {
                    var p = new PointF(fr.X + fr.Width * (gx + 0.5f) / 7, fr.Y + fr.Height * (gy + 0.5f) / 7);
                    if (Native.HitWindow(p).rootPid == OwnPid) continue;     // our card is not the app
                    points.Add(p);
                }
            if (points.Count >= 8) return Contrast.Pick(ScreenCapture.SampleMany(points, 1));
            points.Clear();
        }
        var tb = geo.TargetBounds;
        var c = new PointF(tb.X + tb.Width / 2, tb.Y + tb.Height / 2);
        float rx = tb.Width / 2 + 10 * geo.A.Scale, ry = tb.Height / 2 + 10 * geo.A.Scale;
        points.Add(c);
        for (int i = 0; i < 8; i++)
        {
            double a = i * Math.PI / 4;
            var p = new PointF(c.X + (float)Math.Cos(a) * rx, c.Y + (float)Math.Sin(a) * ry);
            if (Native.HitWindow(p).rootPid == OwnPid) continue;     // our card is not the app
            points.Add(p);
        }
        // one screen read for all nine points
        return Contrast.Pick(ScreenCapture.SampleMany(points, 1));
    }

    /// <summary>
    /// A text/template that is no longer on screen: which edge did it go past? Its last two sightings tell which
    /// way it was moving; failing that, where it was last seen (top third → up, bottom third → down).
    /// </summary>
    private static string? GoneDirection(PointF last, PointF? before, Rectangle frame, RectangleF view, bool moving)
    {
        float ny = (frame.Y + last.Y - view.Top) / Math.Max(1, view.Height);
        if (moving)
        {
            // it was scrolling and a whole-area read did not find it: it went the way it was moving
            if (before is PointF b)
            {
                float dx = last.X - b.X, dy = last.Y - b.Y;
                if (Math.Abs(dy) >= 2 && Math.Abs(dy) >= Math.Abs(dx)) return dy < 0 ? "up" : "down";
                if (Math.Abs(dx) > 20) return dx < 0 ? "left" : "right";
            }
            return ny < 0.5f ? "up" : "down";
        }
        // it was still: only a text right at the top or bottom edge can have gone out unnoticed. Never sideways
        // by position: lines start at the left of a pane, and an unreadable moment there is not a scroll
        if (ny < 0.15f) return "up";
        if (ny > 0.85f) return "down";
        return null;
    }

    private static string? OutsideView(PointF c, RectangleF view, float s, bool lastKnown)
    {
        float m = 6 * s;
        if (c.Y < view.Top + m) return "up";
        if (c.Y > view.Bottom - m) return "down";
        if (c.X < view.Left + m) return "left";
        if (c.X > view.Right - m) return "right";
        return lastKnown ? "unknown" : null;     // anchor not seen right now but its last place is inside: just ask to scroll
    }

    private static readonly HashSet<string> Journaled = new();

    /// <summary>Each mark as drawn this frame, into the frame journal (only what changed is kept there).</summary>
    private static void JournalFrames(List<Mark> marks, Step? step, Tutorial? t, bool holdTargets)
    {
        int si = t?.Index ?? -1;
        var now = new HashSet<string>();
        foreach (var m in marks)
        {
            now.Add(m.Id);
            string why = m.Anchor.Find != null ? Finder.Get(m.Anchor.Key)?.Why ?? "searching"
                       : m.ViaStandIn ? "UIA is slow: framed by its caption" : m.Anchor.IsScreen ? "a screen point" : "an element (UIA)";
            string state = m.Geo == null ? m.Visibility
                         : holdTargets && !m.Satisfied && step != null && step.Targets.Contains(m) ? "held"
                         : m.Satisfied ? "done" : "drawn";
            FrameJournal.Note(m.Id, m.Label, si, state, m.Geo?.Bounds, m.Geo?.TargetBounds, why);
        }
        foreach (var id in Journaled.Where(id => !now.Contains(id)).ToList()) FrameJournal.Gone(id);
        Journaled.Clear();
        Journaled.UnionWith(now);
    }
}
