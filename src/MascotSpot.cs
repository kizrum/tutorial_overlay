using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Linq;
using System.Windows.Forms;

namespace TutorialOverlay;

/// <summary>Where the mascot stands: within reach of the target, clear of the card, the target and busy parts of the app.</summary>
internal sealed partial class MascotWindow
{
    // =========================================================== where to stand

    private static SizeF FigureSize(float s) => new(150 * Unit * s, 140 * Unit * s);

    /// <summary>
    /// Everything the figure may draw when centred at <paramref name="c"/>: hands out and up, feet and shadow, the
    /// sparkles and thinking dots over its head, and the pointing arm to the fingertip (it faces the target).
    /// </summary>
    internal static RectangleF[] Reach(PointF c, PointF? target, float s)
    {
        float u = Unit * s;
        bool flip = target is PointF t0 && t0.X < c.X;
        float m = flip ? -1 : 1;
        // design units around the centre (130,140): hands 30..230, sparkles to 256, dots up to y 9, shadow to 240
        var all = RectangleF.FromLTRB(c.X - Wide * u, c.Y - 148 * u, c.X + Wide * u, c.Y + 102 * u);
        if (target is not PointF t) return new[] { all };
        var sh = new PointF(c.X + m * 66 * u, c.Y - 6 * u);
        float dx = t.X - sh.X, dy = t.Y - sh.Y, len = MathF.Max(1, MathF.Sqrt(dx * dx + dy * dy));
        float reach = (ArmLength + FingerTip + 12) * u;
        var tip = new PointF(sh.X + dx / len * reach, sh.Y + dy / len * reach);
        var arm = RectangleF.FromLTRB(Math.Min(sh.X, tip.X), Math.Min(sh.Y, tip.Y), Math.Max(sh.X, tip.X), Math.Max(sh.Y, tip.Y));
        return new[] { all, RectangleF.Inflate(arm, 14 * u, 14 * u) };
    }

    /// <summary>Would any part of the figure at <paramref name="c"/> touch the card (with a small gap)?</summary>
    private static bool TouchesCard(PointF c, PointF? target, float s) =>
        Engine.CardRect is Rectangle cr && cr.Width > 0 && Touches(c, target, s, cr);

    /// <summary>Would any part of the figure at <paramref name="c"/> touch <paramref name="card"/> (with a small gap)?</summary>
    internal static bool Touches(PointF c, PointF? target, float s, Rectangle card)
    {
        var box = RectangleF.Inflate(card, 4 * s, 4 * s);
        foreach (var r in Reach(c, target, s)) if (r.IntersectsWith(box)) return true;
        return false;
    }

    /// <summary>The figure's own box when centred at <paramref name="c"/>.</summary>
    private static RectangleF Box(PointF c, SizeF size) => new(c.X - size.Width / 2, c.Y - size.Height / 2, size.Width, size.Height);

    /// <summary>
    /// The pointing hand reaches the target from where it stands: shoulder (~0.45 figure widths from the centre)
    /// plus arm and finger (~0.5) — about one figure width to the nearest point of the target.
    /// </summary>
    private bool Reaches(MascotInput inp, PointF t, SizeF size, float s)
    {
        var tb = TargetBox(inp, t, s);
        float nx = Math.Clamp(_pos.X, tb.Left, tb.Right), ny = Math.Clamp(_pos.Y, tb.Top, tb.Bottom);
        return Dist(_pos, new PointF(nx, ny)) <= size.Width * 1.0f;
    }

    private static RectangleF TargetBox(MascotInput inp, PointF t, float s) =>
        inp.TargetBounds.IsEmpty ? new RectangleF(t.X - 12 * s, t.Y - 12 * s, 24 * s, 24 * s) : inp.TargetBounds;

