using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;

namespace TutorialOverlay;

/// <summary>
/// The line the user types a question into, laid exactly over the card's input line. The card can't take keyboard
/// input (it never activates, so the app keeps focus) — this window does, briefly. Enter sends and the line stays for
/// the next question; Esc goes back to the step; clicking elsewhere closes it and the card keeps what was typed.
/// </summary>
internal sealed class ComposeBox : Form
{
    private readonly TextBox _box;
    private readonly IntPtr _returnTo;
    private readonly float _s;
    private Sketch _sketch;
    private readonly Action<string, Sketch?> _send;
    private readonly Action<ComposeBox, string, Sketch?, bool> _closed;
    private bool _sketching, _done;
    private RectangleF _thumbRect, _thumbX, _pencilRect, _sendRect;
    private string _hover = "";
    private Bitmap? _thumb;

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr h);

    /// <param name="send">a question to send (the sketch, if any, now belongs to the receiver)</param>
    /// <param name="closed">the box closed: what was typed and marked and not sent, and whether to go back to the step</param>
    public ComposeBox(Rectangle at, float s, string draft, Sketch? sketch, string placeholder,
        Action<string, Sketch?> send, Action<ComposeBox, string, Sketch?, bool> closed)
    {
        _s = s;
        _send = send;
        _closed = closed;
        _sketch = sketch ?? new Sketch();
        _returnTo = GetForegroundWindow();
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        DoubleBuffered = true;
        BackColor = Palette.Ink;
        KeyPreview = true;
        Text = "TutorialOverlay question";
        Bounds = at;
        _box = new TextBox
        {
            BorderStyle = BorderStyle.None, BackColor = Palette.Ink, ForeColor = Palette.Text,
            Font = Theme.Font(13.5f * s), PlaceholderText = placeholder, Text = draft,
        };
        Controls.Add(_box);
        _box.KeyDown += (_, e) =>
        {
            if (e.KeyCode == System.Windows.Forms.Keys.Enter) { e.SuppressKeyPress = true; Submit(); }
            else if (e.KeyCode == System.Windows.Forms.Keys.Escape) { e.SuppressKeyPress = true; Finish(true); }
        };
        Relayout();
        _box.SelectionStart = _box.TextLength;
    }

    /// <summary>The card moved or grew: stay over its input line.</summary>
    public void Follow(Rectangle r)
    {
        if (_done) return;
        Native.SetWindowPos(Handle, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
        if (Bounds == r) return;
        Bounds = r;
        Relayout();
        Invalidate();
    }

    /// <summary>Takes the keyboard (the card was clicked, so this process may).</summary>
    public void Grab()
    {
        if (_sketching || _done) return;
        Activate();
        SetForegroundWindow(Handle);
        _box.Focus();
    }

    /// <summary>Closed by the card (its step changed, it hid): what was typed goes back to it.</summary>
    public void Dismiss() => Finish(false, false);

    private long _shownAt;
    private int _regrabs;

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        _shownAt = Environment.TickCount64;
        _box.Focus();
    }

    private void Relayout()
    {
        float s = _s, w = ClientSize.Width, h = ClientSize.Height, b = 28 * s;
        _sendRect = new RectangleF(w - 6 * s - b, (h - b) / 2, b, b);
        _pencilRect = new RectangleF(_sendRect.X - 4 * s - b, (h - b) / 2, b, b);
        float x = 12 * s;
        _thumb?.Dispose();
        _thumb = null;
        _thumbRect = _thumbX = RectangleF.Empty;
        if (!_sketch.Empty)
        {
            // what was marked, as a small picture with a cross to drop it (a click on it draws again)
            _thumbRect = new RectangleF(6 * s, 5 * s, 50 * s, h - 10 * s);
            _thumbX = new RectangleF(_thumbRect.Right - 13 * s, _thumbRect.Y - 1 * s, 14 * s, 14 * s);
            _thumb = _sketch.Render();
            x = _thumbRect.Right + 8 * s;
        }
        int th = _box.PreferredHeight;
        _box.Bounds = Rectangle.Round(new RectangleF(x, (h - th) / 2f, Math.Max(10, _pencilRect.X - 6 * s - x), th));
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int round = 3;      // small rounding, like the card's input line under it
        Native.DwmSetWindowAttribute(Handle, Native.DWMWA_WINDOW_CORNER_PREFERENCE, ref round, 4);
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        if (!Visible || _sketching || _done) return;
        var fg = GetForegroundWindow();
        string who;
        try { who = System.Diagnostics.Process.GetProcessById(Native.ProcessId(fg)).ProcessName; } catch { who = "?"; }
        // just opened, and another window took the keyboard at once (the app the click came from, re-asserting its
        // focus): that is not the user clicking away — take it back, a few times at most
        if (Environment.TickCount64 - _shownAt < 600 && _regrabs < 3)
        {
            _regrabs++;
            Log.Info($"question box: focus taken by {who} right after opening, taking it back");
            BeginInvoke(new Action(Grab));
            return;
        }
        Log.Info($"question box: closed, focus went to {who}");
        // clicking elsewhere: the box goes, the card keeps the draft
        BeginInvoke(new Action(() => Finish(false, false)));
    }

    private void Submit()
    {
        var text = _box.Text.Trim();
        if (text.Length == 0 && _sketch.Empty) { _box.Focus(); return; }
        if (text.Length == 0) text = Settings.Current.Text.ChatSketchOnly;
        var sk = _sketch.Empty ? null : _sketch;
        if (sk == null) _sketch.Dispose();
        _sketch = new Sketch();
        _box.Text = "";
        Relayout();
        Invalidate();
        _send(text, sk);
    }

    private void Finish(bool back, bool returnFocus = true)
    {
        if (_done) return;
        _done = true;
        var keep = _sketch.Empty ? null : _sketch;
        if (keep == null) _sketch.Dispose();
        var r = _returnTo;
        _closed(this, _box.Text, keep, back);
        Close();
        if (back && returnFocus && r != IntPtr.Zero) SetForegroundWindow(r);
    }

    /// <summary>Pencil: hide, let the user mark the area on a frozen screen, come back with the text intact.</summary>
    public void StartSketch()
    {
        if (_sketching || _done) return;
        _sketching = true;
        Hide();
        // give DWM a moment to drop this window before the screen is frozen
        var t = new System.Windows.Forms.Timer { Interval = 120 };
        t.Tick += (_, _) =>
        {
            t.Dispose();
            if (IsDisposed) return;
            SketchPad.Open(_sketch, _ =>
            {
                if (IsDisposed) return;
                Show();
                Activate();
                _box.Focus();
                _sketching = false;
                Relayout();
                Invalidate();
            });
        };
        t.Start();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var hv = _thumbX.Contains(e.Location) ? "thumbx" : _thumbRect.Contains(e.Location) ? "thumb"
            : _pencilRect.Contains(e.Location) ? "pencil" : _sendRect.Contains(e.Location) ? "send" : "";
        if (hv != _hover) { _hover = hv; Cursor = hv.Length > 0 ? Cursors.Hand : Cursors.Default; Invalidate(); }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left) return;
        switch (_hover)
        {
            case "thumbx": _sketch.Strokes.Clear(); Relayout(); Invalidate(); _box.Focus(); break;
            case "thumb" or "pencil": StartSketch(); break;
            case "send": Submit(); break;
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        Theme.Quality(g);
        float s = _s, w = ClientSize.Width, h = ClientSize.Height;
        g.Clear(Palette.Ink);
        using (var path = Theme.Rounded(new RectangleF(0.5f, 0.5f, w - 1, h - 1), 7 * s))
        using (var pen = new Pen(Palette.Accent, 1.2f * s))
            g.DrawPath(pen, path);
        if (_thumb != null)
        {
            var st = g.Save();
            using (var clip = Theme.Rounded(_thumbRect, 4 * s)) g.SetClip(clip);
            // cover the box: the middle of the picture, where the marks are
            float k = Math.Max(_thumbRect.Width / _thumb.Width, _thumbRect.Height / _thumb.Height);
            float iw = _thumb.Width * k, ih = _thumb.Height * k;
            g.DrawImage(_thumb, _thumbRect.X + (_thumbRect.Width - iw) / 2, _thumbRect.Y + (_thumbRect.Height - ih) / 2, iw, ih);
            g.Restore(st);
            using (var path = Theme.Rounded(_thumbRect, 4 * s))
            using (var pen = new Pen(_hover == "thumb" ? Palette.TextDim : Palette.Line, 1 * s)) g.DrawPath(pen, path);
            using (var xb = new SolidBrush(Palette.WithAlpha(Palette.Ink, 0.9f))) g.FillEllipse(xb, _thumbX);
            Theme.IconCross(g, new PointF(_thumbX.X + _thumbX.Width / 2, _thumbX.Y + _thumbX.Height / 2), 7 * s, _hover == "thumbx" ? Palette.Text : Palette.TextDim, 1.5f * s);
        }
        var pc = _hover == "pencil" ? Palette.Text : _sketch.Empty ? Palette.TextDim : Palette.Accent;
        if (_hover == "pencil") using (var hb = new SolidBrush(Palette.InkRaised)) using (var p = Theme.Rounded(_pencilRect, 6 * s)) g.FillPath(hb, p);
        Theme.IconPencil(g, new PointF(_pencilRect.X + _pencilRect.Width / 2, _pencilRect.Y + _pencilRect.Height / 2), 16 * s, pc, 1.6f * s);
        Theme.OutlineButton(g, _sendRect, "primary", _hover == "send", true, s);
        CardWindow.DrawSendArrow(g, new PointF(_sendRect.X + _sendRect.Width / 2, _sendRect.Y + _sendRect.Height / 2), Palette.Accent, s);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _thumb?.Dispose();
        base.Dispose(disposing);
    }
}
