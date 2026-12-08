using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

namespace TutorialOverlay.Tests;

// Finding a target in pixels: OCR text matching and ranking, templates, icons, control boxes, scrolling and jitter.

public static class RankTests
{
    private static List<OcrLine> Lines(params (string text, float y)[] rows)
    {
        var res = new List<OcrLine>();
        foreach (var (t, y) in rows)
        {
            var l = new OcrLine();
            float x = 0;
            foreach (var w in t.Split(' ')) { l.Words.Add(new OcrWord(w, new RectangleF(x, y, w.Length * 8, 14))); x += w.Length * 8 + 6; }
            res.Add(l);
        }
        return res;
    }

    /// <summary>The line the mark goes to (by its y), as the search picks: Rank, then find.index.</summary>
    private static float Pick(List<OcrLine> lines, string find)
    {
        var f = FindSpec.Parse(A.Json(find))!;
        var found = Finder.MatchAny(lines, f).OrderBy(m => Math.Round(m.Rect.Y / 8)).ThenBy(m => m.Rect.X).ToList();
        return Finder.Rank(found, lines, f)[f.Nth].Rect.Y;
    }

    public static void TestWholeCaptionBeforePartOfALongerOne()
    {
        var themes = Lines(("Dark orange", 0), ("Dark", 100));
        A.Eq(100f, Pick(themes, "{\"text\":\"Dark\"}"), "the theme Dark, not Dark orange above it");
        A.Eq(0f, Pick(themes, "{\"text\":\"Dark\",\"index\":0}"), "index counts in reading order");
    }

    public static void TestOwnLetterCaseBreaksATie()
    {
        var browser = Lines(("Bassdrum 22", 0), ("W BassDrum", 100));
        A.Eq(100f, Pick(browser, "{\"text\":\"BassDrum\"}"), "the author's case");
        A.Eq(0f, Pick(browser, "{\"text\":\"bassdrum\"}"), "no capitals given: reading order");
    }
}

public static class ControlBoxTests
{
    /// <summary>A grey picture (bg 40) with a text block and full-width border lines at the given rows.</summary>
    private static byte[] Pic(int w, int h, Rectangle text, params int[] borderRows)
    {
        var g = new byte[w * h];
        Array.Fill(g, (byte)40);
        foreach (var y in borderRows) for (int x = 0; x < w; x++) g[y * w + x] = 160;
        for (int y = text.Y; y < text.Bottom; y++) for (int x = text.X; x < text.Right; x += 3) g[y * w + x] = 220;
        return g;
    }

    public static void TestCentredCaptionIsItsButton()
    {
        var t = new Rectangle(100, 50, 80, 20);
        var box = Icons.ControlBox(Pic(300, 120, t, 41, 79), 300, 120, t);
        A.Check(box is Rectangle b && b.Top <= 42 && b.Bottom >= 79, "a box around the caption: " + box);
    }

    public static void TestTwoButtonsOnOneStripAreTwo()
    {
        // one strip (borders above and below), "Reset" and "Save preset" on it with a faint divider: no edge between
        var t = new Rectangle(160, 50, 80, 20);
        var g = Pic(300, 120, t, 41, 79);
        for (int y = 50; y < 70; y++) for (int x = 60; x < 120; x += 3) g[y * 300 + x] = 220;   // the other caption
        var box = Icons.ControlBox(g, 300, 120, t);
        A.Check(box is Rectangle b && b.Left > 120, "the frame stops before the other caption: " + box);
    }

    public static void TestDropDownKeepsItsArrow()
    {
        var t = new Rectangle(100, 50, 80, 20);
        var g = Pic(300, 120, t, 41, 79);
        for (int y = 56; y < 64; y++) for (int x = 200; x < 208; x++) g[y * 300 + x] = 220;   // a small arrow
        for (int y = 41; y < 80; y++) g[y * 300 + 230] = 160;                                  // the box's right edge
        var box = Icons.ControlBox(g, 300, 120, t);
        A.Check(box is Rectangle b && b.Right >= 208, "the arrow is part of the drop-down: " + box);
    }

    public static void TestCaptionPressedToOneEdgeIsNotABox()
    {
        // a tile caption: its picture 6 px above, the next tile 30 px below
        var t = new Rectangle(100, 50, 80, 20);
        var box = Icons.ControlBox(Pic(300, 140, t, 43, 100), 300, 140, t);
        A.Check(box is not Rectangle b || b.Bottom < 90, "the frame must not reach the next tile: " + box);
    }
}

