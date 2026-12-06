using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;

namespace Zoo;

/// <summary>
/// The zoo's program in WinUI 3 (testapps/README.md): the Settings dialog is a ContentDialog drawn inside the window,
/// menus are popup windows, the tool window is a window of its own.
/// </summary>
public static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(_ =>
        {
            var ctx = new Microsoft.UI.Dispatching.DispatcherQueueSynchronizationContext(Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread());
            System.Threading.SynchronizationContext.SetSynchronizationContext(ctx);
            new App(args);
        });
    }
}

public sealed partial class App : Application
{
    private readonly string[] _args;
    private MainWindow? _w;
    public App(string[] args) { _args = args; InitializeComponent(); }

    protected override void OnLaunched(LaunchActivatedEventArgs e)
    {
        _w = new MainWindow(_args);
        _w.Activate();
    }
}

internal sealed class MainWindow : Window
{
    private readonly TextBlock _status = new() { Text = "Status: ready", FontSize = 15, Margin = new Thickness(20, 110, 0, 0) };
    private readonly Grid _root = new();
    private readonly Button _apply;
    private Border? _notice, _welcome;
    private Window? _tools;
    private readonly TruthFile? _truth;

    public MainWindow(string[] args)
    {
        Title = "Zoo WinUI";
        float k = GetScale();
        AppWindow.MoveAndResize(new RectInt32((int)(200 * k), (int)(150 * k), (int)(960 * k), (int)(640 * k)));

        var menu = new MenuBar();
        var file = new MenuBarItem { Title = "File" };
        file.Items.Add(Item("Exit", Close));
        var view = new MenuBarItem { Title = "View" };
        view.Items.Add(Item("Show panel", () => _status.Text = "Status: Panel on"));
        view.Items.Add(Item("Hide panel", () => _status.Text = "Status: Panel off"));
        menu.Items.Add(file); menu.Items.Add(view);

        var body = new Canvas();
        Button Btn(string text, double x, Action click)
        {
            var b = new Button { Content = text, Width = 110, Height = 36, FontSize = 15 };
            b.Click += (_, _) => click();
            Canvas.SetLeft(b, x); Canvas.SetTop(b, 50);
            body.Children.Add(b);
            return b;
        }
        Btn("Settings", 20, () => _ = ShowSettings());
        Btn("Tools", 150, ShowTools);
        Btn("Notice", 280, ShowNotice);
        _apply = Btn("Apply", 410, () => _status.Text = "Status: Applied");
        body.Children.Add(_status);
        AddElements(body);

        var stack = new Grid();
        stack.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        stack.RowDefinitions.Add(new RowDefinition());
        stack.Children.Add(menu);
        Grid.SetRow(body, 1);
        stack.Children.Add(body);
        _root.Children.Add(stack);
        _root.Background = (Brush)Application.Current.Resources["ApplicationPageBackgroundThemeBrush"];
        Content = _root;

        if (args.Contains("--welcome")) ShowWelcome();
        if (args.Contains("--modal")) _root.Loaded += (_, _) => _ = ShowSettings();
        // F8: the notice box over whatever is under the mouse (the robot's in-app window over a lesson's target)
        var f8 = new Microsoft.UI.Xaml.Input.KeyboardAccelerator { Key = Windows.System.VirtualKey.F8 };
        f8.Invoked += (_, e) => { NoticeAtCursor(); e.Handled = true; };
        _root.KeyboardAccelerators.Add(f8);
        _truth = TruthFile.From(args);
        if (_truth != null)
        {
            var timer = DispatcherQueue.CreateTimer();
            timer.Interval = TimeSpan.FromMilliseconds(100);
            timer.Tick += (_, _) => Report();
            timer.Start();
        }
    }

    private float GetScale() => GetDpiForSystem() / 96f;
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern uint GetDpiForSystem();

    private void Say(string s) => _status.Text = "Status: " + s;

