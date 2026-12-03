using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Linq;
using System.Windows.Forms;

namespace TutorialOverlay;

/// <summary>The mascot's props: the plate of keys it presses, sparkles and the thinking dots.</summary>
internal sealed partial class MascotWindow
{
    private static readonly Font KeyFont = new("Consolas", 25, FontStyle.Bold, GraphicsUnit.Pixel);
    private const float KeyCycle = 2.2f;          // s: press the keys one by one, hold the chord, let go, rest

    /// <summary>The chord's keys in pressing order: modifiers first, then the key.</summary>
    internal static string[] CapLabels(Chord c) =>
        TutorialOverlay.Keys.FormatMods(c.Mods).Split('+', StringSplitOptions.RemoveEmptyEntries)
            .Append(TutorialOverlay.Keys.KeyName(c.Vk)).ToArray();

    private static float CapDownAt(int i) => 0.25f + i * 0.22f;     // when key i goes down in the cycle
    private static float AllUpAt(int n) => CapDownAt(n - 1) + 0.45f;

    /// <summary>Is the user holding this key of the chord down right now?</summary>
    private static bool Held(Chord c, int i, int n)
    {
        if (i == n - 1) return (Native.GetAsyncKeyState((int)c.Vk) & 0x8000) != 0;
        var mods = new List<int>();
        if ((c.Mods & Native.MOD_CONTROL) != 0) mods.Add(0x11);
        if ((c.Mods & Native.MOD_ALT) != 0) mods.Add(0x12);
        if ((c.Mods & Native.MOD_SHIFT) != 0) mods.Add(0x10);
        if ((c.Mods & Native.MOD_WIN) != 0) mods.Add(0x5B);
        if (i >= mods.Count) return false;
        bool down = (Native.GetAsyncKeyState(mods[i]) & 0x8000) != 0;
        if (mods[i] == 0x5B) down |= (Native.GetAsyncKeyState(0x5C) & 0x8000) != 0;
        return down;
    }

    /// <summary>
    /// The plate over its head, in design units from <paramref name="top"/>: one key cap per key of the chord
    /// (Ctrl, Shift, P), pressed one after another the way the chord is pressed. A key the user holds down lights up,
    /// so what is still missing shows. Never wider than the hands' reach (240); drawn the right way round when the
    /// figure is mirrored.
    /// </summary>
    private static void DrawKeyPlate(Graphics g, Chord chord, float top, bool flip, float phase, Func<int, int> a)
    {
        var labels = CapLabels(chord);
        int n = labels.Length;
        const float capH = 38, side = 5, gap = 6, pad = 7;
        var widths = labels.Select(l => Math.Max(capH, g.MeasureString(l, KeyFont).Width + 10)).ToArray();
        float inner = widths.Sum() + gap * (n - 1), plateW = inner + 2 * pad, plateH = capH + side + 2 * pad;
        float fit = Math.Min(1, 240 / plateW);

        var st = g.Save();
        if (flip) { g.TranslateTransform(260, 0); g.ScaleTransform(-1, 1); }
        g.TranslateTransform(130, top);
        g.ScaleTransform(fit, fit);
        var plate = new RectangleF(-plateW / 2, 0, plateW, plateH);
        using (var path = Theme.Rounded(plate, 9))
        {
            using (var b = new SolidBrush(Color.FromArgb(a(255), Track))) g.FillPath(b, path);
            using var pen = new Pen(Color.FromArgb(a(255), Palette.Accent), 2.5f);
            g.DrawPath(pen, path);
        }
        using var sideB = new SolidBrush(Color.FromArgb(a(255), Rim));
        using var faceB = new SolidBrush(Color.FromArgb(a(255), 240, 242, 247));
        using var litB = new SolidBrush(Color.FromArgb(a(255), Palette.Accent));
        using var inkB = new SolidBrush(Color.FromArgb(a(255), 32, 35, 44));
        using var litInk = new SolidBrush(Color.FromArgb(a(255), 255, 255, 255));
        using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
        float x = -inner / 2;
        for (int i = 0; i < n; i++)
        {
            bool held = Held(chord, i, n);
            bool down = held || (phase >= CapDownAt(i) && phase < AllUpAt(n));
            float dy = down ? side - 1 : 0;
            var face = new RectangleF(x, pad + dy, widths[i], capH);
            using (var sp = Theme.Rounded(new RectangleF(x, pad + side, widths[i], capH), 7)) g.FillPath(sideB, sp);
            using (var fp = Theme.Rounded(face, 7)) g.FillPath(held ? litB : faceB, fp);
            g.DrawString(labels[i], KeyFont, held ? litInk : inkB, face, sf);
            x += widths[i] + gap;
        }
        g.Restore(st);
    }

    private static void DrawSparkles(Graphics g, float t, Func<int, int> a)
    {
        var spots = new[] { (new PointF(40, 50), Palette.Warn, 0f), (new PointF(222, 44), Palette.Success, 0.33f), (new PointF(236, 150), Palette.Accent, 0.66f) };
        foreach (var (c, col, off) in spots)
        {
            float p = (t / 0.9f + off) % 1, sz = 6 + 10 * p;
            using var b = new SolidBrush(Color.FromArgb(a((int)(255 * (1 - p))), col));
            g.FillPolygon(b, new[]
            {
                new PointF(c.X, c.Y - sz), new PointF(c.X + sz * 0.3f, c.Y - sz * 0.3f), new PointF(c.X + sz, c.Y),
                new PointF(c.X + sz * 0.3f, c.Y + sz * 0.3f), new PointF(c.X, c.Y + sz), new PointF(c.X - sz * 0.3f, c.Y + sz * 0.3f),
                new PointF(c.X - sz, c.Y), new PointF(c.X - sz * 0.3f, c.Y - sz * 0.3f),
            });
        }
    }

    private static void DrawThinkDots(Graphics g, float t, Func<int, int> a)
    {
        var purple = Palette.Named["purple"];
        var dots = new[] { (206f, 58f, 7f), (226f, 40f, 9f), (244f, 20f, 11f) };
        for (int i = 0; i < dots.Length; i++)
        {
            float p = 0.15f + 0.85f * (0.5f + 0.5f * MathF.Sin((t - i * 0.2f) * MathF.PI * 2 / 1.2f));
            using var b = new SolidBrush(Color.FromArgb(a((int)(255 * p)), purple));
            var (x, y, r) = dots[i];
            g.FillEllipse(b, x - r, y - r, 2 * r, 2 * r);
        }
    }
}
