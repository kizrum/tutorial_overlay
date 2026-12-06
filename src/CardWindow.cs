using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Text.Json.Nodes;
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
            Publish(r.Location);
            return;
        }
        Present(r);
    }

    // ---- what a test sees of the card (status "journal"): each control where it is on screen, so a robot can press
    // the card's buttons as a person does

    private static readonly object ControlsGate = new();
    private static (IntPtr hwnd, List<(string id, string text, bool enabled, Rectangle rect)> list)? _published;

    private void Publish(Point at)
    {
        var list = new List<(string, string, bool, Rectangle)>();
        Rectangle R(RectangleF f) => Rectangle.Round(new RectangleF(f.X + at.X, f.Y + at.Y, f.Width, f.Height));
        foreach (var b in _buttons)
            if (!b.Status && b.Rect.Width > 0) list.Add((b.Id, b.Text, b.Enabled && !b.Offline, R(b.Rect)));
        foreach (var (id, rf) in new[] { ("close", _closeRect), ("why", _whyRect), ("agent", _agentRect), ("chat_back", _backRect), ("chat", _chatRowRect), ("compose", _composeRect) })
            if (rf.Width > 0) list.Add((id, id, true, R(rf)));
        lock (ControlsGate) _published = (Handle, list);
    }

    /// <summary>The card's controls on screen now (none while it is hidden): [{id, text, enabled, rect}].</summary>
    public static JsonArray PublishedControls()
    {
        lock (ControlsGate)
        {
            if (_published is not { } p || !Native.IsWindowVisible(p.hwnd)) return new JsonArray();
            return new JsonArray(p.list.Select(c => (JsonNode)new JsonObject
            {
                ["id"] = c.id, ["text"] = c.text, ["enabled"] = c.enabled, ["rect"] = new JsonArray(c.rect.X, c.rect.Y, c.rect.Width, c.rect.Height),
            }).ToArray());
        }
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
        Publish(r.Location);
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
}
