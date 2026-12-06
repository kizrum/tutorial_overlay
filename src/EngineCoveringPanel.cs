using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;

namespace TutorialOverlay;

/// <summary>
/// A box drawn inside the app's window over the target (a notice, a banner, a "what's new" card) that UI Automation
/// does not tell about: the target's words were seen and are gone, not because a menu closed — something lies where
/// they were. When the box round that place has a button that closes it (Close, OK, ×…), it is in the way: the card
/// names it by its first line and points at that button, rather than "I can't see it".
/// </summary>
internal static partial class Engine
{
    private static (Step step, string mark, long at, Blocker? b)? _panelMemo;
    private static volatile bool _panelLooking;
    private static long _panelSaidAt;
    private const int PanelLookEveryMs = 1500, PanelAfterMs = 800;

    private static readonly string[] CloseWords = { "close", "ok", "cancel", "dismiss", "got it", "×", "x", "✕", "закрыть", "отмена", "понятно" };

    private static Blocker? CoveringPanel(Step s)
    {
        if (_tut is not { } t || s.InMenu || (DateTime.UtcNow - s.EnteredAt).TotalMilliseconds < PanelAfterMs) return null;
        // seen and gone: the box is looked for round where it was. Never seen yet (the notice came up before the step
        // began, over the button): anywhere in the window — but only when nothing that nearly spells it is read, as
        // then it is on screen and only misread
        var m = s.Targets.FirstOrDefault(x => !x.Satisfied && x.Visibility == "text not visible" && x.Anchor.Find?.Text != null
                                              && (x.HiddenAt != null || Finder.Get(x.Anchor.Key) is { Found: false, LooksLike: false }));
        if (m == null) return null;
        long now = Environment.TickCount64;
        if (Log.Verbose && now - _panelSaidAt > 2000)
        {
            _panelSaidAt = now;
            Log.Debug($"covering panel: looking for one over \"{m.Anchor.Find!.TextShown}\" (hidden at {m.HiddenAt?.ToString() ?? "-"})");
        }
        var memo = _panelMemo is { } pm && ReferenceEquals(pm.step, s) && pm.mark == m.Id ? pm : ((Step, string, long, Blocker?)?)null;
        if ((memo == null || now - memo.Value.Item3 > PanelLookEveryMs) && !_panelLooking)
        {
            var root = Resolver.Get(m.Anchor.WithoutFind().Key) is { Found: true } r ? r.Root : IntPtr.Zero;
            PointF? at = m.HiddenAt is RectangleF hidden ? new PointF(hidden.X + hidden.Width / 2, hidden.Y + hidden.Height / 2) : null;
            var fr = root != IntPtr.Zero ? Native.FrameRect(root) : RectangleF.Empty;
            bool top = root != IntPtr.Zero && OnTop(root, new[] { at ?? new PointF(fr.X + fr.Width / 2, fr.Y + fr.Height / 2) });
            if (!top && Log.Verbose) Log.Debug($"covering panel: the app's window 0x{root.ToInt64():X} is not on top there");
            if (top)
            {
                _panelLooking = true;
                string id = m.Id;
                Task.Run(() =>
                {
                    Blocker? b = null;
                    // round where it was; that box not found (the spot near the notice's edge, where the window's own
                    // background is the widest): a closable box in the window that covers the spot
                    try { b = at is PointF p ? PanelOver(root, p) ?? (PanelInWindow(root) is { } w && w.frame.Contains(Point.Round(p)) ? w : null) : PanelInWindow(root); }
                    catch (Exception e) { Log.Debug("covering panel: " + e.Message); }
                    lock (Sync) { _panelMemo = (s, id, Environment.TickCount64, b); _panelLooking = false; _stepVersion++; }
                    if (b == null && Log.Verbose) Log.Debug($"covering panel: no closable box round {(at?.ToString() ?? "the window")}");
                    if (b != null) Log.Info($"covering panel over \"{m.Anchor.Find!.TextShown}\": \"{b.title}\" {b.frame}, close at {b.dismiss}");
                });
            }
        }
        return memo?.Item4;
    }

