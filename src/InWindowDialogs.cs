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
/// Modal dialogs drawn inside an app's own window — no window of their own, so the window checks never saw one: the
/// lesson went on under it, a click on the menu behind it counted as a hit although the app swallowed it, and the next
/// step's item never appeared. UI Automation reports them as a modal Window element, found two ways, off the frame loop:
/// <list type="bullet">
/// <item>WinUI's ContentDialog (Notepad's "Cannot find the file", "Save changes?"): looked for in the XAML content of
/// the lesson's app windows, a few times a second — a small tree, a cheap search.</item>
/// <item>Any toolkit, a web page's &lt;dialog&gt; or role="dialog" aria-modal (Chromium, Electron: Steam, Discord, VS
/// Code): a modal dialog takes the keyboard focus, so each focus change is walked up its parents. Searching a Chromium
/// tree instead took 200-260 ms a pass in VS Code; the walk takes a few.</item>
/// </list>
/// A dialog drawn by the app itself (Blender, games) shows nothing to UI Automation and is not found.
/// </summary>
internal static class InWindowDialogs
{
    /// <summary>A modal dialog in a window: its title, its box on screen, its dismiss button, since when it is open.</summary>
    internal sealed record Found(string Title, Rectangle Frame, RectangleF? Close, DateTime Since);

    private static volatile IntPtr[] _watched = Array.Empty<IntPtr>();
    private static readonly ConcurrentDictionary<IntPtr, Found> Seen = new();                                // by the XAML search
    private static readonly ConcurrentDictionary<IntPtr, (AutomationElement el, Found f)> Focused = new();   // by the focus
    private static readonly ConcurrentDictionary<IntPtr, bool> Probed = new();
    private static readonly AutoResetEvent Wake = new(false);
    private static Thread? _thread;
    private const int IntervalMs = 400;

    // the child windows XAML content lives in: WinUI 3 (Notepad, Paint), XAML islands, a UWP app's core window
    private static readonly string[] XamlHosts =
    {
        "Microsoft.UI.Content.DesktopChildSiteBridge", "Windows.UI.Composition.DesktopWindowContentBridge", "Windows.UI.Core.CoreWindow",
    };

    // buttons that only dismiss a dialog — what the card may mark as "close it here" (and the autoplay may press):
    // never "OK" or "Save", which can confirm something that cannot be undone
    private static readonly string[] DismissNames = { "Close", "Cancel", "Закрыть", "Отмена", "×", "✕", "✖" };

