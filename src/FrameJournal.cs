using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text.Json.Nodes;

namespace TutorialOverlay;

/// <summary>
/// What the overlay drew for each mark, and why: one entry each time a mark's frame changes place, size or state, with
/// the time to the millisecond and what put it there (the tracker followed the pixels, OCR read it, UIA named the
/// control, a list row...). A test's observer reads it (status with "journal") and sees every frame drawn, not one in
/// each of its polls, and the reason comes with it — a frame that went astray points at the part that moved it.
/// Kept in memory only, a ring of the last entries; costs a comparison per mark per frame.
/// </summary>
internal static class FrameJournal
{
    internal sealed record Entry(long Seq, long At, string Mark, string Name, int Step, string State,
                                 Rectangle? Bounds, Rectangle? Target, string? Why);

    private const int Keep = 6000;
    private static readonly object Gate = new();
    private static readonly Queue<Entry> Ring = new();
    private static readonly Dictionary<string, Entry> Last = new();
    private static long _seq;

    public static long LastSeq { get { lock (Gate) return _seq; } }

    /// <summary>A mark as it is drawn this frame; recorded only when it differs from the last entry for it.</summary>
    public static void Note(string mark, string name, int step, string state, RectangleF? bounds, RectangleF? target, string? why)
    {
        Rectangle? b = bounds is RectangleF bf ? Rectangle.Round(bf) : null, t = target is RectangleF tf && tf.Width > 0 ? Rectangle.Round(tf) : null;
        lock (Gate)
        {
            if (Last.TryGetValue(mark, out var was) && was.State == state && was.Bounds == b && was.Target == t && was.Step == step) return;
            var e = new Entry(++_seq, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), mark, name, step, state, b, t, why);
            Last[mark] = e;
            Ring.Enqueue(e);
            while (Ring.Count > Keep) Ring.Dequeue();
        }
    }

    /// <summary>A mark no longer on the step (the step changed, the lesson ended): its next drawing is new again.</summary>
    public static void Gone(string mark)
    {
        lock (Gate)
        {
            if (!Last.TryGetValue(mark, out var was) || was.State == "gone") return;
            var e = was with { Seq = ++_seq, At = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), State = "gone", Bounds = null, Target = null, Why = null };
            Last[mark] = e;
            Ring.Enqueue(e);
            while (Ring.Count > Keep) Ring.Dequeue();
        }
    }

    public static IEnumerable<string> Known() { lock (Gate) return Last.Keys.ToList(); }

    public static JsonArray Since(long seq)
    {
        lock (Gate)
            return new JsonArray(Ring.Where(e => e.Seq > seq).Select(e => (JsonNode)new JsonObject
            {
                ["seq"] = e.Seq, ["at"] = e.At, ["mark"] = e.Mark, ["name"] = e.Name, ["step"] = e.Step, ["state"] = e.State,
                ["bounds"] = e.Bounds is Rectangle b ? new JsonArray(b.X, b.Y, b.Width, b.Height) : null,
                ["target"] = e.Target is Rectangle t ? new JsonArray(t.X, t.Y, t.Width, t.Height) : null,
                ["why"] = e.Why,
            }).ToArray());
    }
}
