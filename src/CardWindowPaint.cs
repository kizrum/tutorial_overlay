using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;

namespace TutorialOverlay;

/// <summary>Painting the step card: the header, why, checklist, notes, hint, buttons and icons.</summary>
internal sealed partial class CardWindow
{
    // ------------------------------------------------------------------ paint

    protected override void OnPaint(PaintEventArgs e) { }     // layered: see Present

    private void PaintCard(Graphics g, Size size)
    {
        Theme.Quality(g);
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;  // opaque surface: ClearType is fine
        var m = _model;
        g.Clear(Palette.Ink);
        _closeRect = RectangleF.Empty;
        _agentRect = RectangleF.Empty;
        var note = Note(m);
        foreach (var (part, r, index) in _parts)
        {
            switch (part)
            {
                case Part.Head: DrawHead(g, r); break;
                case Part.Banner: if (note != null) DrawNote(g, note.Value, r); break;
                case Part.Note: if (note != null) DrawNote(g, note.Value, r); break;
                case Part.Title:
                    using (var b = new SolidBrush(Palette.Text)) g.DrawString(m.Title, TitleFont, b, new RectangleF(r.X, r.Y, r.Width, r.Height + 2), Theme.Wrap);
                    break;
                case Part.Text:
                    using (var b = new SolidBrush(Palette.Text)) g.DrawString(m.Text, BodyFont, b, new RectangleF(r.X, r.Y, r.Width, r.Height + 2), Theme.Wrap);
                    break;
                case Part.WhyRow: DrawWhyRow(g, r); break;
                case Part.WhyBody: DrawWhyBody(g, r); break;
                case Part.Check: if (index < m.Checklist.Count) DrawCheck(g, r, m.Checklist[index]); break;
                case Part.Marked:
                    using (var b = new SolidBrush(Palette.TextDim)) g.DrawString(string.Format(Settings.Current.Text.Marked, m.Done, m.Required), Theme.Font(13 * _s), b, r.X, r.Y + 2 * _s);
                    break;
                case Part.Hint: DrawHint(g, r); break;
                case Part.Thread: DrawThread(g, r); break;
                case Part.Compose: DrawCompose(g, r); break;
                case Part.ChatRow: DrawChatRow(g, r); break;
            }
        }
        foreach (var bt in _buttons) DrawButton(g, bt);
    }

