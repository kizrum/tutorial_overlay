using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

namespace TutorialOverlay.Tests;

// Marks: layout of shapes, arrows and curves, the canvas repaint.

public static class DragArrowTests
{
    private static float Dist(PointF a, PointF b) => (float)Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    public static void TestALongDragIsStraightEdgeToEdge()
    {
        var p = Engine.DragArrow(true, new PointF(0, 0), 30, RectangleF.Empty, true, new PointF(600, 0), 30, RectangleF.Empty, 1);
        A.Eq(0f, p.Bend, "straight");
        A.Check(p.A.X > 30 && p.B.X < 570, $"ends outside both rings: {p.A} → {p.B}");
        // a frame: the arrow leaves from its edge, not from its middle
        var r = Engine.DragArrow(false, new PointF(0, 0), 0, new RectangleF(-60, -40, 120, 80), false, new PointF(600, 0), 0, new RectangleF(540, -40, 120, 80), 1);
        A.Check(r.A.X >= 60 && r.B.X <= 540, $"from frame edge to frame edge: {r.A} → {r.B}");
    }

    public static void TestAShortDragBowsBesideTheZones()
    {
        // rings 70 px apart, radius 30: no room between them for an arrow
        var p = Engine.DragArrow(true, new PointF(0, 0), 30, RectangleF.Empty, true, new PointF(70, 0), 30, RectangleF.Empty, 1);
        A.Check(p.Bend != 0, "bows");
        A.Check(Dist(p.A, new PointF(0, 0)) > 30 && Dist(p.B, new PointF(70, 0)) > 30, $"ends outside the rings: {p.A} → {p.B}");
        A.Check(p.A.Y < 0 && p.B.Y < 0, "above them");
        A.Check(p.B.X - p.A.X >= 40, "long enough to read, pointing the drag's way");
        var mid = p.ArrowLine()[12];
        A.Check(mid.Y < Math.Min(p.A.Y, p.B.Y), $"the bow goes up, away from the zones: {mid}");
    }

    public static void TestOverlappingFramesAndADragInPlace()
    {
        var f = new RectangleF(-60, -40, 120, 80);
        var p = Engine.DragArrow(false, new PointF(0, 0), 0, f, false, new PointF(90, 30), 0, new RectangleF(30, -10, 120, 80), 1);
        A.Check(p.Bend != 0, "overlapping frames: bows");
        A.Check(!f.Contains(p.A) && !f.Contains(p.B), $"neither end under the source frame: {p.A} → {p.B}");
        var z = Engine.DragArrow(true, new PointF(5, 5), 20, RectangleF.Empty, true, new PointF(5, 5), 20, RectangleF.Empty, 1);
        A.Check(Dist(z.A, z.B) >= 40 && !float.IsNaN(z.A.X), $"a drag in place still gets a readable arrow: {z.A} → {z.B}");
    }
}

public static class CanvasTests
{
    private static Scene Ring(float pulse, float x = 100)
    {
        var sc = new Scene { Pulse = pulse };
        sc.Prims.Add((new Prim { Kind = PrimKind.Circle, A = new PointF(x, 100), R = 20, Width = 3, Scale = 1, Color = Color.Red }, 1f));
        sc.Prims.Add((new Prim { Kind = PrimKind.Label, Rect = new RectangleF(400, 400, 120, 30), Text = "hi", Scale = 1, Color = Color.Red }, 1f));
        return sc;
    }

    /// <summary>A breathing ring repaints only itself; the still label next to it is left alone.</summary>
    public static void TestPulseRepaintsOnlyAnimated()
    {
        var d = Renderer.Dirty(Renderer.Items(Ring(0.2f)), Renderer.Items(Ring(0.6f)));
        A.Eq(1, d.Count, "dirty parts");
        A.Check(d[0].Contains(new PointF(100, 100)) && !d[0].IntersectsWith(new RectangleF(400, 400, 120, 30)), "only the ring");
        A.Eq(0, Renderer.Dirty(Renderer.Items(Ring(0.6f)), Renderer.Items(Ring(0.6f))).Count, "same frame: nothing");
    }

