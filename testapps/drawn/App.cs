using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace Zoo;

/// <summary>
/// The zoo's program drawn by the app itself (testapps/README.md): one window, no controls, nothing for UI Automation
/// but the window â€” as Blender, games and ImGui tools. Menus, the Settings dialog, the notice and the welcome box are
/// painted inside it; only the tool window is a window of its own (drawn the same way).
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

/// <summary>A window that paints a list of boxes and calls them back when clicked.</summary>
internal abstract class Painted : Form
{
    protected sealed record Box(RectangleF R, string Text, Action? Click, Color Back, Color Fore, float Size = 15, bool Bold = false, bool Frame = true, bool Left = false, string? Name = null);

    /// <summary>What a person sees of each named box (testapps/Truth.cs): every box is painted solid, so one is seen
    /// where no box painted after it covers its middle. Physical screen px.</summary>
    public IEnumerable<(string, double, double, double, double)> Truth()
    {
        if (WindowState == FormWindowState.Minimized || !Visible) yield break;
        var all = Boxes().ToList();
        for (int i = 0; i < all.Count; i++)
        {
            var b = all[i];
            string name = b.Name ?? System.Text.RegularExpressions.Regex.Replace(b.Text, @"^(\[.\] |\(.\) |[+-] )|\s+v$", "");
            if (name.Length == 0) continue;
            var mid = new PointF(b.R.X + b.R.Width / 2, b.R.Y + b.R.Height / 2);
            if (all.Skip(i + 1).Any(o => o.R.Contains(mid))) continue;
            var at = PointToScreen(Point.Round(b.R.Location));
            if (!TruthFile.OnTop(Handle, at.X + b.R.Width / 2, at.Y + b.R.Height / 2)) continue;
            yield return (name, at.X, at.Y, b.R.Width, b.R.Height);
        }
    }

    protected float K => DeviceDpi / 96f;
    protected RectangleF L(float x, float y, float w, float h) => new(x * K, y * K, w * K, h * K);
    protected abstract IEnumerable<Box> Boxes();

    protected Painted()
    {
        DoubleBuffered = true;
        BackColor = Color.FromArgb(46, 46, 46);
        StartPosition = FormStartPosition.Manual;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
        foreach (var b in Boxes())
        {
            using (var br = new SolidBrush(b.Back)) g.FillRectangle(br, b.R);
            if (b.Frame) using (var p = new Pen(Color.FromArgb(90, 90, 90))) g.DrawRectangle(p, b.R.X, b.R.Y, b.R.Width - 1, b.R.Height - 1);
            if (b.Text.Length == 0) continue;
            using var f = new Font("Segoe UI", b.Size * K, b.Bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel);
            using var fb = new SolidBrush(b.Fore);
            bool centre = b.Click != null && !b.Left;
            var fmt = new StringFormat(StringFormatFlags.NoWrap) { LineAlignment = StringAlignment.Center, Alignment = centre ? StringAlignment.Center : StringAlignment.Near };
            g.DrawString(b.Text, f, fb, centre ? b.R : new RectangleF(b.R.X + 8 * K, b.R.Y, b.R.Width - 8 * K, b.R.Height), fmt);
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Right) { RightClick(e.Location); Invalidate(); return; }
        if (e.Button != MouseButtons.Left) return;
        if (Swallow(e.Location)) { Invalidate(); return; }
        if (Press(e.Location)) { Invalidate(); return; }
        // the topmost box under the click: the list is painted first to last
        var hit = Boxes().LastOrDefault(b => b.R.Contains(e.Location) && (b.Click != null || IsBlocker(b)));
        hit?.Click?.Invoke();
        Invalidate();
    }

    /// <summary>Something that takes the click before anything else (the welcome box).</summary>
    protected virtual bool Swallow(Point at) => false;
    protected virtual bool IsBlocker(Box b) => false;
    /// <summary>A press the window handles itself before the boxes (a slider grabbed, a text box focused).</summary>
    protected virtual bool Press(Point at) => false;
    protected virtual void RightClick(Point at) { }
    protected virtual void Drag(Point at) { }
    protected virtual void Release() { }
    protected virtual void Wheel(Point at, int delta) { }
    protected virtual void Typed(char c) { }

