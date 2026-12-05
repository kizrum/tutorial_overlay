using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;

namespace TutorialOverlay;

internal static partial class Finder
{
    /// <summary>
    /// The row a text is in, when it is one of a list's rows: one frame for every row whatever drew the list. An app
    /// that tells UI Automation where its list items are gets a frame across the row; a list drawn by the app itself
    /// (Tk, a drawn UI) has flat rows with no edges, and the frame hugged the words — until the row was selected and
    /// its blue bar gave the pixels an edge, and the frame grew to the row. Told from what was already read and shot:
    /// the lines above and below start where this one does and come at an even pitch. The row: a pitch high, across
    /// the list from its left to its right edge (vertical edges that run past several rows); with no edges seen, as
    /// wide as the column's widest line. Null when the text is not in such a column (a button, a label, a sentence).
    /// All in the picture's coordinates.
    /// </summary>
    internal static Rectangle? ListRow(byte[] g, int w, int h, RectangleF words, List<OcrLine> lines)
    {
        if (words.Height < 4 || lines.Count < 3) return null;
        var c = new PointF(words.X + words.Width / 2, words.Y + words.Height / 2);
        var own = lines.FirstOrDefault(l => { var b = l.Bounds; b.Inflate(2, 2); return b.Contains(c); });
        if (own == null) return null;
        var ob = own.Bounds;
        // the words are the line's start: a row's caption, not words further along a sentence
        if (Math.Abs(words.X - ob.X) > Math.Max(4, ob.Height * 0.5f)) return null;
        float tol = Math.Max(4, ob.Height * 0.4f);
        // the column: lines that start where this one does and are about as tall
        var col = lines.Select(l => l.Bounds)
                       .Where(b => Math.Abs(b.X - ob.X) <= tol && b.Height > ob.Height * 0.6f && b.Height < ob.Height * 1.6f)
                       .OrderBy(b => b.Y).ToList();
        int me = col.FindIndex(b => Math.Abs(b.Y - ob.Y) < 1 && Math.Abs(b.X - ob.X) < 1);
        if (me < 0 || col.Count < 3) return null;
        // an even pitch round it: two gaps that agree (one above and one below, or two on one side at an end)
        float Mid(RectangleF b) => b.Y + b.Height / 2;
        var gaps = new List<float>();
        for (int i = Math.Max(1, me - 2); i <= Math.Min(col.Count - 1, me + 2); i++) gaps.Add(Mid(col[i]) - Mid(col[i - 1]));
        if (gaps.Count < 2) return null;
        gaps.Sort();
        float pitch = gaps[gaps.Count / 2];
        if (pitch < ob.Height * 1.15f || pitch > ob.Height * 3.2f) return null;
        int even = gaps.Count(x => Math.Abs(x - pitch) <= Math.Max(2, pitch * 0.12f));
        if (even < 2) return null;
        // the rows near it, at the pitch: where the list's edges are looked for
        var rows = col.Where(b => Math.Abs(Mid(b) - Mid(ob)) <= pitch * 3.5f).ToList();
        int top = (int)Math.Round(Mid(ob) - pitch / 2), height = (int)Math.Round(pitch);
        int left = (int)Math.Round(rows.Min(b => b.X) - Math.Min(pitch * 0.35f, 12));
        int right = (int)Math.Round(rows.Max(b => b.Right) + Math.Min(pitch * 0.35f, 12));
        if (ListEdge(g, w, h, rows, ob, -1, pitch) is int le) left = le;
        if (ListEdge(g, w, h, rows, ob, +1, pitch) is int re) right = re;
        var row = Rectangle.Intersect(new Rectangle(left, top, right - left, height), new Rectangle(0, 0, w, h));
        return row.Width >= words.Width && row.Height >= words.Height ? row : null;
    }

    /// <summary>
    /// The list's edge left (dir -1) or right (+1) of its rows: the first spot along each row, past the words, where the
    /// background turns (a border, the scroll bar) — taken only where at least two rows agree to 2 px, so a row's own
    /// icon or a wide neighbour's words do not count. Inside the edge, a pixel's gap from it.
    /// </summary>
    private const int ListEdgeContrast = 10;

    private static int? ListEdge(byte[] g, int w, int h, List<RectangleF> rows, RectangleF own, int dir, float pitch)
    {
        int reach = (int)Math.Max(pitch * 1.2f, 30);
        var found = new List<int>();
        foreach (var b in rows)
        {
            int y = (int)Math.Round(b.Y + b.Height / 2);
            if (y < 0 || y >= h) continue;
            // start past this row's words, and past the widest one on the right (a long item reaches further)
            int x0 = dir < 0 ? (int)Math.Floor(Math.Min(b.X, own.X)) - 2 : (int)Math.Ceiling(rows.Max(r => r.Right)) + 2;
            if (x0 < 1 || x0 >= w - 1) continue;
            int bg = g[y * w + x0];
            for (int k = 1; k <= (dir < 0 ? reach : w); k++)
            {
                int x = x0 + dir * k;
                if (x < 0 || x >= w) break;
                // the background turns (a 1 px border is enough: rows that agree on it below rule out a stray pixel).
                // A faint one counts: Tk's list border is light grey on white (under 24 apart) — passed over, the
                // scan ran on through the window's grey to the dark app behind it, and the row came out twice as
                // wide as the list on some reads (on others the scroll bar's thumb stopped it)
                if (Math.Abs(g[y * w + x] - bg) > ListEdgeContrast)
                {
                    found.Add(x - dir);
                    break;
                }
            }
        }
        if (found.Count < 2) return null;
        found.Sort();
        // the place most rows agree on
        var best = found.GroupBy(x => found.Count(y => Math.Abs(y - x) <= 2)).OrderByDescending(gr => gr.Key).First();
        if (best.Key < 2) return null;
        return best.First();
    }
}