    /// <summary>A mark that moves repaints where it was and where it is now.</summary>
    public static void TestMovedMarkRepaintsBothPlaces()
    {
        var d = Renderer.Merge(Renderer.Dirty(Renderer.Items(Ring(0.5f, 100)), Renderer.Items(Ring(0.5f, 300))), new Rectangle(0, 0, 2000, 2000));
        A.Check(d.Any(r => r.Contains(100, 100)) && d.Any(r => r.Contains(300, 100)), "old and new place");
        A.Check(!d.Any(r => r.IntersectsWith(new Rectangle(400, 400, 120, 30))), "label untouched");
    }

    /// <summary>A pulsing frame repaints its border strips, not its whole (possibly panel-sized) inside.</summary>
    public static void TestFramePulseRepaintsBorderOnly()
    {
        Scene F(float pulse)
        {
            var sc = new Scene { Pulse = pulse };
            sc.Prims.Add((new Prim { Kind = PrimKind.Rect, Rect = new RectangleF(100, 100, 1900, 200), Width = 3, Radius = 8, Scale = 1, Color = Color.Red }, 1f));
            return sc;
        }
        var d = Renderer.Merge(Renderer.Dirty(Renderer.Items(F(0.1f)), Renderer.Items(F(0.9f))), new Rectangle(0, 0, 3000, 3000));
        long area = d.Sum(r => (long)r.Width * r.Height);
        A.Check(area < 1900L * 200 / 2, $"border only ({area} px)");
        A.Check(!d.Any(r => r.Contains(1000, 200)), "middle not repainted");
    }

    public static void TestMergeJoinsOverlapping()
    {
        var m = Renderer.Merge(new[] { new RectangleF(0, 0, 10, 10), new RectangleF(5, 5, 10, 10), new RectangleF(100, 100, 5, 5) }, new Rectangle(0, 0, 50, 50));
        A.Eq(1, m.Count, "far one clipped away, near ones merged");
    }
}

public static class LayoutTests
{
    private static Prim Shape(string anchorJson, RectangleF? found = null)
    {
        var m = Mark.Parse(A.Json($$"""{"anchor": {{anchorJson}}}"""), null, "t");
        // the Mixer panel; the text was found near its top-right corner
        var ag = new AnchorGeo { Bounds = new RectangleF(439, 730, 1951, 750), P = new PointF(2136, 753), Scale = 1, Found = found };
        return Layout.Build(m, ag, false).Prims[0];
    }

    /// <summary>A text / template anchor frames what was found, not the whole panel it is searched in.</summary>
    public static void TestFindAnchorFramesTheFoundPiece()
    {
        var found = new RectangleF(2106, 743, 60, 20);
        var p = Shape("""{"process": "FL64", "element": {"name": "Mixer"}, "find": {"text": "Master"}}""", found);
        A.Eq(PrimKind.Rect, p.Kind, "default shape of a find anchor");
        A.Check(p.Rect.Contains(found) && p.Rect.Width < 120, $"frames the found text ({p.Rect})");
        // size unknown: still on the found spot, never round the panel
        var q = Shape("""{"process": "FL64", "element": {"name": "Mixer"}, "find": {"text": "Master"}}""");
        A.Check(q.Rect.Contains(new PointF(2136, 753)) && q.Rect.Width < 120, $"at the spot ({q.Rect})");
    }

    /// <summary>An element anchor without a point still frames the element.</summary>
    public static void TestElementAnchorStillWraps()
    {
        var p = Shape("""{"process": "FL64", "element": {"name": "Mixer"}}""");
        A.Eq(PrimKind.Rect, p.Kind, "default shape of an element anchor");
        A.Check(p.Rect.Contains(new RectangleF(439, 730, 1951, 750)), "frames the panel");
    }

    /// <summary>A point inside an element (an offset) gets a ring, not a 40 px square.</summary>
    /// <summary>A spot gets a frame of the visible thing there (measured live); unmeasured, a small square at the spot.</summary>
    public static void TestPointInElementGetsAFrameAtTheSpot()
    {
        var p = Shape("""{"process": "FL64", "element": {"name": "Mixer"}, "offset": [224, 273]}""");
        A.Eq(PrimKind.Rect, p.Kind, "default shape of a point: a frame, never a ring around a tall caption");
    }

