using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Windows.Automation;

namespace TutorialOverlay.Tests;

/// <summary>
/// Where a target really is, asked apart from the overlay. A zoo app reports its own controls (a file it rewrites
/// as they move: the only truth for an app UI Automation knows nothing of — Tk, a drawn UI — and the only one that
/// can say "not on screen" for sure). Any other app: UI Automation, but only about the element right under the drawn
/// frame — is it the named one, and where is it exactly. Never a search of the app's whole tree: asked several times a
/// second, that search loaded Steam's slow UI Automation so much that the overlay's own searches took seconds and came
/// back "not found" — the observer broke what it watched. Each answer is waited for briefly; an app slow to answer is
/// asked again only once it has.
/// </summary>
internal sealed class TargetTruth
{
    private readonly string _process;
    private readonly string? _zooFile;
    private readonly ConcurrentDictionary<string, Task<Rectangle?>> _pending = new(StringComparer.OrdinalIgnoreCase);

    private readonly Func<string, Rectangle?> _drawnFor;
    private readonly ConcurrentDictionary<string, (Rectangle? r, long at)> _asked = new(StringComparer.OrdinalIgnoreCase);
    private const int AskEveryMs = 500;

    public TargetTruth(string process, string? zooFile, Func<string, Rectangle?> drawnFor)
    {
        _process = process;
        _zooFile = zooFile;
        _drawnFor = drawnFor;
    }

    /// <summary>The truth about each name now (names the app does not answer for are left out).</summary>
    public IEnumerable<FrameWatch.Truth> Look(IEnumerable<string> names, long now)
    {
        var want = names.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var zoo = _zooFile != null ? ReadZoo(now) : null;
        foreach (var n in want)
        {
            // the app vouches for the name: where it is, or that it is not on screen. A name it shows twice (two
            // "Low": the box and its open list) is no truth about either
            if (zoo is { } z && z.known.Contains(n))
            {
                if (!z.twice.Contains(n)) yield return new FrameWatch.Truth(z.at, n, z.items.TryGetValue(n, out var zr) ? zr : null, true, "the zoo app's own report");
            }
            else if (Uia(n) is Rectangle r) yield return new FrameWatch.Truth(now, n, r, false, "UI Automation");
        }
    }

    // ---------------------------------------------------------------- the zoo's report

    /// <summary>{"t": unix ms, "known": [names], "items": [{"name", "rect": [x,y,w,h] screen px}]} — what is on screen
    /// now; a known name not among the items is not on screen.</summary>
    private (long at, Dictionary<string, Rectangle> items, HashSet<string> known, HashSet<string> twice)? ReadZoo(long now)
    {
        try
        {
            if (!File.Exists(_zooFile)) return null;
            string text;
            using (var fs = new FileStream(_zooFile!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var rd = new StreamReader(fs)) text = rd.ReadToEnd();
            var o = JsonNode.Parse(text);
            long at = (long?)J.Num(o, "t") ?? 0;
            // a report not rewritten for a while: the app is not answering — no truth rather than an old one
            if (now - at > 1500) return null;
            var items = new Dictionary<string, Rectangle>(StringComparer.OrdinalIgnoreCase);
            var twice = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var known = new HashSet<string>(J.Items(J.Get(o, "known")).Select(k => k?.GetValue<string>() ?? ""), StringComparer.OrdinalIgnoreCase);
            foreach (var it in J.Items(J.Get(o, "items")))
                if (J.Str(it, "name") is string n && J.Get(it, "rect") is JsonArray a && a.Count == 4)
                {
                    var r = new Rectangle((int)(J.AsNum(a[0]) ?? 0), (int)(J.AsNum(a[1]) ?? 0), (int)(J.AsNum(a[2]) ?? 0), (int)(J.AsNum(a[3]) ?? 0));
                    known.Add(n);
                    if (!items.TryAdd(n, r)) twice.Add(n);
                }
            return (at, items, known, twice);
        }
        catch { return null; }
    }

    // ---------------------------------------------------------------- UI Automation


    private Rectangle? Uia(string name)
    {
        if (_pending.TryGetValue(name, out var p))
        {
            if (!p.IsCompleted) return null;
            _pending.TryRemove(name, out _);
            return p.Result;
        }
        var ask = Task.Run(() => UiaNow(name));
        if (ask.Wait(600)) return ask.Result;
        _pending[name] = ask;
        return null;
    }

    private Rectangle? UiaNow(string name)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (_asked.TryGetValue(name, out var was) && now - was.at < AskEveryMs) return was.r;
        Rectangle? res = null;
        try
        {
            // one hit test at the frame's centre, and up to four parents: the named control or nothing
            if (_drawnFor(name) is Rectangle d)
            {
                var pids = Process.GetProcessesByName(_process).Select(x => x.Id).ToHashSet();
                var e = AutomationElement.FromPoint(new System.Windows.Point(d.X + d.Width / 2.0, d.Y + d.Height / 2.0));
                for (int up = 0; e != null && up < 5; up++)
                {
                    var c = e.Current;
                    if (!pids.Contains(c.ProcessId)) break;
                    if (string.Equals(c.Name?.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase) && !c.BoundingRectangle.IsEmpty)
                    {
                        // a window just brought back from the taskbar: Chromium still gives the place it had while
                        // minimised (-32000, -32000) for a moment — no truth, rather than a target off every screen
                        var r = Round(c.BoundingRectangle);
                        if (System.Windows.Forms.SystemInformation.VirtualScreen.IntersectsWith(r)) res = r;
                        break;
                    }
                    e = TreeWalker.ControlViewWalker.GetParent(e);
                }
            }
        }
        catch { res = null; }
        _asked[name] = (res, now);
        return res;
    }

    private static Rectangle Round(System.Windows.Rect r) => new((int)Math.Round(r.X), (int)Math.Round(r.Y), (int)Math.Round(r.Width), (int)Math.Round(r.Height));
}
