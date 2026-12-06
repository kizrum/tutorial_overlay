using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;

namespace TutorialOverlay.Tests;

/// <summary>
/// The observer's own eyes: ten times a second, a small picture of the screen round each frame the overlay draws
/// (taken by the test, not the server — what a person sees, the overlay included). The last few seconds are kept;
/// a finding gets a strip of them, before and after, so what went wrong is seen, not only told.
/// </summary>
internal sealed class Eyes : IDisposable
{
    private const int Keep = 30;           // 3 s at 10 a second
    private const int Margin = 24;
    private readonly Func<List<(string mark, Rectangle r)>> _where;
    private readonly Thread _thread;
    private volatile bool _stop;
    private readonly object _gate = new();
    private readonly Dictionary<string, LinkedList<(long at, Bitmap bmp)>> _ring = new();

    public Eyes(Func<List<(string mark, Rectangle r)>> where)
    {
        _where = where;
        _thread = new Thread(Loop) { IsBackground = true, Name = "observer's eyes" };
        _thread.Start();
    }

    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private void Loop()
    {
        var screen = SystemInformation.VirtualScreen;
        while (!_stop)
        {
            var t0 = Environment.TickCount64;
            List<(string mark, Rectangle r)> marks;
            try { marks = _where(); } catch { marks = new(); }
            foreach (var (mark, r) in marks)
            {
                var g = Rectangle.Intersect(Rectangle.Inflate(r, Margin, Margin), screen);
                if (g.Width < 4 || g.Height < 4) continue;
                if (g.Width > 900) g.Width = 900;
                if (g.Height > 500) g.Height = 500;
                try
                {
                    var bmp = new Bitmap(g.Width, g.Height, PixelFormat.Format24bppRgb);
                    using (var gr = Graphics.FromImage(bmp))
                        gr.CopyFromScreen(g.Location, Point.Empty, g.Size, CopyPixelOperation.SourceCopy | CopyPixelOperation.CaptureBlt);
                    lock (_gate)
                    {
                        if (!_ring.TryGetValue(mark, out var q)) _ring[mark] = q = new();
                        q.AddLast((Now, bmp));
                        while (q.Count > Keep) { q.First!.Value.bmp.Dispose(); q.RemoveFirst(); }
                    }
                }
                catch { }
            }
            int took = (int)(Environment.TickCount64 - t0);
            Thread.Sleep(Math.Max(10, 100 - took));
        }
    }

    /// <summary>A strip of what was seen round the mark from 1.5 s before to 1 s after <paramref name="at"/> (up to 8
    /// pictures, each with its time), saved as a PNG; null if nothing was seen.</summary>
    public string? Strip(string mark, long at, string dir, string name)
    {
        List<(long at, Bitmap bmp)> pick;
        lock (_gate)
        {
            if (!_ring.TryGetValue(mark, out var q)) return null;
            var span = q.Where(x => x.at >= at - 1500 && x.at <= at + 1000).ToList();
            if (span.Count == 0) return null;
            int n = Math.Min(8, span.Count);
            pick = Enumerable.Range(0, n).Select(i => span[i * (span.Count - 1) / Math.Max(1, n - 1)]).Distinct()
                .Select(x => (x.at, (Bitmap)x.bmp.Clone())).ToList();
        }
        try
        {
            int w = pick.Max(p => p.bmp.Width), h = pick.Max(p => p.bmp.Height), label = 22;
            // two rows when the pictures are wide
            int perRow = w > 450 ? 4 : 8, rows = (pick.Count + perRow - 1) / perRow;
            using var strip = new Bitmap(Math.Min(pick.Count, perRow) * (w + 6), rows * (h + label + 6), PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(strip))
            using (var font = new Font("Segoe UI", 11, GraphicsUnit.Pixel))
            {
                g.Clear(Color.FromArgb(32, 32, 32));
                for (int i = 0; i < pick.Count; i++)
                {
                    int x = i % perRow * (w + 6), y = i / perRow * (h + label + 6);
                    long d = pick[i].at - at;
                    using var b = new SolidBrush(d < 0 ? Color.LightGray : d == 0 ? Color.Gold : Color.LightSkyBlue);
                    g.DrawString($"{(d >= 0 ? "+" : "")}{d} ms", font, b, x + 2, y + 3);
                    g.DrawImage(pick[i].bmp, x, y + label);
                }
            }
            var file = name + ".png";
            strip.Save(Path.Combine(dir, file), ImageFormat.Png);
            return file;
        }
        catch { return null; }
        finally { foreach (var p in pick) p.bmp.Dispose(); }
    }

    public void Dispose()
    {
        _stop = true;
        _thread.Join(1000);
        lock (_gate)
        {
            foreach (var q in _ring.Values) foreach (var x in q) x.bmp.Dispose();
            _ring.Clear();
        }
    }
}
