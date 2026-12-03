using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Linq;
using System.Windows.Forms;

namespace TutorialOverlay;

/// <summary>What the mascot needs from the engine for one frame (built under the engine lock).</summary>
internal sealed class MascotInput
{
    public PointF? Target;                 // the spot to point at; null = stay where it is
    public RectangleF TargetBounds;        // never cover it
    public IntPtr Root;                    // the target's window: its own pixels tell busy UI from empty space
    public string? Say;                    // speech bubble
    public float Progress;                 // 0..1, the bar on its forehead
    public bool Thinking, Outro, Waiting;
    public bool Away;                      // the agent is not listening: it dozes
    public string? Keys;                   // the step waits for a shortcut: it holds up a plate with it
    public Chord? KeyChord;                // the same, as keys: one key cap each on the plate
    public string? Gesture;                // "drag" | "scroll": nothing to point at, the step is a motion — it shows it
    public string ScrollDir = "down";      // the way the scroll gesture runs: up, down, left, right
    public string StepKey = "";            // a new step re-shows the bubble and may move it
    public string TargetKey = "";          // which of the step's targets: the next one of a checklist is a new spot, not a ride-along
    public List<RectangleF> Avoid = new(); // marks, captions, popups
    public float Scale = 1;
    public string Autoplay = "off";        // off | on (dressed for it) | drive (it has the pointer now): its outfit
}

/// <summary>
/// "Шажок": the step card come alive. Stands next to the current target, points at it and says the step's line;
/// hops on a hit, shakes its head on a miss, thinks while the agent prepares a hint, celebrates at the end.
/// Moving to the next target: if its hand already reaches, it only turns the arm; if the new spot is a few steps
/// away it walks there; farther, it vanishes and pops up at the new spot — no long trips across the screen.
/// Everything is decided here from screen positions and engine events — the agent never drives it, so its
/// motion costs no tokens. Drawn in code from the design sheet's shapes (300×260 design units), in its own small
/// click-through layered window, so animating it never redraws the marks' canvas.
/// </summary>
internal sealed partial class MascotWindow : Form
{
    // ---- design palette
    private static readonly Color Body = Color.FromArgb(255, 27, 30, 39), Edge = Color.FromArgb(255, 58, 62, 76),
        Limb = Color.FromArgb(255, 201, 206, 219), White = Color.FromArgb(255, 240, 242, 247), Pupil = Color.FromArgb(255, 18, 20, 26),
        Track = Color.FromArgb(255, 42, 46, 58), Rim = Color.FromArgb(255, 138, 144, 163);
    private const float ArmLength = 56, FingerTip = 19;   // the pointing arm, design units from the shoulder

    private const float Unit = 0.44f;            // design unit → px at 100 %: the body (136 u) is ~60 px
    private const float WalkSpeed = 240;         // px/s at 100 %: slow enough to see the steps, a short hop still takes 0.4 s
    private const float WalkFigures = 3.2f;      // walk only up to this many figure widths; farther: vanish + appear
    private const float VanishTime = 0.2f, AppearTime = 1.0f;
    private const float HitTime = 0.9f, MissTime = 1.5f;
    private const float WalkStart = 0.12f, WalkStop = 0.8f;   // of a walk: lean in, steps, stop with a sway
    private const float IdleAfter = 20;          // s without anything happening: it looks round, stretches
    private const float Wide = 156;              // design units from the centre its widest props reach (the loupe)

    private enum Mood { Normal, Happy, Miss }
    private enum Motion { None, Walk, Vanish, Appear }

    private readonly ConcurrentQueue<string> _events = new();
    private DateTime _last = DateTime.UtcNow;
    private float _time;