    /// <summary>A spot counted from a found caption (a place in a 3D view) is never measured: a ring, not a small square.</summary>
    public static void TestSpotOffAFoundCaptionGetsARing()
    {
        var m = Mark.Parse(A.Json("""{"anchor": {"process": "blender", "find": {"text": "User Perspective"}, "offset": [600, 800]}}"""), null, "spot");
        var ag = new AnchorGeo { Bounds = new Rectangle(0, 0, 2560, 1528), P = new PointF(766, 974), Scale = 1 };
        A.Eq(PrimKind.Circle, Layout.Build(m, ag, false).Prims[0].Kind, "a ring at the spot");
    }
}

public static class AutoShapeTests
{
    private static Mark Target(string json) => Mark.Parse(A.Json(json), null, "t");

    public static void TestNoShapesMeansFramedAtItsOwnSize()
    {
        var m = Target("{\"anchor\":{\"process\":\"FL64\",\"find\":{\"template\":\"auto-1\"}}}");
        A.Eq("auto", m.Shapes[0].Type, "default shape");
        A.Eq("auto", Target("{\"anchor\":{\"process\":\"FL64\"},\"shapes\":[{\"type\":\"fit\"}]}").Shapes[0].Type, "fit is auto");
    }

    public static void TestMisfittingShapesAreReported()
    {
        var tall = new System.Text.Json.Nodes.JsonObject { ["visible"] = new System.Text.Json.Nodes.JsonArray(712, 723, 22, 53) };
        A.Check(Engine.ShapeMisfit(Target("{\"anchor\":{\"process\":\"FL64\"},\"shapes\":[{\"type\":\"circle\",\"r\":16}]}"), tall) is string s1 && s1.Contains("ring"), "ring around a tall caption");
        A.Check(Engine.ShapeMisfit(Target("{\"anchor\":{\"process\":\"FL64\"},\"shapes\":[{\"type\":\"rect\",\"w\":90,\"h\":90}]}"), tall) is string s2 && s2.Contains("x the target"), "a frame far bigger than the target");
        A.Eq(null, Engine.ShapeMisfit(Target("{\"anchor\":{\"process\":\"FL64\"}}"), tall), "auto always fits");
        A.Eq(null, Engine.ShapeMisfit(Target("{\"anchor\":{\"process\":\"FL64\"},\"shapes\":[{\"type\":\"rect\",\"w\":24,\"h\":56}]}"), tall), "a fitting frame");
    }

    public static void TestPanelNameKeepsItsStablePart()
    {
        Inspect.Node N(string name) => new(new Resolver.ElInfo(name, "Pane", "", "", new RectangleF(0, 0, 100, 100)), 1);
        var nodes = new List<Inspect.Node> { N("Mixer - Master"), N("Browser"), N("Mixer - Master") };
        var seg = Inspect.ContainerSegment(nodes, 2);
        A.Eq("Mixer -", J.Str(seg, "name"), "the detail after the dash is dropped");
        A.Eq(1, J.Int(seg, "index"), "the same pane among the 'Mixer -' ones");
        A.Eq("Browser", J.Str(Inspect.ContainerSegment(nodes, 1), "name"), "a plain name stays");
    }
}

public static class CurveTests
{
    private static ShapeSpec Spec(string json) => ShapeSpec.Parse(A.Json(json));

    public static void TestCurveEndTaperParse()
    {
        var s = Spec("""{"type":"arrow","curve":true,"end":"point","taper":"brush"}""");
        A.Eq(ShapeSpec.DefaultCurve, s.Curve ?? 0, "curve: true is the default bow");
        A.Eq("dot", s.End, "point is a dot");
        A.Eq("both", s.Taper, "brush thins at both ends");
        A.Eq(0.5f, Spec("""{"type":"arrow","curve":0.9}""").Curve ?? 0, "bow capped at half the length");
        A.Eq(ShapeSpec.DefaultCurve, Spec("""{"type":"arrow","curve":"auto"}""").Curve ?? 0, "curve: auto");
        A.Check(Spec("""{"type":"arrow"}""").Curve == null, "straight unless asked");
    }

