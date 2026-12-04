using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Linq;

namespace TutorialOverlay;

/// <summary>
/// Whether a click opened something: the app's own pixels around the clicked target before and after it. A menu or a
/// window drawn inside the app (Blender's Add menu) changes a large part of that area; a click the app spent on
/// something else (closing Blender's splash) changes nothing there, or no more than the button's hover light or a
/// tooltip.
/// </summary>
internal static class ClickEffect
{
    /// <summary>A picture of the app around a target: the window's own pixels (no overlay drawings in it).</summary>
    internal sealed class Shot : IDisposable
    {
        public required Bitmap Bmp;
        public required Rectangle Area;      // screen rectangle the picture covers
        public required IntPtr Root;
        public required DateTime At;
        public Rectangle Ignore;             // the target itself, in the picture's own coordinates
        public int[] Pids = Array.Empty<int>();
        public float Scale = 1;
        /// <summary>Top-level windows over the area when it was pictured, of any process.</summary>
        public System.Collections.Generic.HashSet<IntPtr> Near = new();
        public Shot CloneShot() => new() { Bmp = (Bitmap)Bmp.Clone(), Area = Area, Root = Root, At = At, Ignore = Ignore, Pids = Pids, Scale = Scale, Near = Near };
        public void Dispose() => Bmp.Dispose();
    }

    /// <summary>How far around the target the picture reaches, in logical pixels: a menu opens next to what opens it.</summary>
    public const int ReachPx = 420;

    /// <summary>The least that counts as "opened", in logical pixels: a three-item menu; a tooltip or a hover light is less.</summary>
    public const int OpenedPx = 16000;

    /// <summary>
    /// A pixel that changed by more than this (any channel) changed. Dark menus on dark apps differ little (Blender's
    /// menu ~24 on a viewport of ~61); the window's own print has no noise to rise above.
    /// </summary>
    private const int ChangedBy = 18;

    /// <summary>The area pictured for a target at <paramref name="target"/>, inside its window's <paramref name="win"/>.</summary>
    public static Rectangle AreaAround(RectangleF target, Rectangle win, float scale)
    {
        int r = (int)(ReachPx * scale);
        var a = Rectangle.FromLTRB((int)target.Left - r, (int)target.Top - r, (int)target.Right + r, (int)target.Bottom + r);
        return Rectangle.Intersect(a, win);
    }

    public static Shot? Take(IntPtr root, Rectangle area, int maxAgeMs)
    {
        if (area.Width < 8 || area.Height < 8) return null;
        var at = DateTime.UtcNow;
        var bmp = ScreenCapture.CaptureWindow(root, area, maxAgeMs);
        if (bmp == null) return null;
        if (bmp.Width != area.Width || bmp.Height != area.Height) { bmp.Dispose(); return null; }
        // a reused print is up to maxAgeMs old: counted as that old, so it is never taken for one after the click
        return new Shot { Bmp = bmp, Area = area, Root = root, At = maxAgeMs > 0 ? at.AddMilliseconds(-maxAgeMs) : at, Near = WindowsOver(area, root) };
    }

    /// <summary>The visible top-level windows over <paramref name="area"/> other than <paramref name="root"/> (a tooltip is no menu).</summary>
    public static System.Collections.Generic.HashSet<IntPtr> WindowsOver(Rectangle area, IntPtr root)
    {
        var set = new System.Collections.Generic.HashSet<IntPtr>();
        foreach (var w in Resolver.EnumTopWindows())
            if (w.Hwnd != root && !w.Class.Contains("tooltip", StringComparison.OrdinalIgnoreCase) && w.Frame.Width > 1 && w.Frame.Height > 1 && w.Frame.IntersectsWith(area)) set.Add(w.Hwnd);
        return set;
    }

    /// <summary>
    /// A window that came up over the area since <paramref name="before"/> was pictured: the menu or list the click
    /// opened, whichever process draws it (a drop-down of a web page is a window of the browser's own process).
    /// </summary>
    public static bool NewWindowOver(Shot before) => WindowsOver(before.Area, before.Root).Any(h => !before.Near.Contains(h));