public static class ContentShiftTests
{
    /// <summary>A picture: a still sidebar on the left quarter, a striped page on the rest, the page moved by dy.</summary>
    private static byte[] Pic(int w, int h, int dy)
    {
        var g = new byte[w * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                g[y * w + x] = x < w / 4 ? (byte)((y / 7) % 2 == 0 ? 60 : 120)          // the sidebar's own rows, still
                                         : (byte)(((y + dy) / 5 * 37 + x / 9 * 11) % 200 + 20);   // the page, moving
        return g;
    }

    public static void TestPageScrollingBesideAStillSidebar()
    {
        int w = 200, h = 160;
        int shift = Engine.ContentShift(Pic(w, h, 0), Pic(w, h, 20), w, h, true, out _, out _);
        A.Check(shift != 0, "the page moved while the list of sections stayed: " + shift);
        A.Check(shift < 0, "content moved up = scrolled down: " + shift);
    }

    public static void TestNothingMoved()
    {
        int w = 200, h = 160;
        A.Eq(0, Engine.ContentShift(Pic(w, h, 0), Pic(w, h, 0), w, h, true, out _, out _), "still");
    }
}

public static class JitterTests
{
    public static void TestAFarFindAmongLookAlikeRowsIsLeftToOcr()
    {
        A.Check(!Finder.FarAmbiguous(0.02f, 0.20f), "the text, and nothing like it on other lines: followed");
        A.Check(!Finder.FarAmbiguous(0.02f, float.MaxValue), "no other line in view: followed");
        A.Check(Finder.FarAmbiguous(0.05f, 0.06f), "\"Item 28\" fits about as well as \"Item 25\": the pixels cannot tell");
        A.Check(Finder.FarAmbiguous(0.03f, 0.04f), "even when both fit well");
    }

    public static void TestHoverShakeIsNotAMove()
    {
        A.Check(Finder.Jitter(5, 0, 16), "a hovered item sliding sideways");
        A.Check(Finder.Jitter(8, 0, 16), "up to half a line sideways");
        A.Check(Finder.Jitter(2, 1, 16), "the highlight shifting the fit a pixel");
    }

    public static void TestScrollIsStillFollowed()
    {
        A.Check(!Finder.Jitter(0, 3, 16), "a slow scroll step");
        A.Check(!Finder.Jitter(0, -24, 16), "a line up");
        A.Check(!Finder.Jitter(30, 0, 16), "a sideways scroll");
    }
}

public static class FindInTests
{
    private static FindSpec F(string json) => FindSpec.Parse(A.Json(json))!;

    public static void TestWindowByTitleStartAndClass()
    {
        var f = F("{\"text\":\"Theme\",\"in\":{\"title\":\"Settings\",\"class\":\"TMIDIForm\"}}");
        A.Check(f.InMatches("Settings - Look and feel", "TMIDIForm"), "another tab of the same window");
        A.Check(f.InMatches("Settings - Audio devices / mixer", "TMIDIForm"), "and another");
        A.Check(!f.InMatches("", "TQuickPopupMenuWindow"), "not a menu");
        A.Check(!f.InMatches("Settings - x", "TOther"), "class differs");
    }

    public static void TestMenuByClassAndMain()
    {
        var menu = F("{\"text\":\"Audio settings\",\"in\":{\"class\":\"TQuickPopupMenuWindow\"}}");
        A.Check(menu.InMatches("", "TQuickPopupMenuWindow"), "a menu without a title");
        A.Check(!menu.InMatches("Settings - Look and feel", "TMIDIForm"), "not the dialog");
        var main = F("{\"text\":\"OPTIONS\",\"in\":\"main\"}");
        A.Check(main.InMain && !main.InMatches("", "TQuickPopupMenuWindow"), "main: only the main window");
        A.Eq("main", main.InJson()!.ToString(), "written back as main");
        A.Check(F("{\"text\":\"OPTIONS\"}").Key != main.Key, "in is part of the key");
    }