    /// <summary>The standard elements (testapps/README.md), each saying in the status line what was changed.</summary>
    private void AddElements(Canvas c)
    {
        T At<T>(T e, double x, double y, double w = double.NaN, double h = double.NaN) where T : FrameworkElement
        {
            Canvas.SetLeft(e, x); Canvas.SetTop(e, y + 30);
            if (!double.IsNaN(w)) e.Width = w;
            if (!double.IsNaN(h)) e.Height = h;
            c.Children.Add(e);
            return e;
        }
        At(new TextBlock { Text = "Name", FontSize = 15 }, 20, 163);
        At(new TextBox(), 90, 158, 220);
        var sound = At(new CheckBox { Content = "Enable sound" }, 20, 195);
        sound.Checked += (_, _) => Say("Sound on");
        sound.Unchecked += (_, _) => Say("Sound off");
        var small = At(new RadioButton { Content = "Small", IsChecked = true, GroupName = "size" }, 20, 232);
        var large = At(new RadioButton { Content = "Large", GroupName = "size" }, 120, 232);
        small.Checked += (_, _) => Say("Size Small");
        large.Checked += (_, _) => Say("Size Large");
        At(new TextBlock { Text = "Quality", FontSize = 15 }, 20, 275);
        var q = At(new ComboBox { ItemsSource = new[] { "Low", "Medium", "High" }, SelectedIndex = 0 }, 90, 268, 160);
        q.SelectionChanged += (_, _) => Say("Quality " + q.SelectedItem);
        At(new TextBlock { Text = "Volume", FontSize = 15 }, 20, 315);
        var vol = At(new Slider { Minimum = 0, Maximum = 100, Value = 20, StepFrequency = 1 }, 90, 305, 220);
        vol.ValueChanged += (_, _) => Say("Volume " + (int)vol.Value);
        var tabs = At(new TabView { IsAddTabButtonVisible = false, TabWidthMode = TabViewWidthMode.SizeToContent }, 20, 350, 300, 130);
        tabs.TabItems.Add(new TabViewItem { Header = "General", IsClosable = false, Content = new TextBlock { Text = "General options", Margin = new Thickness(10) } });
        tabs.TabItems.Add(new TabViewItem { Header = "Advanced", IsClosable = false, Content = new TextBlock { Text = "Advanced options", Margin = new Thickness(10) } });
        tabs.SelectionChanged += (_, e) => { if (e.RemovedItems.Count > 0 && tabs.SelectedItem is TabViewItem ti) Say("Tab " + ti.Header); };
        var area = At(new Border { BorderBrush = new SolidColorBrush(Colors.Gray), BorderThickness = new Thickness(1), Child = new TextBlock { Text = "Right-click here", FontSize = 15, Margin = new Thickness(10) } }, 330, 160, 190, 60);
        var ctx = new MenuFlyout();
        foreach (var name in new[] { "Copy", "Paste", "Delete" }) ctx.Items.Add(Item(name, () => Say(name)));
        area.ContextFlyout = ctx;
        // the wheel needs the DPI-aware manifest (app.manifest): without it the list took no wheel at all
        var list = new ListView { ItemsSource = Enumerable.Range(1, 30).Select(i => "Item " + i).ToList(), BorderBrush = new SolidColorBrush(Colors.Gray), BorderThickness = new Thickness(1) };
        At(list, 560, 160, 220, 180);
        list.SelectionChanged += (_, _) => Say((string)list.SelectedItem);
        var tree = At(new TreeView { BorderBrush = new SolidColorBrush(Colors.Gray), BorderThickness = new Thickness(1) }, 560, 360, 220, 150);
        TreeViewNode Node(string name, params string[] kids)
        {
            var n = new TreeViewNode { Content = name };
            foreach (var k in kids) n.Children.Add(new TreeViewNode { Content = k });
            return n;
        }
        tree.RootNodes.Add(Node("Documents", "Report.txt", "Notes.txt"));
        tree.RootNodes.Add(Node("Pictures", "Photo.png"));
        tree.ItemInvoked += (_, e) => { if (e.InvokedItem is TreeViewNode n) Say((string)n.Content); };
    }

    private static MenuFlyoutItem Item(string text, Action a)
    {
        var i = new MenuFlyoutItem { Text = text };
        i.Click += (_, _) => a();
        return i;
    }

    private async System.Threading.Tasks.Task ShowSettings()
    {
        var p = new StackPanel();
        p.Children.Add(new TextBlock { Text = "Choose options" });
        p.Children.Add(new CheckBox { Content = "Dark mode", Margin = new Thickness(0, 12, 0, 0) });
        var d = new ContentDialog { Title = "Settings", Content = p, PrimaryButtonText = "OK", CloseButtonText = "Cancel", XamlRoot = _root.XamlRoot };
        await d.ShowAsync();
    }