    public static void TestLintKnowsArrowFields()
    {
        A.Eq(0, SpecLint.CheckDraw(A.Json("""{"shapes":[{"type":"arrow","curve":0.2,"end":"ring","taper":"tail"}]}""")).Count, "clean arrow fields");
        var w = SpecLint.CheckDraw(A.Json("""{"shapes":[{"type":"arrow","end":"chevorn","taper":"thin"}]}"""));
        A.Check(w.Any(x => x.Contains("unknown end 'chevorn'") && x.Contains("'chevron'")), "end typo: " + string.Join("; ", w));
        A.Check(w.Any(x => x.Contains("unknown taper 'thin'")), "unknown taper");
    }

    /// <summary>The bow's middle lies the bow off the straight line, on the side its sign says.</summary>
    public static void TestQuadMiddleIsTheBow()
    {
        var pts = Prim.Quad(new PointF(0, 0), new PointF(100, 0), 20, 16);
        A.Check(Math.Abs(pts[8].X - 50) < 0.01 && Math.Abs(pts[8].Y + 20) < 0.01, $"left of a rightward line is up ({pts[8]})");
        A.Eq(2, Prim.Quad(new PointF(0, 0), new PointF(100, 0), 0, 16).Length, "no bow: a straight line");
    }

    /// <summary>
    /// A curved arrow's head points at the target: its last stretch, carried on, passes through the target's middle
    /// (placed for a straight arrow, the tip would leave the bowed head pointing past a small icon).
    /// </summary>
    public static void TestCurvedTipAimsAtTheTarget()
    {
        var m = Mark.Parse(A.Json("""{"anchor": {"screen": true}, "shapes": [{"type":"arrow","from":"sw","length":220,"curve":0.3}]}"""), null, "aim");
        var t = new RectangleF(900, 500, 24, 24);
        var ag = new AnchorGeo { Bounds = Rectangle.Round(t), P = new PointF(912, 512), Scale = 1 };
        var arrow = Layout.Build(m, ag, false).Prims.Single(p => p.Kind == PrimKind.Arrow);
        A.Check(Math.Abs(arrow.Bend) > 1, "bowed");
        var line = arrow.ArrowLine();
        PointF a = line[^2], b = line[^1];
        float dx = b.X - a.X, dy = b.Y - a.Y, l = (float)Math.Sqrt(dx * dx + dy * dy);
        // distance from the target's centre to the head's line
        float off = Math.Abs((912 - a.X) * dy - (512 - a.Y) * dx) / l;
        A.Check(off < 4, $"head's line passes {off:0.0} px from the centre");
        float reach = (float)Math.Sqrt((b.X - 912) * (b.X - 912) + (b.Y - 512) * (b.Y - 512));
        A.Check(reach < 12 + 2 + 6, $"tip stops close to an icon with no outline ({reach:0.0} px from the centre)");
    }

    /// <summary>validate's shape notes: a marker belongs on text, an arrow does not mark a target alone.</summary>
    public static void TestShapeMisuse()
    {
        string? Note(string json) => Engine.ShapeMisuse(Mark.Parse(A.Json(json), null, "m"));
        A.Check(Note("""{"anchor":{"element":{"name":"Edit","role":"MenuItem"}},"shapes":[{"type":"marker"}]}""")?.Contains("MenuItem") == true, "marker on a menu item");
        A.Check(Note("""{"anchor":{"element":{"name":"Text editor"},"find":{"text":"Hello"}},"shapes":[{"type":"marker"}]}""") == null, "marker on found text");
        A.Check(Note("""{"anchor":{"element":{"name":"Help","role":"Text"}},"shapes":[{"type":"marker"}]}""") == null, "marker on a text element");
        A.Check(Note("""{"anchor":{"element":{"name":"Bold","role":"Button"}},"shapes":[{"type":"arrow"}]}""")?.Contains("only mark") == true, "a lone arrow");
        A.Check(Note("""{"anchor":{"element":{"name":"Bold","role":"Button"}},"shapes":[{"type":"auto"},{"type":"arrow"}]}""") == null, "an arrow beside the outline");
        A.Check(Note("""{"anchor":{"process":"Notepad","element":{"name":"Close","role":"Button"}},"shapes":[{"type":"circle","r":18}]}""")?.Contains("ring around a control") == true, "a ring round a button");
        A.Check(Note("""{"anchor":{"process":"blender","find":{"text":"User Perspective"},"offset":[890,555]},"shapes":[{"type":"circle","r":60}]}""") == null, "a ring on a spot in a 3D view");
    }

