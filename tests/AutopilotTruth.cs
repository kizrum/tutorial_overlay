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
/// can say "not on screen" for sure). Any other app: UI Automation, asked by the target's name in the app's own
/// windows. Each answer is waited for briefly; an app slow to answer is asked again only once it has.
/// </summary>
internal sealed class TargetTruth
{
    private readonly string _process;
    private readonly string? _zooFile;
    private readonly ConcurrentDictionary<string, (AutomationElement el, DateTime at)> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Task<Rectangle?>> _pending = new(StringComparer.OrdinalIgnoreCase);

    public TargetTruth(string process, string? zooFile)
    {
        _process = process;
        _zooFile = zooFile;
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

    private static readonly HashSet<string> Clickable = new()
    {
        "Button", "MenuItem", "ListItem", "CheckBox", "RadioButton", "TabItem", "TreeItem", "Hyperlink", "ComboBox", "Edit", "SplitButton", "DataItem",
    };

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
        try
        {
            if (_cache.TryGetValue(name, out var c) && (DateTime.UtcNow - c.at).TotalSeconds < 2)
            {
                try
                {
                    if (c.el.Current.IsOffscreen) return null;
                    var b = c.el.Current.BoundingRectangle;
                    if (!b.IsEmpty && b.Width > 0) return Round(b);
                }
                catch { }
                _cache.TryRemove(name, out _);
            }
            var pids = Process.GetProcessesByName(_process).Select(x => x.Id).ToHashSet();
            if (pids.Count == 0) return null;
            var found = new List<(AutomationElement el, System.Windows.Rect r, string type)>();
            var byName = new PropertyCondition(AutomationElement.NameProperty, name, PropertyConditionFlags.IgnoreCase);
            foreach (AutomationElement w in AutomationElement.RootElement.FindAll(TreeScope.Children, System.Windows.Automation.Condition.TrueCondition))
            {
                int pid;
                try { pid = w.Current.ProcessId; } catch { continue; }
                if (!pids.Contains(pid)) continue;
                foreach (AutomationElement e in w.FindAll(TreeScope.Descendants, byName))
                {
                    try
                    {
                        if (e.Current.IsOffscreen) continue;
                        var b = e.Current.BoundingRectangle;
                        if (b.IsEmpty || b.Width <= 0) continue;
                        found.Add((e, b, e.Current.ControlType.ProgrammaticName.Replace("ControlType.", "")));
                    }
                    catch { }
                }
            }
            // the control, not the words inside it (a WPF menu item holds a Text of its name)
            var controls = found.Where(f => Clickable.Contains(f.type)).ToList();
            var pick = controls.Count > 0 ? controls : found;
            if (pick.Count == 0) return null;
            // one thing of that name, or ones inside each other: the outermost; two apart: no truth about either
            var outer = pick.OrderByDescending(f => f.r.Width * f.r.Height).First();
            if (pick.Any(f => !outer.r.Contains(f.r))) return null;
            _cache[name] = (outer.el, DateTime.UtcNow);
            return Round(outer.r);
        }
        catch { return null; }
    }

    private static Rectangle Round(System.Windows.Rect r) => new((int)Math.Round(r.X), (int)Math.Round(r.Y), (int)Math.Round(r.Width), (int)Math.Round(r.Height));
}