    public static void TestLintKnowsIn()
    {
        var w = SpecLint.CheckSteps(A.Json("[{\"title\":\"t\",\"targets\":[{\"anchor\":{\"process\":\"FL64\",\"find\":{\"text\":\"OPTIONS\",\"in\":\"main\"}}}]}]"), 0);
        A.Eq(0, w.Count, "find.in is a known field: " + string.Join("; ", w));
    }
}

public static class RepeatTests
{
    private static FindSpec F(string json) => FindSpec.Parse(A.Json(json))!;
    private static readonly List<PointF> Two = new() { new PointF(10, 20), new PointF(300, 400) };

    public static void TestRepeatedTextIsFlagged()
    {
        var note = Engine.RepeatNote(F("{\"text\":\"Save\"}"), Two);
        A.Check(note != null && note.Contains("2 times") && note.Contains("(300,400)"), "two places, both listed: " + note);
    }

    public static void TestPinnedOrSingleTextIsNot()
    {
        A.Eq(null, Engine.RepeatNote(F("{\"text\":\"Save\",\"index\":1}"), Two), "index chosen by the author");
        A.Eq(null, Engine.RepeatNote(F("{\"text\":\"Save\",\"index\":0}"), Two), "index 0 given explicitly");
        A.Eq(null, Engine.RepeatNote(F("{\"text\":\"Save\"}"), new List<PointF> { new(1, 1) }), "only once");
        A.Eq(null, Engine.RepeatNote(F("{\"text\":\"Save\"}"), null), "followed / not counted");
        A.Eq(null, Engine.RepeatNote(F("{\"template\":\"play\"}"), Two), "templates have their own tie check");
    }
}

public static class PerfPathTests
{
    /// <summary>The PSADBW template comparison gives exactly the byte-by-byte sum, for every length and tail.</summary>
    public static void TestSadMatchesScalar()
    {
        var rnd = new Random(7);
        for (int n = 0; n <= 70; n++)
        {
            var a = new byte[n];
            var b = new byte[n];
            rnd.NextBytes(a);
            rnd.NextBytes(b);
            long expected = 0;
            for (int i = 0; i < n; i++) expected += Math.Abs(a[i] - b[i]);
            A.Eq(expected, Finder.Sad(a, b), $"SAD of {n} bytes");
        }
        var hi = Enumerable.Repeat((byte)255, 64).ToArray();
        A.Eq(64L * 255, Finder.Sad(hi, new byte[64]), "SAD at the extremes");
    }

}

public static class ScrollHintTests
{
    public static void TestNoScrollHintForTextInAWholeApp()
    {
        var loose = AnchorSpec.Parse(A.Json("{\"process\":\"FL64\",\"find\":{\"text\":\"General settings\"}}"), null);
        var inList = AnchorSpec.Parse(A.Json("{\"process\":\"FL64\",\"element\":{\"name\":\"Browser\"},\"find\":{\"text\":\"808 Kick\"}}"), null);
        var inPart = AnchorSpec.Parse(A.Json("{\"process\":\"FL64\",\"find\":{\"text\":\"Track 5\",\"within\":[0,100,300,800]}}"), null);
        A.Check(!Engine.ScrollsToFind(loose), "menu item looked for in the whole app: no wheel");
        A.Check(Engine.ScrollsToFind(inList) && Engine.ScrollsToFind(inPart), "inside a list or part: scroll hint as before");
        var strip = AnchorSpec.Parse(A.Json("{\"process\":\"steamwebhelper\",\"find\":{\"text\":\"Steam\",\"within\":[0,0,300,60]}}"), null);
        A.Check(!Engine.ScrollsToFind(strip), "a menu-bar strip does not scroll");
    }

    public static void TestAThinStripNeverThrowsWhereTheHintPoints()
    {
        // FL's playlist ruler, 36 px: a bar on a track counted from its number once put the hint 40 px inside a strip
        // too thin for it, and every frame threw
        A.Check(Engine.ClampIn(500, 232, 196) == 214, "narrower than its margins: the middle");
        A.Check(Engine.ClampIn(500, 0, 300) == 300 && Engine.ClampIn(-5, 0, 300) == 0, "a wide area clamps as before");
    }
}

public static class IconTests
{
    // a picture: background 30, a box of 70 (a drop-down) with "text" ink 220 and an arrow
    private static byte[] Pic(int w, int h, byte bg) { var g = new byte[w * h]; Array.Fill(g, bg); return g; }
    private static void Fill(byte[] g, int w, Rectangle r, byte v) { for (int y = r.Y; y < r.Bottom; y++) for (int x = r.X; x < r.Right; x++) g[y * w + x] = v; }