    /// <summary>A close cross counted from a window's corner measures with edges: a control, framed, never ringed.</summary>
    public static void TestRingRoundAMeasuredControlIsReported()
    {
        var cross = new System.Text.Json.Nodes.JsonObject { ["visible"] = new System.Text.Json.Nodes.JsonArray(1906, 144, 40, 40) };
        A.Check(Engine.ShapeMisfit(Mark.Parse(A.Json("{\"anchor\":{\"process\":\"steamwebhelper\",\"window\":\"Steam Settings\",\"origin\":\"topright\",\"offset\":[-28,24]},\"shapes\":[{\"type\":\"circle\",\"r\":22}]}"), null, "m"), cross) is string s && s.Contains("ring around a control"),
            "a ring round a close cross counted from the corner");
        A.Eq(null, Engine.ShapeMisfit(Mark.Parse(A.Json("{\"anchor\":{\"process\":\"steamwebhelper\",\"window\":\"Steam Settings\",\"origin\":\"topright\",\"offset\":[-28,24]}}"), null, "m"), cross), "the same cross with auto");
    }

    /// <summary>A window opened within 3 s after the user's click or key is the user's doing; one with no input before it opened by itself.</summary>
    public static void TestWindowOpenedByItselfIsNotTheStepsWindow()
    {
        Engine.NoteInputAt(DateTime.UtcNow.AddSeconds(-20));
        A.Check(!Engine.OpenedByUserAt(DateTime.UtcNow), "nothing pressed for 20 s: the app opened it by itself");
        var click = DateTime.UtcNow.AddSeconds(-1);
        Engine.NoteInputAt(click);
        A.Check(Engine.OpenedByUserAt(click.AddMilliseconds(800)), "opened 0.8 s after a click");
        A.Check(!Engine.OpenedByUserAt(click.AddSeconds(-2)), "opened before the click");
    }

    /// <summary>A template's thing that measures bigger than the template (a hovered button lit with its row) keeps the last fit.</summary>
    public static void TestTemplateThingKeepsTheButton()
    {
        var kept = new System.Collections.Concurrent.ConcurrentDictionary<string, RectangleF>();
        var fit = Finder.ThingWithin(kept, "k", new RectangleF(103, 103, 33, 33), new PointF(120, 120), 40, 40);
        A.Check(fit is RectangleF f && f.Width == 33, "a box inside the template is the thing");
        var hovered = Finder.ThingWithin(kept, "k", new RectangleF(40, 100, 140, 40), new PointF(124, 120), 40, 40);
        A.Check(hovered is RectangleF h && h.Width == 33 && Math.Abs(h.X - 107) < 0.01, $"the row is not: the last fit, moved with the match ({hovered})");
        var none = Finder.ThingWithin(kept, "other", new RectangleF(0, 0, 140, 40), new PointF(70, 20), 40, 40);
        A.Check(none is RectangleF n && n.Width == 32 && n.X == 54, $"nothing kept: the template's middle ({none})");
        // Blender's shading spheres: the match at 2034, the measure slid onto the gap toward the next sphere
        var slid = Finder.ThingWithin(kept, "sphere", new RectangleF(2030, 75, 33, 33), new PointF(2034, 89), 40, 40);
        A.Check(slid is RectangleF sl && Math.Abs(sl.X + sl.Width / 2 - 2034) < 0.01, $"a measure off the match's centre is not the thing ({slid})");
    }

