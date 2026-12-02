using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;

namespace TutorialOverlay;

/// <summary>The step card's layout: measuring, the button rows, where the card goes on screen, notes.</summary>
internal sealed partial class CardWindow
{
    // ------------------------------------------------------------------ layout

    private float Pad => 18 * _s;
    private float ContentWidth => 372 * _s;
    private float Radius => 6 * _s;
    private Font HeadFont(bool bold) => Theme.Font(13 * _s, bold);
    private Font TitleFont => Theme.Font(17.5f * _s, true);
    private Font BodyFont => Theme.Font(14.5f * _s);
    private Font SmallFont => Theme.Font(13.5f * _s);
    private Font HintFont => Theme.Font(11.5f * _s);

    /// <summary>Lays the card out once (parts and buttons with their rectangles); painting only follows it.</summary>
    private Size Measure()
    {
        var m = _model;
        float s = _s, y = Pad, x = Pad, w = ContentWidth;
        _parts.Clear();
        _whyRect = RectangleF.Empty;
        _backRect = _composeRect = _chatRowRect = RectangleF.Empty;
        void Block(Part p, float h, float before, int index = 0)
        {
            y += before;
            _parts.Add((p, new RectangleF(x, y, w, h), index));
            y += h;
        }

        Block(Part.Head, 28 * s, 0);
        if (_chatOpen)
        {
            // the conversation, the line to type into, the keys
            Block(Part.Thread, LayoutThread(w), 10 * s);
            Block(Part.Compose, 42 * s, 12 * s);
            _composeRect = _parts[^1].r;
            _buttons.Clear();
            Block(Part.Hint, HintFont.Height, 10 * s);
            return new Size((int)Math.Ceiling(ContentWidth + Pad * 2), (int)Math.Ceiling(y + Pad * 0.7f));
        }
        var note = Note(m);
        if (note is { top: true } banner) Block(Part.Banner, NoteHeight(banner), 10 * s);
        bool help = _helpOpen && m.State is not ("waiting" or "outro");
        if (m.Title.Length > 0) Block(Part.Title, Theme.Measure(m.Title, TitleFont, w).Height, 8 * s);
        if (!help)
        {
            if (m.Text.Length > 0) Block(Part.Text, Theme.Measure(m.Text, BodyFont, w).Height, 6 * s);
            if (m.Why != null)
            {
                Block(Part.WhyRow, 22 * s, 10 * s);
                _whyRect = _parts[^1].r;
                _whyFull = Theme.Measure(m.Why, SmallFont, w - 16 * s).Height + 8 * s;
                float open = _whyFull * WhyEase;
                if (open >= 1) Block(Part.WhyBody, open, 0);
            }
            if (m.Chat.Count > 0)
            {
                // the conversation folded into one line, like "why"
                Block(Part.ChatRow, 32 * s, 10 * s);
                _chatRowRect = _parts[^1].r;
            }
            if (m.Checklist.Count > 0)
            {
                y += 6 * s;
                for (int i = 0; i < m.Checklist.Count; i++) Block(Part.Check, 26 * s, 0, i);
            }
            else if (m.Required > 1) Block(Part.Marked, 22 * s, 6 * s);
            if (note is { top: false } low) Block(Part.Note, NoteHeight(low), 12 * s);
        }
        BuildButtons(ref y);
        if (m.State is not ("waiting" or "outro") || HintHeight() > 0 || m.Agent == "off")
            Block(Part.Hint, Math.Max(HintHeight(), HintFont.Height), 10 * s);
        return new Size((int)Math.Ceiling(ContentWidth + Pad * 2), (int)Math.Ceiling(y + Pad * 0.7f));
    }