    /// <summary>"Step 3 of 8", a strip of short segments next to the close cross (no row of its own), and the cross.</summary>
    private void DrawHead(Graphics g, RectangleF r)
    {
        var m = _model;
        var loc = Settings.Current.Text;
        float s = _s, cy = r.Y + r.Height / 2;
        bool waiting = m.State == "waiting", outro = m.State == "outro";
        string a = _chatOpen ? "" : waiting ? loc.HeadWaiting : outro ? loc.HeadOutro : string.Format(loc.HeadStep, m.Prep ? 0 : m.Index + 1);
        string b = _chatOpen || waiting || outro || m.Total == 0 ? "" : string.Format(loc.HeadOf, m.Total);
        var fa = HeadFont(true);
        var fb = HeadFont(false);
        // the autoplay has the controls: a blue "AUTO" pill with a breathing dot leads the header (blue: not you acting)
        bool auto = AutoRunning(m) && !_chatOpen;
        if (auto)
        {
            var pf = Theme.Font(11 * s, true);
            string pt = loc.HeadAuto;
            float pw = Theme.Measure(pt, pf, 200 * s).Width + 26 * s, ph = 20 * s;
            var pill = new RectangleF(r.X, cy - ph / 2, pw, ph);
            using (var pp = Theme.Rounded(pill, ph / 2))
            {
                using (var bg = new SolidBrush(Palette.WithAlpha(Palette.Machine, 0.18f))) g.FillPath(bg, pp);
                using var rim = new Pen(Palette.Machine, 1.3f * s);
                g.DrawPath(rim, pp);
            }
            float breath = 0.55f + 0.45f * MathF.Sin(Environment.TickCount64 % 1400 / 1400f * MathF.Tau);
            using (var dot = new SolidBrush(Palette.WithAlpha(Palette.Machine, breath)))
                g.FillEllipse(dot, pill.X + 8 * s, cy - 3.5f * s, 7 * s, 7 * s);
            using (var tb = new SolidBrush(Palette.Machine)) g.DrawString(pt, pf, tb, pill.X + 19 * s, cy - pf.Height / 2f);
            r = new RectangleF(pill.Right + 8 * s, r.Y, r.Right - pill.Right - 8 * s, r.Height);
            a = a.ToLowerInvariant();
        }
        float aw = Theme.Measure(a, fa, 300 * s).Width;
        using (var br = new SolidBrush(outro ? Palette.Success : Palette.Text)) g.DrawString(a, fa, br, r.X, cy - fa.Height / 2f);
        float tx = r.X + aw;
        if (b.Length > 0)
        {
            using var br = new SolidBrush(Palette.TextDim);
            g.DrawString(b, fb, br, tx + 3 * s, cy - fb.Height / 2f);
            tx += 3 * s + Theme.Measure(b, fb, 300 * s).Width;
        }
        if (m.Completed && !_chatOpen)
        {
            var c = new PointF(tx + 15 * s, cy);
            using (var br = new SolidBrush(Palette.Success)) g.FillEllipse(br, c.X - 8 * s, c.Y - 8 * s, 16 * s, 16 * s);
            Theme.IconCheck(g, c, 11 * s, Palette.Ink, 2.2f * s);
            tx += 27 * s;
        }

        if (m.Controls.Contains("stop") || waiting)
        {
            _closeRect = new RectangleF(r.Right - 26 * s, cy - 13 * s, 26 * s, 26 * s);
            if (_hoverClose) using (var br = new SolidBrush(Palette.InkHover)) g.FillEllipse(br, _closeRect);
            Theme.IconCross(g, new PointF(_closeRect.X + 13 * s, cy), 14 * s, _hoverClose ? Palette.Text : Palette.TextDim, 2 * s);
        }

        // the assistant: green while it follows the lesson, grey and struck through while it is away; none for a replay
        float edge = _closeRect.IsEmpty ? r.Right : _closeRect.X - 2 * s;
        if (m.Agent.Length > 0)
        {
            bool on = m.Agent == "on";
            _agentRect = new RectangleF(edge - 24 * s, cy - 12 * s, 24 * s, 24 * s);
            var color = on ? Palette.Success : Palette.WithAlpha(Palette.TextDim, _hoverAgent ? 1f : 0.75f);
            Theme.IconAgent(g, new PointF(_agentRect.X + 12 * s, cy + 1 * s), 16 * s, color, 1.6f * s, !on);
            edge = _agentRect.X;
        }

        if (_chatOpen) { DrawBack(g, r, edge); return; }

        // the mini progress strip
        if (m.Total <= 0) return;
        float stripRight = edge - 8 * s;
        float avail = stripRight - (tx + 20 * s);
        int passed = outro ? m.Total : Math.Clamp((m.Prep ? 0 : m.Index) + (m.Completed ? 1 : 0), 0, m.Total);
        int now = outro || waiting || m.Prep || m.Completed ? -1 : m.Index;
        float segW = (m.Total > 12 ? 4 : 7) * s, gap = 2 * s, h = 3 * s;
        float width = m.Total * segW + (m.Total - 1) * gap;
        if (width <= avail && width <= 200 * s)
        {
            float x = stripRight - width;
            for (int i = 0; i < m.Total; i++)
            {
                var seg = new RectangleF(x + i * (segW + gap), cy - h / 2, segW, h);
                var accent = auto ? Palette.Machine : Palette.Accent;
                Color c = i < passed ? accent : i == now ? Palette.WithAlpha(accent, 0.5f) : Palette.Line;
                using var path = Theme.Rounded(seg, 1 * s);
                using var br = new SolidBrush(c);
                g.FillPath(br, path);
            }
        }
        else if (avail > 24 * s)
        {
            // too many steps for segments: one short bar
            float bw = Math.Min(avail, 90 * s);
            var track = new RectangleF(stripRight - bw, cy - h / 2, bw, h);
            using (var path = Theme.Rounded(track, 1 * s))
            using (var br = new SolidBrush(Palette.Line)) g.FillPath(br, path);
            float fw = bw * passed / m.Total;
            if (fw > 0.5f)
                using (var path = Theme.Rounded(new RectangleF(track.X, track.Y, fw, h), 1 * s))
                using (var br = new SolidBrush(auto ? Palette.Machine : Palette.Accent)) g.FillPath(br, path);
        }
    }

