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

/// <summary>What is visible at a found place: the control a template or a measured spot sits on.</summary>
internal static partial class Finder
{
    /// <summary>A template fits another place (half a template or more away) almost as well as the best one.</summary>
    private const float AmbiguousMargin = 0.012f;

    private static bool Ambiguous(Bitmap shot, Template tpl, int bx, int by, float best, float maxScore)
    {
        foreach (var c in MatchRanked(shot, tpl))
        {
            if (Math.Abs(c.x - bx) < tpl.FW / 2 && Math.Abs(c.y - by) < tpl.FH / 2) continue;   // the best place itself
            if (c.score <= maxScore && c.score - best < AmbiguousMargin) return true;
        }
        return false;
    }

    /// <summary>
    /// The visible thing at a spot of a picture (a template's icon, a caption under a pointed spot), relative to the
    /// window frame (dx, dy: where the picture's corner lies in it): what a shape of its own size frames.
    /// </summary>
    internal static RectangleF? VisibleAt(Bitmap pic, Point at, float dx, float dy)
    {
        var gray = Template.GrayFull(pic);
        var box = Icons.TargetBox(gray, pic.Width, pic.Height, at) ?? Icons.TargetBox(gray, pic.Width, pic.Height, at, contrast: 15);
        return box is Rectangle b ? new RectangleF(b.X + dx, b.Y + dy, b.Width, b.Height) : null;
    }

    private static readonly ConcurrentDictionary<string, RectangleF> TemplateBoxes = new();

    /// <summary>
    /// The thing a template found: what <see cref="VisibleAt"/> measured, unless that is bigger than the template
    /// itself. Hovered, a button in a row of alike ones (Blender's shading spheres) lights up on a background it
    /// shares with its neighbours, and the measure takes the whole row — a pill then jumped onto the neighbours. The
    /// last box that fit is kept (relative to the match) and used instead.
    /// </summary>
    internal static RectangleF? TemplateThing(string key, RectangleF? measured, PointF at, Template tpl) =>
        ThingWithin(TemplateBoxes, key, measured, at, tpl.FW, tpl.FH);

    /// <summary>
    /// The thing a template match lies on, measured as for a spot but stricter when that takes in its neighbours: in
    /// a row of buttons a pixel apart (Blender's shading spheres) edges joined across a 3 px gap make the whole row,
    /// across 1 px only the one button. The first measure no bigger than the template and centred on the match.
    /// </summary>
    internal static RectangleF? VisibleOfTemplate(Bitmap pic, Point at, float dx, float dy, float tw, float th, PointF matchRel)
    {
        var gray = Template.GrayFull(pic);
        RectangleF? first = null;
        foreach (var (join, contrast) in new[] { (3, Icons.EdgeContrast), (3, 15), (1, 30), (1, Icons.EdgeContrast), (1, 15) })
        {
            if (Icons.TargetBox(gray, pic.Width, pic.Height, at, join: join, contrast: contrast) is not Rectangle b) continue;
            var r = new RectangleF(b.X + dx, b.Y + dy, b.Width, b.Height);
            first ??= r;
            if (Fits(r, matchRel, tw, th)) return r;
        }
        return first;
    }

    private static bool Fits(RectangleF v, PointF at, float w, float h) =>
        v.Width <= w + 2 && v.Height <= h + 2
        && Math.Abs(v.X + v.Width / 2 - at.X) <= Math.Max(4, v.Width / 4) && Math.Abs(v.Y + v.Height / 2 - at.Y) <= Math.Max(4, v.Height / 4);