    /// <summary>
    /// A row of buttons a pixel apart (Blender's shading spheres): the thing under a template match is the one button,
    /// not the row its edges join into.
    /// </summary>
    public static void TestTemplateThingInARowOfButtons()
    {
        using var bmp = new Bitmap(200, 60);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.FromArgb(40, 40, 40));
            using var face = new SolidBrush(Color.FromArgb(84, 84, 84));
            using var ring = new Pen(Color.FromArgb(200, 200, 200), 2);
            for (int i = 0; i < 4; i++)
            {
                int x = 40 + i * 28;
                g.FillRectangle(face, x, 17, 27, 27);
                g.DrawEllipse(ring, x + 4, 21, 19, 19);
            }
        }
        // the third button: 96..123, centre 109.5, 30.5
        var r = Finder.VisibleOfTemplate(bmp, new Point(110, 31), 0, 0, 40, 40, new PointF(110, 31));
        A.Check(r is RectangleF b && b.Width <= 34 && Math.Abs(b.X + b.Width / 2 - 110) <= 3, $"one button, not the row ({r})");
    }

    public static void TestBendGoesToTheFreeSide()
    {
        var mon = new RectangleF(0, 0, 1920, 1080);
        PointF a = new(800, 500), b = new(1100, 500);
        // something above the line: bow downward (a negative bend is to the right of a rightward line: down)
        var above = new List<RectangleF> { new(900, 400, 100, 80) };
        A.Check(Layout.ChooseBend(a, b, 40, mon, above, 1) > 0 == false, "obstacle above → bows down");
        var below = new List<RectangleF> { new(900, 520, 100, 80) };
        A.Check(Layout.ChooseBend(a, b, 40, mon, below, 1) > 0, "obstacle below → bows up");
        // along the top edge of the screen the bow stays on screen
        A.Check(Layout.ChooseBend(new PointF(800, 20), new PointF(1100, 20), 40, mon, null, 1) < 0, "at the top edge → bows down");
        // nothing anywhere: away from the screen's centre (the line is below the centre → down)
        A.Check(Layout.ChooseBend(new PointF(800, 800), new PointF(1100, 800), 40, mon, null, 1) < 0, "tie → away from the centre");
    }

    public static void TestCurvedArrowBoxHoldsTheBow()
    {
        var p = new Prim { Kind = PrimKind.Arrow, A = new PointF(0, 100), B = new PointF(200, 100), Bend = 50, Width = 3, Scale = 1 };
        A.Check(p.Tight().Top < 55, $"tight box reaches the bow ({p.Tight()})");
        A.Check(p.TailDir().X < 0 && p.TailDir().Y > 0, $"the tail leaves downward-left of a bow upward ({p.TailDir()})");
    }

    public static void TestTaperWidths()
    {
        var pts = new[] { new PointF(0, 0), new PointF(50, 0), new PointF(100, 0) };
        var tail = Renderer.TaperWidths(pts, 10, "tail");
        A.Check(Math.Abs(tail[0] - 3.5) < 0.01 && Math.Abs(tail[2] - 10) < 0.01, "tail: thin start, full tip");
        var both = Renderer.TaperWidths(pts, 10, "both");
        A.Check(both[0] < 4 && both[2] < 4 && Math.Abs(both[1] - 10) < 0.01, "both: full only in the middle");
        A.Eq(2, Renderer.TrimEnd(new[] { new PointF(0, 0), new PointF(10, 0) }, 4).Length, "trim keeps the line");
        A.Eq(6f, Renderer.TrimEnd(new[] { new PointF(0, 0), new PointF(10, 0) }, 4)[1].X, "trimmed by 4");
    }
}

public static class FittedShapeTests
{
    private static MarkGeo Build(string shapes, RectangleF? bounds = null)
    {
        var m = Mark.Parse(A.Json($$$"""{"anchor": {"process": "x", "element": {"name": "Field"}}, "shapes": {{{shapes}}}}"""), null, "t");
        var ag = new AnchorGeo { Bounds = bounds ?? new RectangleF(100, 100, 200, 30), P = new PointF(200, 115), Scale = 1 };
        return Layout.Build(m, ag, false);
    }

    public static void TestAliasesAndTargets()
    {
        A.Eq("brackets", ShapeSpec.Parse(A.Json("""{"type":"corners"}""")).Type, "corners");
        A.Eq("pill", ShapeSpec.Parse(A.Json("""{"type":"capsule"}""")).Type, "capsule");
        A.Eq("marker", ShapeSpec.Parse(A.Json("""{"type":"highlighter"}""")).Type, "highlighter");
        foreach (var t in new[] { "brackets", "pill", "marker" })
        {
            var sp = ShapeSpec.Parse(A.Json($$"""{"type":"{{t}}"}"""));
            A.Check(sp.IsTarget && sp.FitsTarget, t + " is a target at its own size");
        }
        A.Eq(0, SpecLint.CheckDraw(A.Json("""{"shapes":[{"type":"brackets"},{"type":"pill"},{"type":"marker"},{"type":"auto"}]}""")).Count, "lint knows them");
    }