    /// <summary>A spot is fine if it is on screen and covers neither the target nor any mark, caption or the card.</summary>
    private static bool SpotOk(MascotInput inp, PointF c, SizeF size, float s)
    {
        var box = Box(c, size);
        var work = Native.WorkAreaAt(c);
        if (!work.Contains(Rectangle.Round(box))) return false;
        if (inp.Target is PointF t && box.IntersectsWith(RectangleF.Inflate(TargetBox(inp, t, s), 6 * s, 6 * s))) return false;
        if (TouchesCard(c, inp.Target, s)) return false;
        foreach (var a in inp.Avoid)
        {
            var i = RectangleF.Intersect(a, box);
            if (!i.IsEmpty && i.Width * i.Height > box.Width * box.Height * 0.08f) return false;
        }
        return true;
    }

    /// <summary>
    /// The least disturbing spot near the target, out of 24 candidates (8 directions × 3 distances):
    /// on screen; off the target, the marks, captions and the card; off the line from the mouse to the target
    /// (the user's hand travels there); over plain background rather than busy UI (judged from the window's own
    /// pixels); and, other things equal, close to where it stands now — less to move.
    /// </summary>
    private PointF ChooseSpot(MascotInput inp, PointF t, SizeF size, float s)
    {
        var tb = TargetBox(inp, t, s);
        var work = Native.WorkAreaAt(t);
        var avoid = inp.Avoid.ToList();
        avoid.Add(RectangleF.Inflate(tb, 6 * s, 6 * s));
        RectangleF card = Engine.CardRect is Rectangle cr && cr.Width > 0 ? cr : RectangleF.Empty;
        Native.GetCursorPos(out var cp);
        var cursor = new PointF(cp.X, cp.Y);

        var cands = new List<(PointF c, float pref)>();
        for (int i = 0; i < 8; i++)
        {
            float a = i * MathF.PI / 4;
            var dir = new PointF(MathF.Cos(a), MathF.Sin(a));
            for (int d = 0; d < 3; d++)
            {
                // out from the target's own edge (a dialog-sized target is far wider than the figure), then the
                // figure's half-size that way plus a gap; the second and third rings farther out, for when a row of
                // marks and the card leave no room close by
                float edge = EdgeDistance(tb, t, dir) + 6 * s;
                float half = MathF.Abs(dir.X) * size.Width / 2 + MathF.Abs(dir.Y) * size.Height / 2;
                float reach = edge + (half + 8 * s) * (d == 0 ? 1 : d == 1 ? 1.55f : 2.3f);
                // below and beside reads naturally (the hand points up and across); right above is last
                float pref = (dir.Y < -0.5f ? 6 : dir.Y < 0 ? 3 : 0) + d * 5;
                cands.Add((new PointF(t.X + dir.X * reach, t.Y + dir.Y * reach), pref));
            }
        }

        var busy = Busyness(inp.Root, cands.Select(c => Box(c.c, size)).ToList());
        PointF best = cands[0].c;
        float bestScore = float.MaxValue;
        for (int i = 0; i < cands.Count; i++)
        {
            var (c, pref) = cands[i];
            var box = Box(c, size);
            float score = pref;
            if (!work.Contains(Rectangle.Round(box))) score += 1000;
            foreach (var a in avoid)
            {
                var x = RectangleF.Intersect(a, box);
                if (!x.IsEmpty) score += 40 + 300 * x.Width * x.Height / (box.Width * box.Height);
            }
            // the card is what the user reads and presses: no hand, foot or sparkle on it, ever
            if (!card.IsEmpty && TouchesCard(c, t, s)) score += 5000;
            if (SegmentHitsBox(cursor, t, RectangleF.Inflate(box, 12 * s, 12 * s))) score += 25;
            score += busy[i] * 30;
            if (_placed) score += Dist(_pos, c) / size.Width * 2;
            if (score < bestScore) { bestScore = score; best = c; }
        }
        // Never off screen. A target as big as the screen (a maximized window's canvas) leaves no room outside it:
        // every candidate above was off screen, and the figure stood above the top edge for the whole step. Stand
        // next to the point itself then, over the target, and in any case inside the work area.
        if (bestScore >= 1000)
        {
            for (int i = 0; i < 8; i++)
            {
                float a = i * MathF.PI / 4;
                float half = MathF.Abs(MathF.Cos(a)) * size.Width / 2 + MathF.Abs(MathF.Sin(a)) * size.Height / 2;
                var c = new PointF(t.X + MathF.Cos(a) * (half + 30 * s), t.Y + MathF.Sin(a) * (half + 30 * s));
                var box = Box(c, size);
                float score = work.Contains(Rectangle.Round(box)) ? 0 : 1000;
                foreach (var av in inp.Avoid)
                {
                    var x = RectangleF.Intersect(av, box);
                    if (!x.IsEmpty) score += 40 + 300 * x.Width * x.Height / (box.Width * box.Height);
                }
                if (!card.IsEmpty && TouchesCard(c, t, s)) score += 5000;
                if (score < bestScore) { bestScore = score; best = c; }
            }
        }
        return new PointF(Math.Clamp(best.X, work.Left + size.Width / 2, Math.Max(work.Left + size.Width / 2, work.Right - size.Width / 2)),
                          Math.Clamp(best.Y, work.Top + size.Height / 2, Math.Max(work.Top + size.Height / 2, work.Bottom - size.Height / 2)));
    }

