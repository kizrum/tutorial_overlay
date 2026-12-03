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

/// <summary>A small grayscale picture of a piece of UI (e.g. the "C5" label of a piano roll keyboard).</summary>
internal sealed class Template
{
    public int W, H;
    public byte[] Px = Array.Empty<byte>();   // grayscale, row-major, 2x downscaled — for the fast coarse pass
    public int FW, FH;
    public byte[] Full = Array.Empty<byte>(); // grayscale at full size — to pick between look-alike candidates

    public static Template From(Bitmap b) => new()
    {
        W = b.Width / 2, H = b.Height / 2, Px = Gray(b, out _, out _),
        FW = b.Width, FH = b.Height, Full = GrayFull(b),
    };

    public static byte[] GrayFull(Bitmap b)
    {
        int w = b.Width, h = b.Height;
        var res = new byte[w * h];
        var data = b.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            unsafe
            {
                for (int y = 0; y < h; y++)
                {
                    byte* row = (byte*)data.Scan0 + y * data.Stride;
                    for (int x = 0; x < w; x++, row += 4) res[y * w + x] = (byte)((row[2] * 77 + row[1] * 150 + row[0] * 29) >> 8);
                }
            }
        }
        finally { b.UnlockBits(data); }
        return res;
    }

    /// <summary>2x2-averaged grayscale (halves the work, smooths anti-aliasing differences).</summary>
    public static byte[] Gray(Bitmap b, out int w, out int h)
    {
        w = b.Width / 2; h = b.Height / 2;
        var res = new byte[Math.Max(0, w * h)];
        var data = b.LockBits(new Rectangle(0, 0, b.Width, b.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            unsafe
            {
                byte* p0 = (byte*)data.Scan0;
                int stride = data.Stride;
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                    {
                        int sum = 0;
                        for (int dy = 0; dy < 2; dy++)
                        {
                            byte* row = p0 + (2 * y + dy) * stride + 2 * x * 4;
                            for (int dx = 0; dx < 2; dx++)
                            {
                                byte* px = row + dx * 4;
                                sum += (px[2] * 77 + px[1] * 150 + px[0] * 29) >> 8;
                            }
                        }
                        res[y * w + x] = (byte)(sum / 4);
                    }
            }
        }
        finally { b.UnlockBits(data); }
        return res;
    }
}
