using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;

namespace TutorialOverlay.Tests;

/// <summary>
/// The observer's judgement, apart from how it gets its data (so it is tested on its own): what the overlay drew for
/// each mark (its frame journal, every change to the millisecond, with the reason) against where the target really
/// is (the truth: the zoo app's own report of its controls, or UI Automation asked independently of the overlay).
/// A person sees a frame that twitches, blinks, grows in place, sits beside its target or stays behind for a moment
/// — each of those is a finding here, every time it happens, not once a case.
/// </summary>
internal sealed class FrameWatch
{
    internal sealed record Drawn(long Seq, long At, string Mark, string Name, int Step, string State, Rectangle? Bounds, Rectangle? Target, string? Why);

    /// <summary>Where a target is, as its app tells (Reliable: the app's own report — "not on screen" can be trusted).</summary>
    internal sealed record Truth(long At, string Name, Rectangle? Rect, bool Reliable, string Source);

    internal sealed record Finding(long At, int Step, string Kind, string Mark, string Name, string What, string? Why, Rectangle? Drawn, Rectangle? Truth);

    // tolerances: a frame may be off by a few pixels (OCR reads the same words a pixel or two apart), no more
    internal const int Px = 3;
    // how long a frame may be off its target before it counts (the tracker catches up within a few frames)
    internal const int LagMs = 400;
    // a frame that goes out and comes back at the same place within this long blinked
    internal const int BlinkMs = 700;
    // A → B → A within this long: it twitched
    internal const int TwitchMs = 1500;
    // shown though the target is not on screen, for longer than this
    internal const int StaleMs = 700;

    public readonly List<Finding> Findings = new();

    private sealed class MarkState
    {
        public Drawn? Last;               // the last entry
        public Drawn? LastDrawn;          // the last entry with the frame drawn
        public readonly List<Drawn> Recent = new();   // drawn entries of the last few seconds
        public bool OffSaid;              // said for its current frame
        public bool StaleSaid;
        public Drawn? HiddenAfter;        // the drawn entry before it went out
        public long HiddenAt;
    }

    private readonly Dictionary<string, MarkState> _marks = new();
    private readonly Dictionary<string, Truth> _truth = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<Truth>> _truthHistory = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Until this time (ms) the robot itself moves things (scrolls a list, drags a window): sizes and places
    /// change for a reason the journal does not know.</summary>
    public long ExpectMovementUntil;

    /// <summary>Until this time (ms) the robot's last click or key may still be taking effect: a target its own click
    /// covered (the menu it opened over it) or closed is not yet a frame left behind — the step ends a moment later.</summary>
    public long ActedUntil;
    internal const int ActedMs = 1200;

    public static bool Drawing(string state) => state == "drawn";

