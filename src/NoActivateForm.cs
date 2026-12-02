using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;

namespace TutorialOverlay;

/// <summary>Base for our clickable windows: topmost, no taskbar entry, never steals focus, hidden from capture.</summary>
internal class NoActivateForm : Form
{
    public NoActivateForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        BackColor = Palette.Ink;
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.Style = Native.WS_POPUP;
            cp.ExStyle |= Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOPMOST;
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (Settings.Global.HideFromCapture) Native.SetWindowDisplayAffinity(Handle, Native.WDA_EXCLUDEFROMCAPTURE);
        int round = 2; // DWMWCP_ROUND (Windows 11)
        Native.DwmSetWindowAttribute(Handle, Native.DWMWA_WINDOW_CORNER_PREFERENCE, ref round, 4);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == Native.WM_MOUSEACTIVATE) { m.Result = (IntPtr)Native.MA_NOACTIVATE; return; }
        base.WndProc(ref m);
    }

    public void ShowQuiet()
    {
        if (!Visible) Show();
        Native.SetWindowPos(Handle, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
    }

    /// <summary>Moves and sizes the window in one go; a new size drops the old pixels and paints at once.</summary>
    public virtual void MoveTo(Rectangle r)
    {
        if (Bounds == r) return;
        bool resized = r.Size != Size;
        Native.SetWindowPos(Handle, Native.HWND_TOPMOST, r.X, r.Y, r.Width, r.Height,
            Native.SWP_NOACTIVATE | (resized ? Native.SWP_NOCOPYBITS : 0));
        if (resized) { Invalidate(); Update(); }
    }

    protected static void Pill(Graphics g, RectangleF r, string style, bool hover, bool enabled, Color accent, float s)
    {
        using var path = Theme.Rounded(r, r.Height / 2);
        Color fill = style switch
        {
            "primary" => accent,
            "success" => Palette.Success,
            "danger" => Color.FromArgb(255, 96, 36, 44),
            "ghost" => Color.Transparent,
            _ => Palette.InkRaised,
        };
        if (hover && enabled) fill = style is "primary" or "success" ? Lighten(fill, 0.12f) : (style == "ghost" ? Palette.InkRaised : Palette.InkHover);
        if (!enabled) fill = Palette.WithAlpha(fill, 0.45f);
        if (fill.A > 0) using (var b = new SolidBrush(fill)) g.FillPath(b, path);
        if (style is "secondary" or "ghost" or "danger")
            using (var pen = new Pen(Palette.WithAlpha(Palette.Line, enabled ? 1 : 0.5f), 1 * s)) g.DrawPath(pen, path);
    }

    protected static Color Lighten(Color c, float k) => Color.FromArgb(c.A,
        (int)(c.R + (255 - c.R) * k), (int)(c.G + (255 - c.G) * k), (int)(c.B + (255 - c.B) * k));

    protected static Color TextOn(string style) => style is "primary" or "success" ? Palette.Ink : Palette.Text;
}
