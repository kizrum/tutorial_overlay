using System.Collections.Concurrent;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Text.Json.Nodes;

namespace TutorialOverlay;

/// <summary>Layout: keeps marks from piling on each other and places auto-positioned labels and badges.</summary>
internal static partial class Engine
{
    /// <summary>
    /// Keeps marks from piling on each other: auto-sized rings of neighbouring targets shrink to fit,
    /// and auto-placed labels / info boxes / buttons hop to the first free spot around their target.
    /// </summary>
    private static void Declutter(List<Mark> visible)
    {
        // 1) neighbouring auto-sized rings
        var rings = new List<(Prim p, float s)>();
        foreach (var m in visible)
            for (int i = 0; i < m.Geo!.Prims.Count; i++)
            {
                var p = m.Geo.Prims[i];
                if (p.Kind == PrimKind.Circle && p.AutoSize) rings.Add((p, m.Geo.A.Scale));
            }
        for (int i = 0; i < rings.Count; i++)
            for (int k = i + 1; k < rings.Count; k++)
            {
                var (a, s) = rings[i]; var b = rings[k].p;
                float d = (float)Math.Sqrt((a.A.X - b.A.X) * (a.A.X - b.A.X) + (a.A.Y - b.A.Y) * (a.A.Y - b.A.Y));
                float gap = 4 * s + a.Width;
                if (d > 1 && a.R + b.R + gap > d)
                {
                    float r = Math.Max(9 * s, (d - gap) / 2);
                    a.R = Math.Min(a.R, r); b.R = Math.Min(b.R, r);
                }
            }
        foreach (var m in visible)
            foreach (var h in m.Geo!.Hits.Where(h => h.Circle))
            {
                var ring = m.Geo.Prims.FirstOrDefault(p => p.Kind == PrimKind.Circle && p.A == h.C);
                if (ring != null) h.R = ring.R;
            }

        // 2) movable boxes
        var obstacles = new List<RectangleF>();
        var segments = new List<(PointF a, PointF b, float w)>();
        var arrows = new List<(Prim p, float s)>();
        foreach (var m in visible)
        {
            if (m.Satisfied) continue;
            foreach (var p in m.Geo!.Prims)
            {
                if (p.Kind == PrimKind.Arrow) arrows.Add((p, m.Geo.A.Scale));
                else if (!(p.Auto && (p.Kind is PrimKind.Label or PrimKind.Info or PrimKind.Badge))) obstacles.Add(p.Tight());
            }
            foreach (var b in m.Geo.Buttons.Where(b => !b.Auto)) obstacles.Add(b.Rect);
        }
        foreach (var (p, s) in arrows)
        {
            // a curved arrow bows to the side where it crosses fewer targets of the screen
            if (p.BendAuto)
            {
                float was = p.Bend;
                p.Bend = Layout.ChooseBend(p.A, p.B, Math.Abs(p.Bend), Native.MonitorRectAt(new PointF((p.A.X + p.B.X) / 2, (p.A.Y + p.B.Y) / 2)), obstacles, s);
                if (Math.Sign(was) != Math.Sign(p.Bend)) p.AimTip();
            }
            var line = p.ArrowLine();
            for (int i = 1; i < line.Length; i++) segments.Add((line[i - 1], line[i], p.Width * 2));
        }
        foreach (var m in visible)
        {
            if (m.Satisfied) continue;
            var g = m.Geo!;
            foreach (var p in g.Prims.Where(p => p.Auto && (p.Kind == PrimKind.Label || p.Kind == PrimKind.Info)))
            {
                p.Rect = Place(p.Rect, g.TargetBounds, obstacles, segments, g.A.Scale);
                obstacles.Add(p.Rect);
            }
            // step numbers: a small square that must not cover any target, label or other number
            foreach (var p in g.Prims.Where(p => p.Auto && p.Kind == PrimKind.Badge))
            {
                var box = new RectangleF(p.A.X - p.R, p.A.Y - p.R, 2 * p.R, 2 * p.R);
                box = PlaceBadge(box, g.TargetBounds, obstacles, segments, g.A.Scale);
                p.A = new PointF(box.X + box.Width / 2, box.Y + box.Height / 2);
                obstacles.Add(box);
            }
            foreach (var b in g.Buttons.Where(b => b.Auto))
            {
                b.Rect = Rectangle.Round(Place(b.Rect, g.TargetBounds, obstacles, segments, g.A.Scale));
                obstacles.Add(b.Rect);
            }
            RectangleF all = g.Bounds;
            foreach (var p in g.Prims) all = RectangleF.Union(all, p.Extent());
            foreach (var b in g.Buttons) all = RectangleF.Union(all, b.Rect);
            g.Bounds = all;
        }
    }

