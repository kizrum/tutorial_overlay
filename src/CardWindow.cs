using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;

namespace TutorialOverlay;

/// <summary>
/// The step card, "outline" look: header (step n of N, a mini progress strip, close), title, text, a folded "why",
/// checklist, one message, a row of actions (Back / Undo / Skip as quiet icons, Help, Done) and the agent's buttons.
/// It positions itself away from every target and label, and the user can drag it (then it stays put).
/// When only its height changes (the "why" opens, a hint arrives) it keeps the edge nearest the screen edge,
/// so a card in a bottom corner grows upward and its buttons stay under the cursor.
/// </summary>
internal sealed partial class CardWindow : NoActivateForm
{
    private sealed class Btn
    {
        public string Id = "", Text = "", Style = "secondary";
        public string? Action;
        public bool Custom, Enabled = true;
        public RectangleF Rect;
        public string Icon = "";
        public bool IconOnly;      // quiet round icon button; its name shows in the bottom line on hover
        public bool Left;          // content aligned left (the help choices)
        public bool Status;        // shows a state ("Got it!"): drawn bright, but not clickable
        public bool Offline;       // needs the agent, which is away: dimmed, a click only says to write to it in the chat
    }

    private enum Part { Head, Banner, Title, Text, WhyRow, WhyBody, Check, Marked, Note, Hint, Thread, Compose, ChatRow }

    private CardModel _model = new();
    private string _sig = "";
    private float _s = 1;
    private Size _size = new(10, 10);
    private readonly List<Btn> _buttons = new();
    private readonly List<(Part part, RectangleF r, int index)> _parts = new();
    private Btn? _hover, _pressed;
    private RectangleF _closeRect, _whyRect, _agentRect;
    private bool _hoverClose, _hoverWhy, _hoverAgent;
    // a dimmed button was pressed: the bottom line says what to do instead, for a few seconds
    private string? _flash;
    private long _flashUntil;
    private const int FlashMs = 4000;
    // the step's conversation ("Something else"): the card shows it instead of the step until the user goes back
    private bool _chatOpen;
    private readonly Dictionary<int, int> _seen = new();   // per step: messages the user has seen (more: a dot on its row)
    private long _replyTick;                    // the last "answer waits on another step" the card has told about
    private int ChatSeen => _seen.GetValueOrDefault(_model.Index);
    private RectangleF _backRect, _composeRect, _chatRowRect;
    private bool _hoverChat;
    private ComposeBox? _compose;               // the line the user types into, laid exactly over _composeRect
    private string _draft = "";                 // what was typed and not sent (kept when the user clicks away)
    private Sketch? _draftSketch;               // and what was marked with it
    private readonly List<Bubble> _bubbles = new();
    private readonly Dictionary<string, Bitmap?> _thumbs = new();

    private sealed class Bubble
    {
        public ChatLine? Line;
        public bool Typing;
        public RectangleF R;                    // relative to the thread's top left
        public float LabelH, TitleH, TextH, ImgH;
    }
    private Point? _dragFrom;
    private Point _dragOrigin;
    private bool _pinned;
    private int _pinnedStepVersion = -1;
    private bool _helpOpen;                 // "?" pressed: showing the help choices
    private int _helpStepVersion = -1;
    private string _hotkeySig = "";
    private readonly Dictionary<int, string> _hotkeyIds = new();
    private Rectangle _target;
    // "why": folded to one line; opened, it stays open for the rest of the lesson. The height is eased, never jumps.
    private object? _lesson;
    private bool _whyOpen;
    private float _whyFrac;
    private long _whyTick;
    private float _whyFull;

    private const float WhyMs = 200f;

    public CardWindow() { Text = "TutorialOverlay step"; Size = new Size(10, 10); }

    // ------------------------------------------------------------------ layered window
    // The card is a layered window: each frame is drawn into a picture and handed over together with the window's
    // place and size (UpdateLayeredWindow). A plain window shows its new size a frame before its new picture, the
    // old one pinned to the top: a card growing upward ("why") had its buttons jump up and back every frame.