    /// <summary>
    /// Changed pixels between two pictures of the same area, the target itself (its hover light, its pressed look)
    /// left out. Every second pixel each way is looked at, counted for four.
    /// </summary>
    public static long Changed(Bitmap before, Bitmap after, Rectangle ignore)
    {
        if (ReferenceEquals(before, after)) return 0;
        if (before.Width != after.Width || before.Height != after.Height) return long.MaxValue;
        int w = before.Width, h = before.Height;
        var r = new Rectangle(0, 0, w, h);
        var a = before.LockBits(r, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        var b = after.LockBits(r, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        long n = 0;
        try
        {
            unsafe
            {
                for (int y = 0; y < h; y += 2)
                {
                    byte* pa = (byte*)a.Scan0 + y * a.Stride, pb = (byte*)b.Scan0 + y * b.Stride;
                    for (int x = 0; x < w; x += 2)
                    {
                        if (ignore.Contains(x, y)) continue;
                        int i = x * 4;
                        if (Math.Abs(pa[i] - pb[i]) > ChangedBy || Math.Abs(pa[i + 1] - pb[i + 1]) > ChangedBy || Math.Abs(pa[i + 2] - pb[i + 2]) > ChangedBy) n += 4;
                    }
                }
            }
        }
        finally { before.UnlockBits(a); after.UnlockBits(b); }
        return n;
    }

    private const int Cell = 16;

    /// <summary>
    /// Changed pixels joined to the target: a menu opens against what opens it (Blender's Add menu right under Add).
    /// The area is cut into 16 px cells; a cell changed when an eighth of it did; from the cells around the target,
    /// changed cells are followed to their neighbours (one cell's gap is bridged: a menu's border, a line of text).
    /// A window that closed elsewhere in the area (Blender's splash, which the click shut) is not joined to it.
    /// </summary>
    public static long ChangedNear(Bitmap before, Bitmap after, Rectangle ignore, float scale)
    {
        if (ReferenceEquals(before, after)) return 0;
        if (before.Width != after.Width || before.Height != after.Height) return long.MaxValue;
        int w = before.Width, h = before.Height, cw = (w + Cell - 1) / Cell, ch = (h + Cell - 1) / Cell;
        var counts = new int[cw, ch];
        var r = new Rectangle(0, 0, w, h);
        var a = before.LockBits(r, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        var b = after.LockBits(r, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            unsafe
            {
                for (int y = 0; y < h; y += 2)
                {
                    byte* pa = (byte*)a.Scan0 + y * a.Stride, pb = (byte*)b.Scan0 + y * b.Stride;
                    for (int x = 0; x < w; x += 2)
                    {
                        if (ignore.Contains(x, y)) continue;
                        int i = x * 4;
                        if (Math.Abs(pa[i] - pb[i]) > ChangedBy || Math.Abs(pa[i + 1] - pb[i + 1]) > ChangedBy || Math.Abs(pa[i + 2] - pb[i + 2]) > ChangedBy) counts[x / Cell, y / Cell]++;
                    }
                }
            }
        }
        finally { before.UnlockBits(a); after.UnlockBits(b); }
        const int samples = Cell / 2 * (Cell / 2);
        bool On(int cx, int cy) => counts[cx, cy] * 8 >= samples;
        // seeds: changed cells within a short reach of the target
        var near = Rectangle.Inflate(ignore, (int)(24 * scale), (int)(24 * scale));
        var seen = new bool[cw, ch];
        var queue = new System.Collections.Generic.Queue<(int, int)>();
        for (int cx = Math.Max(0, near.Left / Cell); cx <= Math.Min(cw - 1, (near.Right - 1) / Cell); cx++)
            for (int cy = Math.Max(0, near.Top / Cell); cy <= Math.Min(ch - 1, (near.Bottom - 1) / Cell); cy++)
                if (On(cx, cy)) { seen[cx, cy] = true; queue.Enqueue((cx, cy)); }
        long n = 0;
        while (queue.Count > 0)
        {
            var (cx, cy) = queue.Dequeue();
            n += counts[cx, cy] * 4L;
            for (int dx = -2; dx <= 2; dx++)
                for (int dy = -2; dy <= 2; dy++)
                {
                    int nx = cx + dx, ny = cy + dy;
                    if (nx < 0 || ny < 0 || nx >= cw || ny >= ch || seen[nx, ny] || !On(nx, ny)) continue;
                    seen[nx, ny] = true;
                    queue.Enqueue((nx, ny));
                }
        }
        return n;
    }

    /// <summary>Whether that many changed pixels mean something opened, at the monitor's <paramref name="scale"/>.</summary>
    public static bool Opened(long changed, float scale) => changed >= (long)(OpenedPx * scale * scale);
}