    public static void TestControlBoxTakesTheDropDownWithItsArrow()
    {
        int w = 400, h = 120;
        var g = Pic(w, h, 30);
        Fill(g, w, new Rectangle(200, 40, 110, 44), 70);              // the drop-down box
        var text = new Rectangle(230, 53, 32, 18);
        for (int x = text.X; x < text.Right; x += 3) Fill(g, w, new Rectangle(x, text.Y, 1, text.Height), 220);   // letters
        Fill(g, w, new Rectangle(285, 58, 8, 6), 220);                 // the arrow
        var box = Icons.ControlBox(g, w, h, text);
        A.Check(box is Rectangle b && b.X <= 202 && b.Right >= 300 && b.Y <= 42 && b.Bottom >= 82, $"the whole box, arrow included: {box}");
    }

    public static void TestControlBoxOnAFlatBarStopsAtTheNextCaption()
    {
        int w = 400, h = 60;
        var g = Pic(w, h, 30);
        var steam = new Rectangle(40, 20, 50, 14);
        var view = new Rectangle(110, 20, 40, 14);
        foreach (var t in new[] { steam, view }) for (int x = t.X; x < t.Right; x += 3) Fill(g, w, new Rectangle(x, t.Y, 1, t.Height), 220);
        Fill(g, w, new Rectangle(10, 18, 18, 18), 220);                // the app icon left of "Steam"
        var box = Icons.ControlBox(g, w, h, steam);
        A.Check(box is Rectangle b && b.X > 28 && b.X < 40 && b.Right > 90 && b.Right < 110, $"from the icon's gap to the next caption's gap: {box}");
    }

    public static void TestControlBoxNotForTextInAPage()
    {
        int w = 900, h = 300;
        var g = Pic(w, h, 30);
        var text = new Rectangle(400, 140, 60, 16);
        for (int x = text.X; x < text.Right; x += 3) Fill(g, w, new Rectangle(x, text.Y, 1, text.Height), 220);
        A.Check(Icons.ControlBox(g, w, h, text) == null, "nothing around it: the words are the target");
    }

    // a dark picture with marks drawn on it: gray and rgb buffers like inspect's
    private static (byte[] gray, byte[] rgb, int w, int h) Canvas(int w, int h, Action<Action<int, int, byte, byte, byte>> draw)
    {
        var gray = new byte[w * h]; var rgb = new byte[w * h * 3];
        for (int i = 0; i < w * h; i++) { gray[i] = 30; rgb[i * 3] = rgb[i * 3 + 1] = rgb[i * 3 + 2] = 30; }
        draw((x, y, r, g, b) => { int i = y * w + x; gray[i] = (byte)((r * 77 + g * 150 + b * 29) >> 8); rgb[i * 3] = r; rgb[i * 3 + 1] = g; rgb[i * 3 + 2] = b; });
        return (gray, rgb, w, h);
    }

    private static void Square(Action<int, int, byte, byte, byte> px, int x0, int y0, int s, byte r, byte g, byte b)
    {
        for (int y = y0; y < y0 + s; y++) for (int x = x0; x < x0 + s; x++) px(x, y, r, g, b);
    }

    public static void TestRepeatedMarksAreDroppedTheOneOffKept()
    {
        var (gray, rgb, w, h) = Canvas(600, 200, px =>
        {
            for (int k = 0; k < 10; k++) Square(px, 20 + k * 40, 120, 16, 200, 200, 200);         // ten step buttons
            for (int y = 0; y < 20; y++) for (int x = 0; x <= y; x++) px(30 + x, 20 + y, 220, 220, 220);   // a play triangle
        });
        var blobs = Icons.FindBlobs(gray, w, h);
        A.Check(blobs.Count >= 11, $"triangle and squares found ({blobs.Count})");
        var sigs = blobs.Select(b => Icons.Signature(gray, w, h, b, rgb)).ToList();
        var unique = Icons.Unique(blobs, sigs);
        A.Eq(1, unique.Count, "only the one-off mark");
        A.Check(blobs[unique[0]].Y < 60, "it is the triangle");
    }

