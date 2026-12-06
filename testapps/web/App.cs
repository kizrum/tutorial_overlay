using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using Microsoft.Web.WebView2.WinForms;

namespace Zoo;

/// <summary>
/// The zoo's program as a web page in WebView2 (testapps/README.md): menus, the Settings &lt;dialog&gt;, the notice and the
/// welcome box are the page's; only the tool window is a window of its own, opened by the host.
/// </summary>
public static class App
{
    [STAThread]
    public static void Main(string[] args)
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.Run(new Main(args));
    }
}

internal sealed class Main : Form
{
    private readonly WebView2 _web = new() { Dock = DockStyle.Fill };
    private readonly TruthFile? _truth;

    public Main(string[] args)
    {
        Text = "Zoo Web";
        StartPosition = FormStartPosition.Manual;
        float k = DeviceDpi / 96f;
        Bounds = new Rectangle((int)(200 * k), (int)(150 * k), (int)(960 * k), (int)(640 * k));
        Controls.Add(_web);
        // the native drop-down list of the page's <select> is Chromium's own popup: the page cannot see its rows
        _truth = TruthFile.From(args, "Medium", "High");
        var query = string.Join("&", args.TakeWhile(a => a != "--truth").Select(a => a.TrimStart('-')).Append(_truth != null ? "truth" : "").Where(a => a.Length > 0));
        Load += async (_, _) =>
        {
            var data = Path.Combine(AppContext.BaseDirectory, "webdata");
            var env = await Microsoft.Web.WebView2.Core.CoreWebView2Environment.CreateAsync(null, data);
            await _web.EnsureCoreWebView2Async(env);
            _web.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
            _web.CoreWebView2.WebMessageReceived += (_, e) => OnMessage(e.TryGetWebMessageAsString());
            using var s = typeof(App).Assembly.GetManifestResourceStream("page.html")!;
            var page = Path.Combine(AppContext.BaseDirectory, "page.html");
            using (var f = File.Create(page)) s.CopyTo(f);
            _web.Source = new Uri(new Uri(page) + (query.Length > 0 ? "?" + query : ""));
        };
    }

    private void OnMessage(string m)
    {
        if (m == "exit") { Close(); return; }
        if (m.StartsWith("truth:")) { Report(m[6..]); return; }
        if (!m.StartsWith("tools:")) return;
        // the page's Apply in CSS px; the tool window goes over it
        var v = m[6..].Split(',').Select(x => double.Parse(x, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        var at = _web.PointToScreen(new Point((int)(v[0] * v[2]), (int)(v[1] * v[2])));
        float k = DeviceDpi / 96f;
        var t = new Form
        {
            Text = "Tools", Owner = this, ShowInTaskbar = false, FormBorderStyle = FormBorderStyle.FixedToolWindow,
            StartPosition = FormStartPosition.Manual, Bounds = new Rectangle(at.X - (int)(20 * k), at.Y - (int)(40 * k), (int)(300 * k), (int)(200 * k)),
        };
        t.Controls.Add(new Label { Text = "Tool options", Location = new Point((int)(18 * k), (int)(14 * k)), AutoSize = true, Font = new Font("Segoe UI", 11) });
        var close = new Button { Text = "Close", Location = new Point((int)(18 * k), (int)(100 * k)), Size = new Size((int)(90 * k), (int)(32 * k)) };
        close.Click += (_, _) => t.Close();
        t.Controls.Add(close);
        t.Show();
    }

    /// <summary>The page's own report (testapps/Truth.cs): [dpr, [name, x, y, w, h], …] in CSS px of the page; here
    /// they become screen px, and what the tool window stands over is left out.</summary>
    private void Report(string json)
    {
        if (_truth == null || WindowState == FormWindowState.Minimized) { _truth?.Write(Array.Empty<(string, double, double, double, double)>()); return; }
        var items = new List<(string, double, double, double, double)>();
        try
        {
            var a = System.Text.Json.JsonDocument.Parse(json).RootElement;
            double k = a[0].GetDouble();
            var o = _web.PointToScreen(Point.Empty);
            foreach (var it in a.EnumerateArray().Skip(1))
            {
                double x = o.X + it[1].GetDouble() * k, y = o.Y + it[2].GetDouble() * k, w = it[3].GetDouble() * k, h = it[4].GetDouble() * k;
                if (TruthFile.OnTop(Handle, x + w / 2, y + h / 2)) items.Add((it[0].GetString() ?? "", x, y, w, h));
            }
        }
        catch (Exception) { return; }
        _truth.Write(items);
    }
}