    public static void TestEachWrapsTheElement()
    {
        var b = Build("""[{"type":"brackets"}]""");
        A.Eq(PrimKind.Brackets, b.Prims[0].Kind, "brackets prim");
        A.Eq(new RectangleF(94, 94, 212, 42), b.Prims[0].Rect, "pad 6 round the element");
        A.Eq(1, b.Hits.Count, "clickable target");
        var p = Build("""[{"type":"pill"}]""").Prims[0];
        A.Eq(new RectangleF(97, 97, 206, 36), p.Rect, "capsule pad 3");
        A.Eq(18f, p.Radius, "capsule ends are half its height");
        var m = Build("""[{"type":"marker","pad":4}]""").Prims[0];
        A.Eq(new RectangleF(96, 98, 208, 34), m.Rect, "marker: given pad sideways, half of it up and down");
    }

    public static void TestCornersStayShortOnBigTargets()
    {
        A.Eq(14f, Renderer.CornerLength(new RectangleF(0, 0, 400, 300), 1), "big panel: 14");
        A.Eq(8f, Renderer.CornerLength(new RectangleF(0, 0, 32, 32), 1), "icon: a quarter");
        A.Eq(6f, Renderer.CornerLength(new RectangleF(0, 0, 12, 12), 1), "never under 6");
    }
}

public static class AreaShapeTests
{
    private static MarkGeo Build(string shapes, RectangleF bounds, PointF p, RectangleF? view = null)
    {
        var m = Mark.Parse(A.Json($$$"""{"anchor": {"process": "x", "element": {"name": "Row"}}, "shapes": {{{shapes}}}}"""), null, "t");
        return Layout.Build(m, new AnchorGeo { Bounds = bounds, P = p, Scale = 1, View = view }, false);
    }

    public static void TestElbowGoesAcrossThenDown()
    {
        var g = Build("""[{"type":"rect"},{"type":"arrow","from":[-200,-120],"route":"elbow"}]""", new RectangleF(400, 300, 40, 16), new PointF(420, 308));
        var arrow = g.Prims.First(p => p.Kind == PrimKind.Arrow);
        A.Eq("elbow-h", arrow.Route, "longer way first: across");
        var line = arrow.ArrowLine();
        A.Check(Math.Abs(line[1].Y - line[0].Y) < 0.01, "first leg level");
        A.Check(Math.Abs(line[^1].X - line[^2].X) < 0.01, "last leg straight down");
        A.Check(Math.Abs(arrow.B.X - 420) < 0.5 && arrow.B.Y < 300, $"into the middle of the top side ({arrow.B})");
        var level = Build("""[{"type":"arrow","from":"w","route":"elbow"}]""", new RectangleF(400, 300, 60, 30), new PointF(430, 315)).Prims[0];
        A.Check(level.Route == null && Math.Abs(level.A.Y - level.B.Y) < 0.5, "level with the target: one straight leg");
        A.Check(SpecLint.CheckDraw(A.Json("""{"shapes":[{"type":"arrow","route":"zigzag"}]}""")).Any(x => x.Contains("unknown route")), "lint names a bad route");
    }

    public static void TestBandSpansThePane()
    {
        var view = new RectangleF(100, 200, 500, 400);
        var g = Build("""[{"type":"band"}]""", new RectangleF(150, 300, 120, 24), new PointF(160, 312), view);
        A.Eq(PrimKind.Band, g.Prims[0].Kind, "band");
        A.Check(g.Prims[0].Rect.Left == 100 && g.Prims[0].Rect.Right == 600, $"row across the pane ({g.Prims[0].Rect})");
        A.Eq(1, g.Hits.Count, "a row is a target");
        var col = Build("""[{"type":"band","dir":"column"}]""", new RectangleF(150, 300, 120, 24), new PointF(160, 312), view).Prims[0];
        A.Check(col.Vertical && col.Rect.Top == 200 && col.Rect.Bottom == 600, "column down the pane");
    }