    private bool _dirty = true, _flushQueued;

    protected override CreateParams CreateParams
    {
        get { var cp = base.CreateParams; cp.ExStyle |= Native.WS_EX_LAYERED; return cp; }
    }

    protected override void OnInvalidated(InvalidateEventArgs e)
    {
        base.OnInvalidated(e);
        _dirty = true;
        if (_flushQueued || !IsHandleCreated) return;
        _flushQueued = true;
        BeginInvoke(() => { _flushQueued = false; if (_dirty) Present(Bounds); });
    }

    public override void MoveTo(Rectangle r)
    {
        if (r == Bounds && !_dirty) return;
        if (r.Size == Size && !_dirty)
        {
            // only moved (dragged): the picture stays
            Native.SetWindowPos(Handle, Native.HWND_TOPMOST, r.X, r.Y, 0, 0, Native.SWP_NOACTIVATE | Native.SWP_NOSIZE);
            return;
        }
        Present(r);
    }

    private void Present(Rectangle r)
    {
        if (!IsHandleCreated || r.Width <= 0 || r.Height <= 0) return;
        _dirty = false;
        using var content = new Bitmap(r.Width, r.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(content)) PaintCard(g, r.Size);
        using var frame = new Bitmap(r.Width, r.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(frame))
        {
            // rounded corners of our own, smoothed (the system rounds only plain windows)
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float rad = 8 * _s;
            using (var path = Theme.Rounded(new RectangleF(0, 0, r.Width, r.Height), rad))
            using (var tb = new TextureBrush(content)) g.FillPath(tb, path);
            using (var edge = Theme.Rounded(new RectangleF(0.5f, 0.5f, r.Width - 1, r.Height - 1), rad - 0.5f))
            using (var pen = new Pen(Palette.Line, 1)) g.DrawPath(pen, edge);
        }
        Native.PresentLayered(Handle, frame, r);
        UpdateBounds();     // the window moved without telling WinForms: Bounds would still say the old place and size
    }

    public void UpdateModel(CardModel m)
    {
        if (!m.Visible)
        {
            Engine.CardRect = null;
            CloseCompose();
            if (Visible) Hide();
            SetHotkeys(false);
            return;
        }
        SetHotkeys(true);
        // a conversation belongs to its step: a new step (or lesson, or the end card) starts without one open
        if (_chatOpen && (m.Index != _model.Index || !ReferenceEquals(m.Lesson, _lesson) || m.State is "waiting" or "outro")) CloseChat(true);
        if (_chatOpen) _seen[m.Index] = m.Chat.Count;
        if (!ReferenceEquals(m.Lesson, _lesson)) { _lesson = m.Lesson; _whyOpen = false; _whyFrac = 0; _seen.Clear(); }
        if (m.ReplyTick != _replyTick)
        {
            _replyTick = m.ReplyTick;
            if (m.ReplyOn >= 0 && m.ReplyOn != m.Index) Flash(string.Format(Settings.Current.Text.ReplyElsewhere, m.ReplyOn + 1), 8000);
        }
        if (_helpOpen && _helpStepVersion != m.StepVersion && m.Index != _model.Index) _helpOpen = false;
        StepWhy();
        float s = Native.ScaleAt(m.Focus == default ? new PointF(Location.X, Location.Y) : m.Focus);
        var sig = Signature(m, s) + (_helpOpen ? "|help" : "") + "|why" + _whyOpen + ":" + _whyFrac.ToString("0.000")
            + "|chat" + _chatOpen + ":" + m.Chat.Count + ":" + (m.Chat.Count > 0 ? m.Chat[^1].Text : "") + ":" + _seen.GetValueOrDefault(m.Index)
            + ":" + _draft + ":" + (_draftSketch?.Strokes.Count ?? 0);
        _model = m;
        if (sig != _sig || Math.Abs(s - _s) > 0.01f)
        {
            _sig = sig;
            _s = s;
            _size = Measure();              // placement below decides the location
            Invalidate();
        }
        if (Busy(m)) Invalidate();          // the spinner keeps turning while we wait for the assistant
        if (_flash != null && Environment.TickCount64 > _flashUntil) { _flash = null; Invalidate(); }
        if (_pinned && _pinnedStepVersion != m.StepVersion && Intersects(Bounds, m.Avoid)) _pinned = false;
        var work = Native.WorkAreaAt(m.Focus == default ? new PointF(0, 0) : m.Focus);
        // while the user holds the card, only the hand moves it (pulling it back here fought the drag at the screen's
        // edge and the taskbar: the card shook); dropped, it keeps to the monitor it was dropped on
        if (_dragFrom != null) { if (Size != _size) MoveTo(new Rectangle(Location, _size)); }
        else if (!_pinned) Place(m, work);
        else MoveTo(Anchored(Bounds, _size, Native.WorkAreaAt(new PointF(Left + Width / 2f, Top + Height / 2f))));
        ShowQuiet();
        Engine.CardRect = Bounds;
        _compose?.Follow(ComposeScreenRect());
    }