    // where it is and where it goes (screen px, centre of the figure)
    private bool _placed;
    private PointF _pos, _from, _to;
    private PointF _offset;                      // spot relative to the target: follows it when the window moves
    private Motion _move;
    private float _moveT, _moveDur;
    private float _walkPhase;
    private bool _flip, _faceLeft;
    private float _alpha;
    private string _spotKey = "";                // the step whose spot was chosen
    private PointF _spotTarget;
    private string _spotTargetKey = "";          // which target of the step the spot was chosen for
    private DateTime _targetMovedAt;
    private bool _respot;               // the glued spot went bad while the target moved: choose again once it rests
    // No clean spot existed when this one was chosen: keep it until the target or the card moves. Without this the
    // figure re-chose every 0.7 s, hopping (vanish, appear) between equally bad spots by a crowded row of cells.
    private bool _acceptBad;
    private Rectangle _cardAtChoice;

    private Mood _mood;
    private float _moodLeft;
    private float _nextBlink = 3, _blink;
    private string _stepKey = "";
    private float _bubble;                       // 0..1 fade
    private bool _visible;
    // The card is never under its hands or feet: when the card moves onto it (dragged, grown), it fades out at once
    // and comes back at a free spot once the card has rested
    private bool _tucked;
    private Rectangle _lastCard, _triedCard;
    private DateTime _cardChangedAt;
    private float _raisedAt;
    private MascotInput? _lastInput;
    private bool _showKeys;                      // it holds up the plate with the step's keys this frame
    private int _hitN;                           // hits so far: the reactions take turns
    private DateTime _idleSince = DateTime.UtcNow;
    private Point _lastCursor;
    // the autoplay's outfit: a pilot's cap (on while it has the controls) and goggles (down while it moves the pointer);
    // handing the controls back it throws its hands up ("all yours") and the cap comes off
    private float _dress, _goggles, _handback;
    private bool _wasAuto;
    internal const float HandbackTime = 1.1f;