    internal static RectangleF? ThingWithin(ConcurrentDictionary<string, RectangleF> kept, string key, RectangleF? measured, PointF at, float w, float h)
    {
        // the thing is what the template was cut round: no bigger than it, and centred on the match (in a row of
        // alike buttons on one background the measure can slide onto the gap between two of them)
        if (measured is RectangleF v && Fits(v, at, w, h))
        {
            kept[key] = new RectangleF(v.X - at.X, v.Y - at.Y, v.Width, v.Height);
            return v;
        }
        if (kept.TryGetValue(key, out var k)) return new RectangleF(at.X + k.X, at.Y + k.Y, k.Width, k.Height);
        // nothing measured that fits: the middle of the template (it was cut with a margin round the thing)
        float side = Math.Min(w, h) * 0.8f;
        return new RectangleF(at.X - side / 2, at.Y - side / 2, side, side);
    }

    private static volatile AnchorSpec[] _measured = Array.Empty<AnchorSpec>();
    private static readonly ConcurrentDictionary<string, (RectangleF rel, DateTime at)> Measured = new();
    private const int MeasureEveryMs = 1500;
    /// <summary>A measure unlike the kept one, waiting for the next to say the same.</summary>
    private static readonly ConcurrentDictionary<string, RectangleF> MeasuredNext = new();

    private static bool SameBox(RectangleF a, RectangleF b) =>
        Math.Abs(a.X - b.X) <= 2 && Math.Abs(a.Y - b.Y) <= 2 && Math.Abs(a.Width - b.Width) <= 2 && Math.Abs(a.Height - b.Height) <= 2;

    /// <summary>Spots (offset anchors) whose marks frame the visible thing there: measured now and then.</summary>
    public static void SetMeasured(IEnumerable<AnchorSpec> anchors) =>
        _measured = anchors.GroupBy(MeasureKey).Select(g => g.First()).ToArray();

    private static string MeasureKey(AnchorSpec a) => a.Key + "|" + a.Origin + "|" + a.Dx + "," + a.Dy;

    /// <summary>The visible thing at an offset anchor's spot, relative to its window frame, when measured.</summary>
    public static RectangleF? VisibleAtSpot(AnchorSpec a) => Measured.TryGetValue(MeasureKey(a), out var m) ? m.rel : null;

    /// <summary>Measures the thing at an offset anchor's spot from the window's own pixels (validate uses it too).</summary>
    public static RectangleF? MeasureSpot(AnchorSpec a)
    {
        var r = Resolver.Get(a.Key) ?? Resolver.ResolveNow(a);
        if (!r.Found || !Native.IsWindow(r.Root) || Native.IsIconic(r.Root)) return null;
        var frame = Native.FrameRect(r.Root);
        RectangleF b = r.Rel is RectangleF rel ? new RectangleF(frame.X + rel.X, frame.Y + rel.Y, rel.Width, rel.Height) : a.Client ? Native.ClientScreenRect(r.Root) : frame;
        var o = a.OriginOf(b);
        var p = new PointF(o.X + a.Dx, o.Y + a.Dy);
        var around = Rectangle.Intersect(Rectangle.Round(new RectangleF(p.X - 200, p.Y - 200, 400, 400)), frame);
        if (around.Width < 8 || around.Height < 8) return null;
        using var shot = ScreenCapture.CaptureWindow(r.Root, around);
        if (shot == null) return null;
        var vis = VisibleAt(shot, new Point((int)Math.Round(p.X - around.X), (int)Math.Round(p.Y - around.Y)), around.X - frame.X, around.Y - frame.Y);
        if (vis is not RectangleF v) return null;
        var key = MeasureKey(a);
        // a measure that differs from the kept one is taken when the next one says the same: the button pressed or
        // hovered at that moment (FL Studio's close cross, drawn bigger under the click) grew the frame for a blink
        if (Measured.TryGetValue(key, out var kept) && !SameBox(kept.rel, v))
        {
            bool twice = MeasuredNext.TryGetValue(key, out var next) && SameBox(next, v);
            MeasuredNext[key] = v;
            if (!twice) { Measured[key] = (kept.rel, DateTime.UtcNow); return kept.rel; }
        }
        MeasuredNext.TryRemove(key, out _);
        Measured[key] = (v, DateTime.UtcNow);
        return v;
    }
}