    public static void TestSameShapeOtherColourOrSizeIsAnotherIcon()
    {
        var (gray, rgb, w, h) = Canvas(400, 120, px =>
        {
            Square(px, 20, 20, 20, 210, 40, 40);     // a red record circle's stand-in
            Square(px, 100, 20, 20, 120, 120, 120);  // a grey one of the same shape
            Square(px, 180, 20, 14, 120, 120, 120);  // a grey smaller one
        });
        var blobs = Icons.FindBlobs(gray, w, h);
        var sigs = blobs.Select(b => Icons.Signature(gray, w, h, b, rgb)).ToList();
        A.Eq(blobs.Count, Icons.Unique(blobs, sigs).Count, "colour and size tell them apart");
    }

    public static void TestFramesLinesAndSpecksAreNotIcons()
    {
        var (gray, _, w, h) = Canvas(500, 300, px =>
        {
            for (int x = 10; x < 300; x++) { px(x, 10, 200, 200, 200); px(x, 200, 200, 200, 200); }   // a panel frame
            for (int y = 10; y <= 200; y++) { px(10, y, 200, 200, 200); px(299, y, 200, 200, 200); }
            for (int x = 350; x < 480; x++) px(x, 50, 200, 200, 200);                                 // a long line
            px(400, 250, 200, 200, 200);                                                                // a speck
        });
        A.Eq(0, Icons.FindBlobs(gray, w, h).Count, "no icons");
    }
}

public static class TemplateRankTests
{
    private static Bitmap Picture()
    {
        var b = new Bitmap(400, 120);
        using var g = Graphics.FromImage(b);
        g.Clear(Color.FromArgb(30, 30, 30));
        using var light = new SolidBrush(Color.FromArgb(220, 220, 220));
        for (int k = 0; k < 3; k++) g.FillRectangle(light, 40 + k * 100, 40, 20, 20);   // three identical strips
        g.FillEllipse(light, 350, 40, 24, 24);                                          // something else
        return b;
    }