    /// <summary>
    /// A box anywhere in the window with a button that closes it: each closing word read in the window, the box round
    /// it (a box of its own — not the window's background, which PanelAround refuses as too big). The smallest wins.
    /// </summary>
    internal static Blocker? PanelInWindow(IntPtr root)
    {
        // the client area only: the caption's own × closes the app, not a notice in it
        var frame = Native.ClientScreenRect(root);
        if (frame.Width < 40 || frame.Height < 40) return null;
        List<PointF> words = new();
        using (var bmp = ScreenCapture.CaptureWindow(root, frame, 0))
        {
            if (bmp == null) return null;
            foreach (var l in Ocr.Read(bmp))
                foreach (var w in l.Words)
                    if (IsCloseWord(w.Text))
                        words.Add(new PointF(frame.X + w.Rect.X + w.Rect.Width / 2, frame.Y + w.Rect.Y + w.Rect.Height / 2));
        }
        Blocker? best = null;
        foreach (var p in words.Take(6))
            if (PanelOver(root, p) is { } b && (best == null || b.frame.Width * b.frame.Height < best.frame.Width * best.frame.Height))
                best = b;
        return best;
    }

    private static bool IsCloseWord(string w) => CloseWords.Any(c => Ocr.Look(c) == Ocr.Look(w.Trim().ToLowerInvariant()));

    /// <summary>The box round <paramref name="at"/> in the window, when it has a button that closes it.</summary>
    internal static Blocker? PanelOver(IntPtr root, PointF at)
    {
        if (PanelAround(root, at) is not RectangleF box) return null;
        var area = Rectangle.Round(box);
        // a box reaching from edge to edge of the client area is a strip of the window itself (a toolbar, a status
        // bar, a side pane); one that only leans on an edge is a box of its own — a notice pushed against the
        // window's side was taken for a strip, and the card said "can't find it" with the box's Close in plain view
        var client = Native.ClientScreenRect(root);
        int edge = Math.Max(2, (int)(4 * Native.ScaleAt(at)));
        bool atL = area.Left < client.Left + edge, atT = area.Top < client.Top + edge, atR = area.Right > client.Right - edge, atB = area.Bottom > client.Bottom - edge;
        if (atL && atR || atT && atB) return null;
        using var bmp = ScreenCapture.CaptureWindow(root, area, 0);
        if (bmp == null) return null;
        var lines = Ocr.Read(bmp);
        if (lines.Count == 0) return null;
        RectangleF? close = null;
        foreach (var l in lines)
            foreach (var w in l.Words)
                if (IsCloseWord(w.Text))
                    close ??= new RectangleF(area.X + w.Rect.X, area.Y + w.Rect.Y, w.Rect.Width, w.Rect.Height);
        if (close is not RectangleF cr) return null;
        // its name: the first line that is not the button
        var title = lines.OrderBy(l => l.Bounds.Y).Select(l => l.Text.Trim())
            .FirstOrDefault(x => x.Length > 1 && !CloseWords.Contains(x.ToLowerInvariant())) ?? "";
        // the button round the word, measured from its pixels; none (a bare ×, a link): the word with a little room
        RectangleF dismiss;
        var wr = new Rectangle((int)cr.X - area.X, (int)cr.Y - area.Y, (int)Math.Ceiling(cr.Width), (int)Math.Ceiling(cr.Height));
        // a box much bigger than a button (a flat caption spreads to the panel's edge) is not one
        if (Icons.ControlBox(Template.GrayFull(bmp), bmp.Width, bmp.Height, wr) is Rectangle cb
            && cb.Width <= wr.Width * 4 + wr.Height * 2 && cb.Height <= wr.Height * 3)
            dismiss = new RectangleF(area.X + cb.X, area.Y + cb.Y, cb.Width, cb.Height);
        else
        {
            float pad = Math.Max(4, cr.Height * 0.4f);
            dismiss = RectangleF.Inflate(cr, pad, pad);
        }
        return new Blocker(root, title, area, modal: false, inWindow: true, dismiss: dismiss);
    }
}
