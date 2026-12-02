using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;

namespace TutorialOverlay;

/// <summary>A clickable pill button placed on screen by a "button" shape.</summary>
internal sealed class FloatButton : NoActivateForm
{
    public ButtonGeo Geo;
    private bool _hover;

    public FloatButton(ButtonGeo g) { Geo = g; Text = "TutorialOverlay button"; BackColor = Palette.Ink; }

    public void Apply(ButtonGeo g)
    {
        bool repaint = g.Text != Geo.Text || g.Style != Geo.Style || g.Color != Geo.Color;
        Geo = g;
        MoveTo(g.Rect);
        if (repaint) Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        Theme.Quality(g);
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
        g.Clear(Palette.Ink);
        var r = new RectangleF(0, 0, ClientSize.Width, ClientSize.Height);
        var style = Geo.Style is "secondary" or "ghost" or "danger" or "success" ? Geo.Style : "primary";
        Pill(g, r, style, _hover, true, Geo.Color, Geo.Scale);
        using var tb = new SolidBrush(TextOn(style));
        g.DrawString(Geo.Text, Theme.Font(14 * Geo.Scale, true), tb, r, Theme.Center);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        // pill-shaped window
        using var path = Theme.Rounded(new RectangleF(0, 0, Width, Height), Height / 2f);
        Region = new Region(path);
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (!IsHandleCreated) return;
        using var path = Theme.Rounded(new RectangleF(0, 0, Width, Height), Height / 2f);
        Region = new Region(path);
    }

    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hover = true; Cursor = Cursors.Hand; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hover = false; Invalidate(); }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button == MouseButtons.Left && ClientRectangle.Contains(e.Location))
            Engine.ButtonPressed(Geo.MarkId, Geo.ButtonId, Geo.Action, "button");
    }
}

/// <summary>Keeps one FloatButton window per visible "button" shape.</summary>
internal sealed class ButtonHost
{
    private readonly Dictionary<string, FloatButton> _windows = new();

    /// <summary>The on-screen buttons' windows.</summary>
    public IEnumerable<IntPtr> Handles => _windows.Values.Select(w => w.Handle);

    public void Update(List<ButtonGeo> buttons)
    {
        var keep = new HashSet<string>();
        foreach (var b in buttons)
        {
            keep.Add(b.Key);
            if (!_windows.TryGetValue(b.Key, out var w))
            {
                w = new FloatButton(b) { Bounds = b.Rect };
                _windows[b.Key] = w;
            }
            w.Apply(b);
            w.ShowQuiet();
        }
        foreach (var k in _windows.Keys.Where(k => !keep.Contains(k)).ToList())
        {
            _windows[k].Close();
            _windows[k].Dispose();
            _windows.Remove(k);
        }
    }
}
