using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Automation;

namespace TutorialOverlay;

/// <summary>
/// Modal dialogs drawn inside an app's own window — WinUI's ContentDialog (Notepad's "Cannot find the file", "Save
/// changes?"), which is no window of its own. The window checks never saw one: the lesson went on under it, a click
/// on the menu behind it counted as a hit although the app swallowed it, and the next step's item never appeared.
/// Looked for off the frame loop with UI Automation, only in the XAML content of the lesson's app windows, a few
/// times a second.
/// </summary>
internal static class InWindowDialogs
{
    /// <summary>A modal dialog in a window: its title, its box on screen, its dismiss button (ContentDialog's CloseButton).</summary>
    internal sealed record Found(string Title, Rectangle Frame, RectangleF? Close, DateTime Since);

    private static volatile IntPtr[] _watched = Array.Empty<IntPtr>();
    private static readonly ConcurrentDictionary<IntPtr, Found> Seen = new();
    private static readonly ConcurrentDictionary<IntPtr, bool> Probed = new();
    private static readonly AutoResetEvent Wake = new(false);
    private static Thread? _thread;
    private const int IntervalMs = 400;

    // the child windows XAML content lives in: WinUI 3 (Notepad, Paint), XAML islands, a UWP app's core window
    private static readonly string[] XamlHosts =
    {
        "Microsoft.UI.Content.DesktopChildSiteBridge", "Windows.UI.Composition.DesktopWindowContentBridge", "Windows.UI.Core.CoreWindow",
    };

    /// <summary>The app windows to keep an eye on (the step's); cheap when they did not change.</summary>
    public static void Watch(IEnumerable<IntPtr> roots)
    {
        var now = roots.Where(r => r != IntPtr.Zero).Distinct().OrderBy(r => r.ToInt64()).ToArray();
        if (now.SequenceEqual(_watched)) return;
        _watched = now;
        foreach (var k in Seen.Keys.Where(k => !now.Contains(k)).ToList()) Seen.TryRemove(k, out _);
        foreach (var k in Probed.Keys.Where(k => !now.Contains(k)).ToList()) Probed.TryRemove(k, out _);
        if (now.Length > 0 && _thread == null)
        {
            _thread = new Thread(Loop) { IsBackground = true, Name = "in-window-dialogs", Priority = ThreadPriority.BelowNormal };
            _thread.SetApartmentState(ApartmentState.MTA);
            _thread.Start();
        }
        Wake.Set();
    }

    /// <summary>The modal dialog open in <paramref name="root"/>, if any.</summary>
    public static Found? Get(IntPtr root) => Seen.TryGetValue(root, out var f) ? f : null;

    /// <summary>Whether <paramref name="root"/> has been looked at since it was first watched (until then: unknown).</summary>
    public static bool Known(IntPtr root) => Probed.ContainsKey(root);

    private static void Loop()
    {
        while (true)
        {
            foreach (var root in _watched)
            {
                try
                {
                    var f = Native.IsWindow(root) ? Probe(root) : null;
                    if (f == null) Seen.TryRemove(root, out _);
                    else Seen[root] = Seen.TryGetValue(root, out var was) && was.Title == f.Title ? f with { Since = was.Since } : f;
                }
                catch (Exception e) { Log.Debug("in-window dialog: " + e.Message); }
                if (_watched.Contains(root)) Probed[root] = true;
            }
            Wake.WaitOne(IntervalMs);
        }
    }

    private static Found? Probe(IntPtr root)
    {
        var isDialog = new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Window),
            new PropertyCondition(AutomationElement.IsWindowPatternAvailableProperty, true));
        foreach (var host in XamlChildren(root))
        {
            AutomationElement hostEl;
            try { hostEl = AutomationElement.FromHandle(host); } catch { continue; }
            foreach (AutomationElement w in hostEl.FindAll(TreeScope.Descendants, isDialog))
            {
                if (w.GetCurrentPropertyValue(WindowPattern.IsModalProperty) is not true) continue;
                // the popup itself spans the whole window (its smoke layer): the dialog's box is what it holds
                var walker = TreeWalker.ControlViewWalker;
                RectangleF box = RectangleF.Empty;
                RectangleF? close = null;
                for (var c = walker.GetFirstChild(w); c != null; c = walker.GetNextSibling(c))
                {
                    var r = c.Current.BoundingRectangle;
                    if (r.IsEmpty || double.IsInfinity(r.Width)) continue;
                    var rf = new RectangleF((float)r.X, (float)r.Y, (float)r.Width, (float)r.Height);
                    box = box.IsEmpty ? rf : RectangleF.Union(box, rf);
                    if (c.Current.ControlType == ControlType.Button && c.Current.AutomationId == "CloseButton") close = rf;
                }
                if (box.IsEmpty) continue;
                // the dialog's own padding round its content and buttons (24 px at 100 %)
                float k = Native.ScaleAt(new PointF(box.X + box.Width / 2, box.Y + box.Height / 2));
                box.Inflate(24 * k, 24 * k);
                string title = w.Current.Name ?? "";
                if (title.Length == 0) title = Native.WindowTitle(root);
                return new Found(title, Rectangle.Round(box), close, DateTime.UtcNow);
            }
        }
        return null;
    }

    private static IEnumerable<IntPtr> XamlChildren(IntPtr root)
    {
        foreach (var cls in XamlHosts)
            for (var h = FindWindowEx(root, IntPtr.Zero, cls, null); h != IntPtr.Zero; h = FindWindowEx(root, h, cls, null))
                yield return h;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string? title);
}