    protected override void OnMouseMove(MouseEventArgs e) { if (e.Button == MouseButtons.Left) { Drag(e.Location); Invalidate(); } }
    protected override void OnMouseUp(MouseEventArgs e) { Release(); }
    protected override void OnMouseWheel(MouseEventArgs e) { Wheel(e.Location, e.Delta); Invalidate(); }
    protected override void OnKeyPress(KeyPressEventArgs e) { Typed(e.KeyChar); Invalidate(); }

    protected static readonly Color Btn = Color.FromArgb(70, 70, 70), Txt = Color.FromArgb(230, 230, 230);
}

internal sealed class Main : Painted
{
    private string _status = "Status: ready";
    private bool _viewOpen, _fileOpen, _settings, _notice, _welcome, _dark;
    private Box? _applyBox;

    public Main(string[] args)
    {
        Text = "Zoo Drawn";
        Location = new Point(200, 150);
        ClientSize = new Size((int)(960 * DeviceDpi / 96f), (int)(600 * DeviceDpi / 96f));
        _welcome = args.Contains("--welcome");
        _settings = args.Contains("--modal");
        DpiChanged += (_, _) => Invalidate();
        // F8: the notice box over whatever is under the mouse (the robot's in-app window over a lesson's target)
        KeyPreview = true;
        KeyDown += (_, e) =>
        {
            if (e.KeyCode != Keys.F8) return;
            var c = PointToClient(Cursor.Position);
            _noticeAt = new PointF(Math.Clamp(c.X / K - 180, 0, 960 - 360), Math.Clamp(c.Y / K - 100, 30, 630 - 200));
            _notice = true;
            Invalidate();
        };
        _truth = TruthFile.From(args);
        if (_truth != null)
        {
            var timer = new System.Windows.Forms.Timer { Interval = 100 };
            timer.Tick += (_, _) => _truth.Write(Application.OpenForms.OfType<Painted>().ToList().SelectMany(f => f.Truth()).ToList());
            timer.Start();
        }
    }

    private readonly TruthFile? _truth;
    private PointF _noticeAt = new(380, 60);

    // ---- the standard elements (testapps/README.md), all painted; each says in the status line what was changed
    private string _name = "";
    private bool _nameFocus, _sound, _large, _qualityOpen, _dragVolume;
    private int _quality, _volume = 20, _tab, _listTop, _listSel = -1;
    private PointF? _ctxAt;
    private readonly bool[] _treeOpen = new bool[2];
    private string? _treeSel;
    private static readonly string[] Qualities = { "Low", "Medium", "High" };
    private const int ListRows = 7;

    private void Say(string s) => _status = "Status: " + s;
    /// <summary>A rectangle in the README's coordinates: below the 30 px menu bar.</summary>
    private RectangleF E(float x, float y, float w, float h) => L(x, y + 30, w, h);
    private RectangleF SliderRect => E(90, 308, 220, 30);
    private RectangleF ListRect => E(560, 160, 220, 180);

    private IEnumerable<(string text, int depth, int folder)> TreeRows()
    {
        yield return ((_treeOpen[0] ? "- " : "+ ") + "Documents", 0, 0);
        if (_treeOpen[0]) { yield return ("Report.txt", 1, -1); yield return ("Notes.txt", 1, -1); }
        yield return ((_treeOpen[1] ? "- " : "+ ") + "Pictures", 0, 1);
        if (_treeOpen[1]) yield return ("Photo.png", 1, -1);
    }