    /// <summary>The app windows to keep an eye on (the step's); cheap when they did not change.</summary>
    public static void Watch(IEnumerable<IntPtr> roots)
    {
        var now = roots.Where(r => r != IntPtr.Zero).Distinct().OrderBy(r => r.ToInt64()).ToArray();
        if (now.SequenceEqual(_watched)) return;
        _watched = now;
        foreach (var k in Seen.Keys.Where(k => !now.Contains(k)).ToList()) Seen.TryRemove(k, out _);
        foreach (var k in Focused.Keys.Where(k => !now.Contains(k)).ToList()) Focused.TryRemove(k, out _);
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
    public static Found? Get(IntPtr root) =>
        Seen.TryGetValue(root, out var f) ? f : Focused.TryGetValue(root, out var ff) ? ff.f : null;

    /// <summary>Whether <paramref name="root"/> has been looked at since it was first watched (until then: unknown).</summary>
    public static bool Known(IntPtr root) => Probed.ContainsKey(root);

    private static void Loop()
    {
        try { Automation.AddAutomationFocusChangedEventHandler(OnFocus); }
        catch (Exception e) { Log.Debug("in-window dialog: no focus events: " + e.Message); }
        while (true)
        {
            foreach (var root in _watched)
            {
                try
                {
                    bool alive = Native.IsWindow(root);
                    var f = alive ? Probe(root) : null;
                    if (f == null) Seen.TryRemove(root, out _);
                    else Seen[root] = Seen.TryGetValue(root, out var was) && was.Title == f.Title ? f with { Since = was.Since } : f;
                    // a dialog that took the focus before anyone listened (open before the window was watched, or while
                    // the lesson was still on another window): looked at while the window is in front and none is known
                    if (alive && (!Probed.ContainsKey(root) || GetForegroundWindow() == root && !Focused.ContainsKey(root)))
                        CheckFocus(AutomationElement.FocusedElement, root);
                    StillThere(root);
                }
                catch (Exception e) { Log.Debug("in-window dialog: " + e.Message); }
                if (_watched.Contains(root)) Probed[root] = true;
            }
            Wake.WaitOne(IntervalMs);
        }
    }

    // ------------------------------------------------------------------ WinUI: the XAML content searched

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
                if (w.GetCurrentPropertyValue(WindowPattern.IsModalProperty) is true && Describe(w, root) is { } f) return f;
        }
        return null;
    }

    private static IEnumerable<IntPtr> XamlChildren(IntPtr root)
    {
        foreach (var cls in XamlHosts)
            for (var h = FindWindowEx(root, IntPtr.Zero, cls, null); h != IntPtr.Zero; h = FindWindowEx(root, h, cls, null))
                yield return h;
    }

    // ------------------------------------------------------------------ any toolkit: the focus walked up

    private static void OnFocus(object sender, AutomationFocusChangedEventArgs e)
    {
        try { if (sender is AutomationElement el) CheckFocus(el, IntPtr.Zero); }
        catch (Exception ex) { Log.Debug("in-window dialog (focus): " + ex.Message); }
    }

    /// <summary>
    /// The focus is in <paramref name="el"/>: is it inside a modal dialog drawn in one of the watched windows? Focus
    /// moving elsewhere in that window ends it once its element is gone; focus in another app says nothing about it.
    /// <paramref name="only"/>: look at this window only (the first look), any watched one otherwise.
    /// </summary>
    private static void CheckFocus(AutomationElement? el, IntPtr only)
    {
        if (el == null) return;
        var walker = TreeWalker.ControlViewWalker;
        AutomationElement? modal = null;
        IntPtr hwnd = IntPtr.Zero;
        var x = el;
        for (int n = 0; x != null && n < 60; n++)
        {
            var c = x.Current;
            if (c.NativeWindowHandle != 0) { hwnd = new IntPtr(c.NativeWindowHandle); break; }
            if (modal == null && c.ControlType == ControlType.Window
                && x.GetCurrentPropertyValue(AutomationElement.IsWindowPatternAvailableProperty) is true
                && x.GetCurrentPropertyValue(WindowPattern.IsModalProperty) is true)
                modal = x;
            x = walker.GetParent(x);
        }
        if (hwnd == IntPtr.Zero) return;
        var root = GetAncestor(hwnd, GaRoot);
        if (!_watched.Contains(root) || (only != IntPtr.Zero && root != only)) return;
        // the focus elsewhere in the window: the dialog was answered — or the focus only went to the browser's own
        // address bar while the page's dialog stays. Its element says which
        if (modal == null) { StillThere(root); return; }
        if (Describe(modal, root) is not { } f) return;
        Focused[root] = (modal, Focused.TryGetValue(root, out var was) && was.f.Title == f.Title ? f with { Since = was.f.Since } : f);
    }

    /// <summary>A dialog found by the focus is gone when its element is (closed without the focus going anywhere watched).</summary>
    private static void StillThere(IntPtr root)
    {
        if (!Focused.TryGetValue(root, out var d)) return;
        try
        {
            var r = d.el.Current.BoundingRectangle;
            if (!r.IsEmpty && !d.el.Current.IsOffscreen) return;
        }
        catch (ElementNotAvailableException) { }
        Focused.TryRemove(root, out _);
    }

    // ------------------------------------------------------------------ what it is

    private static Found? Describe(AutomationElement w, IntPtr root)
    {
        var wr = w.Current.BoundingRectangle;
        if (wr.IsEmpty || double.IsInfinity(wr.Width)) return null;
        var box = new RectangleF((float)wr.X, (float)wr.Y, (float)wr.Width, (float)wr.Height);
        var frame = Native.FrameRect(root);
        float k = Native.ScaleAt(new PointF(box.X + box.Width / 2, box.Y + box.Height / 2));
        // WinUI's popup spans the whole window (its smoke layer): the dialog's box is what it holds, with the dialog's
        // own padding round its content and buttons (24 px at 100 %). A web dialog's element is its box already
        if ((double)box.Width * box.Height >= 0.8 * frame.Width * frame.Height)
        {
            var walker = TreeWalker.ControlViewWalker;
            var held = RectangleF.Empty;
            for (var c = walker.GetFirstChild(w); c != null; c = walker.GetNextSibling(c))
            {
                var r = c.Current.BoundingRectangle;
                if (r.IsEmpty || double.IsInfinity(r.Width)) continue;
                var rf = new RectangleF((float)r.X, (float)r.Y, (float)r.Width, (float)r.Height);
                held = held.IsEmpty ? rf : RectangleF.Union(held, rf);
            }
            if (held.IsEmpty) return null;
            held.Inflate(24 * k, 24 * k);
            box = held;
        }
        RectangleF? close = null;
        foreach (AutomationElement b in w.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button)))
        {
            var c = b.Current;
            // ContentDialog's CloseButton is its dismiss button whatever it says ("OK" on a message, "Cancel" on a question)
            bool dismiss = c.AutomationId == "CloseButton" || DismissNames.Any(n => string.Equals(c.Name?.Trim(), n, StringComparison.OrdinalIgnoreCase));
            if (!dismiss || c.BoundingRectangle.IsEmpty) continue;
            var r = c.BoundingRectangle;
            close = new RectangleF((float)r.X, (float)r.Y, (float)r.Width, (float)r.Height);
            if (c.AutomationId == "CloseButton") break;
        }
        string title = w.Current.Name ?? "";
        if (title.Length == 0)
        {
            // a web <dialog> without a label: its heading names it
            var heading = w.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text));
            title = heading?.Current.Name ?? "";
        }
        if (title.Length == 0) title = Native.WindowTitle(root);
        return new Found(title, FitToEdges(Rectangle.Round(box), root, k), close, DateTime.UtcNow);
    }

    /// <summary>
    /// The box as drawn: UI Automation's rectangle is not always the dialog's edge (VS Code's welcome dialog reported
    /// ~38 px more on each side, WinUI's box is only guessed from what it holds), and the frame round it did not meet
    /// the dialog. Each edge is moved to the sharpest step in brightness near it — the dialog against the dimmed app
    /// behind — measured on the median of a band across the middle (text inside does not count). No clear step: the
    /// edge stays.
    /// </summary>
    private static Rectangle FitToEdges(Rectangle box, IntPtr root, float k)
    {
        int outward = (int)(16 * k);
        var area = Rectangle.Intersect(Rectangle.Inflate(box, outward, outward), Native.FrameRect(root));
        if (area.Width < 40 || area.Height < 40) return box;
        using var shot = ScreenCapture.CaptureWindow(root, area, 0);
        if (shot == null || shot.Width != area.Width || shot.Height != area.Height) return box;
        var g = Template.GrayFull(shot);
        int w = area.Width, h = area.Height;
        int bx = box.X - area.X, by = box.Y - area.Y;
        // medians along a band through the middle half of the box
        float[] cols = Profile(g, w, h, horizontal: true, from: by + box.Height / 4, to: by + box.Height * 3 / 4);
        float[] rows = Profile(g, w, h, horizontal: false, from: bx + box.Width / 4, to: bx + box.Width * 3 / 4);
        int inX = Math.Max(4, box.Width / 8), inY = Math.Max(4, box.Height / 8);
        int left = Step(cols, bx, bx - outward, bx + inX) ?? bx;
        int right = Step(cols, bx + box.Width, bx + box.Width - inX, bx + box.Width + outward) ?? bx + box.Width;
        int top = Step(rows, by, by - outward, by + inY) ?? by;
        int bottom = Step(rows, by + box.Height, by + box.Height - inY, by + box.Height + outward) ?? by + box.Height;
        if (right - left < box.Width / 2 || bottom - top < box.Height / 2) return box;
        return new Rectangle(area.X + left, area.Y + top, right - left, bottom - top);
    }

    /// <summary>Median gray of each column (horizontal) or row across the band [from, to) of the other axis.</summary>
    private static float[] Profile(byte[] g, int w, int h, bool horizontal, int from, int to)
    {
        int n = horizontal ? w : h, lim = horizontal ? h : w;
        from = Math.Clamp(from, 0, lim - 1);
        to = Math.Clamp(to, from + 1, lim);
        var res = new float[n];
        var buf = new byte[to - from];
        for (int i = 0; i < n; i++)
        {
            for (int j = from; j < to; j++) buf[j - from] = horizontal ? g[j * w + i] : g[i * w + j];
            Array.Sort(buf);
            res[i] = buf[buf.Length / 2];
        }
        return res;
    }

    /// <summary>
    /// Where in [lo, hi] the profile steps most (between i-1 and i, the edge at i), if clearly: a few gray levels.
    /// Ties go to the one nearest <paramref name="at"/>.
    /// </summary>
    private static int? Step(float[] p, int at, int lo, int hi)
    {
        lo = Math.Max(1, lo);
        hi = Math.Min(p.Length - 1, hi);
        int? best = null;
        float bestD = 3.5f;
        for (int i = lo; i <= hi; i++)
        {
            float d = Math.Abs(p[i] - p[i - 1]);
            if (d > bestD + 0.5f || (best is int b && Math.Abs(d - bestD) <= 0.5f && Math.Abs(i - at) < Math.Abs(b - at)))
            {
                if (d > bestD) bestD = d;
                best = i;
            }
        }
        return best;
    }

    private const uint GaRoot = 2;

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string? title);
}
