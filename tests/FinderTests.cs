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

public static class OcrTests
{
    private static List<OcrLine> Lines(params string[] texts)
    {
        var res = new List<OcrLine>();
        int y = 0;
        foreach (var t in texts)
        {
            var l = new OcrLine();
            int x = 0;
            foreach (var w in t.Split(' ')) { l.Words.Add(new OcrWord(w, new RectangleF(x, y, w.Length * 8, 14))); x += w.Length * 8 + 6; }
            res.Add(l);
            y += 20;
        }
        return res;
    }

    /// <summary>WPF's selected row: light blue, a dotted focus frame a pixel from the words.</summary>
    private static Bitmap FocusedRow(bool dots, bool scaled = false)
    {
        var bmp = new Bitmap(320, 60, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.Clear(Color.White);
        g.FillRectangle(new SolidBrush(Color.FromArgb(0xCC, 0xE8, 0xFF)), 10, 12, 290, 34);
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
        using var font = new Font("Segoe UI", 15f, GraphicsUnit.Pixel);
        g.DrawString("Item 25", font, Brushes.Black, 13, 18);
        if (dots && scaled)
        {
            // at 150%: dots 1.5 px at a 4.5 px pitch, smoothed over two rows
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using var pen = new Pen(Color.Black, 1.5f) { DashPattern = new[] { 1f, 2f } };
            g.DrawRectangle(pen, 11.6f, 13.6f, 287f, 31f);
        }
        else if (dots)
        {
            for (int x = 11; x < 299; x += 2) { bmp.SetPixel(x, 13, Color.Black); bmp.SetPixel(x, 44, Color.Black); }
            for (int y = 13; y < 45; y += 2) { bmp.SetPixel(11, y, Color.Black); bmp.SetPixel(298, y, Color.Black); }
        }
        return bmp;
    }

    public static void TestADottedFocusFrameIsWipedBeforeReading()
    {
        int w = 60, h = 30;
        var px = new byte[w * h * 4];
        for (int i = 0; i < w * h; i++) { px[i * 4] = 255; px[i * 4 + 1] = 232; px[i * 4 + 2] = 204; px[i * 4 + 3] = 255; }
        for (int x = 2; x < 58; x += 2) { int i = (5 * w + x) * 4; px[i] = px[i + 1] = px[i + 2] = 0; }
        for (int y = 5; y < 26; y += 2) { int i = (y * w + 2) * 4; px[i] = px[i + 1] = px[i + 2] = 0; }
        // a letter's stem: solid, not dotted — it stays
        for (int y = 10; y < 22; y++) { int i = (y * w + 20) * 4; px[i] = px[i + 1] = px[i + 2] = 0; }
        A.Eq(2, Ocr.EraseFocusDots(px, w, h), "the frame's top and left lines");
        bool dark(int x, int y) => px[(y * w + x) * 4] < 100;
        A.Check(!Enumerable.Range(2, 56).Any(x => dark(x, 5)) && !Enumerable.Range(5, 21).Any(y => dark(2, y)), "no dot is left");
        A.Check(Enumerable.Range(10, 12).All(y => dark(20, y)), "the letter's stem is untouched");
        A.Eq(0, Ocr.EraseFocusDots(new byte[w * h * 4], w, h), "a plain picture: nothing wiped");
        // text whose letters stand in a row ("mm" in Steam's "Recommended" lost its tops): left alone
        foreach (var (size, light) in new[] { (12f, false), (15f, false), (18f, true), (22f, false) })
        {
            using var txt = new Bitmap(620, 50, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(txt))
            {
                g.Clear(light ? Color.FromArgb(0x1B, 0x28, 0x38) : Color.White);
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
                using var font = new Font("Segoe UI", size, GraphicsUnit.Pixel);
                g.DrawString("Recommended mmmm uuuu nnnn Visibility Initialization перезапускать", font, light ? Brushes.White : Brushes.Black, 2, 8);
            }
            var tp = new byte[620 * 50 * 4];
            var td = txt.LockBits(new Rectangle(0, 0, 620, 50), System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            System.Runtime.InteropServices.Marshal.Copy(td.Scan0, tp, 0, tp.Length);
            txt.UnlockBits(td);
            var spots = new List<Rectangle>();
            A.Eq(0, Ocr.EraseFocusDots(tp, 620, 50, spots), $"text at {size}px is no dotted line ({string.Join(" ", spots)})");
        }
        // the real reader: the row is found while selected, as it is when not
        // the real thing: Zoo WPF's list at 150%, "Item 25" selected with its focus frame (OCR read "Eltem 25")
        using (var shot = new Bitmap(typeof(OcrTests).Assembly.GetManifestResourceStream("wpf-focused-row.png")!))
        {
            var lines = Ocr.Read(shot, "en-US");
            A.Eq(1, Ocr.Find(lines, "Item 25", "exact").Count, $"WPF's focused row read: {string.Join(" | ", lines.Select(l => l.Text))}");
            A.Eq(1, Ocr.Find(lines, "Item 24", "exact").Count, "the row above it is still read");
        }
        foreach (var (dots, scaled) in new[] { (false, false), (true, false), (true, true) })
        {
            using var bmp = FocusedRow(dots, scaled);
            var lines = Ocr.Read(bmp, "en-US");
            A.Eq(1, Ocr.Find(lines, "Item 25", "exact").Count,
                $"\"Item 25\" read {(dots ? scaled ? "in a smoothed dotted frame (150%)" : "in a dotted focus frame" : "plain")}: {string.Join(" | ", lines.Select(l => l.Text))}");
        }
    }

    public static void TestContainsAndExact()
    {
        var lines = Lines("808 Kick", "808 Snare", "Kicks");
        A.Eq(2, Ocr.Find(lines, "kick").Count, "contains: 'Kick' and the 'Kick' inside 'Kicks'");
        A.Eq("808 Kick", Ocr.Find(lines, "808 kick", "exact").Single().Text, "exact line");
    }

    public static void TestLookAlikeLettersForgivenInWholeWords()
    {
        var lines = Lines("Channel rack", "Resample");
        A.Eq(1, Ocr.Find(lines, "Channe1 rack").Count, "1 read for l");
        A.Eq(0, Ocr.Find(lines, "Sample").Count(m => m.Score > 0), "no fuzzy match inside a longer word");
    }

    public static void TestOtherCharactersAreNotForgiven()
    {
        // FL's channel menu: while "Fill each 2 steps" is hovered OCR may not read it, and the mark must not jump to 8.
        var menu = Lines("Fill each 4 steps", "Fill each 8 steps");
        A.Eq(0, Ocr.Find(menu, "Fill each 2 steps").Count, "8 is not a look-alike of 2");
        A.Eq(0, Ocr.Find(menu, "Fill each 2 steps", "exact").Count, "exact: 8 is not a look-alike of 2");
        A.Eq(1, Ocr.Find(Lines("Fill each Z steps"), "Fill each 2 steps").Count, "Z read for 2 is forgiven");
        A.Eq(0, Ocr.Find(Lines("Pattern 12"), "Pattern 1", "exact").Count, "an extra digit is a different line");
        A.Eq(1, Ocr.Find(Lines("Pattern 1"), "Pattern l", "exact").Count, "l read for 1");
        // a menu bar read as one line: items 10 px apart (a word space here is 6 px)
        var bar = new OcrLine();
        int bx = 0;
        foreach (var w in new[] { "Steam", "View", "Friends", "Games", "Help" }) { bar.Words.Add(new OcrWord(w, new RectangleF(bx, 0, w.Length * 8, 14))); bx += w.Length * 8 + 10; }
        var hit = Ocr.Find(new List<OcrLine> { bar }, "Steam", "exact");
        A.Eq(1, hit.Count, "an item of a menu bar matches exactly");
        A.Check(hit[0].Rect.Width == 40, "framed on the item alone");
        A.Eq(0, Ocr.Find(Lines("Audio settings"), "Audio", "exact").Count, "a word of a phrase is still not the whole line");
        A.Eq(1, Ocr.Find(Lines("Мaстер"), "Мастер").Count, "Latin a read for Cyrillic а");
        A.Eq(1, Ocr.Find(Lines("Presets", "Save preset...", "Reset"), "Reset").Count, "not inside another word: only the button");
        A.Eq(1, Ocr.Find(Lines("Bender Image"), "Render Image").Count, "an underlined shortcut letter read as another");
        A.Eq(1, Ocr.Find(Lines("Bender Image"), "Render Image", "exact").Count, "exact too");
        A.Eq(0, Ocr.Find(Lines("Bender"), "Render").Count, "a short word: no");
        A.Eq(0, Ocr.Find(Lines("Render Imade"), "Render Image").Count, "only a word's first letter");
        A.Eq(2, Ocr.Find(Lines("Kicks", "808 Kick"), "Kick").Count, "from a word's start on it still counts");
        A.Eq(1, Ocr.Find(Lines("(none)"), "none").Count, "after punctuation is a word's start");
        var title = new OcrLine();
        float tx = 0;
        foreach (var w in new[] { "Mixer", "-", "Master" }) { title.Words.Add(new OcrWord(w, new RectangleF(tx, 0, w.Length * 8, 14))); tx += w.Length * 8 + 12; }
        A.Eq(0, Ocr.Find(new List<OcrLine> { title }, "Master", "exact").Count, "a dashed title is one line, not menu items");
        A.Eq(1, Ocr.Find(new List<OcrLine> { title }, "Mixer - Master", "exact").Count, "the whole title still matches");
    }

    public static void TestCaptionStandsInOnlyForCaptionedElements()
    {
        AnchorSpec Anc(string json) => AnchorSpec.Parse(JsonNode.Parse(json), null);
        var tab = Engine.TextStandIn(Anc("""{"process":"steamwebhelper","window":"Steam Settings","element":{"name":"Interface","role":"TabItem","match":"exact"}}"""));
        A.Check(tab?.Find is { Text: "Interface", TextMatch: "exact", Lang: "en-US" }, "an exactly named tab: its caption, read in English");
        A.Check(tab!.Path.Count == 0 && tab.Window == "Steam Settings" && tab.Process == "steamwebhelper", "same window, no UIA path");
        A.Check(Engine.TextStandIn(Anc("""{"process":"x","element":{"name":"Настройки","role":"MenuItem","match":"exact"}}"""))?.Find?.Lang == null, "a Cyrillic caption: the user's languages");
        A.Check(Engine.TextStandIn(Anc("""{"process":"x","element":{"name":"Interface","role":"TabItem"}}""")) == null, "a name that only contains: no");
        A.Check(Engine.TextStandIn(Anc("""{"process":"x","element":{"name":"24-hour clock","role":"CheckBox","match":"exact"}}""")) == null, "a check box: its name is a label beside it");
        A.Check(Engine.TextStandIn(Anc("""{"process":"x","element":{"name":"PLAY","role":"Button","match":"exact","index":1}}""")) == null, "the second of several: no");
        A.Check(Engine.TextStandIn(Anc("""{"process":"x","element":{"name":"Seven","role":"Button","match":"exact"},"offset":[10,0]}""")) == null, "a point beside it: no");
        A.Check(Engine.TextStandIn(Anc("""{"process":"x","element":{"name":"OK","role":"Button","match":"exact"}}""")) != null, "a short caption still counts");
        A.Check(Engine.TextStandIn(Anc("""{"process":"x","element":{"name":"7","role":"Button","match":"exact"}}""")) == null, "no letters: no");
    }

    public static void TestCardSpeaksTheStepsLanguage()
    {
        JsonNode Spec(params string[] says) => new JsonObject
        {
            ["steps"] = new JsonArray(says.Select(s => (JsonNode)new JsonObject { ["title"] = s }).ToArray()),
        };
        A.Eq("en", Loc.LangOf(Spec("Click Torus", "Point at the 3D view and press Delete")), "English steps");
        A.Eq("ru", Loc.LangOf(Spec("Наведите на Mesh", "Нажмите Torus — это наш бублик")), "Russian steps naming Latin items");
        A.Eq("en", Loc.LangOf(Spec("Click «Файл», then choose Save as and pick a folder")), "an English step quoting a Russian button");
        A.Eq(null, Loc.LangOf(Spec("OK", "7")), "too few letters to tell");
    }

    public static void TestMisreadTextIsNotSentScrolling()
    {
        // words that nearly spell the text are read in the area: it is there, misread — no wheel says to scroll
        List<OcrLine> Read(params string[] words)
        {
            var l = new OcrLine();
            float x = 0;
            foreach (var w in words) { l.Words.Add(new OcrWord(w, new RectangleF(x, 0, w.Length * 8, 14))); x += w.Length * 8 + 6; }
            return new List<OcrLine> { l };
        }
        A.Check(Ocr.Find(Read("Audio", "settinqs.."), "Audio settings", "exact").Count == 0, "the misread line is not a match");
        A.Check(Ocr.Resembles(Read("Audio", "settinqs.."), "Audio settings"), "but it nearly spells it");
        A.Check(Ocr.Resembles(Read("General", "Interfase", "Library"), "Interface"), "one word of a tab strip");
        A.Check(Ocr.Resembles(Read("Аудио", "нстройки"), "Аудио настройки"), "a letter dropped");
        A.Check(!Ocr.Resembles(Read("Track", "2"), "Track 12"), "other digits: another item of the list, scroll for it");
        A.Check(!Ocr.Resembles(Read("Downloads", "Library"), "Settings"), "other words");
        A.Check(!Ocr.Resembles(Read("Fil"), "Fit"), "too short to judge");
    }

    public static void TestMenuGlyphsDoNotMoveTheMark()
    {
        // Blender's menu rows: OCR reads the submenu arrow and the icon now as a word of their own, now glued to the
        // caption, now not at all. The mark must stay on the caption every time.
        OcrLine Row(params (string t, float x, float w)[] words)
        {
            var l = new OcrLine();
            foreach (var (t, x, w) in words) l.Words.Add(new OcrWord(t, new RectangleF(x, 0, w, 14)));
            return l;
        }
        var plain = Ocr.Find(new List<OcrLine> { Row(("Mesh", 30, 34)) }, "Mesh", "exact").Single().Rect;
        var arrow = Ocr.Find(new List<OcrLine> { Row(("Mesh", 30, 34), (">", 40 + 34, 8)) }, "Mesh", "exact");
        A.Eq(1, arrow.Count, "an arrow as a word of its own beside the caption");
        A.Eq(plain, arrow[0].Rect, "framed on the caption alone");
        var glued = Ocr.Find(new List<OcrLine> { Row(("Mesh>", 30, 120)) }, "Mesh", "exact");
        A.Eq(1, glued.Count, "an arrow glued to the caption across the row");
        A.Check(Math.Abs(glued[0].Rect.X - plain.X) < 1 && glued[0].Rect.Width < 50, $"glued: the letters' part, not the row ({glued[0].Rect})");
        var icon = Ocr.Find(new List<OcrLine> { Row(("©Torus", 12, 60)) }, "Torus").Single().Rect;
        A.Check(Math.Abs(icon.Right - 72) < 1 && icon.Width < 55, $"a leading icon glued: the right part ({icon})");
        var both = Ocr.Find(new List<OcrLine> { Row(("○", 12, 10), ("Shade", 30, 40), ("Smooth", 76, 50), ("▸", 200, 8)) }, "Shade Smooth", "exact");
        A.Eq(1, both.Count, "an icon and an arrow around a two-word caption");
        A.Check(both[0].Rect.X == 30 && both[0].Rect.Right == 126, $"framed on the two words ({both[0].Rect})");
        A.Eq(0, Ocr.Find(new List<OcrLine> { Row(("Mesh", 30, 34), ("Tools", 70, 40)) }, "Mesh", "exact").Count, "a word beside it is still another line");
    }

    public static void TestYoAndRegex()
    {
        A.Eq(1, Ocr.Find(Lines("Ещё раз"), "еще").Count, "ё = е");
        A.Eq(1, Ocr.Find(Lines("Pattern 12"), @"pattern \d+", "regex").Count, "regex");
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

public static class OcrMergeTests
{
    private static OcrLine L(string text, float x, float y, float w = 80, float h = 16)
    {
        var l = new OcrLine();
        var words = text.Split(' ');
        float ww = w / words.Length;
        for (int i = 0; i < words.Length; i++) l.Words.Add(new OcrWord(words[i], new RectangleF(x + i * ww, y, ww - 2, h)));
        return l;
    }

    public static void TestFoldMakesLookAlikesEqual()
    {
        A.Eq(Ocr.Fold("Track 6"), Ocr.Fold("ТгасК 6"), "Track / ТгасК");
        A.Eq(Ocr.Fold("808 CH"), Ocr.Fold("808 СН"), "CH / СН");
        A.Check(Ocr.Fold("Файл") != Ocr.Fold("Fain"), "real Cyrillic stays different");
    }

    public static void TestLookAlikeLinesFollowTheUnambiguousOnes()
    {
        // an English UI: "Track 6" read by the Cyrillic recognizer as "ТгасК 6" stays Latin
        var latin = new List<OcrLine> { L("Track 6", 0, 0), L("Browser", 0, 30), L("Mixer", 0, 60) };
        var cyr = new List<OcrLine> { L("ТгасК 6", 0, 0), L("Вгоwsег", 0, 30), L("Міхег", 0, 60) };
        var en = Ocr.Merge(latin, cyr);
        A.Check(en.Any(l => l.Text == "Track 6") && !en.Any(l => l.Text == "ТгасК 6"), "English UI keeps Latin twins");
        // a Russian UI: the same twin goes Cyrillic, because the sure lines are Cyrillic
        var latin2 = new List<OcrLine> { L("HeT", 0, 0), L("Fanл", 0, 30), L("Npaвka", 0, 60) };
        var cyr2 = new List<OcrLine> { L("Нет", 0, 0), L("Файл", 0, 30), L("Правка", 0, 60) };
        var ru = Ocr.Merge(latin2, cyr2);
        A.Check(ru.Any(l => l.Text == "Нет") && ru.Any(l => l.Text == "Файл"), "Russian UI keeps Cyrillic");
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

public static class OcrShortWordTests
{
    private static OcrLine L(string text)
    {
        var l = new OcrLine();
        float x = 0;
        foreach (var w in text.Split(' ')) { l.Words.Add(new OcrWord(w, new RectangleF(x, 0, 10 * w.Length, 14))); x += 10 * w.Length + 6; }
        return l;
    }

    public static void TestOneLookAlikeSlipInShortWords()
    {
        var lines = new List<OcrLine> { L("MIDl"), L("Audio"), L("Pattern 12") };
        A.Eq(1, Ocr.Find(lines, "MIDI").Count, "MIDl read for MIDI");
        A.Eq(1, Ocr.Find(lines, "MIDI", "exact").Count, "exact too");
        A.Eq(0, Ocr.Find(lines, "MIDX").Count, "a real difference is not forgiven");
        A.Eq(0, Ocr.Find(lines, "Pattern 1", "exact").Count, "Pattern 12 is not Pattern 1");
        A.Eq(0, Ocr.Find(lines, "Aud").Count == 1 ? 0 : 1, "a short query still finds its word");
    }

    public static void TestATwoLetterButtonReadWithALookAlike()
    {
        var lines = new List<OcrLine> { L("0K"), L("Сапсе1"), L("ок") };
        A.Eq(2, Ocr.Find(lines, "OK", "exact").Count, "\"0K\" (a zero) and \"ок\" (Cyrillic) are the OK button");
        A.Eq(1, Ocr.Find(lines, "Cancel").Count, "\"Сапсе1\" is Cancel read by the Cyrillic recognizer");
        A.Eq(0, Ocr.Find(new List<OcrLine> { L("OX") }, "OK").Count, "another letter is still another word");
        A.Eq(1, Ocr.Find(new List<OcrLine> { L("Hiah") }, "High").Count, "a small g read as a");
    }
}

public static class TextVariantTests
{
    private static OcrLine L(string text)
    {
        var l = new OcrLine();
        float x = 0;
        foreach (var w in text.Split(' ')) { l.Words.Add(new OcrWord(w, new RectangleF(x, 0, 10 * w.Length, 14))); x += 10 * w.Length + 6; }
        return l;
    }

    public static void TestOneOrSeveralWordings()
    {
        var one = FindSpec.Parse(A.Json("{\"text\":\"OPTIONS\"}"))!;
        A.Eq("OPTIONS", one.Text, "single text");
        A.Eq(1, one.Texts.Count, "one wording");
        var many = FindSpec.Parse(A.Json("{\"text\":[\"General preferences\",\"General settings\",\" \"],\"match\":\"exact\"}"))!;
        A.Eq("General preferences", many.Text, "first wording is the text");
        A.Eq(2, many.Texts.Count, "blank ones dropped");
        A.Eq("General preferences / General settings", many.TextShown, "shown in messages");
        A.Check(one.Key != many.Key && many.Key != FindSpec.Parse(A.Json("{\"text\":\"General preferences\",\"match\":\"exact\"}"))!.Key, "keys differ");
    }

    public static void TestFirstWordingThatOccursWins()
    {
        var menu = new List<OcrLine> { L("MIDI settings"), L("General settings"), L("File settings") };
        var f = FindSpec.Parse(A.Json("{\"text\":[\"General preferences\",\"General settings\"],\"match\":\"exact\"}"))!;
        var m = Finder.MatchAny(menu, f);
        A.Eq(1, m.Count, "found by the second wording");
        A.Eq("General settings", m[0].Text, "the right line");
        var both = FindSpec.Parse(A.Json("{\"text\":[\"File settings\",\"General settings\"],\"match\":\"exact\"}"))!;
        A.Eq("File settings", Finder.MatchAny(menu, both)[0].Text, "the author's order decides");
        var none = FindSpec.Parse(A.Json("{\"text\":[\"Preferences\",\"Options\"]}"))!;
        A.Eq(0, Finder.MatchAny(menu, none).Count, "none occurs");
    }
}

public static class SharedPrefixTests
{
    private static OcrLine L(string text)
    {
        var l = new OcrLine();
        float x = 0;
        foreach (var w in text.Split(' ')) { l.Words.Add(new OcrWord(w, new RectangleF(x, 0, 10 * w.Length, 14))); x += 10 * w.Length + 6; }
        return l;
    }

    /// <summary>FL's browser: every item starts with "808". A missing one must not turn into a neighbour.</summary>
    public static void TestMissingItemIsNotTakenForANeighbour()
    {
        var list = new List<OcrLine> { L("808 Clav"), L("808 CH"), L("808 Kick"), L("808kit_01"), L("Basic 808"), L("808 Clap"), L("808 HiHat") };
        foreach (var q in new[] { "808 Snare", "808 Ride", "808 Crash", "808 Clop" })
        {
            A.Eq(0, Ocr.Find(list, q).Count, q + " (contains)");
            A.Eq(0, Ocr.Find(list, q, "exact").Count, q + " (exact)");
        }
        A.Eq(1, Ocr.Find(list, "808 Clap").Count, "the real one");
        A.Check(Ocr.Find(list, "808").Count > 1, "only the shared prefix: several lines — ambiguous");
        A.Eq(1, Ocr.Find(list, "808 Kik", "exact").Count, "one dropped letter is an OCR slip, forgiven on purpose");
    }

    /// <summary>Wordings written ahead: a short one must not catch an item that merely contains it.</summary>
    public static void TestAShortWordingDoesNotCatchALongerItem()
    {
        var list = new List<OcrLine> { L("808 Clap"), L("808 Kick"), L("AP - Future Bass Snare Reverse"), L("O Subkicker") };
        var f = FindSpec.Parse(A.Json("{\"text\":[\"808 Snare\",\"Snare\"]}"))!;
        A.Eq(0, Finder.MatchAny(list, f).Count, "Snare is a word inside another item, not that item");
        var g = FindSpec.Parse(A.Json("{\"text\":[\"Sub kicker\",\"Subkicker\"]}"))!;
        A.Eq(1, Finder.MatchAny(list, g).Count, "an icon read as O before the name still counts");
    }

    /// <summary>A menu bar or a tab strip is one OCR line: wordings of their own still find their word in it.</summary>
    public static void TestWordingsOfTheirOwnFindAWordInAMenuBar()
    {
        var bar = new List<OcrLine> { L("FILE EDIT ADD PATTERNS VIEW OPTIONS TOOLS HELP"), L("MIDI Audio General File Theme") };
        A.Eq(1, Finder.MatchAny(bar, FindSpec.Parse(A.Json("{\"text\":[\"preferences\",\"options\"]}"))!).Count, "options in the menu bar");
        A.Eq(1, Finder.MatchAny(bar, FindSpec.Parse(A.Json("{\"text\":[\"Themes\",\"Theme\"]}"))!).Count, "Theme tab (Themes is not a word there)");
        A.Check(Finder.IsCutDown("Snare", new List<string> { "808 Snare", "Snare" }) && !Finder.IsCutDown("options", new List<string> { "preferences", "options" }), "cut-down detection");
    }
}

public static class CaseTests
{
    private static OcrLine L(string text)
    {
        var l = new OcrLine();
        float x = 0;
        foreach (var w in text.Split(' ')) { l.Words.Add(new OcrWord(w, new RectangleF(x, 0, 10 * w.Length, 14))); x += 10 * w.Length + 6; }
        return l;
    }

    public static void TestLetterCaseNeverMatters()
    {
        var lines = new List<OcrLine> { L("OPTIONS"), L("General settings"), L("ЁЛКА"), L("Track 5") };
        foreach (var (q, mode) in new[] { ("options", "contains"), ("OpTiOnS", "exact"), ("GENERAL SETTINGS", "exact"), ("ёлка", "exact"), ("елка", "contains"), ("track 5", "exact") })
            A.Eq(1, Ocr.Find(lines, q, mode).Count, $"{q} ({mode})");
        var f = FindSpec.Parse(A.Json("{\"text\":[\"general Preferences\",\"GENERAL settings\"]}"))!;
        A.Eq(1, Finder.MatchAny(lines, f).Count, "variants too");
        var save = new Resolver.ElInfo("Save As", "Button", "", "", new RectangleF(0, 0, 10, 10));
        A.Check(Resolver.Matches(new ElementSpec { Name = "save as", Role = "button" }, save), "element name and role");
        A.Check(Resolver.Matches(new ElementSpec { Name = "SAVE AS", NameExact = true }, save), "exact element name");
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