    private IEnumerable<Box> Elements()
    {
        var field = Color.FromArgb(30, 30, 30);
        yield return new Box(E(12, 160, 76, 28), "Name", null, BackColor, Txt, Frame: false);
        yield return new Box(E(90, 160, 220, 28), _name + (_nameFocus ? "|" : ""), null, field, Txt, Name: "Name box");
        yield return new Box(E(20, 198, 200, 28), (_sound ? "[x] " : "[ ] ") + "Enable sound", () => { _sound = !_sound; Say(_sound ? "Sound on" : "Sound off"); }, BackColor, Txt, Frame: false, Left: true);
        yield return new Box(E(20, 233, 90, 28), (_large ? "( ) " : "(o) ") + "Small", () => { _large = false; Say("Size Small"); }, BackColor, Txt, Frame: false, Left: true);
        yield return new Box(E(120, 233, 90, 28), (_large ? "(o) " : "( ) ") + "Large", () => { _large = true; Say("Size Large"); }, BackColor, Txt, Frame: false, Left: true);
        yield return new Box(E(12, 270, 76, 28), "Quality", null, BackColor, Txt, Frame: false);
        yield return new Box(E(90, 270, 160, 28), Qualities[_quality] + "   v", () => _qualityOpen = !_qualityOpen, field, Txt, Left: true);
        yield return new Box(E(12, 310, 76, 28), "Volume", null, BackColor, Txt, Frame: false);
        var s = SliderRect;
        yield return new Box(new RectangleF(s.X, s.Y + s.Height / 2 - 2 * K, s.Width, 4 * K), "", null, Color.FromArgb(110, 110, 110), Txt, Frame: false);
        yield return new Box(new RectangleF(s.X + s.Width * _volume / 100f - 6 * K, s.Y + 4 * K, 12 * K, s.Height - 8 * K), "", null, Color.FromArgb(90, 160, 230), Txt, Frame: false);
        // tabs
        yield return new Box(E(20, 350, 300, 120), "", null, Color.FromArgb(56, 56, 56), Txt);
        yield return new Box(E(20, 350, 90, 30), "General", () => { _tab = 0; Say("Tab General"); }, _tab == 0 ? Color.FromArgb(80, 80, 80) : Color.FromArgb(56, 56, 56), Txt);
        yield return new Box(E(110, 350, 100, 30), "Advanced", () => { _tab = 1; Say("Tab Advanced"); }, _tab == 1 ? Color.FromArgb(80, 80, 80) : Color.FromArgb(56, 56, 56), Txt);
        yield return new Box(E(28, 388, 280, 28), _tab == 0 ? "General options" : "Advanced options", null, Color.FromArgb(56, 56, 56), Txt, Frame: false);
        // the right-click area
        yield return new Box(E(330, 160, 190, 60), "Right-click here", null, Color.FromArgb(240, 240, 240), Color.Black);
        // the list, 7 rows at a time, and its scroll bar
        var lr = ListRect;
        yield return new Box(lr, "", null, field, Txt);
        for (int i = 0; i < ListRows; i++)
        {
            int n = _listTop + i;
            if (n >= 30) break;
            int item = n;
            yield return new Box(new RectangleF(lr.X, lr.Y + i * 24 * K + 2 * K, lr.Width - 16 * K, 24 * K), "Item " + (item + 1),
                                 () => { _listSel = item; Say("Item " + (item + 1)); }, item == _listSel ? Color.FromArgb(40, 80, 140) : field, Txt, Frame: false, Left: true);
        }
        yield return new Box(new RectangleF(lr.Right - 16 * K, lr.Y, 16 * K, lr.Height), "", null, Color.FromArgb(50, 50, 50), Txt, Frame: false);
        float thumbH = lr.Height * ListRows / 30f, thumbY = lr.Y + (lr.Height - thumbH) * _listTop / (30f - ListRows);
        yield return new Box(new RectangleF(lr.Right - 14 * K, thumbY, 12 * K, thumbH), "", null, Color.FromArgb(120, 120, 120), Txt, Frame: false);
        // the tree
        var tr = E(560, 360, 220, 150);
        yield return new Box(tr, "", null, field, Txt);
        int row = 0;
        foreach (var (text, depth, folder) in TreeRows().ToList())
        {
            var r = new RectangleF(tr.X + (4 + depth * 20) * K, tr.Y + (4 + row * 24) * K, tr.Width - (8 + depth * 20) * K, 24 * K);
            string name = folder >= 0 ? text[2..] : text;
            Action click = folder >= 0 ? () => { _treeOpen[folder] = !_treeOpen[folder]; _treeSel = name; Say(name); } : () => { _treeSel = name; Say(name); };
            yield return new Box(r, text, click, name == _treeSel ? Color.FromArgb(40, 80, 140) : field, Txt, Frame: false, Left: true);
            row++;
        }
    }

