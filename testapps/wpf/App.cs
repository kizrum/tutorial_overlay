using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Zoo;

/// <summary>The zoo's program in WPF (testapps/README.md): the dialog and the tool window are windows of their own.</summary>
public static class App
{
    [STAThread]
    public static void Main(string[] args)
    {
        var app = new Application();
        var w = new Main(args);
        app.Run(w);
    }
}

internal sealed class Main : Window
{
    private readonly TextBlock _status = new() { Text = "Status: ready", Margin = new Thickness(20, 16, 0, 0), FontSize = 15 };
    private readonly Grid _root = new();
    private readonly Button _apply;
    private Border? _notice, _welcome;

    public Main(string[] args)
    {
        Title = "Zoo WPF";
        Width = 960; Height = 640; Left = 200; Top = 150;
        WindowStartupLocation = WindowStartupLocation.Manual;
        var dock = new DockPanel();
        var menu = new Menu();
        var file = new MenuItem { Header = "File" };
        file.Items.Add(Item("Exit", Close));
        var view = new MenuItem { Header = "View" };
        view.Items.Add(Item("Show panel", () => _status.Text = "Status: Panel on"));
        view.Items.Add(Item("Hide panel", () => _status.Text = "Status: Panel off"));
        menu.Items.Add(file); menu.Items.Add(view);
        DockPanel.SetDock(menu, Dock.Top);
        dock.Children.Add(menu);

        var body = new Canvas();
        Button Btn(string text, double x, Action click)
        {
            var b = new Button { Content = text, Width = 110, Height = 36, FontSize = 15 };
            b.Click += (_, _) => click();
            Canvas.SetLeft(b, x); Canvas.SetTop(b, 50);
            body.Children.Add(b);
            return b;
        }
        Btn("Settings", 20, () => ShowSettings());
        Btn("Tools", 150, ShowTools);
        Btn("Notice", 280, ShowNotice);
        _apply = Btn("Apply", 410, () => _status.Text = "Status: Applied");
        Canvas.SetTop(_status, 110);
        body.Children.Add(_status);
        AddElements(body);
        dock.Children.Add(body);
        _root.Children.Add(dock);
        Content = _root;

        if (args.Contains("--welcome")) ShowWelcome();
        if (args.Contains("--modal")) Loaded += (_, _) => Dispatcher.BeginInvoke(() => ShowSettings());
    }

    private void Say(string s) => _status.Text = "Status: " + s;

    /// <summary>The standard elements (testapps/README.md), each saying in the status line what was changed.</summary>
    private void AddElements(Canvas c)
    {
        T At<T>(T e, double x, double y, double w = double.NaN, double h = double.NaN) where T : FrameworkElement
        {
            Canvas.SetLeft(e, x); Canvas.SetTop(e, y + 30);
            if (!double.IsNaN(w)) e.Width = w;
            if (!double.IsNaN(h)) e.Height = h;
            if (e is Control ctl) ctl.FontSize = 15;
            c.Children.Add(e);
            return e;
        }
        At(new TextBlock { Text = "Name", FontSize = 15 }, 20, 163);
        At(new TextBox(), 90, 160, 220, 28);
        var sound = At(new CheckBox { Content = "Enable sound" }, 20, 200);
        sound.Checked += (_, _) => Say("Sound on");
        sound.Unchecked += (_, _) => Say("Sound off");
        var small = At(new RadioButton { Content = "Small", IsChecked = true, GroupName = "size" }, 20, 235);
        var large = At(new RadioButton { Content = "Large", GroupName = "size" }, 120, 235);
        small.Checked += (_, _) => Say("Size Small");
        large.Checked += (_, _) => Say("Size Large");
        At(new TextBlock { Text = "Quality", FontSize = 15 }, 20, 273);
        var q = At(new ComboBox { ItemsSource = new[] { "Low", "Medium", "High" }, SelectedIndex = 0 }, 90, 270, 160, 30);
        q.SelectionChanged += (_, _) => Say("Quality " + q.SelectedItem);
        At(new TextBlock { Text = "Volume", FontSize = 15 }, 20, 313);
        var vol = At(new Slider { Minimum = 0, Maximum = 100, Value = 20, IsSnapToTickEnabled = true, TickFrequency = 1 }, 90, 312, 220);
        vol.ValueChanged += (_, _) => Say("Volume " + (int)vol.Value);
        var tabs = At(new TabControl(), 20, 350, 300, 120);
        tabs.Items.Add(new TabItem { Header = "General", Content = new TextBlock { Text = "General options", Margin = new Thickness(10) } });
        tabs.Items.Add(new TabItem { Header = "Advanced", Content = new TextBlock { Text = "Advanced options", Margin = new Thickness(10) } });
        tabs.SelectionChanged += (_, e) => { if (e.Source == tabs && tabs.IsLoaded) Say("Tab " + ((TabItem)tabs.SelectedItem).Header); };
        var area = At(new Border { BorderBrush = Brushes.Gray, BorderThickness = new Thickness(1), Background = Brushes.White, Child = new TextBlock { Text = "Right-click here", FontSize = 15, Margin = new Thickness(10) } }, 330, 160, 190, 60);
        var ctx = new ContextMenu();
        foreach (var name in new[] { "Copy", "Paste", "Delete" }) ctx.Items.Add(Item(name, () => Say(name)));
        area.ContextMenu = ctx;
        var list = At(new ListBox { ItemsSource = Enumerable.Range(1, 30).Select(i => "Item " + i).ToList() }, 560, 160, 220, 180);
        list.SelectionChanged += (_, _) => Say((string)list.SelectedItem);
        var tree = At(new TreeView(), 560, 360, 220, 150);
        TreeViewItem Node(string name, params string[] kids)
        {
            var n = new TreeViewItem { Header = name, FontSize = 15 };
            foreach (var k in kids) n.Items.Add(new TreeViewItem { Header = k, FontSize = 15 });
            return n;
        }
        tree.Items.Add(Node("Documents", "Report.txt", "Notes.txt"));
        tree.Items.Add(Node("Pictures", "Photo.png"));
        tree.SelectedItemChanged += (_, e) => { if (e.NewValue is TreeViewItem n) Say((string)n.Header); };
    }