    private static string Signature(CardModel m, float s) =>
        string.Join("\u0001", Settings.Current.Lang, Settings.Current.Accent.ToArgb(), Settings.Current.HotkeySignature, m.State, m.Index, m.Prep, m.Total, m.Title, m.Text, m.Done, m.Required, m.Completed, m.CanBack, m.CanUndo,
            string.Join(",", m.Checklist.Select(c => c.label + c.done)), string.Join(",", m.Extra.Select(b => b.Id + b.Text)),
            string.Join(",", m.Controls), m.Why, m.Hint, m.HintTitle, m.Issue, m.HelpPending, m.Highlighting, m.Review, m.Checking, m.Agent, s,
            m.AutoAvailable, m.AutoState, m.AutoTitle, m.AutoNote, m.AutoCanResume, m.AutoDanger, m.DangerNote);

    /// <summary>Moves the "why" height a frame's worth toward open or closed (the UI tick calls us every ~30 ms).</summary>
    private void StepWhy()
    {
        float target = _whyOpen ? 1 : 0;
        long now = Environment.TickCount64;
        float dt = _whyTick == 0 ? 1 : (now - _whyTick) / WhyMs;
        _whyTick = now;
        if (!Engine.Animate || _model.Why == null) _whyFrac = target;
        else if (_whyFrac < target) _whyFrac = Math.Min(target, _whyFrac + dt);
        else if (_whyFrac > target) _whyFrac = Math.Max(target, _whyFrac - dt);
    }

    private float WhyEase => 1 - (1 - _whyFrac) * (1 - _whyFrac) * (1 - _whyFrac);

    /// <summary>Global hotkeys exist only while the card is shown; re-registered when the settings change.</summary>
    private void SetHotkeys(bool on)
    {
        var settings = Settings.Current;
        var sig = on ? settings.HotkeySignature : "";
        if (sig == _hotkeySig || !IsHandleCreated) return;
        foreach (var id in _hotkeyIds.Keys) Native.UnregisterHotKey(Handle, id);
        _hotkeyIds.Clear();
        _hotkeySig = sig;
        if (!on) return;
        int next = 1;
        foreach (var (action, chord) in settings.Hotkeys)
        {
            int id = next++;
            if (Native.RegisterHotKey(Handle, id, chord.Mods | Native.MOD_NOREPEAT, chord.Vk)) _hotkeyIds[id] = action;
            else Log.Warn($"hotkey {chord} ({action}) is taken by another app");
        }
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == Native.WM_HOTKEY)
        {
            if (_hotkeyIds.TryGetValue((int)m.WParam, out var action)) Engine.UserAction(action, "hotkey");
            return;
        }
        base.WndProc(ref m);
    }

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
