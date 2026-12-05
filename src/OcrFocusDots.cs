using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Linq;
using System.Runtime.InteropServices;

namespace TutorialOverlay;

internal static unsafe partial class Ocr
{
    // a dotted line: this many dots at least, each 1–3 px, a steady 2–6 px apart, standing out by this much from the
    // plain background between them
    private const int DotCount = 5, DotContrast = 40, DotSame = 14;
    // and this long at least: a frame's shortest side round one line of text at 100% is about 18 px; the dots of a
    // few i's in a row at a small size are shorter
    private const int DotSpan = 16;
    /// <summary>
    /// The picture with Windows' dotted focus frames wiped out, or null when it has none. WPF draws the frame a pixel
    /// from the selected row's words, and OCR read its dots as a letter glued to them: "Item 25" came out "Eltem 25"
    /// and the row could not be found while it was selected (Win32 and WinForms draw the same frame).
    /// </summary>
    private static Bitmap? WithoutFocusDots(Bitmap img)
    {
        int w = img.Width, h = img.Height;
        if (w < 24 || h < 8) return null;
        var px = new byte[w * h * 4];
        var data = img.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try { for (int y = 0; y < h; y++) Marshal.Copy(data.Scan0 + y * data.Stride, px, y * w * 4, w * 4); }
        finally { img.UnlockBits(data); }
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        var where = Log.Verbose ? new List<Rectangle>() : null;
        int wiped = EraseFocusDots(px, w, h, where);
        if (Log.Verbose && (wiped > 0 || w * h > 1_000_000))
            Log.Debug($"  focus dots: {wiped} dotted line(s) wiped in {w}x{h}, {System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds:0.0} ms"
                      + (where!.Count > 0 ? ": " + string.Join(" ", where.Take(4).Select(r => $"[{r.X},{r.Y} {r.Width}x{r.Height}]")) : ""));
        if (wiped == 0) return null;
        var clean = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        var cd = clean.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try { for (int y = 0; y < h; y++) Marshal.Copy(px, y * w * 4, cd.Scan0 + y * cd.Stride, w * 4); }
        finally { clean.UnlockBits(cd); }
        return clean;
    }

    /// <summary>
    /// Wipes dotted lines out of a BGRA picture: a row (or column) of small dots, 1–3 px each, at a steady pitch of
    /// 2–6 px on a plain background — what a focus frame is at any display scale (at 150% WPF's dots are spread over
    /// two rows by smoothing). Each dot takes the background's colour from just before it. A letter's stems may
    /// stand in a row like that ("mm"), but they run on up or down: a dot counts only where the line two pixels
    /// off is plain on one side at least, and most of a line's dots must be plain on both (a corner's are not).
    /// Returns how many dotted stretches were wiped.
    /// </summary>
    internal static int EraseFocusDots(byte[] px, int w, int h, List<Rectangle>? where = null)
    {
        var lum = new byte[w * h];
        for (int i = 0; i < w * h; i++) lum[i] = (byte)((px[i * 4 + 2] * 77 + px[i * 4 + 1] * 150 + px[i * 4] * 29) >> 8);
        var wipe = new List<(int at, int from)>();
        int stretches = Find(lum, w, h, 1, w, w, h, wipe, where) + Find(lum, w, h, w, 1, h, w, wipe, where);
        // wiped after both directions are looked at: a corner's dots belong to both lines
        foreach (var (at, from) in wipe)
        {
            px[at * 4] = px[from * 4]; px[at * 4 + 1] = px[from * 4 + 1]; px[at * 4 + 2] = px[from * 4 + 2];
        }
        return stretches;
    }

    // dotted stretches along the lines of one direction; their dots' pixels go to `wipe` with the pixel whose colour
    // they take
    private static int Find(byte[] lum, int w, int h, int along, int across, int length, int lines, List<(int at, int from)> wipe, List<Rectangle>? where)
    {
        int found = 0;
        var dots = new List<(int start, int len, int bg)>();
        int strong = 0;
        for (int line = 2; line < lines - 2; line++)
        {
            int Px(int k) => line * across + k * along;
            // the line two pixels off to one side is plain at k: no stroke runs on through the dot
            bool Plain(int k, int side)
            {
                int o = Px(k) + side * 2 * across;
                int before = o - along;
                return Math.Abs(lum[o] - lum[before]) <= DotSame && Math.Abs(lum[o] - lum[o + along]) <= DotSame;
            }
            dots.Clear();
            int lastEnd = -100, pitch = 0;
            void Close()
            {
                // most dots plain on both sides: the tops of "mm" are plain above only, the stems run on below
                if (strong >= DotCount && strong * 4 >= dots.Count * 3
                    && dots[^1].start + dots[^1].len - dots[0].start >= DotSpan)
                {
                    found++;
                    if (where != null)
                    {
                        int a = Px(dots[0].start), b = Px(dots[^1].start + dots[^1].len - 1);
                        where.Add(Rectangle.FromLTRB(a % w, a / w, b % w + 1, b / w + 1));
                    }
                    foreach (var (st, len, bg) in dots)
                        for (int k = st; k < st + len; k++) wipe.Add((Px(k), Px(bg)));
                }
                dots.Clear();
                pitch = 0;
                strong = 0;
            }
            // walk the line: the background is the last plain pixel, a spot what stands out of it
            int bgK = 0, kk = 1;
            while (kk < length - 1)
            {
                int bg = lum[Px(bgK)];
                if (Math.Abs(lum[Px(kk)] - bg) <= DotSame) { bgK = kk++; continue; }
                int st = kk, peak = 0;
                while (kk < length - 1 && Math.Abs(lum[Px(kk)] - bg) > DotSame) { peak = Math.Max(peak, Math.Abs(lum[Px(kk)] - bg)); kk++; }
                int len = kk - st;
                bool dot = len <= 3 && peak > DotContrast && Math.Abs(lum[Px(kk)] - bg) <= DotSame
                           && (Plain(st, -1) || Plain(st, +1));
                bool both = dot && Plain(st, -1) && Plain(st, +1);
                if (!dot) { Close(); bgK = kk++; continue; }
                int step = dots.Count > 0 ? st - dots[^1].start : 0;
                bool steady = dots.Count == 0
                    || step >= 2 && step <= 7 && st - lastEnd <= 5 && Math.Abs(lum[Px(dots[^1].bg)] - bg) <= DotSame
                       && (pitch == 0 || Math.Abs(step - pitch) <= 1);
                if (!steady) Close();
                if (dots.Count == 1 && pitch == 0) pitch = st - dots[0].start;
                dots.Add((st, len, bgK));
                if (both) strong++;
                lastEnd = kk;
            }
            Close();
        }
        return found;
    }
}