    /// <summary>The drop-down's list and the context menu, over everything else.</summary>
    private IEnumerable<Box> Popups()
    {
        if (_qualityOpen)
            for (int i = 0; i < 3; i++)
            {
                int q = i;
                yield return new Box(E(90, 298 + i * 28, 160, 28), Qualities[i], () => { _quality = q; _qualityOpen = false; Say("Quality " + Qualities[q]); }, Color.FromArgb(28, 28, 28), Txt);
            }
        if (_ctxAt is PointF c)
        {
            string[] items = { "Copy", "Paste", "Delete" };
            for (int i = 0; i < 3; i++)
            {
                string n = items[i];
                yield return new Box(new RectangleF(c.X, c.Y + i * 32 * K, 160 * K, 32 * K), n, () => { _ctxAt = null; Say(n); }, Color.FromArgb(28, 28, 28), Txt);
            }
        }
    }

    protected override bool Press(Point at)
    {
        _nameFocus = E(90, 160, 220, 28).Contains(at);
        if (_nameFocus) return true;
        if (Overlay()) return false;
        var s = SliderRect;
        if (s.Contains(at)) { _dragVolume = true; Drag(at); return true; }
        var lr = ListRect;
        if (new RectangleF(lr.Right - 16 * K, lr.Y, 16 * K, lr.Height).Contains(at))
        {
            _listTop = Math.Clamp(_listTop + (at.Y < lr.Y + lr.Height / 2 ? -5 : 5), 0, 30 - ListRows);
            return true;
        }
        return false;
    }

    /// <summary>Something modal is drawn over the elements: they take no press.</summary>
    private bool Overlay() => _settings || _welcome;

    protected override void Drag(Point at)
    {
        if (!_dragVolume) return;
        var s = SliderRect;
        int v = (int)Math.Round(Math.Clamp((at.X - s.X) / s.Width, 0, 1) * 100);
        if (v != _volume) { _volume = v; Say("Volume " + v); }
    }

    protected override void Release() => _dragVolume = false;

    protected override void Wheel(Point at, int delta)
    {
        if (ListRect.Contains(at)) _listTop = Math.Clamp(_listTop - Math.Sign(delta) * 3, 0, 30 - ListRows);
    }

    protected override void Typed(char c)
    {
        if (!_nameFocus) return;
        if (c == '\b') { if (_name.Length > 0) _name = _name[..^1]; }
        else if (!char.IsControl(c)) _name += c;
    }

    protected override void RightClick(Point at)
    {
        if (_welcome) { _welcome = false; return; }
        _ctxAt = !Overlay() && E(330, 160, 190, 60).Contains(at) ? at : null;
    }

    protected override bool Swallow(Point at)
    {
        if (_welcome) { _welcome = false; return true; }
        // an open drop-down or context menu: a click outside it only closes it
        if ((_qualityOpen || _ctxAt != null) && !Popups().Any(b => b.R.Contains(at)) && !(_qualityOpen && E(90, 270, 160, 28).Contains(at)))
        {
            _qualityOpen = false;
            _ctxAt = null;
            return true;
        }
        // an open menu: a click outside it and its header only closes it
        if ((_viewOpen || _fileOpen) && !Boxes().Any(b => b.Click != null && b.R.Contains(at) && b.R.Top < 110 * K && (b.R.Top < 30 * K || b.R.Width >= 180 * K)))
        {
            _viewOpen = _fileOpen = false;
            return true;
        }
        return false;
    }