    private void BuildButtons(ref float y)
    {
        var m = _model;
        float s = _s, h = 36 * s, gap = 8 * s, x0 = Pad, right = Pad + ContentWidth;
        _buttons.Clear();

        if (m.Extra.Count > 0)
        {
            y += 12 * s;
            float x = x0, bh = 34 * s;
            foreach (var b in m.Extra)
            {
                bool off = b.Id == "outro_continue" && m.Agent == "off";   // the next lesson is the agent's to write
                float w = TextW(b.Text) + 28 * s + (off ? 22 * s : 0);
                if (x + w > right && x > x0) { x = x0; y += bh + gap; }
                _buttons.Add(new Btn { Id = b.Id, Text = b.Text, Style = b.Style, Action = b.Action, Custom = true, Offline = off, Rect = new RectangleF(x, y, Math.Min(w, ContentWidth), bh) });
                x += w + gap;
            }
            y += bh;
        }

        if (m.State is "waiting" or "outro") return;
        var loc = Settings.Current.Text;
        if (!_helpOpen && m.AutoAvailable) AutoButtons(ref y);
        if (_helpOpen)
        {
            // the kinds of trouble, one per line, then a way out
            y += 12 * s;
            float lh = 40 * s;
            foreach (var (id, text, icon) in new[] { ("cant_find", loc.CantFind, "search"), ("dont_understand", loc.DontGet, "bulb"), ("help_other", loc.Other, "message") })
            {
                // "something else" is a question for the agent; the other two the card answers itself
                _buttons.Add(new Btn { Id = id, Action = id, Text = text, Icon = icon, Left = true, Offline = id == "help_other" && m.Agent == "off", Rect = new RectangleF(x0, y, ContentWidth, lh) });
                y += lh + gap;
            }
            float cw = Math.Max(96 * s, TextW(loc.Cancel) + 32 * s);
            _buttons.Add(new Btn { Id = "help_cancel", Action = "help_cancel", Text = loc.Cancel, Style = "ghost", Rect = new RectangleF(right - cw, y, cw, h) });
            y += h;
            return;
        }

        // quiet icons on the left; only the ones that can do something now are shown
        var left = new List<Btn>();
        if (m.Controls.Contains("back") && m.CanBack)
            left.Add(new Btn { Id = "back", Action = "back", Icon = "back", Text = loc.Back, IconOnly = true });
        if (m.Controls.Contains("undo") && m.CanUndo)
            left.Add(new Btn { Id = "undo", Action = "undo", Icon = "undo", Text = loc.Undo, IconOnly = true });
        if (m.Controls.Contains("skip") && !m.Completed)
            left.Add(new Btn { Id = "skip", Action = "skip", Icon = "skip", Text = loc.Skip, IconOnly = true });
        // Help and Done on the right, Done at the very corner: "forward" is always in the same place
        var rightBtns = new List<Btn>();
        if (m.Controls.Contains("help") && !m.Completed)
            rightBtns.Add(new Btn { Id = "help", Action = "help_open", Icon = "help", Text = loc.Help, Style = m.HelpPending ? "active" : "secondary" });
        if (m.Controls.Contains("done"))
            rightBtns.Add(new Btn
            {
                Id = "done", Action = "done", Icon = "check", Text = m.Completed ? loc.Got : loc.Done,
                Style = m.Completed ? "success" : "primary", Enabled = !m.Completed, Status = m.Completed,
            });
        if (left.Count + rightBtns.Count == 0) return;
        y += 14 * s;
        float lx = x0;
        foreach (var b in left)
        {
            b.Rect = new RectangleF(lx, y, h, h);
            _buttons.Add(b);
            lx += h + 2 * s;
        }
        float rx = right;
        for (int i = rightBtns.Count - 1; i >= 0; i--)
        {
            var b = rightBtns[i];
            float bw = TextW(b.Text) + 18 * s + 6 * s + 30 * s;
            b.Rect = new RectangleF(rx - bw, y, bw, h);
            _buttons.Add(b);
            rx -= bw + gap;
        }
        y += h;
    }

    /// <summary>
    /// "Show me" (this step) and "To the end"; while it runs, Stop; once it handed the controls back, "Continue
    /// automatically"; the first time, "Got it, start" under the note about the mouse moving by itself.
    /// </summary>
    private void AutoButtons(ref float y)
    {
        var m = _model;
        var loc = Settings.Current.Text;
        float s = _s, h = 32 * s, gap = 8 * s, x = Pad;
        var row = new List<Btn>();
        switch (m.AutoState)
        {
            case "intro":
                row.Add(new Btn { Id = "auto_go", Action = "autoplay_intro_ok", Icon = "play", Text = loc.AutoIntroGo, Style = "primary" });
                row.Add(new Btn { Id = "auto_cancel", Action = "autoplay_intro_cancel", Text = loc.Cancel, Style = "ghost" });
                break;
            case "starting" or "acting" or "verifying" or "between":
                row.Add(new Btn { Id = "auto_stop", Action = "autoplay_stop", Icon = "stop", Text = loc.AutoStop, Style = "active" });
                break;
            case "paused":
                if (m.AutoCanResume) row.Add(new Btn { Id = "auto_resume", Action = "autoplay_resume", Icon = "play", Text = loc.AutoResume, Style = "secondary" });
                break;
            default:
                if (m.Completed || m.Prep) return;
                row.Add(new Btn { Id = "auto_step", Action = "autoplay_step", Icon = "play", Text = loc.ShowMe, Style = "ghost" });
                row.Add(new Btn { Id = "auto_all", Action = "autoplay_all", Icon = "fast", Text = loc.ShowAll, Style = "ghost" });
                break;
        }
        if (row.Count == 0) return;
        y += 12 * s;
        foreach (var b in row)
        {
            float bw = Math.Min(ContentWidth, TextW(b.Text) + (b.Icon.Length > 0 ? 30 * s : 0) + 26 * s);
            if (x + bw > Pad + ContentWidth && x > Pad) { x = Pad; y += h + gap; }
            b.Rect = new RectangleF(x, y, bw, h);
            _buttons.Add(b);
            x += bw + gap;
        }
        y += h;
    }

    private float TextW(string t) => Theme.Measure(t, Theme.Font(13.5f * _s, true), 600 * _s).Width;

    private float HintHeight()
    {
        var line = Settings.Current.HintLine(_model.State is "waiting" or "outro");
        return line.Length == 0 ? 0 : Theme.Measure(line, HintFont, ContentWidth).Height;
    }