    private static RectangleF Place(RectangleF box, RectangleF target, List<RectangleF> obstacles, List<(PointF a, PointF b, float w)> segments, float s)
    {
        bool Free(RectangleF r, Rectangle mon) =>
            mon.Contains(Rectangle.Round(r)) && !obstacles.Any(o => o.Width > 0 && o.IntersectsWith(Inflate(r, 3 * s)))
            && !segments.Any(sg => SegmentHits(sg.a, sg.b, Inflate(r, sg.w)));
        var mon = Native.WorkAreaAt(new PointF(target.X + target.Width / 2, target.Y + target.Height / 2));
        if (Free(box, mon)) return box;
        float w = box.Width, h = box.Height, cx = target.X + target.Width / 2 - w / 2, cy = target.Y + target.Height / 2 - h / 2;
        for (int ring = 0; ring < 6; ring++)
        {
            float gap = (12 + ring * 26) * s;
            var cands = new[]
            {
                new PointF(cx, target.Bottom + gap), new PointF(cx, target.Top - gap - h),
                new PointF(target.Right + gap, cy), new PointF(target.Left - gap - w, cy),
                new PointF(target.Right + gap, target.Bottom + gap), new PointF(target.Left - gap - w, target.Bottom + gap),
                new PointF(target.Right + gap, target.Top - gap - h), new PointF(target.Left - gap - w, target.Top - gap - h),
            };
            foreach (var c in cands)
            {
                var r = new RectangleF(c, box.Size);
                if (Free(r, mon)) return r;
            }
        }
        return box;
    }

    private static RectangleF Inflate(RectangleF r, float by) { r.Inflate(by, by); return r; }

    /// <summary>Badges hug their target: try the four outside corners, then the sides, then fall back to Place.</summary>
    private static RectangleF PlaceBadge(RectangleF box, RectangleF t, List<RectangleF> obstacles, List<(PointF a, PointF b, float w)> segments, float s)
    {
        float w = box.Width, h = box.Height, g = 5 * s;   // just past the target's tight outline
        // straight above / below first: in a row of neighbouring cells that gives a tidy zig-zag
        var cands = new[]
        {
            new PointF(t.Left + t.Width / 2 - w / 2, t.Top - h - g), new PointF(t.Left + t.Width / 2 - w / 2, t.Bottom + g),
            new PointF(t.Left - w - g, t.Top - h * 0.5f), new PointF(t.Right + g, t.Top - h * 0.5f),
            new PointF(t.Left - w - g, t.Bottom - h * 0.5f), new PointF(t.Right + g, t.Bottom - h * 0.5f),
            new PointF(t.Left - w - g, t.Top + t.Height / 2 - h / 2), new PointF(t.Right + g, t.Top + t.Height / 2 - h / 2),
        };
        bool Free(RectangleF r) => !obstacles.Any(o => o.Width > 0 && o.IntersectsWith(r))
                                   && !segments.Any(sg => SegmentHits(sg.a, sg.b, Inflate(r, sg.w)));
        if (Free(box)) return box;
        foreach (var c in cands)
        {
            var r = new RectangleF(c, box.Size);
            if (Free(r)) return r;
        }
        return Place(box, t, obstacles, segments, s);
    }

    /// <summary>Does segment a-b cross rectangle r? (sampled; boxes are much larger than the step)</summary>
    private static bool SegmentHits(PointF a, PointF b, RectangleF r)
    {
        float len = (float)Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Y - a.Y) * (b.Y - a.Y));
        int n = Math.Max(2, (int)(len / 4));
        for (int i = 0; i <= n; i++)
        {
            float t = i / (float)n;
            if (r.Contains(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t)) return true;
        }
        return false;
    }
}