    public void Journal(Drawn e)
    {
        if (!_marks.TryGetValue(e.Mark, out var m)) _marks[e.Mark] = m = new MarkState();
        // the journal comes in batches: how the mark stood until this entry is judged at the entry's own time
        TickMark(m, e.At);
        var prev = m.Last;
        m.Last = e;
        bool stepChanged = prev != null && prev.Step != e.Step;
        if (stepChanged) { m.Recent.Clear(); m.LastDrawn = null; m.HiddenAfter = null; }
        // a frame that changed is judged anew
        m.OffSaid = false; m.StaleSaid = false;
        if (!Drawing(e.State))
        {
            if (m.LastDrawn != null && prev != null && Drawing(prev.State)) { m.HiddenAfter = m.LastDrawn; m.HiddenAt = e.At; }
            return;
        }
        if (e.Target is not Rectangle now) return;
        bool moving = e.At < ExpectMovementUntil;

        // blinked: out and back at the same place within a moment, while it stood there
        if (m.HiddenAfter is { Target: Rectangle before } hb && prev != null && !Drawing(prev.State)
            && e.At - m.HiddenAt < BlinkMs && Near(before, now) && !moving && hb.Step == e.Step)
            Add(e, "blink", $"went out ({prev.State}) for {e.At - m.HiddenAt} ms and came back at the same place", now);
        m.HiddenAfter = null;

        if (m.LastDrawn is { Target: Rectangle was } ld && !stepChanged && !moving)
        {
            // grew or shrank while it stood where it was (its target did not change size meanwhile)
            bool sameCentre = Math.Abs(Cx(was) - Cx(now)) <= Px && Math.Abs(Cy(was) - Cy(now)) <= Px;
            bool resized = Math.Abs(was.Width - now.Width) > Px || Math.Abs(was.Height - now.Height) > Px;
            // framed by its caption while UI Automation was slow, then by the control that holds the caption once
            // it answered: the frame found its real target, it did not jitter (the way back is still caught)
            bool foundItsControl = ld.Why != null && ld.Why.Contains("framed by its caption") && e.Why != null
                && !e.Why.Contains("caption") && Rectangle.Inflate(now, Px, Px).Contains(was);
            if (resized && !foundItsControl && (sameCentre || Overlap(was, now) > 0.6) && !TruthResized(e.Name, ld.At, e.At))
                Add(e, "resize", $"changed its size in place: {Box(was)} → {Box(now)} (was by: {ld.Why}; now by: {e.Why})", now);
            // twitched: back where it was a moment ago, after a step aside that its target did not take
            var back = m.Recent.LastOrDefault(r => r.Seq < ld.Seq && r.Target is Rectangle rt && Near(rt, now) && e.At - r.At < TwitchMs);
            if (back != null && !Near(was, now) && !TruthMoved(e.Name, back.At, e.At))
                Add(e, "twitch", $"jumped {Box(back.Target!.Value)} → {Box(was)} → {Box(now)} within {e.At - back.At} ms (by: {ld.Why}; then {e.Why})", now);
        }
        m.LastDrawn = e;
        m.Recent.Add(e);
        m.Recent.RemoveAll(r => e.At - r.At > TwitchMs * 2);
    }

    public void See(Truth t)
    {
        _truth[t.Name] = t;
        if (!_truthHistory.TryGetValue(t.Name, out var h)) _truthHistory[t.Name] = h = new List<Truth>();
        if (h.Count == 0 || h[^1].Rect != t.Rect) h.Add(t);
        h.RemoveAll(x => t.At - x.At > 10_000 && x != h[^1]);
    }

    /// <summary>The time-based checks: a frame off its target for too long, a frame shown for a target not on screen.</summary>
    public void Tick(long now)
    {
        foreach (var (id, m) in _marks) TickMark(m, now);
    }

    // UI Automation is asked a few times a second and answers late: its word on a move comes this much after the move
    internal const int UiaLagMs = 600;

    /// <summary>How the mark stood at a time: its last entry, against the truth of that time. The off and stale spans
    /// start at the latest of: the frame's last change, the target's last move, the end of the robot's own movement —
    /// so a span is measured right however late the journal and the truth come in.</summary>
    private void TickMark(MarkState m, long now)
    {
        if (m.Last is not { } e || !Drawing(e.State) || e.Target is not Rectangle drawn || e.At > now) return;
        if (!_truth.TryGetValue(e.Name, out var latest) || latest.At < now - 1500) return;
        if (TruthAt(e.Name, now) is not { } t) return;
        long since = Math.Max(Math.Max(e.At, t.At), ExpectMovementUntil);
        long lag = t.Reliable ? LagMs : LagMs + UiaLagMs;
        if (t.Rect is Rectangle real)
        {
            m.StaleSaid = false;
            // the frame and the target share most of the smaller of the two: on it. A frame round the words of a
            // wide row and the row itself still share the words
            bool on = Overlap(drawn, real) >= 0.5 || drawn.Contains(Centre(real)) || real.Contains(Centre(drawn)) && Overlap(drawn, real) >= 0.25;
            if (on) { m.OffSaid = false; return; }
            if (!m.OffSaid && now - since > lag)
            {
                m.OffSaid = true;
                Add(e, "off", $"is off its target for {now - since} ms: drawn {Box(drawn)}, the target is at {Box(real)} ({t.Source}); by: {e.Why}", drawn, real, now);
            }
        }
        else if (t.Reliable)
        {
            m.OffSaid = false;
            if (!m.StaleSaid && now - Math.Max(since, ActedUntil) > StaleMs)
            {
                m.StaleSaid = true;
                Add(e, "stale", $"is shown {now - Math.Max(since, ActedUntil)} ms though its target is not on screen ({t.Source}); by: {e.Why}", drawn, null, now);
            }
        }
    }