    protected override IEnumerable<Box> Boxes()
    {
        // the menu bar
        yield return new Box(L(0, 0, 960, 30), "", null, Color.FromArgb(36, 36, 36), Txt, Frame: false);
        yield return new Box(L(6, 2, 60, 26), "File", () => { _fileOpen = !_fileOpen; _viewOpen = false; }, Color.FromArgb(36, 36, 36), Txt, Frame: false);
        yield return new Box(L(70, 2, 60, 26), "View", () => { _viewOpen = !_viewOpen; _fileOpen = false; }, Color.FromArgb(36, 36, 36), Txt, Frame: false);
        // the buttons and the status line
        yield return new Box(L(20, 50, 110, 36), "Settings", () => _settings = true, Btn, Txt);
        yield return new Box(L(150, 50, 110, 36), "Tools", ShowTools, Btn, Txt);
        yield return new Box(L(280, 50, 110, 36), "Notice", () => _notice = true, Btn, Txt);
        yield return _applyBox = new Box(L(410, 50, 110, 36), "Apply", () => _status = "Status: Applied", Btn, Txt);
        yield return new Box(L(20, 110, 500, 30), _status, null, BackColor, Txt, Frame: false);
        foreach (var b in Elements()) yield return b;
        foreach (var b in Popups()) yield return b;
        // the menus, drawn over everything
        if (_fileOpen)
        {
            yield return new Box(L(6, 30, 180, 36), "Exit", Close, Color.FromArgb(28, 28, 28), Txt);
        }
        if (_viewOpen)
        {
            yield return new Box(L(70, 30, 200, 36), "Show panel", () => { _status = "Status: Panel on"; _viewOpen = false; }, Color.FromArgb(28, 28, 28), Txt);
            yield return new Box(L(70, 66, 200, 36), "Hide panel", () => { _status = "Status: Panel off"; _viewOpen = false; }, Color.FromArgb(28, 28, 28), Txt);
        }
        if (_notice)
        {
            float nx = _noticeAt.X, ny = _noticeAt.Y;
            yield return new Box(L(nx, ny, 360, 200), "", () => { }, Color.FromArgb(250, 246, 225), Color.Black);
            yield return new Box(L(nx + 10, ny + 10, 300, 34), "Notice", null, Color.FromArgb(250, 246, 225), Color.Black, 18, true, false);
            yield return new Box(L(nx + 10, ny + 50, 300, 30), "Something happened", null, Color.FromArgb(250, 246, 225), Color.Black, Frame: false);
            yield return new Box(L(nx + 20, ny + 140, 90, 34), "Close", () => { _notice = false; _noticeAt = new PointF(380, 60); }, Color.FromArgb(220, 216, 200), Color.Black);
        }
        if (_settings)
        {
            // a modal dialog drawn inside: a dimmed backdrop takes every click outside it
            yield return new Box(L(0, 30, 960, 600), "", () => { }, Color.FromArgb(30, 30, 30), Txt, Frame: false);
            yield return new Box(L(290, 150, 380, 220), "", () => { }, Color.FromArgb(60, 60, 60), Txt);
            yield return new Box(L(300, 156, 300, 32), "Settings", null, Color.FromArgb(60, 60, 60), Txt, 18, true, false);
            yield return new Box(L(300, 192, 300, 28), "Choose options", null, Color.FromArgb(60, 60, 60), Txt, Frame: false);
            yield return new Box(L(310, 232, 200, 30), (_dark ? "[x] " : "[ ] ") + "Dark mode", () => _dark = !_dark, Color.FromArgb(60, 60, 60), Txt, Frame: false);
            yield return new Box(L(460, 316, 90, 34), "OK", () => _settings = false, Btn, Txt);
            yield return new Box(L(560, 316, 90, 34), "Cancel", () => _settings = false, Btn, Txt);
        }
        if (_welcome)
        {
            yield return new Box(L(280, 180, 400, 240), "", null, Color.FromArgb(40, 44, 52), Txt);
            yield return new Box(L(300, 200, 360, 50), "Welcome", null, Color.FromArgb(40, 44, 52), Color.White, 26, false, false);
            yield return new Box(L(300, 260, 360, 30), "Click anywhere to begin", null, Color.FromArgb(40, 44, 52), Color.LightGray, Frame: false);
        }
    }

    private void ShowTools()
    {
        var at = PointToScreen(Point.Round(_applyBox!.R.Location));
        new Tools { Location = new Point(at.X - (int)(20 * K), at.Y - (int)(50 * K)), Owner = this }.Show();
    }
}

internal sealed class Tools : Painted
{
    public Tools()
    {
        Text = "Tools";
        ClientSize = new Size((int)(300 * DeviceDpi / 96f), (int)(170 * DeviceDpi / 96f));
        FormBorderStyle = FormBorderStyle.FixedToolWindow;
        ShowInTaskbar = false;
    }

    protected override IEnumerable<Box> Boxes()
    {
        yield return new Box(L(10, 14, 280, 30), "Tool options", null, BackColor, Txt, Frame: false);
        yield return new Box(L(18, 100, 90, 34), "Close", Close, Btn, Txt);
    }
}
