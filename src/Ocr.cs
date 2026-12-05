using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace TutorialOverlay;

/// <summary>One recognised word, in the coordinates of the image that was read.</summary>
internal readonly record struct OcrWord(string Text, RectangleF Rect);

/// <summary>A line of recognised words.</summary>
internal sealed class OcrLine
{
    public readonly List<OcrWord> Words = new();
    public string Text => string.Join(" ", Words.Select(w => w.Text));
    public RectangleF Bounds => Union(Words.Select(w => w.Rect));

    public static RectangleF Union(IEnumerable<RectangleF> rects)
    {
        RectangleF? all = null;
        foreach (var r in rects) all = all is RectangleF a ? RectangleF.Union(a, r) : r;
        return all ?? RectangleF.Empty;
    }
}

/// <summary>Where a piece of text was found.</summary>
internal readonly record struct TextMatch(string Text, RectangleF Rect, float Score);

/// <summary>
/// Text recognition with the OCR engine built into Windows (Windows.Media.Ocr), called through raw WinRT
/// interfaces — no projection assembly, so the exe stays small. Interface ids and slot numbers come from
/// Windows.winmd (UnionMetadata 10.0.26100.0).
/// </summary>
internal static unsafe partial class Ocr
{
    // ---- WinRT plumbing (combase.dll)
    [DllImport("combase.dll")] private static extern int RoInitialize(int type);
    [DllImport("combase.dll", CharSet = CharSet.Unicode)] private static extern int WindowsCreateString(string s, int len, out IntPtr h);
    [DllImport("combase.dll")] private static extern int WindowsDeleteString(IntPtr h);
    [DllImport("combase.dll")] private static extern char* WindowsGetStringRawBuffer(IntPtr h, out uint len);
    [DllImport("combase.dll")] private static extern int RoGetActivationFactory(IntPtr classId, ref Guid iid, out IntPtr factory);

    private static readonly Guid IID_IOcrEngineStatics = new("5BFFA85A-3384-3540-9940-699120D428A8");
    private static readonly Guid IID_ISoftwareBitmapStatics = new("DF0385DB-672F-4A9D-806E-C2442F343E86");
    private static readonly Guid IID_IBufferFactory = new("71AF914D-C10F-484B-BC50-14BC623B3A27");
    private static readonly Guid IID_IBufferByteAccess = new("905A0FEF-BC53-11DF-8C49-001E4FC686DA");
    private static readonly Guid IID_IAsyncInfo = new("00000036-0000-0000-C000-000000000046");
    private static readonly Guid IID_ILanguageFactory = new("9B0252AC-0C27-44F8-B792-9793FB66C63E");
    private const int BitmapPixelFormat_Bgra8 = 87;

    [ThreadStatic] private static bool _roInit;
    private static readonly ConcurrentDictionary<string, IntPtr> Engines = new();   // OcrEngine per language ("" = user profile)
    private static readonly object Gate = new();

    private static void* Slot(IntPtr obj, int i) => (*(void***)obj)[i];
    private static void Release(IntPtr p) { if (p != IntPtr.Zero) ((delegate* unmanaged[Stdcall]<IntPtr, uint>)Slot(p, 2))(p); }

    private static void Check(int hr, string what)
    {
        if (hr < 0) throw new InvalidOperationException($"OCR: {what} failed (0x{hr:X8})");
    }

    private static IntPtr QueryInterface(IntPtr p, Guid iid)
    {
        IntPtr res;
        Check(((delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)Slot(p, 0))(p, &iid, &res), "QueryInterface");
        return res;
    }

    private static IntPtr HString(string s)
    {
        Check(WindowsCreateString(s, s.Length, out var h), "WindowsCreateString");
        return h;
    }

    private static string ReadHString(IntPtr h)
    {
        if (h == IntPtr.Zero) return "";
        var p = WindowsGetStringRawBuffer(h, out uint len);
        var s = new string(p, 0, (int)len);
        WindowsDeleteString(h);
        return s;
    }

    private static IntPtr Factory(string cls, Guid iid)
    {
        if (!_roInit) { RoInitialize(1); _roInit = true; }   // MTA; harmless if the thread is already initialised
        var h = HString(cls);
        try
        {
            Check(RoGetActivationFactory(h, ref iid, out var f), "activation of " + cls);
            return f;
        }
        finally { WindowsDeleteString(h); }
    }

    private static List<string>? _languages;

    /// <summary>Languages the OCR engine can read on this machine (BCP-47 tags).</summary>
    public static List<string> Languages() => _languages ??= LoadLanguages();