    private void ShowTools()
    {
        var t = new Window { Title = "Tools" };
        var p = new StackPanel { Margin = new Thickness(18) };
        p.Children.Add(new TextBlock { Text = "Tool options", FontSize = 15 });
        var close = new Button { Content = "Close", Width = 90, Margin = new Thickness(0, 30, 0, 0) };
        close.Click += (_, _) => t.Close();
        t.Closed += (_, _) => _tools = null;
        _tools = t;
        p.Children.Add(close);
        t.Content = new Grid { Children = { p }, Background = (Brush)Application.Current.Resources["ApplicationPageBackgroundThemeBrush"] };
        var at = _apply.TransformToVisual(null).TransformPoint(new Windows.Foundation.Point(0, 0));
        float k = (float)_root.XamlRoot.RasterizationScale;
        var pos = AppWindow.Position;
        var client = AppWindow.ClientSize; var size = AppWindow.Size;
        int border = (size.Width - client.Width) / 2, caption = size.Height - client.Height - border;
        t.AppWindow.MoveAndResize(new RectInt32(pos.X + border + (int)(at.X * k) - (int)(20 * k), pos.Y + caption + (int)(at.Y * k) - (int)(40 * k), (int)(300 * k), (int)(200 * k)));
        if (t.AppWindow.Presenter is OverlappedPresenter op) { op.IsMinimizable = false; op.IsMaximizable = false; op.IsAlwaysOnTop = true; }
        t.Activate();
    }

    private void NoticeAtCursor()
    {
        if (_root.XamlRoot == null) return;
        TruthFile.GetCursorPos(out var c);
        var (ox, oy) = ClientOrigin(Hwnd(this));
        double k = _root.XamlRoot.RasterizationScale;
        double x = (c.X - ox) / k - 180, y = (c.Y - oy) / k - 100;
        ShowNotice(Math.Clamp(x, 0, Math.Max(0, _root.ActualWidth - 360)), Math.Clamp(y, 0, Math.Max(0, _root.ActualHeight - 200)));
    }

    private void ShowNotice() => ShowNotice(380, 70);