    private static bool AutoRunning(CardModel m) => m.AutoState is "starting" or "acting" or "verifying" or "between";

    /// <summary>The folded "why": a bulb, the label, the start of the text (while folded), a chevron.</summary>
    private void DrawWhyRow(Graphics g, RectangleF r)
    {
        float s = _s, cy = r.Y + r.Height / 2;
        var gold = Palette.Named["yellow"];
        if (_hoverWhy) gold = Lighten(gold, 0.25f);
        Theme.IconBulb(g, new PointF(r.X + 8 * s, cy + 1 * s), 16 * s, gold, 1.7f * s);
        var lf = Theme.Font(13 * s, true);
        var label = Settings.Current.Text.Why;
        float lw = Theme.Measure(label, lf, 300 * s).Width;
        using (var b = new SolidBrush(gold)) g.DrawString(label, lf, b, r.X + 22 * s, cy - lf.Height / 2f);
        Theme.IconChevronV(g, new PointF(r.Right - 7 * s, cy), 10 * s, _whyOpen, _hoverWhy ? Palette.Text : Palette.TextDim, 1.8f * s);
        if (!_whyOpen && _model.Why != null)
        {
            float px = r.X + 22 * s + lw + 8 * s, pw = r.Right - 22 * s - px;
            if (pw > 30 * s)
            {
                using var fmt = new StringFormat(StringFormat.GenericTypographic) { FormatFlags = StringFormatFlags.NoWrap, Trimming = StringTrimming.EllipsisCharacter, LineAlignment = StringAlignment.Center };
                using var b = new SolidBrush(Palette.WithAlpha(Palette.TextDim, 0.8f));
                g.DrawString(_model.Why.Replace('\n', ' '), SmallFont, b, new RectangleF(px, r.Y, pw, r.Height), fmt);
            }
        }
    }

    /// <summary>The open "why": clipped to the eased height, so it unrolls instead of popping in.</summary>
    private void DrawWhyBody(Graphics g, RectangleF r)
    {
        if (_model.Why == null) return;
        float s = _s;
        var state = g.Save();
        g.SetClip(r);
        float a = Math.Clamp(WhyEase, 0, 1);
        using (var pen = new Pen(Palette.WithAlpha(Palette.Named["yellow"], 0.45f * a), 2 * s))
            g.DrawLine(pen, r.X + 7 * s, r.Y + 8 * s, r.X + 7 * s, r.Y + _whyFull - 2 * s);
        using (var b = new SolidBrush(Palette.WithAlpha(Palette.TextDim, 0.4f + 0.6f * a)))
            g.DrawString(_model.Why, SmallFont, b, new RectangleF(r.X + 16 * s, r.Y + 8 * s, r.Width - 16 * s, _whyFull), Theme.Wrap);
        g.Restore(state);
    }

    private void DrawCheck(Graphics g, RectangleF r, (string label, bool done) item)
    {
        float s = _s;
        var c = new PointF(r.X + 9 * s, r.Y + 11 * s);
        if (item.done)
        {
            using (var b = new SolidBrush(Palette.Success)) g.FillEllipse(b, c.X - 9 * s, c.Y - 9 * s, 18 * s, 18 * s);
            Theme.IconCheck(g, c, 12 * s, Palette.Ink, 2.2f * s);
        }
        else using (var pen = new Pen(Palette.Line, 1.5f * s)) g.DrawEllipse(pen, c.X - 8 * s, c.Y - 8 * s, 16 * s, 16 * s);
        // the tick says "done"; the text stays readable (green text on dark reads worse, strike-through reads "disabled")
        using var tb = new SolidBrush(item.done ? Palette.TextDim : Palette.Text);
        g.DrawString(item.label, Theme.Font(14 * s), tb, new RectangleF(r.X + 26 * s, r.Y + 2 * s, r.Width - 26 * s, 22 * s), Theme.Wrap);
    }

