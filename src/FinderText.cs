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

/// <summary>Reading and matching text: OCR of a picture, the wordings matched, read closer, ranked.</summary>
internal static partial class Finder
{
    /// <summary>
    /// One read for every wording: in their language, or with both recognizers when they mix scripts. An area bigger
    /// than the budget (a whole app window) is read at full size in tiles: shrunk to fit one run, small UI text such
    /// as FL's "TOOLS" was lost; smaller areas are enlarged up to 2× as before.
    /// </summary>
    private static List<OcrLine> ReadFor(Bitmap shot, FindSpec f, float budget)
    {
        bool oneScript = f.Texts.Select(Ocr.AutoLang).Distinct().Count() <= 1;
        var query = oneScript ? f.Text : null;
        return (float)shot.Width * shot.Height > budget ? Ocr.ReadTiled(shot, f.Lang, 1f, query) : Ocr.Read(shot, f.Lang, query, budget);
    }

    /// <summary>OCR budget for reading a text's whole search area (pixels handed to one recognizer run).</summary>
    internal const float WholeAreaBudget = 1_500_000f;

    /// <summary>
    /// A text's occurrences in a picture, in reading order (top-to-bottom, then left-to-right) — what a search picks
    /// from: find.index counts in this order. The OCR bench reads saved screenshots through this same path.
    /// </summary>
    internal static List<OcrLine> ReadForBench(Bitmap shot, FindSpec f) => ReadFor(shot, f, WholeAreaBudget);

    internal static List<TextMatch> FindIn(Bitmap shot, FindSpec f, float budget = WholeAreaBudget) => FindIn(shot, f, out _, budget);

    internal static List<TextMatch> FindIn(Bitmap shot, FindSpec f, out List<OcrLine> read, float budget = WholeAreaBudget)
    {
        var lines = read = ReadFor(shot, f, budget);
        var found = MatchAny(lines, f);
        if (found.Count == 0 && f.TextMatch != "regex") found = Closer(shot, lines, f, out lines);
        found = found.OrderBy(m => Math.Round(m.Rect.Y / 8)).ThenBy(m => m.Rect.X).ToList();
        Func<TextMatch, bool>? onControl = null;
        if (found.Count > 1 && !f.NthGiven)
        {
            // whether a control's box holds the words, measured from the pixels — the same for every toolkit
            var g = Template.GrayFull(shot);
            int w = shot.Width, h = shot.Height;
            onControl = m => Icons.ControlBox(g, w, h, Rectangle.Round(m.Rect)) != null;
        }
        return Rank(found, lines, f, onControl);
    }