    private void ShowNotice(double left, double top)
    {
        if (_notice != null) return;
        var p = new StackPanel { Margin = new Thickness(20) };
        p.Children.Add(new TextBlock { Text = "Notice", FontSize = 18, FontWeight = Microsoft.UI.Text.FontWeights.Bold, Foreground = new SolidColorBrush(Colors.Black) });
        p.Children.Add(new TextBlock { Text = "Something happened", FontSize = 15, Margin = new Thickness(0, 10, 0, 20), Foreground = new SolidColorBrush(Colors.Black) });
        var close = new Button { Content = "Close", Width = 90 };
        close.Click += (_, _) => { _root.Children.Remove(_notice); _notice = null; };
        p.Children.Add(close);
        _notice = new Border
        {
            Child = p, Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 250, 246, 225)), BorderBrush = new SolidColorBrush(Colors.Gray), BorderThickness = new Thickness(1),
            Width = 360, Height = 200, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(left, top, 0, 0),
            // a light card in any theme: under the dark one its Close button was drawn white on cream, unreadable
            RequestedTheme = ElementTheme.Light,
        };
        _root.Children.Add(_notice);
    }

    private void ShowWelcome()
    {
        var box = new Border
        {
            Width = 400, Height = 240, Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 40, 44, 52)),
            Child = new StackPanel
            {
                Margin = new Thickness(24),
                Children =
                {
                    new TextBlock { Text = "Welcome", FontSize = 26, Foreground = new SolidColorBrush(Colors.White) },
                    new TextBlock { Text = "Click anywhere to begin", FontSize = 15, Foreground = new SolidColorBrush(Colors.LightGray), Margin = new Thickness(0, 12, 0, 0) },
                },
            },
        };
        _welcome = new Border { Background = new SolidColorBrush(Colors.Transparent), Child = box };
        _welcome.PointerPressed += (_, e) => { e.Handled = true; _root.Children.Remove(_welcome); _welcome = null; };
        _root.Children.Add(_welcome);
    }

    // ---------------------------------------------------------------- the truth file (testapps/Truth.cs)

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr h, ref TruthFile.POINT p);
    private static IntPtr Hwnd(Window w) => WinRT.Interop.WindowNative.GetWindowHandle(w);
    private static (int x, int y) ClientOrigin(IntPtr h) { var p = new TruthFile.POINT(); ClientToScreen(h, ref p); return (p.X, p.Y); }

    private void Report()
    {
        var items = new List<(string, double, double, double, double)>();
        try
        {
            if (_root.XamlRoot != null && AppWindow.Presenter is not OverlappedPresenter { State: OverlappedPresenterState.Minimized })
            {
                var hwnd = Hwnd(this);
                var popups = VisualTreeHelper.GetOpenPopupsForXamlRoot(_root.XamlRoot).Where(p => p.Child != null).ToList();
                Walk(_root, _root, hwnd, popups, false, items);
                foreach (var p in popups) Walk(p.Child, _root, hwnd, popups, true, items);
                if (_tools?.Content is UIElement tc && tc.XamlRoot != null) Walk(tc, tc, Hwnd(_tools), new(), false, items);
            }
        }
        catch (Exception) { }     // a window closing this moment
        _truth!.Write(items);
    }

    private void Walk(DependencyObject d, UIElement host, IntPtr hwnd, List<Popup> popups, bool inPopup, List<(string, double, double, double, double)> items)
    {
        if (d is UIElement u && u.Visibility != Visibility.Visible) return;
        if (d is FrameworkElement fe && NameOf(fe) is string name && !Inside(fe) && Box(fe, host, hwnd) is { } b && Seen(fe, host, hwnd, popups, inPopup, b))
            items.Add((name, b.x, b.y, b.w, b.h));
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++) Walk(VisualTreeHelper.GetChild(d, i), host, hwnd, popups, inPopup, items);
    }

    private static string? NameOf(FrameworkElement e) => e switch
    {
        MenuBarItem m => m.Title,
        MenuFlyoutItem m => m.Text,
        TabViewItem t => t.Header as string,
        TreeViewItem t => (t.Content as string) ?? ((t.Content as TreeViewNode) ?? (t.DataContext as TreeViewNode))?.Content as string,
        SelectorItem s => s.Content as string,
        ButtonBase b => b.Content as string,
        ComboBox c => c.SelectedItem as string,
        TextBox => "Name box",
        TextBlock t when !string.IsNullOrEmpty(t.Text) => t.Text,
        _ => null,
    };

    /// <summary>A part of a named control (the button inside a menu bar item, a caption): the control is the one reported.</summary>
    private static bool Inside(DependencyObject d)
    {
        for (var p = VisualTreeHelper.GetParent(d); p != null; p = VisualTreeHelper.GetParent(p))
            if (p is ButtonBase or MenuBarItem or MenuFlyoutItem or SelectorItem or ComboBox or TabViewItem or TextBox or TreeViewItem) return true;
        return false;
    }

    private static Windows.Foundation.Rect Dips(FrameworkElement e, UIElement host) =>
        e.TransformToVisual(host).TransformBounds(new Windows.Foundation.Rect(0, 0, e.ActualWidth, e.ActualHeight));

    /// <summary>Where it is on screen, physical px, cut to the part its scrolled list shows.</summary>
    private static (double x, double y, double w, double h)? Box(FrameworkElement e, UIElement host, IntPtr hwnd)
    {
        if (e.ActualWidth <= 0 || e.ActualHeight <= 0) return null;
        var r = Dips(e, host);
        for (var p = VisualTreeHelper.GetParent(e); p != null; p = VisualTreeHelper.GetParent(p))
            if (p is ScrollContentPresenter sp && sp.ActualWidth > 0)
            {
                r.Intersect(Dips(sp, host));
                if (r.IsEmpty || r.Width < 1 || r.Height < 1) return null;
            }
        double k = host.XamlRoot.RasterizationScale;
        var (ox, oy) = ClientOrigin(hwnd);
        return (ox + r.X * k, oy + r.Y * k, r.Width * k, r.Height * k);
    }

    /// <summary>Does a person see it: its window on top there, no open popup (a menu, the dialog's dim) over it, no box
    /// of the app's own over it (the welcome box's see-through cover is none).</summary>
    private bool Seen(FrameworkElement e, UIElement host, IntPtr hwnd, List<Popup> popups, bool inPopup, (double x, double y, double w, double h) b)
    {
        double cx = b.x + b.w / 2, cy = b.y + b.h / 2;
        if (inPopup) return true;
        if (!TruthFile.OnTop(hwnd, cx, cy)) return false;
        var r = Dips(e, host);
        var at = new Windows.Foundation.Point(r.X + r.Width / 2, r.Y + r.Height / 2);
        foreach (var p in popups)
            if (p.Child is FrameworkElement pc && pc.ActualWidth > 0)
            {
                var pr = Dips(pc, host);
                if (pr.Contains(at)) return false;
            }
        var top = VisualTreeHelper.FindElementsInHostCoordinates(at, host).FirstOrDefault(x => x != _welcome);
        if (top == null) return false;
        for (DependencyObject? p = top; p != null; p = VisualTreeHelper.GetParent(p))
            if (p == e) return true;
        return false;
    }
}