    /// <summary>Where the target was at a time: the last word on it given by then.</summary>
    private Truth? TruthAt(string name, long at) =>
        _truthHistory.TryGetValue(name, out var h) ? h.LastOrDefault(x => x.At <= at) : null;

    private bool TruthResized(string name, long from, long to) =>
        _truthHistory.TryGetValue(name, out var h) && h.Count > 1
        && h.Where(x => x.At >= from - 500 && x.At <= to + 200 && x.Rect != null).Select(x => x.Rect!.Value).Distinct().ToList() is { Count: > 1 } rs
        && rs.Any(a => rs.Any(b => Math.Abs(a.Width - b.Width) > Px || Math.Abs(a.Height - b.Height) > Px));

    private bool TruthMoved(string name, long from, long to) =>
        _truthHistory.TryGetValue(name, out var h)
        && h.Where(x => x.At >= from - 500 && x.At <= to + 200 && x.Rect != null).Select(x => x.Rect!.Value).Distinct().Count() > 1;

    private void Add(Drawn e, string kind, string what, Rectangle drawn, Rectangle? truth = null, long? at = null)
    {
        // the same finding over and over (a frame that keeps twitching) is one line every few seconds, not hundreds
        var when = at ?? e.At;
        if (Findings.Any(f => f.Mark == e.Mark && f.Kind == kind && when - f.At < 3000)) return;
        Findings.Add(new Finding(when, e.Step, kind, e.Mark, e.Name, what, e.Why, drawn, truth));
    }

    private static bool Near(Rectangle a, Rectangle b) =>
        Math.Abs(a.X - b.X) <= Px && Math.Abs(a.Y - b.Y) <= Px && Math.Abs(a.Width - b.Width) <= Px && Math.Abs(a.Height - b.Height) <= Px;

    internal static double Overlap(Rectangle a, Rectangle b)
    {
        var i = Rectangle.Intersect(a, b);
        if (i.IsEmpty) return 0;
        return i.Width * (double)i.Height / Math.Max(1, Math.Min(a.Width * (double)a.Height, b.Width * (double)b.Height));
    }

    private static float Cx(Rectangle r) => r.X + r.Width / 2f;
    private static float Cy(Rectangle r) => r.Y + r.Height / 2f;
    private static Point Centre(Rectangle r) => new(r.X + r.Width / 2, r.Y + r.Height / 2);
    internal static string Box(Rectangle r) => $"[{r.X},{r.Y} {r.Width}x{r.Height}]";

    /// <summary>Each mark drawn now, where (its frame's bounds as drawn): where the observer's eyes look.</summary>
    /// <summary>Where the frame of the mark named <paramref name="name"/> is drawn now (its target box), if it is.</summary>
    public Rectangle? DrawnFor(string name) =>
        _marks.Values.Where(m => m.Last is { } e && Drawing(e.State) && string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase))
              .Select(m => m.Last!.Target ?? m.Last.Bounds).FirstOrDefault(r => r != null);

    /// <summary>A frame drawn now only by its caption, because the app's UI Automation is slow: the app is still loading.</summary>
    public bool DrawnWhileSlow() =>
        _marks.Values.Any(m => m.Last is { } e && Drawing(e.State) && e.Why != null && e.Why.Contains("UIA is slow"));

    public List<(string mark, Rectangle r)> DrawnNow() =>
        _marks.Where(kv => kv.Value.Last is { } e && Drawing(e.State) && (e.Bounds ?? e.Target) != null)
              .Select(kv => (kv.Key, (kv.Value.Last!.Bounds ?? kv.Value.Last.Target)!.Value)).ToList();
}