    /// <summary>
    /// The text read again right where it stood (picture coordinates): cut out with room around it, enlarged, and once
    /// more inverted — a selected row is light on a strong colour, which the recognizer often drops.
    /// </summary>
    private static RectangleF? ReadAround(Bitmap shot, RectangleF at, FindSpec f)
    {
        var cut = Rectangle.Intersect(Rectangle.Round(RectangleF.Inflate(at, at.Width * 0.4f + 8, at.Height)),
                                      new Rectangle(0, 0, shot.Width, shot.Height));
        if (cut.Width < 8 || cut.Height < 8) return null;
        using var part = shot.Clone(cut, shot.PixelFormat);
        for (int pass = 0; pass < 2; pass++)
        {
            using var big = new Bitmap(part.Width * 2, part.Height * 2);
            using (var g = Graphics.FromImage(big))
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                if (pass == 0) g.DrawImage(part, 0, 0, big.Width, big.Height);
                else
                {
                    var inv = new System.Drawing.Imaging.ColorMatrix(new[]
                    {
                        new float[] { -1, 0, 0, 0, 0 }, new float[] { 0, -1, 0, 0, 0 }, new float[] { 0, 0, -1, 0, 0 },
                        new float[] { 0, 0, 0, 1, 0 }, new float[] { 1, 1, 1, 0, 1 },
                    });
                    using var ia = new System.Drawing.Imaging.ImageAttributes();
                    ia.SetColorMatrix(inv);
                    g.DrawImage(part, new Rectangle(0, 0, big.Width, big.Height), 0, 0, part.Width, part.Height, GraphicsUnit.Pixel, ia);
                }
            }
            var lines = ReadFor(big, f, 1_000_000f).Select(x =>
            {
                var ol = new OcrLine();
                foreach (var w in x.Words)
                    ol.Words.Add(new OcrWord(w.Text, new RectangleF(cut.X + w.Rect.X / 2, cut.Y + w.Rect.Y / 2, w.Rect.Width / 2, w.Rect.Height / 2)));
                return ol;
            }).ToList();
            var m = MatchAny(lines, f);
            if (m.Count > 0) return m[0].Rect;
        }
        return null;
    }

    /// <summary>
    /// The followed word's letters are still there, whatever their colours now: the pixels off the background at that
    /// spot cover mostly the same places as the word's own letters did (a new theme keeps the shapes, other words
    /// do not). <paramref name="at"/>: top-left of the word in the picture.
    /// </summary>
    private static bool SameShape(Bitmap shot, Point at, Track tr)
    {
        // where it stood is known to a pixel or so (a centre at .5 rounds either way): thin letters a pixel off share
        // little ink, so a couple of pixels round it are tried and the best overlap counts
        const int slack = 2;
        if (tr.Ink.Length < 12) return false;
        var r = Rectangle.Intersect(new Rectangle(at.X - slack, at.Y - slack, tr.W + 2 * slack, tr.H + 2 * slack), new Rectangle(0, 0, shot.Width, shot.Height));
        if (r.Width < tr.W || r.Height < tr.H)
        {
            if (Log.Verbose) Log.Debug($"  same shape at {at} {tr.W}x{tr.H}: off the picture {shot.Width}x{shot.Height}");
            return false;
        }
        using var part = shot.Clone(r, shot.PixelFormat);
        var big = Template.GrayFull(part);
        double best = 0;
        for (int oy = 0; oy + tr.H <= r.Height; oy++)
            for (int ox = 0; ox + tr.W <= r.Width; ox++)
            {
                var px = new byte[tr.W * tr.H];
                for (int y = 0; y < tr.H; y++) Array.Copy(big, (oy + y) * r.Width + ox, px, y * tr.W, tr.W);
                var nowInk = InkOf(px);
                if (nowInk.Length == px.Length) continue;              // no letters at all: background
                var was = new HashSet<int>(tr.Ink);
                int both = nowInk.Count(was.Contains);
                int union = was.Count + nowInk.Length - both;
                if (union > 0) best = Math.Max(best, both / (double)union);
            }
        if (Log.Verbose) Log.Debug($"  same shape at {at} {tr.W}x{tr.H}: best overlap {best:0.00}");
        return best >= 0.45;
    }

    /// <summary>Something is written there (not an empty strip): the gray levels vary like letters do.</summary>
    private static bool HasInk(Bitmap shot, RectangleF at)
    {
        var r = Rectangle.Intersect(Rectangle.Round(at), new Rectangle(0, 0, shot.Width, shot.Height));
        if (r.Width < 4 || r.Height < 4) return false;
        using var part = shot.Clone(r, shot.PixelFormat);
        var g = Template.GrayFull(part);
        double mean = 0; foreach (var v in g) mean += v; mean /= g.Length;
        double var0 = 0; foreach (var v in g) var0 += (v - mean) * (v - mean);
        return Math.Sqrt(var0 / g.Length) > 18;
    }

    /// <summary>
    /// Not found, but a line holds part of it ("B Reset preset..." for "Save preset": white "Save" on FL's dark-orange
    /// button was dropped by the recognizer): that line is read again, cut out with room on both sides and enlarged —
    /// small, dim or low-contrast words read there that a whole-window read loses. At most a few lines, and only
    /// after a miss, so a found text costs nothing more.
    /// </summary>
    private static List<TextMatch> Closer(Bitmap shot, List<OcrLine> lines, FindSpec f, out List<OcrLine> read)
    {
        read = lines;
        var words = f.Texts.SelectMany(t => t.ToLowerInvariant().Split(Spaces, StringSplitOptions.RemoveEmptyEntries))
                           .Where(w => w.Count(char.IsLetterOrDigit) >= 4).Distinct().ToList();
        if (words.Count == 0) return new List<TextMatch>();
        // a line with one of the words, or with one cut short by a letter at its end: a text box's caret sits right
        // after what was typed, and the last letter glued to it is dropped ("Robo" for "Robot")
        bool CutShort(OcrLine l) => l.Words.Any(x =>
        {
            var t = new string(x.Text.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
            return t.Length >= 3 && words.Any(w => w.Length == t.Length + 1 && w.StartsWith(t, StringComparison.Ordinal));
        });
        var partial = lines.Where(l => words.Any(w => l.Text.ToLowerInvariant().Contains(w)) || CutShort(l)).Take(3).ToList();
        foreach (var l in partial)
        {
            var b = l.Bounds;
            float pad = b.Height * 6;   // a dropped word sits beside the read ones
            var cut = Rectangle.Intersect(Rectangle.Round(RectangleF.FromLTRB(b.Left - pad, b.Top - b.Height, b.Right + pad, b.Bottom + b.Height)),
                                          new Rectangle(0, 0, shot.Width, shot.Height));
            if (cut.Width < 8 || cut.Height < 8) continue;
            using var part = shot.Clone(cut, shot.PixelFormat);
            using var big = new Bitmap(part.Width * 2, part.Height * 2);
            using (var g = Graphics.FromImage(big))
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.DrawImage(part, 0, 0, big.Width, big.Height);
            }
            var again = ReadFor(big, f, 1_000_000f);
            // back to the picture's coordinates
            var mapped = again.Select(x =>
            {
                var ol = new OcrLine();
                foreach (var w in x.Words)
                    ol.Words.Add(new OcrWord(w.Text, new RectangleF(cut.X + w.Rect.X / 2, cut.Y + w.Rect.Y / 2, w.Rect.Width / 2, w.Rect.Height / 2)));
                return ol;
            }).ToList();
            var m = MatchAny(mapped, f);
            if (Log.Verbose) Log.Debug($"find text \"{f.TextShown}\": read closer around \"{l.Text}\": " + string.Join(" / ", mapped.Select(x => x.Text)));
            if (m.Count > 0) { read = lines.Concat(mapped).ToList(); return m; }
        }
        return new List<TextMatch>();
    }

    /// <summary>
    /// Which of several occurrences a text the author did not pin (no index) means: first one that is the whole
    /// caption ("Dark", not the "Dark" of "Dark orange"; the "Ports" tab, not "Ports.cs"), then one a control holds
    /// (the "Open" button, not the dialog's title "Open" or a heading — told from the pixels, whatever drew them),
    /// then one in the author's own letter case ("BassDrum", not "Bassdrum 22"), then reading order. With index,
    /// reading order alone — that is what the index counts in.
    /// </summary>
    internal static List<TextMatch> Rank(List<TextMatch> found, List<OcrLine> lines, FindSpec f, Func<TextMatch, bool>? onControl = null)
    {
        if (f.NthGiven || found.Count < 2) return found;
        if (f.TextMatch != "contains")
            return onControl == null ? found : found.OrderBy(m => onControl(m) ? 0 : 1).ToList();
        var whole = f.Texts.SelectMany(t => Ocr.Find(lines, t, "exact")).Select(m => m.Rect).ToList();
        bool Whole(TextMatch m) => whole.Any(w =>
        {
            var x = RectangleF.Intersect(w, m.Rect);
            return x.Width * x.Height > 0.5f * m.Rect.Width * m.Rect.Height;
        });
        bool OwnCase(TextMatch m) => f.Texts.Any(t => t.Any(char.IsUpper) && m.Text.Contains(t.Trim(), StringComparison.Ordinal));
        return found.Select(m => (m, ctrl: onControl == null || onControl(m)))
                    .OrderBy(x => Whole(x.m) ? 0 : 1).ThenBy(x => x.ctrl ? 0 : 1)
                    .ThenBy(x => OwnCase(x.m) ? 0 : 1).Select(x => x.m).ToList();   // stable: reading order within
    }

    /// <summary>
    /// The matches of the first wording that occurs at all (the order is the author's preference). A wording that
    /// is a cut-down form of another one listed ("Snare" beside "808 Snare") is a fallback keyword, and such a one
    /// counts only where it is most of its line — else it catches "AP - Future Bass Snare Reverse" when the item
    /// itself is missing. Wordings of their own ("Preferences" / "Options") match like any text: a menu bar or a
    /// tab strip reads as one line, with the item a small part of it.
    /// </summary>
    internal static List<TextMatch> MatchAny(List<OcrLine> lines, FindSpec f)
    {
        foreach (var t in f.Texts)
        {
            var m = Ocr.Find(lines, t, f.TextMatch);
            if (IsCutDown(t, f.Texts)) m = m.Where(x => MostOfItsLine(t, x, lines)).ToList();
            if (Log.Verbose && m.Count > 0) Log.Debug($"find text \"{t}\": " + string.Join(" | ", m.Select(x => $"{x.Text} @{x.Rect}")));
            if (m.Count > 0) return m;
        }
        return new List<TextMatch>();
    }

    private static readonly char[] Spaces = { ' ', '	' };

    /// <summary>Every word of <paramref name="t"/> is in another, longer wording of the list.</summary>
    internal static bool IsCutDown(string t, List<string> all)
    {
        var words = t.ToLowerInvariant().Split(Spaces, StringSplitOptions.RemoveEmptyEntries);
        return all.Any(o => o != t && o.Length > t.Length
                            && words.All(w => o.ToLowerInvariant().Split(Spaces, StringSplitOptions.RemoveEmptyEntries).Contains(w)));
    }

    private static int Signs(string s) => s.Count(char.IsLetterOrDigit);

    /// <summary>Per anchor: was the text last found as a caption of its own (most of its line)?</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> Captioned = new();

    /// <summary>The match is most of its line for one of the wordings: a caption of its own, not words in a sentence.</summary>
    internal static bool Caption(TextMatch m, List<OcrLine> lines, FindSpec f) => f.Texts.Any(t => MostOfItsLine(t, m, lines));

    private static bool MostOfItsLine(string wording, TextMatch m, List<OcrLine> lines)
    {
        var c = new PointF(m.Rect.X + m.Rect.Width / 2, m.Rect.Y + m.Rect.Height / 2);
        var line = lines.FirstOrDefault(l => { var b = l.Bounds; b.Inflate(2, 2); return b.Contains(c); });
        return line == null || Signs(wording) >= 0.6 * Signs(line.Text);
    }
}