    /// <summary>
    /// A card that only changed height keeps the edge nearest the screen edge: in the lower half it grows upward,
    /// in the upper half downward — never out of the work area, so placement has no reason to jump.
    /// </summary>
    private static Rectangle Anchored(Rectangle old, Size size, Rectangle work)
    {
        if (old.Width <= 10) return new Rectangle(old.Location, size);
        bool bottom = old.Top + old.Height / 2 > work.Top + work.Height / 2;
        int y = bottom ? old.Bottom - size.Height : old.Top;
        y = Math.Max(work.Top, Math.Min(y, work.Bottom - size.Height));
        int x = Math.Max(work.Left, Math.Min(old.X, work.Right - size.Width));
        return new Rectangle(x, y, size.Width, size.Height);
    }

    /// <summary>Where a dragged card goes: where the hand puts it, stopped whole inside the monitor's work area.</summary>
    internal static Point DragTo(Point wanted, Size size, Rectangle work) => new(
        Math.Clamp(wanted.X, work.Left, Math.Max(work.Left, work.Right - size.Width)),
        Math.Clamp(wanted.Y, work.Top, Math.Max(work.Top, work.Bottom - size.Height)));

    private void Place(CardModel m, Rectangle work)
    {
        float s = _s, margin = 16 * s;
        var size = _size;
        var avoid = m.Avoid.Select(r => { r.Inflate(14 * s, 14 * s); return r; }).ToList();
        Rectangle At(float x, float y) => new((int)x, (int)y, size.Width, size.Height);
        // stay where we are while that spot is still free (no jumping around)
        var current = Anchored(Bounds, size, work);
        if (_target != Rectangle.Empty && work.Contains(current) && !Intersects(current, avoid)) { MoveTo(current); return; }
        var cands = new List<Rectangle>
        {
            At(work.Right - size.Width - margin, work.Bottom - size.Height - margin),
            At(work.Left + margin, work.Bottom - size.Height - margin),
            At(work.Right - size.Width - margin, work.Top + margin + 40 * s),
            At(work.Left + margin, work.Top + margin + 40 * s),
            At(work.Left + (work.Width - size.Width) / 2f, work.Bottom - size.Height - margin),
            At(work.Left + (work.Width - size.Width) / 2f, work.Top + margin + 40 * s),
            At(work.Right - size.Width - margin, work.Top + (work.Height - size.Height) / 2f),
            At(work.Left + margin, work.Top + (work.Height - size.Height) / 2f),
        };
        var best = cands.FirstOrDefault(c => !Intersects(c, avoid));
        if (best == Rectangle.Empty) best = cands.OrderBy(c => avoid.Sum(a => Overlap(c, a))).First();
        _target = best;
        MoveTo(best);
    }

    private static bool Intersects(RectangleF r, IEnumerable<RectangleF> rs) => rs.Any(a => a.IntersectsWith(r));
    private static float Overlap(RectangleF a, RectangleF b) { var i = RectangleF.Intersect(a, b); return i.Width * i.Height; }

    private void Relayout()
    {
        _sig = "";            // next UpdateModel re-measures
        UpdateModel(_model);
    }

    /// <summary>Waiting for the next steps or for an answer to "help": show motion, not a frozen card.</summary>
    private static bool Busy(CardModel m) => m.State == "waiting" || (m.HelpPending && m.Hint == null) || m.Checking || AutoRunning(m);

    /// <summary>
    /// One message: the agent's hint, else "checking / sent", else why targets are hidden. A problem that blocks the
    /// step (an issue) goes on top, under the header — it is the first thing to read; the rest sits above the buttons.
    /// </summary>
    private (string? title, string text, Color color, bool top)? Note(CardModel m)
    {
        var loc = Settings.Current.Text;
        if (m.State == "waiting") return (m.HintTitle, m.Hint ?? loc.Preparing, Palette.Named["blue"], false);
        // the autoplay: blue while it has the controls (not the user acting), red when it stopped in front of what
        // cannot be undone; on top — it is what the user must read first
        if (m.AutoNote != null) return (m.AutoTitle, m.AutoNote, m.AutoDanger ? Palette.Danger : Palette.Machine, true);
        if (m.Hint != null) return (m.HintTitle, m.Hint, Palette.Named["blue"], false);
        if (m.Checking) return (null, loc.Checking, Palette.Named["blue"], false);
        if (m.HelpPending && m.Chat.Count == 0) return (null, m.Highlighting ? loc.Highlighting + " " + loc.HelpSent : loc.HelpSent, Palette.Named["blue"], false);
        if (m.Issue != null) return (null, m.Issue, Palette.Warn, true);
        if (m.DangerNote != null) return (null, m.DangerNote, Palette.Danger, true);
        if (m.Review) return (null, loc.Review, Palette.Named["blue"], false);
        return null;
    }

    private float NoteHeight((string? title, string text, Color color, bool top) n)
    {
        float s = _s, w = ContentWidth - 44 * s;
        float h = Theme.Measure(n.text, SmallFont, w).Height;
        if (n.title != null) h += Theme.Measure(n.title, Theme.Font(14 * s, true), w).Height + 2 * s;
        return h + 18 * s;
    }
}