    private static List<string> LoadLanguages()
    {
        var res = new List<string>();
        var stat = Factory("Windows.Media.Ocr.OcrEngine", IID_IOcrEngineStatics);
        try
        {
            IntPtr vec;
            Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Slot(stat, 7))(stat, &vec), "AvailableRecognizerLanguages");
            try
            {
                foreach (var lang in VectorItems(vec))
                {
                    IntPtr tag;
                    if (((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Slot(lang, 6))(lang, &tag) >= 0) res.Add(ReadHString(tag));
                    Release(lang);
                }
            }
            finally { Release(vec); }
        }
        finally { Release(stat); }
        return res;
    }

    private static IntPtr Engine(string? lang)
    {
        var key = lang ?? "";
        if (Engines.TryGetValue(key, out var e)) return e;
        lock (Gate)
        {
            if (Engines.TryGetValue(key, out e)) return e;
            var stat = Factory("Windows.Media.Ocr.OcrEngine", IID_IOcrEngineStatics);
            try
            {
                IntPtr engine;
                if (string.IsNullOrEmpty(lang))
                    Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Slot(stat, 10))(stat, &engine), "TryCreateFromUserProfileLanguages");
                else
                {
                    var lf = Factory("Windows.Globalization.Language", IID_ILanguageFactory);
                    IntPtr language;
                    var tag = HString(lang);
                    try { Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)Slot(lf, 6))(lf, tag, &language), "CreateLanguage"); }
                    finally { WindowsDeleteString(tag); Release(lf); }
                    try { Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)Slot(stat, 9))(stat, language, &engine), "TryCreateFromLanguage"); }
                    finally { Release(language); }
                }
                if (engine == IntPtr.Zero)
                    throw new InvalidOperationException($"OCR: no recognizer for '{(string.IsNullOrEmpty(lang) ? "user profile languages" : lang)}'; " +
                                                        $"installed: {string.Join(", ", Languages())} (add one in Windows Settings → Language)");
                Engines[key] = engine;
                return engine;
            }
            finally { Release(stat); }
        }
    }

    /// <summary>All items of an IVectorView; the caller releases each one.</summary>
    private static List<IntPtr> VectorItems(IntPtr vec)
    {
        uint n;
        Check(((delegate* unmanaged[Stdcall]<IntPtr, uint*, int>)Slot(vec, 7))(vec, &n), "IVectorView.Size");
        var items = new List<IntPtr>((int)n);
        for (uint i = 0; i < n; i++)
        {
            IntPtr item;
            Check(((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)Slot(vec, 6))(vec, i, &item), "IVectorView.GetAt");
            items.Add(item);
        }
        return items;
    }

    // =========================================================== which recognizer

    // A recognizer reads one script: the English one turns Russian into Latin junk, the Russian one turns
    // "You" into "Уои". So the recognizer is chosen by the script of what we look for.
    private static readonly string[] CyrillicLangs = { "ru", "uk", "be", "bg", "sr", "kk", "mk" };

    private static bool IsCyrillicLang(string tag) => CyrillicLangs.Any(c => tag.StartsWith(c, StringComparison.OrdinalIgnoreCase));

    private static (int cyr, int lat) Letters(string s)
    {
        int cyr = 0, lat = 0;
        foreach (var ch in s)
        {
            if (ch is >= 'Ѐ' and <= 'ӿ') cyr++;
            else if (ch is >= 'a' and <= 'z' or >= 'A' and <= 'Z') lat++;
        }
        return (cyr, lat);
    }

    private static double CyrillicShare(string s)
    {
        var (cyr, lat) = Letters(s);
        return cyr + lat == 0 ? 0 : cyr / (double)(cyr + lat);
    }

    /// <summary>An installed recognizer for Cyrillic (true) or Latin (false) text, or null if there is none.</summary>
    private static string? LangFor(bool cyrillic)
    {
        var langs = Languages();
        return cyrillic ? langs.FirstOrDefault(IsCyrillicLang)
                        : langs.FirstOrDefault(l => l.StartsWith("en", StringComparison.OrdinalIgnoreCase)) ?? langs.FirstOrDefault(l => !IsCyrillicLang(l));
    }

    /// <summary>The recognizer for a query: by its script (null = the user's profile languages, e.g. digits only).</summary>
    public static string? AutoLang(string query)
    {
        var (cyr, lat) = Letters(query);
        if (cyr == 0 && lat == 0) return null;
        return LangFor(cyr >= lat);
    }

    /// <summary>
    /// Reads the text in <paramref name="img"/>. lang given → that recognizer; else chosen by the script of
    /// <paramref name="query"/>; with neither (read everything) both a Latin and a Cyrillic recognizer run, if
    /// installed, and each line keeps the reading that fits it.
    /// </summary>
    /// <param name="budget">most pixels handed to the recognizer (the image is enlarged up to 2× within it); the cost grows with it</param>
    public static List<OcrLine> Read(Bitmap img, string? lang = null, string? query = null, float budget = 2_500_000f)
    {
        if (lang != null) return ReadWith(img, lang, budget);
        if (!string.IsNullOrWhiteSpace(query)) return ReadWith(img, AutoLang(query), budget);
        string? latin = LangFor(false), cyrillic = LangFor(true);
        if (latin == null || cyrillic == null) return ReadWith(img, null, budget);
        return Merge(ReadWith(img, latin, budget), ReadWith(img, cyrillic, budget));
    }

    /// <summary>
    /// Latin reading by default; where the Cyrillic recognizer saw mostly Cyrillic letters, its reading wins —
    /// unless those letters are only look-alikes of the Latin reading ("ТгасК" for "Track", "СН" for "CH"): such a
    /// line could be either script, and goes to the one the unambiguous lines of the picture are written in.
    /// </summary>
    internal static List<OcrLine> Merge(List<OcrLine> latin, List<OcrLine> cyrillic)
    {
        var cyr = cyrillic.Where(c => CyrillicShare(c.Text) >= 0.6).ToList();
        bool Twin(OcrLine c) => latin.Any(l => Overlap(l.Bounds, c.Bounds) > 0.3 && Fold(l.Text) == Fold(c.Text));
        int cyrSure = cyr.Count(c => !Twin(c));
        // sure Latin: the Cyrillic recognizer did not see Cyrillic there at all
        int latSure = latin.Count(l => Letters(l.Text).lat > 0 && !cyr.Any(c => Overlap(l.Bounds, c.Bounds) > 0.3));
        bool twinsAreCyrillic = cyrSure > latSure;
        var res = new List<OcrLine>(latin);
        foreach (var c in cyr)
        {
            if (Twin(c) && !twinsAreCyrillic) continue;
            var cb = c.Bounds;
            res.RemoveAll(l => Overlap(l.Bounds, cb) > 0.3);
            res.Add(c);
        }
        return res.OrderBy(l => Math.Round(l.Bounds.Y / 8)).ThenBy(l => l.Bounds.X).ToList();
    }

    private const string CyrTwins = "авекмнорстухгпиёіѕ", LatTwins = "abekmhopctyxrnueis";

    /// <summary>Lower case, no spaces, Cyrillic look-alikes as their Latin twins: "ТгасК 6" and "Track 6" fold alike.</summary>
    internal static string Fold(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s.ToLowerInvariant())
        {
            if (char.IsWhiteSpace(ch)) continue;
            int k = CyrTwins.IndexOf(ch);
            sb.Append(k >= 0 ? LatTwins[k] : ch);
        }
        return sb.ToString();
    }

    /// <summary>
    /// Everything in a big picture at <paramref name="scale"/> (small UI text needs ≥ 1×): one recognizer run per
    /// tile within the engine's size limit, tiles overlapping so a line cut by one edge is whole in the next tile;
    /// a line read twice is kept once (the longer reading).
    /// </summary>
    public static List<OcrLine> ReadTiled(Bitmap img, string? lang, float scale, string? query = null)
    {
        const int maxDim = 2600, overlap = 320;
        int tile = Math.Max(overlap * 2, (int)(maxDim / scale) - 8);
        var res = new List<OcrLine>();
        for (int ty = 0; ty < img.Height; ty += tile - overlap)
        {
            for (int tx = 0; tx < img.Width; tx += tile - overlap)
            {
                var r = Rectangle.Intersect(new Rectangle(tx, ty, tile, tile), new Rectangle(0, 0, img.Width, img.Height));
                if (r.Width < 8 || r.Height < 8) continue;
                using var part = img.Clone(r, img.PixelFormat);
                foreach (var line in Read(part, lang, query, r.Width * (float)r.Height * scale * scale + 1))
                {
                    var moved = new OcrLine();
                    foreach (var w in line.Words) moved.Words.Add(new OcrWord(w.Text, new RectangleF(w.Rect.X + r.X, w.Rect.Y + r.Y, w.Rect.Width, w.Rect.Height)));
                    var twin = res.FindIndex(o => Overlap(o.Bounds, moved.Bounds) > 0.5);
                    if (twin < 0) res.Add(moved);
                    else if (moved.Text.Length > res[twin].Text.Length) res[twin] = moved;
                }
                if (r.Right >= img.Width) break;
            }
            if (ty + tile >= img.Height) break;
        }
        return res.OrderBy(l => Math.Round(l.Bounds.Y / 8)).ThenBy(l => l.Bounds.X).ToList();
    }

    /// <summary>Intersection over the smaller rectangle.</summary>
    private static double Overlap(RectangleF a, RectangleF b)
    {
        var i = RectangleF.Intersect(a, b);
        if (i.IsEmpty) return 0;
        double small = Math.Min(a.Width * a.Height, b.Width * b.Height);
        return small <= 0 ? 0 : i.Width * i.Height / small;
    }

    /// <summary>
    /// One recognizer run. Small UI text is read better enlarged, so the image is scaled up to 2× (within the
    /// engine's size limit); rectangles come back in <paramref name="img"/>'s pixels.
    /// The engine fails with E_ABORT when two recognitions overlap, so runs are queued.
    /// </summary>
    private static List<OcrLine> ReadWith(Bitmap img, string? lang, float budget)
    {
        lock (RecognizeGate) return ReadUnlocked(img, lang, budget);
    }

    private static readonly object RecognizeGate = new();

    private static List<OcrLine> ReadUnlocked(Bitmap img, string? lang, float budget)
    {
        var engine = Engine(lang);
        const int maxDim = 2600;    // conservative; OcrEngine.MaxImageDimension is 10000 on current Windows
        // small UI text reads better enlarged, but the cost grows with the pixel count: a big area (a whole editor)
        // is enlarged less — at most `budget` pixels go to the recognizer
        float scale = Math.Min(Math.Min(2f, maxDim / (float)Math.Max(img.Width, img.Height)),
                               MathF.Sqrt(budget / Math.Max(1, img.Width * img.Height)));
        scale = Math.Max(scale, 0.75f);
        int w = Math.Max(1, (int)(img.Width * scale)), h = Math.Max(1, (int)(img.Height * scale));
        using var src = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        // a dotted focus frame round a selected row is read as a letter glued to its words: wiped out first
        using var clean = WithoutFocusDots(img);
        using (var g = Graphics.FromImage(src))
        {
            g.InterpolationMode = scale >= 1 ? InterpolationMode.HighQualityBicubic : InterpolationMode.HighQualityBilinear;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.DrawImage(clean ?? img, 0, 0, w, h);
        }

        IntPtr buffer = IntPtr.Zero, sbmp = IntPtr.Zero, op = IntPtr.Zero, info = IntPtr.Zero, result = IntPtr.Zero, lines = IntPtr.Zero;
        try
        {
            // pixels → IBuffer
            uint size = (uint)(w * h * 4);
            var bf = Factory("Windows.Storage.Streams.Buffer", IID_IBufferFactory);
            try { Check(((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)Slot(bf, 6))(bf, size, &buffer), "Buffer.Create"); }
            finally { Release(bf); }
            Check(((delegate* unmanaged[Stdcall]<IntPtr, uint, int>)Slot(buffer, 8))(buffer, size), "IBuffer.Length");
            var access = QueryInterface(buffer, IID_IBufferByteAccess);
            try
            {
                byte* dst;
                Check(((delegate* unmanaged[Stdcall]<IntPtr, byte**, int>)Slot(access, 3))(access, &dst), "IBufferByteAccess.Buffer");
                var data = src.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                try
                {
                    for (int y = 0; y < h; y++)
                        Buffer.MemoryCopy((byte*)data.Scan0 + y * data.Stride, dst + y * w * 4, w * 4, w * 4);
                }
                finally { src.UnlockBits(data); }
            }
            finally { Release(access); }

            // IBuffer → SoftwareBitmap (Bgra8)
            var sbs = Factory("Windows.Graphics.Imaging.SoftwareBitmap", IID_ISoftwareBitmapStatics);
            try { Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int, int, int, IntPtr*, int>)Slot(sbs, 9))(sbs, buffer, BitmapPixelFormat_Bgra8, w, h, &sbmp), "SoftwareBitmap.CreateCopyFromBuffer"); }
            finally { Release(sbs); }

            // RecognizeAsync — wait for it on this (worker) thread
            Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)Slot(engine, 6))(engine, sbmp, &op), "RecognizeAsync");
            info = QueryInterface(op, IID_IAsyncInfo);
            var until = DateTime.UtcNow.AddSeconds(15);
            while (true)
            {
                int status;
                Check(((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)Slot(info, 7))(info, &status), "IAsyncInfo.Status");
                if (status == 1) break;                                    // Completed
                if (status == 2) throw new InvalidOperationException("OCR: cancelled");
                if (status == 3)
                {
                    int err;
                    ((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)Slot(info, 8))(info, &err);
                    throw new InvalidOperationException($"OCR: recognition failed (0x{err:X8})");
                }
                if (DateTime.UtcNow > until) throw new TimeoutException("OCR: no result in 15 s");
                System.Threading.Thread.Sleep(5);
            }
            Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Slot(op, 8))(op, &result), "GetResults");
            // the recognizer straightens text it thinks is tilted and gives the words' boxes in the straightened picture:
            // turned about the picture's centre by TextAngle. A flat UI read as tilted by a degree or two (Blender's
            // properties with a number field being dragged: 1.7°) put the boxes far from the centre tens of pixels off
            // — the mark on "Location X" jumped a row up and back as the field was dragged. Turned back here
            double angle = TextAngle(result);
            float cos = (float)Math.Cos(angle * Math.PI / 180), sin = (float)Math.Sin(angle * Math.PI / 180);
            float cx = w / 2f, cy = h / 2f;

            // OcrResult.Lines → words with their rectangles
            var res = new List<OcrLine>();
            Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Slot(result, 6))(result, &lines), "OcrResult.Lines");
            foreach (var line in VectorItems(lines))
            {
                try
                {
                    IntPtr words;
                    Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Slot(line, 6))(line, &words), "OcrLine.Words");
                    try
                    {
                        var ol = new OcrLine();
                        foreach (var word in VectorItems(words))
                        {
                            try
                            {
                                RectangleF r;
                                IntPtr text;
                                Check(((delegate* unmanaged[Stdcall]<IntPtr, RectangleF*, int>)Slot(word, 6))(word, &r), "OcrWord.BoundingRect");
                                Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Slot(word, 7))(word, &text), "OcrWord.Text");
                                if (angle != 0)
                                {
                                    float vx = r.X + r.Width / 2 - cx, vy = r.Y + r.Height / 2 - cy;
                                    r.X = cx + vx * cos - vy * sin - r.Width / 2;
                                    r.Y = cy + vx * sin + vy * cos - r.Height / 2;
                                }
                                ol.Words.Add(new OcrWord(ReadHString(text), new RectangleF(r.X / scale, r.Y / scale, r.Width / scale, r.Height / scale)));
                            }
                            finally { Release(word); }
                        }
                        if (ol.Words.Count > 0) res.Add(ol);
                    }
                    finally { Release(words); }
                }
                finally { Release(line); }
            }
            return res;
        }
        finally
        {
            Release(lines); Release(result); Release(info); Release(op); Release(sbmp); Release(buffer);
        }
    }

    /// <summary>OcrResult.TextAngle in degrees: how far the recognizer found the text tilted; 0 when it says nothing.</summary>
    private static double TextAngle(IntPtr result)
    {
        IntPtr reference = IntPtr.Zero;
        try
        {
            if (((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Slot(result, 7))(result, &reference) < 0 || reference == IntPtr.Zero) return 0;
            double angle;
            if (((delegate* unmanaged[Stdcall]<IntPtr, double*, int>)Slot(reference, 6))(reference, &angle) < 0 || double.IsNaN(angle)) return 0;
            return Math.Abs(angle) < 0.05 ? 0 : angle;
        }
        finally { Release(reference); }
    }

    // =========================================================== matching

    /// <summary>
    /// Runs of words of a line set apart by gaps over half the text height (a word space is about a third of
    /// it): the separate items of a menu bar or toolbar that OCR joins into one line.
    /// </summary>
    internal static IEnumerable<(int from, int to)> Items(OcrLine line)
    {
        // a dash standing alone joins the two sides into one title ("Mixer - Master", "Out 1 - Out 2"): no menu bar
        // has one, and its items would let "Master" pass for the whole line
        if (line.Words.Any(w => w.Text is "-" or "–" or "—")) { yield return (0, line.Words.Count); yield break; }
        int start = 0;
        for (int i = 1; i <= line.Words.Count; i++)
        {
            if (i < line.Words.Count)
            {
                var a = line.Words[i - 1].Rect; var b = line.Words[i].Rect;
                float h = Math.Max(a.Height, b.Height);
                if (b.X - a.Right <= h * 0.55f) continue;
            }
            yield return (start, i);
            start = i;
        }
    }

    private static string Norm(string s) => Regex.Replace(s.ToLowerInvariant().Replace('ё', 'е'), @"\s+", " ").Trim();

    /// <summary>
    /// Characters that look alike, one for one (the length stays): a Russian system reads the "OK" button "ок" with
    /// the Cyrillic recognizer and "0K" with the Latin one, and a two-letter word has no room for a slip.
    /// </summary>
    internal static string Look(string s)
    {
        var a = s.ToCharArray();
        for (int i = 0; i < a.Length; i++)
        {
            int k = CyrTwins.IndexOf(a[i]);
            a[i] = k >= 0 ? LatTwins[k] : a[i] switch { '0' => 'o', '1' or '|' => 'l', _ => a[i] };
        }
        return new string(a);
    }

    /// <summary>
    /// The part of a word's box that its characters [from, from+len) take. The whole word when they are all of it.
    /// Otherwise the letters keep the side away from the extra glyphs (a leading icon: the right side; a trailing
    /// arrow: the left side), and their width is the smaller of their share of the box and what that many letters
    /// take at this text height: an arrow at the far edge of a menu row widens the box far beyond its share.
    /// </summary>
    internal static RectangleF WordPart(OcrWord w, int from, int len)
    {
        var t = Norm(w.Text);
        if (t.Length == 0 || (from <= 0 && from + len >= t.Length)) return w.Rect;
        float share = w.Rect.Width * len / t.Length;
        float letters = len * 0.62f * w.Rect.Height * 1.15f;
        float width = Math.Min(share, letters);
        float x = from == 0 ? w.Rect.X
            : from + len >= t.Length ? w.Rect.Right - width
            : w.Rect.X + w.Rect.Width * from / t.Length;
        return new RectangleF(x, w.Rect.Y, width, w.Rect.Height);
    }

    /// <summary>
    /// Occurrences of <paramref name="query"/> in the recognised lines, best first. match: contains (default) |
    /// exact (the whole line) | regex. OCR misreads a letter now and then (l/I, 0/O), so contains/exact also accept
    /// a near match: up to one wrong character per 6 (score = share of wrong characters, 0 = exact).
    /// </summary>
    public static List<TextMatch> Find(List<OcrLine> lines, string query, string match = "contains")
    {
        var res = new List<TextMatch>();
        var q = Norm(query);
        if (q.Length == 0) return res;
        if (match != "regex") q = Look(q);
        foreach (var line in lines)
        {
            // line text with each character mapped back to its word
            var sb = new StringBuilder();
            var owner = new List<int>();
            var pos = new List<int>();   // each character's place in its word
            for (int i = 0; i < line.Words.Count; i++)
            {
                if (i > 0) { sb.Append(' '); owner.Add(-1); pos.Add(-1); }
                var wt = Norm(line.Words[i].Text);
                if (match != "regex") wt = Look(wt);
                sb.Append(wt);
                for (int k = 0; k < wt.Length; k++) { owner.Add(i); pos.Add(k); }
            }
            var text = sb.ToString();
            // the words the span covers; a word only partly in it (an icon or a submenu arrow OCR glued to the
            // caption: "©Torus", "Mesh>") gives only the part the letters take, or the mark jumps whenever OCR
            // reads the glyph glued and back
            RectangleF Span(int start, int len)
            {
                var parts = new List<RectangleF>();
                for (int c = start; c < start + len && c < owner.Count; )
                {
                    int w = owner[c];
                    if (w < 0) { c++; continue; }
                    int from = pos[c], to = from;
                    while (c < start + len && c < owner.Count && owner[c] == w) { to = pos[c]; c++; }
                    parts.Add(WordPart(line.Words[w], from, to - from + 1));
                }
                return OcrLine.Union(parts);
            }
            string Original(int start, int len)
            {
                var idx = owner.Skip(start).Take(len).Where(o => o >= 0).Distinct();
                return string.Join(" ", idx.Select(i => line.Words[i].Text));
            }

            if (match == "regex")
            {
                foreach (Match m in Regex.Matches(text, query, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                    if (m.Length > 0) res.Add(new TextMatch(Original(m.Index, m.Length), Span(m.Index, m.Length), 0));
                continue;
            }
            // one look-alike slip is forgiven from 4 characters on ("MIDl" for "MIDI"); longer texts, one per 6.
            // Other differences cost more than the tolerance, so "Pattern 12" still never passes for "Pattern 1"
            int tol = Math.Max(q.Length >= 4 ? 1 : 0, q.Length / 6);
            if (match == "exact")
            {
                int d = Distance(text, q, tol + 1);
                if (d <= tol)
                {
                    // the slip is a glyph glued at an end ("mesh>" for "Mesh", "©torus"): frame the letters only
                    int at = text.StartsWith(q, StringComparison.Ordinal) && !text[q.Length..].Any(char.IsLetterOrDigit) ? 0
                        : text.EndsWith(q, StringComparison.Ordinal) && !text[..^q.Length].Any(char.IsLetterOrDigit) ? text.Length - q.Length : -1;
                    res.Add(new TextMatch(line.Text, at >= 0 && text.Length != q.Length ? Span(at, q.Length) : line.Bounds, d / (float)q.Length));
                    continue;
                }
                // a menu bar or a toolbar is read as one line ("Steam View Friends Games Help"): its items, set apart
                // by gaps wider than a word space, each count as a whole line of their own
                // a word of no letters at an end ("Mesh ▸", "○ Torus": the submenu arrow, an icon) is not part of
                // the caption: OCR reads it one time and not the next, and the line must match and frame the same
                bool Glyph(int i) => !Norm(line.Words[i].Text).Any(char.IsLetterOrDigit);
                var seen = new HashSet<(int, int)>();
                foreach (var (from0, to0) in Items(line).Prepend((0, line.Words.Count)))
                {
                    int from = from0, to = to0;
                    while (from < to && Glyph(from)) from++;
                    while (to > from && Glyph(to - 1)) to--;
                    if (from == to || (from == 0 && to == line.Words.Count) || !seen.Add((from, to))) continue;
                    var it = Look(string.Join(" ", line.Words.Skip(from).Take(to - from).Select(w => Norm(w.Text))));
                    int di = Distance(it, q, tol + 1);
                    if (di <= tol)
                        res.Add(new TextMatch(string.Join(" ", line.Words.Skip(from).Take(to - from).Select(w => w.Text)),
                            OcrLine.Union(line.Words.Skip(from).Take(to - from).Select(w => w.Rect)), di / (float)q.Length));
                }
                continue;
            }
            // from the start of a word on: "Kick" is in "Kicks", but "Reset" is not in "Presets" — a word that only
            // holds the letters is another word, and the mark would land on it (the "Presets" heading over the button)
            bool any = false;
            for (int at = text.IndexOf(q, StringComparison.Ordinal); at >= 0; at = text.IndexOf(q, at + 1, StringComparison.Ordinal))
            {
                if (at > 0 && char.IsLetterOrDigit(text[at - 1]) && char.IsLetterOrDigit(q[0])) continue;
                res.Add(new TextMatch(Original(at, q.Length), Span(at, q.Length), 0));
                any = true;
                at += q.Length - 1;
            }
            if (any) continue;
            if (tol == 0 || text.Length < q.Length) continue;
            // near match: an OCR slip swaps a letter for a look-alike (l/I, 0/O) — same length, whole words only.
            // Letting letters go missing turned "Sampler" into the "sample" inside "Resample".
            int best = int.MaxValue, bestAt = -1;
            for (int s = 0; s + q.Length <= text.Length; s++)
            {
                int e = s + q.Length;
                if ((s > 0 && text[s - 1] != ' ') || (e < text.Length && text[e] != ' ')) continue;
                int d = 0;
                for (int k = 0; k < q.Length && d <= tol; k++)
                    if (text[s + k] != q[k]) d += LookAlike(text[s + k], q[k]) || Underlined(q, k, text[s + k]) ? 1 : tol + 1;
                if (d < best) { best = d; bestAt = s; }
            }
            if (bestAt >= 0 && best <= tol) res.Add(new TextMatch(Original(bestAt, q.Length), Span(bestAt, q.Length), best / (float)q.Length));
        }
        return res.OrderBy(m => m.Score).ToList();
    }

    // Groups of characters OCR mistakes for each other (lower case, after Norm). Anything else is a real
    // difference: "Fill each 8 steps" must not pass for "Fill each 2 steps", nor "Pattern 12" for "Pattern 1".
    private static readonly string[] LookAlikeGroups =
    {
        "l1i|!íì", "0oо°", "5s", "8bв", "2z", "6б", "9gq", "ga",   // a small "g" read as "a" (Tk's "High" as "Hiah")
        "aа", "eеё", "pр", "cс", "yу", "xх", "kк", "mм", "tт", "hн", "nп", "uи", "rг",
    };

    /// <summary>
    /// A menu underlines the letter of its shortcut (Blender's "R̲ender Image", Windows' Alt keys), mostly the first
    /// of a word, and the underline turns it into another letter ("Bender Image"). In a longer text (8+) a word's
    /// first letter read as another letter costs one slip, like a look-alike; digits never (2 and 8 are other steps).
    /// </summary>
    private static bool Underlined(string q, int k, char read) =>
        q.Length >= 8 && (k == 0 || q[k - 1] == ' ') && char.IsLetter(q[k]) && char.IsLetter(read);

    private static bool LookAlike(char a, char b)
    {
        foreach (var g in LookAlikeGroups) if (g.IndexOf(a) >= 0 && g.IndexOf(b) >= 0) return true;
        return false;
    }

    /// <summary>
    /// Some words read here nearly spell <paramref name="query"/> (a third of its letters wrong at most): the text is
    /// likely on screen, only misread ("Settinqs", "Аудио нстройки"). Digits must agree — "Track 12" is not "Track 2",
    /// so a list of like items still says to scroll. Too short a text to judge (under 4 signs): no.
    /// </summary>
    internal static bool Resembles(List<OcrLine> lines, string query)
    {
        var q = Norm(query);
        int signs = q.Count(char.IsLetterOrDigit);
        if (signs < 4) return false;
        string digits = new(q.Where(char.IsDigit).ToArray());
        int qWords = q.Split(' ').Length, limit = Math.Max(1, (int)(signs * 0.34));
        foreach (var line in lines)
        {
            var words = line.Words.Select(w => Norm(w.Text)).Where(w => w.Length > 0).ToList();
            for (int n = Math.Max(1, qWords - 1); n <= qWords + 1; n++)
                for (int i = 0; i + n <= words.Count; i++)
                {
                    var win = string.Join(" ", words.Skip(i).Take(n));
                    if (new string(win.Where(char.IsDigit).ToArray()) != digits) continue;
                    if (Math.Abs(win.Length - q.Length) > limit) continue;
                    if (Distance(win, q, 1) <= limit) return true;
                }
        }
        return false;
    }

    /// <summary>
    /// The words read over <paramref name="spot"/> carry digits, and they are not the number of any of the texts
    /// looked for: "Item 22" where "Item 25" stood. Returns those words, else null (no words there, no digits read —
    /// a misread highlighted caption — or the same number).
    /// </summary>
    internal static string? OtherNumberAt(List<OcrLine> lines, RectangleF spot, IEnumerable<string> texts)
    {
        var wanted = texts.Select(t => new string(t.Where(char.IsDigit).ToArray())).ToList();
        if (wanted.All(d => d.Length == 0)) return null;
        var words = lines.SelectMany(l => l.Words).Where(w =>
        {
            var i = RectangleF.Intersect(w.Rect, spot);
            return !i.IsEmpty && i.Width * i.Height >= 0.5f * w.Rect.Width * w.Rect.Height;
        }).OrderBy(w => w.Rect.X).ToList();
        if (words.Count == 0) return null;
        string text = string.Join(" ", words.Select(w => w.Text));
        string digits = new(text.Where(char.IsDigit).ToArray());
        return digits.Length > 0 && !wanted.Contains(digits) ? text : null;
    }

    // Edit distance where swapping look-alikes costs 1, and swapping other characters or dropping/adding a digit
    // costs `hard` (more than the tolerance, so such a line never matches). Dropping/adding a letter costs 1.
    private static int Distance(string a, string b, int hard)
    {
        int Indel(char c) => char.IsDigit(c) ? hard : 1;
        var prev = new int[b.Length + 1];
        var cur = new int[b.Length + 1];
        for (int j = 1; j <= b.Length; j++) prev[j] = prev[j - 1] + Indel(b[j - 1]);
        for (int i = 1; i <= a.Length; i++)
        {
            cur[0] = prev[0] + Indel(a[i - 1]);
            for (int j = 1; j <= b.Length; j++)
            {
                int sub = a[i - 1] == b[j - 1] ? 0 : LookAlike(a[i - 1], b[j - 1]) || Underlined(b, j - 1, a[i - 1]) ? 1 : hard;
                cur[j] = Math.Min(Math.Min(cur[j - 1] + Indel(b[j - 1]), prev[j] + Indel(a[i - 1])), prev[j - 1] + sub);
            }
            (prev, cur) = (cur, prev);
        }
        return prev[b.Length];
    }
}
