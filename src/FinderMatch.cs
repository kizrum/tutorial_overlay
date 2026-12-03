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

/// <summary>Template matching by pixels: where a template fits a picture best, half size first, then full size around the best few.</summary>
internal static partial class Finder
{
    private const int Candidates = 8, Refine = 3;

    /// <summary>
    /// Best position (full-size pixels) by mean absolute difference (0 = identical … 1 = opposite).
    /// The half-size pass is fast but blurs small differences — "808 Kick" and "808 Snare" buttons score
    /// almost alike, and the 2×2 grid may not line up with the template — so the best few half-size
    /// candidates are compared again at full size, ±3 px around each.
    /// </summary>
    private static (int x, int y, float score) Match(byte[] img, int iw, int ih, Template t, byte[] full, int fw, int fh)
    {
        int mw = iw - t.W + 1, mh = ih - t.H + 1;
        if (mw <= 0 || mh <= 0) return (0, 0, 1f);
        var map = new long[mw * mh];
        unsafe
        {
            fixed (byte* pi = img, pt = t.Px)
                for (int y = 0; y < mh; y++)
                    for (int x = 0; x < mw; x++)
                    {
                        long sad = 0;
                        for (int ty = 0; ty < t.H; ty++) sad += Sad(pi + (y + ty) * iw + x, pt + ty * t.W, t.W);
                        map[y * mw + x] = sad;
                    }
        }

        // the best few half-size positions, at least half a template apart
        var picked = new List<(int x, int y)>();
        var taken = new bool[map.Length];
        int rx = Math.Max(1, t.W / 2), ry = Math.Max(1, t.H / 2);
        for (int k = 0; k < Candidates; k++)
        {
            int bi = -1;
            for (int i = 0; i < map.Length; i++)
                if (!taken[i] && (bi < 0 || map[i] < map[bi])) bi = i;
            if (bi < 0) break;
            int cx = bi % mw, cy = bi / mw;
            picked.Add((cx, cy));
            for (int y = Math.Max(0, cy - ry); y <= Math.Min(mh - 1, cy + ry); y++)
                for (int x = Math.Max(0, cx - rx); x <= Math.Min(mw - 1, cx + rx); x++) taken[y * mw + x] = true;
        }

        // full-size comparison around each candidate
        long best = long.MaxValue;
        int bx = 0, by = 0;
        unsafe
        {
            fixed (byte* pf = full, ptf = t.Full)
                foreach (var (cx, cy) in picked)
                    for (int y = Math.Max(0, cy * 2 - Refine); y <= Math.Min(fh - t.FH, cy * 2 + Refine); y++)
                        for (int x = Math.Max(0, cx * 2 - Refine); x <= Math.Min(fw - t.FW, cx * 2 + Refine); x++)
                        {
                            long sad = 0;
                            for (int ty = 0; ty < t.FH && sad < best; ty++) sad += Sad(pf + (y + ty) * fw + x, ptf + ty * t.FW, t.FW);
                            if (sad < best) { best = sad; bx = x; by = y; }
                        }
        }
        long n = (long)t.FW * t.FH;
        return (bx, by, best == long.MaxValue ? 1f : (float)(best / (double)(n * 255)));
    }

    /// <summary>
    /// Every candidate the search weighs, each refined on its own and scored (0 identical … 1 opposite), best first:
    /// how much worse the runner-up is tells whether a template is unique in the picture (anchor_at).
    /// </summary>
    internal static List<(int x, int y, float score)> MatchRanked(Bitmap picture, Template t, int candidates = Candidates)
    {
        var img = Template.Gray(picture, out int iw, out int ih);
        var full = Template.GrayFull(picture);
        int fw = picture.Width, fh = picture.Height;
        int mw = iw - t.W + 1, mh = ih - t.H + 1;
        var res = new List<(int x, int y, float score)>();
        if (mw <= 0 || mh <= 0) return res;
        var map = new long[mw * mh];
        unsafe
        {
            fixed (byte* pi = img, pt = t.Px)
                for (int y = 0; y < mh; y++)
                    for (int x = 0; x < mw; x++)
                    {
                        long sad = 0;
                        for (int ty = 0; ty < t.H; ty++) sad += Sad(pi + (y + ty) * iw + x, pt + ty * t.W, t.W);
                        map[y * mw + x] = sad;
                    }
        }
        var taken = new bool[map.Length];
        int rx = Math.Max(1, t.W / 2), ry = Math.Max(1, t.H / 2);
        long n = (long)t.FW * t.FH;
        for (int k = 0; k < candidates; k++)
        {
            int bi = -1;
            for (int i = 0; i < map.Length; i++)
                if (!taken[i] && (bi < 0 || map[i] < map[bi])) bi = i;
            if (bi < 0) break;
            int cx = bi % mw, cy = bi / mw;
            for (int y = Math.Max(0, cy - ry); y <= Math.Min(mh - 1, cy + ry); y++)
                for (int x = Math.Max(0, cx - rx); x <= Math.Min(mw - 1, cx + rx); x++) taken[y * mw + x] = true;
            long best = long.MaxValue;
            int bx = 0, by = 0;
            unsafe
            {
                fixed (byte* pf = full, ptf = t.Full)
                    for (int y = Math.Max(0, cy * 2 - Refine); y <= Math.Min(fh - t.FH, cy * 2 + Refine); y++)
                        for (int x = Math.Max(0, cx * 2 - Refine); x <= Math.Min(fw - t.FW, cx * 2 + Refine); x++)
                        {
                            long sad = 0;
                            for (int ty = 0; ty < t.FH && sad < best; ty++) sad += Sad(pf + (y + ty) * fw + x, ptf + ty * t.FW, t.FW);
                            if (sad < best) { best = sad; bx = x; by = y; }
                        }
            }
            res.Add((bx, by, best == long.MaxValue ? 1f : (float)(best / (double)(n * 255))));
        }
        return res.OrderBy(c => c.score).ToList();
    }

    /// <summary>
    /// Sum of absolute differences of n bytes. PSADBW sums 16 byte differences in one instruction, which makes the
    /// template search several times faster than a byte at a time; the result is exactly the same.
    /// </summary>
    internal static unsafe long Sad(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        if (a.Length != b.Length) throw new ArgumentException("lengths differ");
        fixed (byte* pa = a, pb = b) return Sad(pa, pb, a.Length);
    }

    internal static unsafe long Sad(byte* a, byte* b, int n)
    {
        int i = 0;
        long s = 0;
        if (Sse2.IsSupported)
        {
            var acc = Vector128<ulong>.Zero;
            for (; i + 16 <= n; i += 16)
                acc = Sse2.Add(acc, Sse2.SumAbsoluteDifferences(Sse2.LoadVector128(a + i), Sse2.LoadVector128(b + i)).AsUInt64());
            if (i + 8 <= n)
            {
                // the upper halves load as zero on both sides, so they add nothing
                var va = Sse2.LoadScalarVector128((ulong*)(a + i)).AsByte();
                var vb = Sse2.LoadScalarVector128((ulong*)(b + i)).AsByte();
                acc = Sse2.Add(acc, Sse2.SumAbsoluteDifferences(va, vb).AsUInt64());
                i += 8;
            }
            s = (long)(acc.GetElement(0) + acc.GetElement(1));
        }
        for (; i < n; i++) s += Math.Abs(a[i] - b[i]);
        return s;
    }
}