    public static void TestForbidIsNotATarget()
    {
        var g = Build("""[{"type":"forbid"}]""", new RectangleF(100, 100, 200, 40), new PointF(200, 120));
        A.Eq(PrimKind.Forbid, g.Prims[0].Kind, "forbid");
        A.Eq(0, g.Hits.Count, "nothing to click there");
        A.Check(!string.IsNullOrEmpty(g.Prims[0].Text), "tag says so");
        var m = Mark.Parse(A.Json("""{"anchor": {"process": "x"}, "shapes": [{"type":"danger","text":"не трогать"}]}"""), null, "f");
        A.Check(!m.HasHitArea, "a forbid-only target is not waited for");
        A.Check(g.Prims[0].Extent().Top < 100 - 10, "extent holds the tag over the top edge");
    }

    public static void TestGroupField()
    {
        var m = Mark.Parse(A.Json("""{"anchor": {"process": "x"}, "group": "все три"}"""), null, "g");
        A.Eq("все три", m.Group, "group name");
        A.Eq(0, SpecLint.CheckDraw(A.Json("""{"marks":[{"group":"a","shapes":[{"type":"band"},{"type":"forbid"}]}]}""")).Count, "lint knows group, band, forbid");
    }

    public static void TestEdgeTabSitsOnTheEdgeItIsPast()
    {
        var area = new RectangleF(0, 0, 1920, 1040);
        var right = Engine.EdgeTabFor(new PointF(2300, 500), area, 1);
        A.Check(right.Rect.Right <= 1920 && right.Rect.Right > 1900 && right.B.X == 1, $"right edge, pointing out ({right.Rect})");
        A.Check(Math.Abs(right.Rect.Y + right.Rect.Height / 2 - 500) < 1, "on the line toward the target");
        var top = Engine.EdgeTabFor(new PointF(900, -300), area, 1);
        A.Check(top.Rect.Top >= 0 && top.Rect.Top < 10 && top.B.Y == -1, "top edge");
        var corner = Engine.EdgeTabFor(new PointF(-50, 5000), area, 1);
        A.Check(corner.B.Y == 1 && corner.Rect.Left >= 0, "furthest past the bottom: bottom edge, kept on screen");
        A.Check(right.Text == null || right.EdgeTabLabel().Right <= right.Rect.Left, "caption on the screen's side");
    }

    /// <summary>A title strip drawn as Steam draws it: text, a maximise box, a minimise bar and the close "X" at the right.</summary>
    public static void TestCloseCrossIsFoundInATitleStrip()
    {
        foreach (float k in new[] { 1f, 1.5f })
        {
            using var bmp = new Bitmap((int)(220 * k), (int)(60 * k));
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.FromArgb(37, 40, 47));
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                using var pen = new Pen(Color.FromArgb(150, 160, 170), 1.6f * k);
                using var font = new Font("Segoe UI", 11 * k, GraphicsUnit.Pixel);
                g.DrawString("Offers x", font, Brushes.Gainsboro, 4 * k, 18 * k);
                g.DrawRectangle(pen, 130 * k, 20 * k, 11 * k, 11 * k);   // maximise
                g.DrawLine(pen, 100 * k, 30 * k, 112 * k, 30 * k);        // minimise
                g.DrawLine(pen, 180 * k, 18 * k, 194 * k, 32 * k);        // close
                g.DrawLine(pen, 194 * k, 18 * k, 180 * k, 32 * k);
            }
            var x = Engine_DialogClose(bmp, k);
            A.Check(x is RectangleF r && Math.Abs(r.X + r.Width / 2 - 187 * k) < 3 * k && Math.Abs(r.Y + r.Height / 2 - 25 * k) < 3 * k,
                $"the close X at {187 * k},{25 * k} (scale {k}): found {x}");
        }
        using var plain = new Bitmap(200, 50);
        using (var g = Graphics.FromImage(plain)) { g.Clear(Color.White); g.FillEllipse(Brushes.Gray, 150, 15, 16, 16); }
        A.Check(Engine_DialogClose(plain, 1) == null, "a dot is no close X");
    }

    private static RectangleF? Engine_DialogClose(Bitmap b, float k) => DialogClose.FindCross(b, k);
}