    /// <summary>How far from t (inside or at the box) the ray along dir leaves the box.</summary>
    private static float EdgeDistance(RectangleF box, PointF t, PointF dir)
    {
        float tx = dir.X > 1e-4f ? (box.Right - t.X) / dir.X : dir.X < -1e-4f ? (box.Left - t.X) / dir.X : float.MaxValue;
        float ty = dir.Y > 1e-4f ? (box.Bottom - t.Y) / dir.Y : dir.Y < -1e-4f ? (box.Top - t.Y) / dir.Y : float.MaxValue;
        return Math.Max(0, Math.Min(tx, ty));
    }

    /// <summary>0 (plain background) … 1 (dense UI) for each box, from the window's own pixels.</summary>
    private static float[] Busyness(IntPtr root, List<RectangleF> boxes)
    {
        var res = new float[boxes.Count];
        if (root == IntPtr.Zero || boxes.Count == 0) return res;
        var all = boxes.Aggregate(RectangleF.Union);
        // how busy the background is changes slowly: a print up to 2 s old (the finder's, say) will do, so a new
        // spot rarely costs a whole-window print on the UI thread
        using var shot = ScreenCapture.CaptureWindow(root, Rectangle.Round(all), maxAgeMs: 2000);
        if (shot == null) return res;
        // CaptureWindow crops to the window; find where the shot sits on screen
        var wr = Native.FrameRect(root);
        var shotRect = Rectangle.Intersect(Rectangle.Round(all), new Rectangle(wr.X, wr.Y, wr.Width, wr.Height));
        var gray = Template.GrayFull(shot);
        int w = shot.Width, h = shot.Height;
        for (int i = 0; i < boxes.Count; i++)
        {
            var b = Rectangle.Intersect(Rectangle.Round(boxes[i]), shotRect);
            if (b.Width < 4 || b.Height < 4) { res[i] = 0.5f; continue; }
            long sum = 0, n = 0;
            for (int y = b.Top - shotRect.Top; y < b.Bottom - shotRect.Top - 1 && y < h - 1; y += 2)
                for (int x = b.Left - shotRect.Left; x < b.Right - shotRect.Left - 1 && x < w - 1; x += 2)
                {
                    int p = gray[y * w + x];
                    sum += Math.Abs(p - gray[y * w + x + 1]) + Math.Abs(p - gray[(y + 1) * w + x]);
                    n++;
                }
            res[i] = n == 0 ? 0.5f : Math.Clamp(sum / (float)n / 24f, 0, 1);
        }
        return res;
    }

    private static bool SegmentHitsBox(PointF a, PointF b, RectangleF r)
    {
        for (int i = 0; i <= 16; i++)
        {
            float t = i / 16f;
            if (r.Contains(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t)) return true;
        }
        return false;
    }
}
