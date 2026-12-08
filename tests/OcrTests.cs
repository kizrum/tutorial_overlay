using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

namespace TutorialOverlay.Tests;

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