    private void DrawNote(Graphics g, (string? title, string text, Color color, bool top) n, RectangleF r)
    {
        float s = _s, x = r.X, y = r.Y, w = r.Width, h = r.Height;
        using (var path = Theme.Rounded(r, Radius))
        {
            if (n.top) using (var b = new SolidBrush(Palette.WithAlpha(n.color, 0.06f))) g.FillPath(b, path);
            using var pen = new Pen(n.top ? Palette.WithAlpha(n.color, 0.55f) : Palette.Line, 1 * s);
            g.DrawPath(pen, path);
        }
        float tx = x + 34 * s, ty = y + 9 * s, tw = w - 44 * s;
        var ic = new PointF(x + 17 * s, y + 9 * s + 9 * s);
        if (Busy(_model) && !n.top)
        {
            float rr = 7 * s, ang = (Environment.TickCount % 1100) / 1100f * 360f;
            var c = new PointF(ic.X, y + h / 2);
            using (var track = new Pen(Palette.WithAlpha(n.color, 0.25f), 2.2f * s)) g.DrawEllipse(track, c.X - rr, c.Y - rr, 2 * rr, 2 * rr);
            using (var arc = new Pen(n.color, 2.2f * s) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                g.DrawArc(arc, c.X - rr, c.Y - rr, 2 * rr, 2 * rr, ang, 100);
        }
        else if (n.top) Theme.IconWarn(g, ic, 17 * s, n.color, 1.7f * s);
        else if (_model.Hint != null) Theme.IconMessage(g, ic, 16 * s, n.color, 1.7f * s);
        else using (var b = new SolidBrush(n.color)) g.FillEllipse(b, ic.X - 3.5f * s, ic.Y - 3.5f * s, 7 * s, 7 * s);
        if (n.title != null)
        {
            var tf = Theme.Font(14 * s, true);
            var th = Theme.Measure(n.title, tf, tw).Height;
            using var tb = new SolidBrush(Palette.Text);
            g.DrawString(n.title, tf, tb, new RectangleF(tx, ty, tw, th + 2), Theme.Wrap);
            ty += th + 2 * s;
        }
        using var db = new SolidBrush(Palette.Text);
        g.DrawString(n.text, SmallFont, db, new RectangleF(tx, ty, tw, r.Bottom - ty), Theme.Wrap);
    }

    /// <summary>The hotkeys; while the pointer is on an action, that action's name and key instead.</summary>
    private void DrawHint(Graphics g, RectangleF r)
    {
        var loc = Settings.Current.Text;
        string line;
        bool loud = false, dot = false;
        if (_flash != null) { line = _flash; loud = true; }
        else if (_hoverAgent && _model.Agent.Length > 0) { line = AgentStatus(); loud = true; dot = true; }
        else if (_hover is { Offline: true } ob) line = ob.Id == "outro_continue" ? loc.AgentOffContinue : loc.AgentOff;
        else if (_hover is { Custom: false, Enabled: true } hb && hb.Text.Length > 0 && hb.Action is not ("help_cancel" or "cant_find" or "dont_understand" or "help_other"))
        {
            var key = hb.Id == "help" ? "help" : hb.Action ?? "";
            line = Settings.Current.Hotkeys.TryGetValue(key, out var ch) ? $"{hb.Text} · {ch}" : hb.Text;
        }
        else line = _chatOpen ? loc.ChatHint : Settings.Current.HintLine(_model.State is "waiting" or "outro");
        if (line.Length == 0) return;
        if (dot)
        {
            // the state the icon stands for, in its colour, before the words
            float d = 7 * _s, cy = r.Y + HintFont.Height / 2f;
            using (var db = new SolidBrush(_model.Agent == "on" ? Palette.Success : Palette.TextDim)) g.FillEllipse(db, r.X, cy - d / 2, d, d);
            r = new RectangleF(r.X + d + 6 * _s, r.Y, r.Width - d - 6 * _s, r.Height);
        }
        using var b = new SolidBrush(loud ? Palette.Text : Palette.WithAlpha(Palette.TextDim, 0.85f));
        g.DrawString(line, HintFont, b, new RectangleF(r.X, r.Y, r.Width, r.Height + 2), Theme.Wrap);
    }

    /// <summary>What the assistant icon means now: here, or away (and for how long, once it is a minute or more).</summary>
    private string AgentStatus()
    {
        var loc = Settings.Current.Text;
        if (_model.Agent == "on") return loc.AgentOn;
        int min = _model.AgentSeen == default ? 0 : (int)(DateTime.UtcNow - _model.AgentSeen).TotalMinutes;
        return min >= 1 ? string.Format(loc.AgentOffFor, min) : loc.AgentOff;
    }

    private void DrawButton(Graphics g, Btn b)
    {
        float s = _s;
        bool hover = _hover == b && b.Enabled && !b.Offline;
        var r = b.Rect;
        if (b.IconOnly)
        {
            if (hover) using (var br = new SolidBrush(Palette.InkRaised)) g.FillEllipse(br, r);
            DrawIcon(g, b.Icon, new PointF(r.X + r.Width / 2, r.Y + r.Height / 2), hover ? Palette.Text : Palette.TextDim);
            return;
        }
        bool lit = (b.Enabled && !b.Offline) || b.Status;
        var fg = Theme.OutlineButton(g, r, b.Style, hover, lit, s);
        if (b.Offline)
        {
            // the struck-through assistant at the end says why it is dimmed; the caption keeps the rest of the room
            Theme.IconAgent(g, new PointF(r.Right - 18 * s, r.Y + r.Height / 2 + 1 * s), 15 * s, Palette.WithAlpha(Palette.TextDim, 0.7f), 1.5f * s, true);
            r = new RectangleF(r.X, r.Y, r.Width - 22 * s, r.Height);
        }
        var f = Theme.Font(13.5f * s, true);
        float iconW = b.Icon.Length > 0 ? 18 * s : 0;
        float textW = b.Text.Length > 0 ? Math.Min(Theme.Measure(b.Text, f, r.Width).Width, r.Width - iconW - (iconW > 0 ? 8 * s : 0) - (b.Left ? 28 : 16) * s) : 0;
        float total = iconW + (textW > 0 && iconW > 0 ? 8 * s : 0) + textW;
        float x = b.Left ? r.X + 14 * s : r.X + (r.Width - total) / 2, cy = r.Y + r.Height / 2;
        bool iconAfter = b.Icon == "check";
        float ix = iconAfter ? x + textW + 8 * s : x;
        float tx = iconAfter ? x : x + iconW + (iconW > 0 ? 8 * s : 0);
        var iconColor = b.Icon is "help" or "search" or "bulb" or "message" && lit ? Palette.Named["blue"] : fg;
        if (iconW > 0) DrawIcon(g, b.Icon, new PointF(ix + iconW / 2, cy), iconColor);
        if (textW > 0)
            using (var tb = new SolidBrush(fg))
            using (var fmt = new StringFormat(Theme.Center) { Alignment = StringAlignment.Near, Trimming = StringTrimming.EllipsisCharacter })
                g.DrawString(b.Text, f, tb, new RectangleF(tx, r.Y, textW + 2, r.Height), fmt);
    }

    private void DrawIcon(Graphics g, string icon, PointF c, Color color)
    {
        float s = _s;
        switch (icon)
        {
            case "back": Theme.IconChevron(g, c, 14 * s, true, color, 2.1f * s); break;
            case "undo": Theme.IconUndo(g, c, 19 * s, color, 2f * s); break;
            case "skip": Theme.IconSkip(g, c, 12 * s, color, 2f * s); break;
            case "check": Theme.IconCheck(g, c, 13 * s, color, 2.3f * s); break;
            case "help": Theme.IconQuestion(g, c, 16 * s, color, 1.9f * s); break;
            case "search": Theme.IconSearch(g, c, 16 * s, color, 1.9f * s); break;
            case "bulb": Theme.IconBulb(g, c, 16 * s, color, 1.8f * s); break;
            case "message": Theme.IconMessage(g, c, 16 * s, color, 1.8f * s); break;
            case "play":
            case "fast":
            {
                // a triangle (two for "to the end")
                using var b = new SolidBrush(color);
                float k = 5.5f * s;
                if (icon == "play") g.FillPolygon(b, new[] { new PointF(c.X - k * 0.8f, c.Y - k), new PointF(c.X + k, c.Y), new PointF(c.X - k * 0.8f, c.Y + k) });
                else
                    foreach (float dx in new[] { -k * 0.85f, k * 0.55f })
                        g.FillPolygon(b, new[] { new PointF(c.X + dx - k * 0.7f, c.Y - k * 0.9f), new PointF(c.X + dx + k * 0.7f, c.Y), new PointF(c.X + dx - k * 0.7f, c.Y + k * 0.9f) });
                break;
            }
            case "stop":
            {
                using var b = new SolidBrush(color);
                float k = 4.5f * s;
                using var p = Theme.Rounded(new RectangleF(c.X - k, c.Y - k, 2 * k, 2 * k), 1.5f * s);
                g.FillPath(b, p);
                break;
            }
        }
    }
}
