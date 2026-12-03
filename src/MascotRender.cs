using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Linq;
using System.Windows.Forms;

namespace TutorialOverlay;

/// <summary>Rendering one frame of the mascot: the figure, the poof and the speech bubble and where it goes.</summary>
internal sealed partial class MascotWindow
{
    // =========================================================== drawing

    private void Render(MascotInput? inp, float dt)
    {
        if (inp == null) return;
        if (AimFrozen) inp = inp.AimedAt(_aim, _aimBounds);
        float s = inp.Scale;
        var size = FigureSize(s);
        float u = Unit * s;

        // vanish: a shrink with a spin; appear: a fall from above, from lower down when the card is right above
        float grow = 1, spin = 0;
        if (_move == Motion.Vanish) { grow = 1 - SmoothStep(_moveT); spin = 160 * _moveT; }
        float dropMax = 140;
        if (_move == Motion.Appear && Engine.CardRect is Rectangle cr0 && cr0.Width > 0
            && RectangleF.FromLTRB(_pos.X - 70 * u, _pos.Y - 220 * u, _pos.X + 70 * u, _pos.Y - 78 * u).IntersectsWith(cr0))
            dropMax = 50;
        var pose = PoseFor(inp, dropMax);
        _showKeys = pose.ArmsHold;
        float k = u * Math.Max(0.01f, grow);

        var fig = RectangleF.FromLTRB(_pos.X - (Wide + 6) * u, _pos.Y - (152 + (_move == Motion.Appear ? dropMax : 0)) * u,
                                      _pos.X + (Wide + 6) * u, _pos.Y + 108 * u);
        RectangleF bubble = RectangleF.Empty;
        string? say = inp.Say;
        var font = Theme.Font(13 * s);
        if (_bubble > 0.01f && say != null)
        {
            float maxW = 250 * s, pad = 10 * s;
            var ts = Theme.Measure(say, font, maxW - 2 * pad);
            float h = Math.Min(ts.Height, font.GetHeight() * 3 + 2) + 2 * pad, w = ts.Width + 2 * pad + 2;
            bubble = BubbleSpot(inp, size, w, h, s);
        }

        var area = bubble.IsEmpty ? fig : RectangleF.Union(fig, bubble);
        var rect = Rectangle.Ceiling(RectangleF.Inflate(area, 6, 6));
        if (rect.Width <= 0 || rect.Height <= 0) return;

        using var bmp = new Bitmap(rect.Width, rect.Height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            Theme.Quality(g);
            g.Clear(Color.Transparent);
            g.TranslateTransform(-rect.X, -rect.Y);
            if (_move == Motion.Vanish) DrawPoof(g, s);
            if (grow > 0.02f)
            {
                // nothing it draws (confetti, a loupe, the drag's dot) leaves the box that is kept off the card
                var st = g.Save();
                if (_move != Motion.Appear)
                {
                    using var clip = new Region(RectangleF.Empty);
                    foreach (var r in Reach(_pos, inp.Target, s)) clip.Union(r);
                    g.Clip = clip;
                }
                DrawFigure(g, inp, k, spin, pose);
                g.Restore(st);
            }
            if (!bubble.IsEmpty) DrawBubble(g, bubble, say!, font, s);
        }
        Present(bmp, rect);
    }

    /// <summary>
    /// Development only (the README's pictures: tests --mascot): one frame of an act drawn into <paramref name="g"/>
    /// without the window — the same pose model and figure as in a lesson. act: point | appear | walk | hit1 | hit2 |
    /// hit3 | miss (anything else: what <paramref name="inp"/> asks for — keys, a gesture, thinking, the end);
    /// p is how far into the act (0..1), time the figure's clock (breathing, the key plate, confetti).
    /// </summary>
    internal void DrawStill(Graphics g, MascotInput inp, PointF pos, float time, string act, float p,
                            string? say = null, RectangleF bubble = default)
    {
        _pos = pos; _time = time; _alpha = 1; _blink = 0; _bubble = 1; _faceLeft = false;
        _move = Motion.None; _moveT = p; _mood = Mood.Normal; _idleSince = DateTime.UtcNow;
        _spotKey = inp.StepKey; _spotTargetKey = inp.TargetKey; _respot = false;   // a still stands at its spot: the hand points
        _dress = inp.Autoplay != "off" ? 1 : 0;
        _goggles = inp.Autoplay == "drive" ? 1 : 0;
        _handback = 0;
        switch (act)
        {
            case "dress": _dress = p; _goggles = 0; break;
            case "handback": _handback = (1 - p) * HandbackTime; _dress = 1 - p; _goggles = Math.Max(0, 1 - 3 * p); break;
            case "appear": _move = Motion.Appear; break;
            case "walk": _move = Motion.Walk; _walkPhase = time * 2.6f * MathF.PI * 2; break;
            case "miss": _mood = Mood.Miss; _moodLeft = (1 - p) * MissTime; break;
            case "hit1" or "hit2" or "hit3": _mood = Mood.Happy; _moodLeft = (1 - p) * HitTime; _hitN = act[^1] - '0'; break;
        }
        var pose = PoseFor(inp, 140);
        DrawFigure(g, inp, Unit * inp.Scale, 0, pose);
        if (say != null && !bubble.IsEmpty) DrawBubble(g, bubble, say, Theme.Font(13 * inp.Scale), inp.Scale);
    }