    private static MenuItem Item(string text, Action a)
    {
        var i = new MenuItem { Header = text };
        i.Click += (_, _) => a();
        return i;
    }

    private void ShowSettings()
    {
        var d = new Window { Title = "Settings", Width = 380, Height = 230, Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false };
        var p = new StackPanel { Margin = new Thickness(18) };
        p.Children.Add(new TextBlock { Text = "Choose options", FontSize = 15 });
        p.Children.Add(new CheckBox { Content = "Dark mode", Margin = new Thickness(0, 14, 0, 18), FontSize = 15 });
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var ok = new Button { Content = "OK", Width = 90, Height = 32, IsDefault = true, Margin = new Thickness(0, 0, 10, 0) };
        var cancel = new Button { Content = "Cancel", Width = 90, Height = 32, IsCancel = true };
        ok.Click += (_, _) => d.DialogResult = true;
        row.Children.Add(ok); row.Children.Add(cancel);
        p.Children.Add(row);
        d.Content = p;
        d.ShowDialog();
    }

    private void ShowTools()
    {
        var at = _apply.PointToScreen(new Point(0, 0));
        var dpi = VisualTreeHelper.GetDpi(this);
        var t = new Window
        {
            Title = "Tools", Width = 300, Height = 200, Owner = this, ShowInTaskbar = false, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = at.X / dpi.DpiScaleX - 20, Top = at.Y / dpi.DpiScaleY - 20,
        };
        var p = new StackPanel { Margin = new Thickness(18) };
        p.Children.Add(new TextBlock { Text = "Tool options", FontSize = 15 });
        var close = new Button { Content = "Close", Width = 90, Height = 32, Margin = new Thickness(0, 30, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
        close.Click += (_, _) => t.Close();
        p.Children.Add(close);
        t.Content = p;
        t.Show();
    }

    /// <summary>A box drawn inside the window over Apply: it takes every click on it.</summary>
    private void ShowNotice()
    {
        if (_notice != null) return;
        var p = new StackPanel { Margin = new Thickness(20) };
        p.Children.Add(new TextBlock { Text = "Notice", FontSize = 18, FontWeight = FontWeights.Bold });
        p.Children.Add(new TextBlock { Text = "Something happened", FontSize = 15, Margin = new Thickness(0, 10, 0, 20) });
        var close = new Button { Content = "Close", Width = 90, Height = 32, HorizontalAlignment = HorizontalAlignment.Left };
        close.Click += (_, _) => { _root.Children.Remove(_notice); _notice = null; };
        p.Children.Add(close);
        _notice = new Border
        {
            Child = p, Background = new SolidColorBrush(Color.FromRgb(250, 246, 225)), BorderBrush = Brushes.Gray, BorderThickness = new Thickness(1),
            Width = 360, Height = 200, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(380, 60, 0, 0),
        };
        _root.Children.Add(_notice);
    }

    /// <summary>A welcome box at start: the first click anywhere only closes it (Blender's splash).</summary>
    private void ShowWelcome()
    {
        var box = new Border
        {
            Width = 400, Height = 240, Background = new SolidColorBrush(Color.FromRgb(40, 44, 52)),
            Child = new StackPanel
            {
                Margin = new Thickness(24),
                Children =
                {
                    new TextBlock { Text = "Welcome", FontSize = 26, Foreground = Brushes.White },
                    new TextBlock { Text = "Click anywhere to begin", FontSize = 15, Foreground = Brushes.LightGray, Margin = new Thickness(0, 12, 0, 0) },
                },
            },
        };
        _welcome = new Border { Background = Brushes.Transparent, Child = box };
        _welcome.PreviewMouseDown += (_, e) => { e.Handled = true; _root.Children.Remove(_welcome); _welcome = null; };
        _root.Children.Add(_welcome);
    }
}