    public static void TestRankedMatchesListLookAlikesBestFirst()
    {
        using var pic = Picture();
        using var piece = pic.Clone(new Rectangle(140 - 6, 40 - 6, 32, 32), pic.PixelFormat);   // the middle strip
        var ranked = Finder.MatchRanked(pic, Template.From(piece), 12);
        var same = ranked.Where(c => c.score <= 0.02f).OrderBy(c => c.x).ToList();
        A.Eq(3, same.Count, "all three strips are perfect matches");
        A.Check(Math.Abs(same[1].x - 134) <= 2, "the middle one is among them, in reading order second");
        A.Check(ranked.First(c => c.score > 0.02f).score > 0.05f, "anything else is clearly worse");
    }
}

public static class ScrollBoxTests
{
    public static void TestTheBoxRoundAListIsFoundFromAWordInIt()
    {
        using var bmp = new Bitmap(600, 400);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.FromArgb(240, 240, 240));
            g.FillRectangle(Brushes.White, 100, 100, 200, 150);
            g.DrawRectangle(Pens.Gray, 100, 100, 200, 150);
            for (int i = 0; i < 5; i++) g.FillRectangle(Brushes.Black, 108, 106 + i * 28, 60, 14);   // the rows' words
        }
        var box = TutorialOverlay.Engine.PanelAround(bmp, new Point(138, 113 + 2 * 28), 1);
        A.Check(box is Rectangle b && b.X >= 100 && b.X <= 103 && b.Right >= 297 && b.Right <= 301 && b.Y >= 100 && b.Y <= 103 && b.Bottom >= 247 && b.Bottom <= 251,
            $"the list's box, not the window: {box}");
        A.Check(TutorialOverlay.Engine.PanelAround(bmp, new Point(450, 300), 1) == null, "on the window's own background: no box");
    }

    public static void TestANoticeOverAButtonNearItsTopEdgeIsTheBox()
    {
        using var bmp = new Bitmap(600, 400);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.FromArgb(240, 240, 240));
            g.FillRectangle(Brushes.LightGray, 20, 20, 100, 36);            // a button left of it
            using var cream = new SolidBrush(Color.FromArgb(250, 246, 225));
            g.FillRectangle(cream, 200, 30, 300, 180);
            g.DrawRectangle(Pens.Gray, 200, 30, 300, 180);
            g.FillRectangle(Brushes.Black, 215, 42, 70, 16);                 // "Notice"
            g.FillRectangle(Brushes.Black, 215, 80, 140, 12);                // "Something happened"
        }
        // where Apply was: just inside the notice's top edge, above its middle of nothing
        var box = TutorialOverlay.Engine.PanelAround(bmp, new Point(260, 38), 1);
        A.Check(box is Rectangle b && b.X >= 200 && b.X <= 203 && b.Right >= 497 && b.Right <= 501 && b.Y >= 30 && b.Y <= 33 && b.Bottom >= 207 && b.Bottom <= 211,
            $"the notice, not the window above it: {box}");
    }

    public static void TestAMenuOpenedAgainInWpfIsTheSameWindowClass()
    {
        var f = new FindSpec { Text = "Show panel", InClass = "HwndWrapper[ZooWpf;;1fe758ec-4ad0-4343-a351-9cb07d0466df]" };
        f.Texts.Add("Show panel");
        A.Check(f.InMatches("", "HwndWrapper[ZooWpf;;027a7273-e5dc-4492-8321-d333583b6f58]"), "the same popup with a new GUID is the same window class");
        A.Check(!f.InMatches("", "HwndWrapper[OtherApp;;027a7273-e5dc-4492-8321-d333583b6f58]"), "another app's popup is not");
        A.Check(!f.InMatches("", "#32768"), "a Win32 menu is not");
    }

    public static void TestAControlNamedOtherThanItsWordsIsANeighbour()
    {
        var t = new[] { "Settings" };
        A.Check(Finder.Mismatch("Restore Game Backup...", t), "Steam's row above, hit at the words of Settings: a neighbour");
        A.Check(!Finder.Mismatch("Settings", t), "the item itself");
        A.Check(!Finder.Mismatch("Settings  Ctrl+,", t), "its name with a shortcut still holds the words");
        A.Check(!Finder.Mismatch("", t), "no name: no verdict");
    }

    /// <summary>A menu of 7 rows 55 px high, 200 px wide: dark rows, light letters, row <paramref name="lit"/> lit up.</summary>
    private static byte[] Menu(int w, int h, int scroll, int lit)
    {
        var px = new byte[w * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int cy = y + scroll, row = cy / 55, inRow = cy % 55;
                byte bg = (byte)(row == lit ? 90 : 40);
                // each row's own "word": letters of a different length and stroke spacing
                bool ink = inRow >= 18 && inRow < 36 && x >= 20 && x < 60 + row * 17 && (x + row * 3) % (4 + row % 3) == 0;
                px[y * w + x] = ink ? (byte)220 : bg;
            }
        return px;
    }

    private static OcrLine Line(params (string text, float x)[] words)
    {
        var l = new OcrLine();
        foreach (var (t, x) in words) l.Words.Add(new OcrWord(t, new RectangleF(x, 100, t.Length * 9, 17)));
        return l;
    }

    public static void TestAnotherNumberWhereTheItemStoodIsAnotherItem()
    {
        var spot = new RectangleF(0, 100, 72, 17);
        var t = new[] { "Item 25" };
        A.Check(Ocr.OtherNumberAt(new() { Line(("Item", 0), ("22", 45)) }, spot, t) == "Item 22", "the list scrolled: Item 22 stands there");
        A.Check(Ocr.OtherNumberAt(new() { Line(("Item", 0), ("25", 45)) }, spot, t) == null, "the item itself");
        A.Check(Ocr.OtherNumberAt(new() { Line(("In", 0), ("бате", 30)) }, spot, new[] { "In Game" }) == null,
            "a highlighted caption misread, no digits: no verdict, the mark may wait");
        A.Check(Ocr.OtherNumberAt(new() { Line(("Item", 300), ("22", 345)) }, spot, t) == null, "words elsewhere do not count");
    }

    public static void TestAnItemIsACaptionTheStatusLineIsNot()
    {
        var f = new FindSpec { Text = "Item 25", Texts = new() { "Item 25" } };
        var row = Line(("Item", 0), ("25", 45));
        var status = Line(("Status:", 0), ("Item", 70), ("25", 115));
        A.Check(Finder.Caption(new TextMatch("Item 25", new RectangleF(0, 100, 63, 17), 0), new() { row }, f), "the list row is a caption of its own");
        A.Check(!Finder.Caption(new TextMatch("Item 25", new RectangleF(70, 100, 63, 17), 0), new() { status }, f),
            "inside 'Status: Item 25' it is words in a longer line");
    }

    /// <summary>A 400x300 picture, background 50; a list box from x 100 to 300 (border 120) with rows every 36 px.</summary>
    private static (byte[] g, List<OcrLine> lines) ListPicture(bool border, int selected = -1, byte borderShade = 120, bool darkBeyond = false)
    {
        int w = 400, h = 300;
        var g = Enumerable.Repeat((byte)50, w * h).ToArray();
        var lines = new List<OcrLine>();
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                if (darkBeyond && x >= 340) g[y * w + x] = 5;
                if (border && (x == 100 || x == 300) && y >= 20 && y < 280) g[y * w + x] = borderShade;
                int row = (y - 20) / 36;
                if (row == selected && y >= 20 && x > 100 && x < 300) g[y * w + x] = 110;
            }
        for (int i = 0; i < 7; i++)
        {
            float top = 20 + i * 36 + 9;
            lines.Add(Line2(("Item", 110, top), ($"{20 + i}", 150, top)));
            for (int y = (int)top + 3; y < top + 15; y++) for (int x = 112; x < 170; x += 3) g[y * w + x] = 220;
        }
        return (g, lines);
    }

    private static OcrLine Line2(params (string text, float x, float y)[] words)
    {
        var l = new OcrLine();
        foreach (var (t, x, y) in words) l.Words.Add(new OcrWord(t, new RectangleF(x, y, t.Length * 9, 18)));
        return l;
    }

    public static void TestAListRowIsFramedAsTheRowWhateverDrewIt()
    {
        var (g, lines) = ListPicture(border: true);
        var words = lines[3].Bounds;
        var row = Finder.ListRow(g, 400, 300, words, lines);
        A.Check(row is { } r && r.Left >= 100 && r.Left <= 102 && r.Right >= 298 && r.Right <= 300 && r.Height == 36,
            $"a flat row in a bordered list: the row from edge to edge ({row})");
        var (gs, ls) = ListPicture(border: true, selected: 3);
        var sel = Finder.ListRow(gs, 400, 300, ls[3].Bounds, ls);
        A.Check(sel is { } s && row is { } r0 && Math.Abs(s.Left - r0.Left) <= 2 && Math.Abs(s.Right - r0.Right) <= 2 && s.Height == r0.Height,
            $"selected, the same row frame ({sel} vs {row})");
        var (gn, ln) = ListPicture(border: false);
        var bare = Finder.ListRow(gn, 400, 300, ln[3].Bounds, ln);
        A.Check(bare is { } b && b.Height == 36 && b.Width >= ln[3].Bounds.Width, $"no border: a row as wide as the column ({bare})");
        // Tk: a light grey border on white, a dark app behind the window — the row ends at the faint border
        var (gf, lf) = ListPicture(border: true, borderShade: 65, darkBeyond: true);
        var faint = Finder.ListRow(gf, 400, 300, lf[3].Bounds, lf);
        A.Check(faint is { } fr && fr.Right >= 298 && fr.Right <= 300, $"a faint border is the list's edge, not the dark app past the window ({faint})");
        var lone = new List<OcrLine> { Line2(("Name", 20, 50)), Line2(("Quality", 20, 215)), Line2(("Volume", 20, 275)), Line2(("Apply", 200, 50)) };
        A.Check(Finder.ListRow(gn, 400, 300, lone[1].Bounds, lone) == null, "labels at uneven spacing are no list");
    }

    public static void TestAMenuRowLightingUpIsNoMoveAScrollIs()
    {
        var r = new Rectangle(0, 0, 200, 385);
        // the hand goes from row 3 to row 1: row 1 lights up, the text did not move — the follower's "fit 2 rows up"
        A.Check(Finder.ContentMoved(Menu(200, 385, 0, 3), r, Menu(200, 385, 0, 1), r, 0, -110) == false,
            "a row lighting up under the hand is no move");
        // the list scrolls 55 px up: everything round the text went with it
        var r2 = new Rectangle(0, -55, 200, 385);
        A.Check(Finder.ContentMoved(Menu(200, 385, 0, -1), r, Menu(200, 385, 55, -1), r, 0, -55) == true,
            "a scroll moves the rows round the text by as much");
        // the search area went up with the text: the new look over it is the old picture again
        A.Check(Finder.ContentMoved(Menu(200, 385, 0, -1), r, Menu(200, 385, 0, -1), r2, 0, -55) == true,
            "a scroll is seen with the search area following the text");
        A.Check(Finder.ContentMoved(null, r, Menu(200, 385, 0, 1), r, 0, -55) == null, "no earlier look: no verdict");
    }
}