    /// <summary>A ring of sparks where it vanishes.</summary>
    private void DrawPoof(Graphics g, float s)
    {
        float p = _moveT, rad = (14 + 40 * p) * s;
        int a = (int)(220 * (1 - p) * _alpha);
        using var b = new SolidBrush(Color.FromArgb(a, Palette.Accent));
        using var w = new SolidBrush(Color.FromArgb(a, White));
        for (int i = 0; i < 8; i++)
        {
            float ang = i * MathF.PI / 4 + p * 0.6f, d = 4 * s * (1 - p) + 2 * s;
            var c = new PointF(_pos.X + MathF.Cos(ang) * rad, _pos.Y + MathF.Sin(ang) * rad);
            g.FillEllipse(i % 2 == 0 ? b : w, c.X - d, c.Y - d, 2 * d, 2 * d);
        }
    }

    private enum Side { Above, Below, Away, Toward }
    private Side _bubbleSide = Side.Above;

    /// <summary>
    /// The bubble never covers the target (or a mark, a caption, the card): above, below, or beside the figure on
    /// the side away from the target, whichever is clear; the current side wins ties so it does not jump.
    /// </summary>
    private RectangleF BubbleSpot(MascotInput inp, SizeF fig, float w, float h, float s)
    {
        var work = Native.WorkAreaAt(_pos);
        var avoid = inp.Avoid.ToList();
        if (inp.Target is PointF t) avoid.Add(RectangleF.Inflate(TargetBox(inp, t, s), 10 * s, 10 * s));
        if (Engine.CardRect is Rectangle cr && cr.Width > 0) avoid.Add(cr);
        float away = _flip ? 1 : -1, gap = 10 * s;
        RectangleF At(Side side) => side switch
        {
            Side.Above => new RectangleF(_pos.X - w / 2, _pos.Y - fig.Height * 0.62f - (_showKeys ? 46 * Unit * s : 0) - h - gap, w, h),
            Side.Below => new RectangleF(_pos.X - w / 2, _pos.Y + fig.Height * 0.62f + gap, w, h),
            Side.Away => new RectangleF(away < 0 ? _pos.X - fig.Width * 0.6f - w - gap : _pos.X + fig.Width * 0.6f + gap, _pos.Y - h / 2, w, h),
            _ => new RectangleF(away < 0 ? _pos.X + fig.Width * 0.6f + gap : _pos.X - fig.Width * 0.6f - w - gap, _pos.Y - h / 2, w, h),
        };
        RectangleF Clamp(RectangleF r) => new(Math.Clamp(r.X, work.Left + 4, Math.Max(work.Left + 4, work.Right - r.Width - 4)),
                                              Math.Clamp(r.Y, work.Top + 4, Math.Max(work.Top + 4, work.Bottom - r.Height - 4)), r.Width, r.Height);
        Side best = _bubbleSide;
        float bestScore = float.MaxValue;
        foreach (Side side in Enum.GetValues(typeof(Side)))
        {
            var raw = At(side);
            var r = Clamp(raw);
            float score = (int)side * 3 + (side == _bubbleSide ? -5 : 0) + (Math.Abs(r.X - raw.X) + Math.Abs(r.Y - raw.Y)) / s;
            foreach (var a in avoid)
            {
                var i = RectangleF.Intersect(a, r);
                if (!i.IsEmpty) score += 400 * i.Width * i.Height / (r.Width * r.Height) + 50;
            }
            if (score < bestScore) { bestScore = score; best = side; }
        }
        _bubbleSide = best;
        return Clamp(At(best));
    }

    private void DrawBubble(Graphics g, RectangleF r, string text, Font font, float s)
    {
        int a = (int)(255 * _bubble * _alpha);
        using (var shadow = new SolidBrush(Color.FromArgb(a / 3, 0, 0, 0)))
        using (var sp = Theme.Rounded(new RectangleF(r.X + 2, r.Y + 4, r.Width, r.Height), 12 * s)) g.FillPath(shadow, sp);
        using (var path = Theme.Rounded(r, 12 * s))
        using (var b = new SolidBrush(Color.FromArgb(a, White)))
        {
            g.FillPath(b, path);
            // tail towards the figure, from whichever edge faces it
            if (r.Bottom < _pos.Y || r.Top > _pos.Y)
            {
                bool above = r.Bottom < _pos.Y;
                float tx = Math.Clamp(_pos.X, r.Left + 16 * s, r.Right - 16 * s), ty = above ? r.Bottom : r.Top, dy = above ? 9 * s : -9 * s;
                g.FillPolygon(b, new[] { new PointF(tx - 8 * s, ty), new PointF(tx + 8 * s, ty), new PointF(tx, ty + dy) });
            }
            else
            {
                bool left = r.Right < _pos.X;
                float ty = Math.Clamp(_pos.Y, r.Top + 12 * s, r.Bottom - 12 * s), tx = left ? r.Right : r.Left, dx = left ? 9 * s : -9 * s;
                g.FillPolygon(b, new[] { new PointF(tx, ty - 8 * s), new PointF(tx, ty + 8 * s), new PointF(tx + dx, ty) });
            }
        }
        using var tb = new SolidBrush(Color.FromArgb(a, Pupil));
        var pad = 10 * s;
        g.DrawString(text, font, tb, new RectangleF(r.X + pad, r.Y + pad, r.Width - 2 * pad + 2, r.Height - 2 * pad),
                     new StringFormat(Theme.Wrap) { Trimming = StringTrimming.EllipsisWord });
    }
}