    public MascotWindow()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        Text = "TutorialOverlay mascot";
        Bounds = new Rectangle(0, 0, 1, 1);
        TutorialOverlay.Events.Published += ev => { if (ev["event"]?.GetValue<string>() is string kind) _events.Enqueue(kind); };
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.Style = Native.WS_POPUP;
            cp.ExStyle |= Native.WS_EX_LAYERED | Native.WS_EX_TRANSPARENT | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOPMOST;
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (Settings.Global.HideFromCapture) Native.SetWindowDisplayAffinity(Handle, Native.WDA_EXCLUDEFROMCAPTURE);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == Native.WM_MOUSEACTIVATE) { m.Result = (IntPtr)Native.MA_NOACTIVATE; return; }
        base.WndProc(ref m);
    }

    // =========================================================== per frame (UI thread)

    public void Update(MascotInput? inp)
    {
        var now = DateTime.UtcNow;
        float dt = (float)Math.Clamp((now - _last).TotalSeconds, 0, 0.1);
        _last = now;
        _time += dt;

        while (_events.TryDequeue(out var kind))
        {
            _idleSince = now;
            if (kind == "hit") { _mood = Mood.Happy; _moodLeft = HitTime; _hitN++; }
            else if (kind == "miss" && _mood != Mood.Happy) { _mood = Mood.Miss; _moodLeft = MissTime; }
            else if (kind is "tutorial_started" or "tutorial_stopped") { _placed = false; _spotKey = ""; }
        }
        if (_mood != Mood.Normal && (_moodLeft -= dt) <= 0) _mood = Mood.Normal;

        var card = Engine.CardRect is Rectangle crd && crd.Width > 0 ? crd : Rectangle.Empty;
        if (card != _lastCard) { _lastCard = card; _cardChangedAt = now; }
        if (inp != null && _placed && !_tucked && (TouchesCard(_pos, inp.Target, inp.Scale) || (_move is Motion.Walk or Motion.Vanish && TouchesCard(_to, inp.Target, inp.Scale))))
            Tuck();
        _alpha = Approach(_alpha, inp != null && !_tucked ? 1 : 0, dt * (_tucked ? 14 : 6));
        if (inp == null)
        {
            if (_alpha <= 0.01f) { Hide(); _placed = false; _spotKey = ""; }
            else Render(_lastInput, dt);
            return;
        }
        _lastInput = inp;
        bool dressed = inp.Autoplay != "off";
        if (_wasAuto && !dressed) _handback = HandbackTime;
        _wasAuto = dressed;
        _dress = Approach(_dress, dressed ? 1 : 0, dt * (dressed ? 2.4f : 1.6f));
        _goggles = Approach(_goggles, inp.Autoplay == "drive" ? 1 : 0, dt * 4);
        if (_handback > 0) _handback = Math.Max(0, _handback - dt);

        Steer(inp);
        Advance(dt, inp.Scale);

        if ((_nextBlink -= dt) <= 0) { _blink = 0.14f; _nextBlink = 2.5f + (float)Random.Shared.NextDouble() * 3; }
        if (_blink > 0) _blink -= dt;

        if (inp.StepKey != _stepKey) { _stepKey = inp.StepKey; _bubble = 0; _idleSince = now; }
        if (Native.GetCursorPos(out var cur) && (Math.Abs(cur.X - _lastCursor.X) > 3 || Math.Abs(cur.Y - _lastCursor.Y) > 3))
        {
            _lastCursor = new Point(cur.X, cur.Y);
            _idleSince = now;
        }
        if (_move != Motion.None) _idleSince = now;
        bool settled = _move == Motion.None && _alpha > 0.98f;
        bool wantBubble = inp.Say is { Length: > 0 } && settled && !inp.Thinking && _mood != Mood.Miss && !inp.Outro
                          && !SaysKeys(inp.Say, inp.Keys);
        _bubble = Approach(_bubble, wantBubble ? 1 : 0, dt * 5);

        // tell the engine the highlight can come in: standing still, fully shown, at this step's spot
        Engine.MascotSettledKey = settled && _spotKey == inp.StepKey ? inp.StepKey : null;
        Render(inp, dt);
    }

    /// <summary>
    /// The line only repeats the shortcut on the plate it holds ("Press Ctrl+Shift+P"): the plate says it, no bubble.
    /// A line that adds something ("Save the file" with Ctrl+S) keeps its bubble.
    /// </summary>
    internal static bool SaysKeys(string? say, string? keys)
    {
        if (string.IsNullOrEmpty(say) || string.IsNullOrEmpty(keys)) return false;
        static string Norm(string x) => new(x.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
        string sn = Norm(say), kn = Norm(keys);
        return kn.Length > 0 && sn.Contains(kn) && sn.Length - kn.Length <= 12;
    }

    private static float Approach(float v, float target, float step) => v < target ? Math.Min(target, v + step) : Math.Max(target, v - step);
    private static float Dist(PointF a, PointF b) => MathF.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));
    private static float SmoothStep(float t) => t * t * (3 - 2 * t);
    private static float EaseInOut(float x) => x < 0.5f ? 2 * x * x : 1 - (-2 * x + 2) * (-2 * x + 2) / 2;

    // =========================================================== layered window

    private void Present(Bitmap bmp, Rectangle rect)
    {
        Native.PresentLayered(Handle, bmp, rect);
        if (!_visible) { Native.ShowWindow(Handle, Native.SW_SHOWNOACTIVATE); _visible = true; _raisedAt = 0; }
        // Re-asserting "topmost" every frame made it swap places with the marks' canvas 30 times a second, which
        // flickered wherever the two overlap: raise it when it appears, then once a second (other apps' topmost
        // windows) is enough.
        if (_raisedAt == 0 || _time - _raisedAt > 1)
        {
            _raisedAt = Math.Max(_time, 0.001f);
            Native.SetWindowPos(Handle, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
        }
    }

    private new void Hide()
    {
        if (!_visible) return;
        Native.ShowWindow(Handle, Native.SW_HIDE);
        _visible = false;
    }
}
