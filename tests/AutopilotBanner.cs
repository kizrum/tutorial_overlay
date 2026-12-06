using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Windows.Forms;

namespace TutorialOverlay.Tests;

/// <summary>
/// A plate at the bottom of the screen while the robot runs: which case, in which app, how long it has been at it,
/// what it does now, how many cases are left and about when all of them are done. It lives in the robot's process:
/// shown means the robot is running, gone means it has ended (finished, failed or killed) — no guessing whether a
/// run in the background is still going. The dot says whether the robot still talks to the server.
/// Click-through, never activates and hidden from capture: the overlay's hit tests (WindowFromPoint skips
/// transparent layered windows), its OCR and the robot's screenshots never see it. Shown once before the first
/// case, so no lesson sees a window open midway.
/// </summary>
internal sealed class AutopilotBanner : IDisposable
{
    private readonly object _lock = new();
    private readonly Thread _ui;
    private Plate? _form;
    private readonly ManualResetEventSlim _ready = new();

    // what it shows (under _lock)
    private int _index, _total;
    private string _case = "", _app = "", _doing = "";
    private DateTime _caseStart = DateTime.Now, _lastBeat = DateTime.Now, _progressAt = DateTime.Now;
    private string? _server;          // who holds the server while the robot waits for it
    private int _passed, _failed, _skipped;
    /// <summary>The run's live.json (its folder): rewritten each second, for whoever wants to know how the run goes.</summary>
    public string? LiveFile;
    private readonly System.Threading.Timer _live;
    /// <summary>No progress this long: the plate turns yellow and says on what.</summary>
    public const int StuckS = 30;
    /// <summary>No progress this long: the robot's next move ends the case (<see cref="Autopilot"/>'s input gate).</summary>
    public const int GiveUpS = 120;
    private long[] _estimates = Array.Empty<long>();       // ms per case, the cases in run order
    private string? _final;

    /// <summary>Pause on the plate: the robot holds before its next move (<see cref="Autopilot"/>'s input gate).</summary>
    public volatile bool Paused;
    /// <summary>The last pause came from the person's own hands (not the plate's Pause): read once by the robot.</summary>
    public volatile bool PausedByPerson;
    /// <summary>Stop on the plate: the robot ends the case at its next move, and the run after it.</summary>
    public volatile bool StopAsked;
    private Buttons? _buttons;

    /// <summary>In the overlay's own language (its config.json), else Windows'.</summary>
    private readonly bool _ru = OverlayLang() == "ru";

    private static string OverlayLang()
    {
        try
        {
            if (File.Exists(Settings.FilePath) && J.Str(JsonNode.Parse(File.ReadAllText(Settings.FilePath)), "lang") is { Length: >= 2 } l)
                return l[..2].ToLowerInvariant();
        }
        catch { }
        return CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
    }

    public AutopilotBanner()
    {
        _ui = new Thread(() =>
        {
            _form = new Plate(this);
            _form.HandleCreated += (_, _) => _ready.Set();
            // the two buttons beside it: a window of their own, since the plate lets every click through
            _form.Shown += (_, _) => { _buttons = new Buttons(this); _buttons.Show(); };
            Application.Run(_form);
        }) { IsBackground = true, Name = "autopilot banner" };
        _ui.SetApartmentState(ApartmentState.STA);
        _ui.Start();
        _ready.Wait(3000);
        _live = new System.Threading.Timer(_ => WriteLive(), null, 1000, 1000);
    }

    /// <summary>Seconds since the robot last got on (a new case, step or phase).</summary>
    public double StillS { get { lock (_lock) return (DateTime.Now - _progressAt).TotalSeconds; } }

    /// <summary>What it is stuck on, if it has been for <see cref="GiveUpS"/>: the robot ends the case.</summary>
    public string? GaveUp { get { lock (_lock) return !Paused && (DateTime.Now - _progressAt).TotalSeconds > GiveUpS ? _doing : null; } }

    /// <summary>The robot waits for the server, held by someone else (null: it has it).</summary>
    public void Server(string? heldBy) { lock (_lock) { _server = heldBy; _progressAt = DateTime.Now; } }

    /// <summary>A case ended: its verdict counts in live.json.</summary>
    public void Ended(string verdict) { lock (_lock) { if (verdict == "pass") _passed++; else if (verdict == "skip") _skipped++; else _failed++; } }

    private void WriteLive()
    {
        string? path = LiveFile;
        if (path == null) return;
        JsonObject o;
        lock (_lock)
        {
            var now = DateTime.Now;
            o = new JsonObject
            {
                ["at"] = now.ToString("HH:mm:ss"), ["pid"] = Environment.ProcessId,
                ["case"] = _case, ["index"] = _index + 1, ["total"] = _total, ["app"] = _app, ["doing"] = _doing,
                ["caseS"] = (int)(now - _caseStart).TotalSeconds, ["stillS"] = (int)(now - _progressAt).TotalSeconds,
                ["quietS"] = (int)(now - _lastBeat).TotalSeconds, ["stuck"] = (now - _progressAt).TotalSeconds > StuckS && !Paused,
                ["paused"] = Paused, ["stopping"] = StopAsked, ["server"] = _server,
                ["passed"] = _passed, ["failed"] = _failed, ["skipped"] = _skipped, ["final"] = _final,
            };
        }
        try
        {
            File.WriteAllText(path + ".tmp", o.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            File.Move(path + ".tmp", path, true);
        }
        catch { }
    }

    /// <summary>The run's cases and how long each is expected to take (ms).</summary>
    public void Plan(long[] estimates) { lock (_lock) { _estimates = estimates; _total = estimates.Length; } }

    public void StartCase(int index, string name, string? app)
    {
        lock (_lock) { _index = index; _case = name; _app = app ?? ""; _caseStart = _progressAt = DateTime.Now; _server = null; _doing = T("launching the app", "запускает приложение"); }
    }

    public void Doing(string what) { lock (_lock) { if (what != _doing) _progressAt = DateTime.Now; _doing = what; } }

    /// <summary>The case file is read: its own name and its app.</summary>
    public void Name(string name, string? app) { lock (_lock) { _case = name; if (app != null) _app = app; } }

    public void WaitingForApp() => Doing(T("waiting for the app", "ждёт приложение"));
    public void Closing() => Doing(T("closing the app", "закрывает приложение"));

    public void Step(int index, int count, string title) =>
        Doing(T($"step {index + 1} of {count}: ", $"шаг {index + 1} из {count}: ") + title);

    /// <summary>The robot talked to the server just now (every MCP call).</summary>
    public void Beat() { lock (_lock) _lastBeat = DateTime.Now; }

    /// <summary>The run is over: the plate says so for a moment, then closes.</summary>
    public void Finish(int passed, int failed, int skipped)
    {
        lock (_lock) _final = T($"Autopilot done: {passed} passed, {failed} failed, {skipped} skipped",
                                $"Автопилот закончил: прошли {passed}, упали {failed}, пропущены {skipped}");
        WriteLive();
        Thread.Sleep(4000);
    }

    public void Dispose()
    {
        _live.Dispose();
        try { _form?.BeginInvoke(new Action(() => { _buttons?.Close(); _form.Close(); })); } catch { }
        _ui.Join(2000);
    }

    private string T(string en, string ru) => _ru ? ru : en;

    /// <summary>Where the plate drew its two buttons (screen): the click window lies over them.</summary>
    internal volatile object? ButtonsBox;
    internal (Rectangle pause, Rectangle stop) ButtonRects
    {
        get => ButtonsBox is ValueTuple<Rectangle, Rectangle> r ? r : default;
        set => ButtonsBox = value;
    }
    /// <summary>The button under the pointer (0 pause, 1 stop, -1 none): the plate draws it lit.</summary>
    internal volatile int Hover = -1;

    private static string Clock(TimeSpan t) => t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";

    /// <summary>The plate's two lines and the share of the run done, as of now.</summary>
    private (string head, string line, float done, bool alive, bool stuck) Lines()
    {
        lock (_lock)
        {
            if (_final != null) return (_final, "", 1, true, false);
            var now = DateTime.Now;
            var ran = now - _caseStart;
            long left = 0;
            if (_index < _estimates.Length) left += Math.Max(0, _estimates[_index] - (long)ran.TotalMilliseconds);
            for (int i = _index + 1; i < _estimates.Length; i++) left += _estimates[i];
            long all = Math.Max(1, _estimates.Sum());
            long behind = _estimates.Take(_index).Sum() + Math.Min(_index < _estimates.Length ? _estimates[_index] : 0, (long)ran.TotalMilliseconds);
            int after = _total - _index - 1;
            double quiet = (now - _lastBeat).TotalSeconds;
            bool alive = quiet < 8;
            double still = (now - _progressAt).TotalSeconds;
            bool stuck = still > StuckS && !Paused;
            // 1: which case, where, how long; 2: what it does now, what is left, when all is done
            string head = string.Join("  ·  ", new[] { $"{_index + 1}/{_total}  {_case}", _app.Length > 0 ? _app : null, Clock(ran) }.Where(x => x != null));
            string line = string.Join("  ·  ", new[]
            {
                StopAsked ? T("stopping: the case ends at the robot's next move", "останавливается: случай закончится на следующем движении робота")
                    : Paused ? T("PAUSED — the robot waits; the mouse is yours", "ПАУЗА — робот ждёт, мышь ваша") : null,
                _server != null ? T($"waiting for the server: {_server}", $"ждёт сервер: {_server}") : null,
                stuck ? T($"stuck {still:0} s (ends the case at {GiveUpS} s)", $"застрял {still:0} с (на {GiveUpS} с случай закончится)") : null,
                alive || Paused ? null : T($"no word from the robot for {quiet:0} s", $"робот молчит {quiet:0} с"),
                after > 0 ? T($"{after} more", $"ещё {after}") : T("the last one", "последний"),
                // a countdown to the end of the run, by the estimates (it stands still while a case runs past its own)
                T("ends in ", "до конца ") + Clock(TimeSpan.FromMilliseconds(left)),
                _doing.Length > 0 ? _doing : null,
            }.Where(x => x != null));
            return (head, line, (float)behind / all, alive, stuck);
        }
    }

    /// <summary>The click-through layered window, redrawn a few times a second (the timer ticks).</summary>
    private sealed class Plate : Form
    {
        private readonly AutopilotBanner _b;
        private readonly System.Windows.Forms.Timer _tick = new() { Interval = 250 };

        public Plate(AutopilotBanner b)
        {
            _b = b;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            Text = "TutorialOverlay autopilot";
            Bounds = new Rectangle(0, 0, 1, 1);
            _tick.Tick += (_, _) => Draw();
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
            Native.SetWindowDisplayAffinity(Handle, Native.WDA_EXCLUDEFROMCAPTURE);
            Draw();
            Native.ShowWindow(Handle, Native.SW_SHOWNOACTIVATE);
            _tick.Start();
        }

        protected override void OnFormClosed(FormClosedEventArgs e) { _tick.Dispose(); base.OnFormClosed(e); }

        private void Draw()
        {
            var (head, line, done, alive, stuck) = _b.Lines();
            var scr = Screen.PrimaryScreen!;
            var bounds = scr.Bounds; var work = scr.WorkingArea;
            // on the taskbar, bottom left; a taskbar that is not at the bottom (or hides): just above the bottom left
            bool onBar = work.Bottom < bounds.Bottom && work.Left == bounds.Left && work.Width == bounds.Width;
            float s = Native.ScaleAt(new PointF(bounds.Left + 20, bounds.Bottom - 20));
            int barTop = onBar ? work.Bottom : bounds.Bottom - (int)(48 * s) - (int)(8 * s);
            int barH = onBar ? bounds.Bottom - work.Bottom : (int)(48 * s);
            float m = Math.Max(2, 3 * s), pad = 10 * s, dot = 7 * s, prog = Math.Max(2, 2.5f * s);
            float h = barH - 2 * m;
            // two lines fill the height: the font follows the taskbar's size
            float px = Math.Clamp((h - prog - 6 * s) / 2 / 1.3f, 9 * s, 14 * s);
            var fHead = Theme.Font(px, true);          // cached by Theme: not disposed here
            var fLine = Theme.Font(px * 0.92f);
            float w = Math.Min(bounds.Width * 0.36f, 620 * s);
            var rect = new Rectangle(bounds.Left + (int)(onBar ? m + 4 * s : 8 * s), barTop + (int)m, (int)Math.Ceiling(w), (int)Math.Ceiling(h));

            using var bmp = new Bitmap(rect.Width, rect.Height, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                Theme.Quality(g);
                g.Clear(Color.Transparent);
                var box = new RectangleF(0.5f, 0.5f, rect.Width - 1, rect.Height - 1);
                using (var path = Theme.Rounded(box, 6 * s))
                using (var fill = new SolidBrush(Color.FromArgb(240, Palette.Ink)))
                using (var edge = new Pen(Palette.Line, 1))
                {
                    g.FillPath(fill, path);
                    var clip = g.Save();
                    g.SetClip(path);
                    // the run's progress along the bottom edge
                    using (var track = new SolidBrush(Palette.Line)) g.FillRectangle(track, 0, rect.Height - prog, rect.Width, prog);
                    using (var bar = new SolidBrush(Palette.Accent)) g.FillRectangle(bar, 0, rect.Height - prog, rect.Width * Math.Clamp(done, 0, 1), prog);
                    g.Restore(clip);
                    g.DrawPath(edge, path);
                }
                float lh = fHead.GetHeight(), ll = fLine.GetHeight();
                float y = (rect.Height - prog - lh - (line.Length > 0 ? ll : 0)) / 2;
                using (var d = new SolidBrush(alive ? Palette.Success : Color.FromArgb(255, 245, 180, 60)))
                    g.FillEllipse(d, pad, y + (lh - dot) / 2, dot, dot);
                // Pause / Resume and Stop: two square buttons at the plate's right end, the text stops short of them
                int bs = (int)Math.Max(14 * s, (rect.Height - prog) * 0.7f), bgap = (int)(5 * s);
                int by = (int)((rect.Height - prog - bs) / 2);
                var stopR = new Rectangle(rect.Width - (int)(6 * s) - bs, by, bs, bs);
                var pauseR = new Rectangle(stopR.X - bgap - bs, by, bs, bs);
                if (_b._final == null) DrawButtons(g, pauseR, stopR, s);
                else { pauseR = stopR = Rectangle.Empty; }
                _b.ButtonRects = (pauseR.IsEmpty ? pauseR : new Rectangle(rect.X + pauseR.X, rect.Y + pauseR.Y, bs, bs),
                                  stopR.IsEmpty ? stopR : new Rectangle(rect.X + stopR.X, rect.Y + stopR.Y, bs, bs));
                using var fmt = new StringFormat(StringFormatFlags.NoWrap) { Trimming = StringTrimming.EllipsisCharacter };
                float x = pad + dot + 7 * s, tw = (_b._final == null ? pauseR.X - 6 * s : rect.Width - pad) - x;
                using var text = new SolidBrush(Palette.Text);
                // stuck: the line in yellow, so a glance at the taskbar tells it
                using var muted = new SolidBrush(stuck ? Color.FromArgb(255, 245, 200, 70) : Color.FromArgb(200, Palette.Text));
                g.DrawString(head, fHead, text, new RectangleF(x, y, tw, lh + 1), fmt);
                if (line.Length > 0) g.DrawString(line, fLine, muted, new RectangleF(x, y + lh, tw, ll + 1), fmt);
            }
            Native.PresentLayered(Handle, bmp, rect);
            // the taskbar is topmost too: stay above it (once a second is enough, like the mascot)
            if (++_raise % 4 == 1)
                Native.SetWindowPos(Handle, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
        }
        private int _raise;

        /// <summary>Pause (two bars) or Resume (a triangle), and Stop (a square): drawn shapes, no font glyphs.</summary>
        private void DrawButtons(Graphics g, Rectangle pause, Rectangle stop, float s)
        {
            bool paused = _b.Paused, stopping = _b.StopAsked;
            void Box(Rectangle r, Color fill, bool hover)
            {
                var box = new RectangleF(r.X + 0.5f, r.Y + 0.5f, r.Width - 1, r.Height - 1);
                using var path = Theme.Rounded(box, 4 * s);
                using var b = new SolidBrush(Color.FromArgb(hover ? 255 : 200, fill));
                using var edge = new Pen(Palette.Line, 1);
                g.FillPath(b, path);
                g.DrawPath(edge, path);
            }
            using var ink = new SolidBrush(Palette.Text);
            Box(pause, paused ? Palette.Accent : Palette.Line, _b.Hover == 0);
            float c = pause.Width * 0.3f;   // the glyph's half size
            float cx = pause.X + pause.Width / 2f, cy = pause.Y + pause.Height / 2f;
            if (paused)
                g.FillPolygon(ink, new[] { new PointF(cx - c * 0.7f, cy - c), new PointF(cx - c * 0.7f, cy + c), new PointF(cx + c, cy) });
            else
            {
                g.FillRectangle(ink, cx - c * 0.8f, cy - c, c * 0.55f, 2 * c);
                g.FillRectangle(ink, cx + c * 0.25f, cy - c, c * 0.55f, 2 * c);
            }
            Box(stop, Color.FromArgb(255, 150, 45, 45), _b.Hover == 1 || stopping);
            float q = stop.Width * 0.22f;
            g.FillRectangle(ink, stop.X + stop.Width / 2f - q, stop.Y + stop.Height / 2f - q, 2 * q, 2 * q);
        }
    }

    /// <summary>
    /// Pause / Resume and Stop, right of the plate. Unlike the plate it takes clicks, but never the focus (the lesson's
    /// app keeps it), and it is hidden from capture like the plate: the overlay's OCR and the robot's screenshots never
    /// see it. Each button acts at once; the robot obeys at its next move.
    /// </summary>
    private sealed class Buttons : Form
    {
        private readonly AutopilotBanner _b;
        private readonly System.Windows.Forms.Timer _tick = new() { Interval = 250 };
        private Rectangle _pause, _stop;      // client coordinates
        private int _hover = -1;

        public Buttons(AutopilotBanner b)
        {
            _b = b;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            Text = "TutorialOverlay autopilot controls";
            Bounds = new Rectangle(0, 0, 1, 1);
            _tick.Tick += (_, _) => Draw();
        }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.Style = Native.WS_POPUP;
                cp.ExStyle |= Native.WS_EX_LAYERED | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOPMOST;
                return cp;
            }
        }

        // a click never takes the focus from the lesson's app
        protected override void WndProc(ref Message m)
        {
            const int WM_MOUSEACTIVATE = 0x21, MA_NOACTIVATE = 3;
            if (m.Msg == WM_MOUSEACTIVATE) { m.Result = (IntPtr)MA_NOACTIVATE; return; }
            base.WndProc(ref m);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Native.SetWindowDisplayAffinity(Handle, Native.WDA_EXCLUDEFROMCAPTURE);
            Draw();
            Native.ShowWindow(Handle, Native.SW_SHOWNOACTIVATE);
            _tick.Start();
        }

        protected override void OnFormClosed(FormClosedEventArgs e) { _tick.Dispose(); base.OnFormClosed(e); }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            _hover = _pause.Contains(e.Location) ? 0 : _stop.Contains(e.Location) ? 1 : -1;
            _b.Hover = _hover;
        }

        protected override void OnMouseLeave(EventArgs e) { _hover = -1; _b.Hover = -1; base.OnMouseLeave(e); }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            if (_pause.Contains(e.Location) && !_b.StopAsked) _b.Paused = !_b.Paused;
            else if (_stop.Contains(e.Location)) { _b.StopAsked = true; _b.Paused = false; }
        }

        /// <summary>Lies over the buttons the plate drew, all but invisible (alpha 1: still takes the clicks).</summary>
        private void Draw()
        {
            var (pause, stop) = _b.ButtonRects;
            if (pause.IsEmpty || stop.IsEmpty) { if (Visible) Native.ShowWindow(Handle, 0); return; }
            var rect = Rectangle.Union(pause, stop);
            _pause = new Rectangle(pause.X - rect.X, pause.Y - rect.Y, pause.Width, pause.Height);
            _stop = new Rectangle(stop.X - rect.X, stop.Y - rect.Y, stop.Width, stop.Height);
            using var bmp = new Bitmap(rect.Width, rect.Height, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            using (var hit = new SolidBrush(Color.FromArgb(1, 0, 0, 0)))
            {
                g.Clear(Color.Transparent);
                g.FillRectangle(hit, _pause);
                g.FillRectangle(hit, _stop);
            }
            Native.PresentLayered(Handle, bmp, rect);
            if (++_raise % 4 == 1)
                Native.SetWindowPos(Handle, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
        }
        private int _raise;
    }

    // ================================================================ estimates

    /// <summary>How long each case took when it last passed: {case file name: ms}, beside the run reports.</summary>
    public static Dictionary<string, long> LoadDurations(string path)
    {
        try
        {
            if (File.Exists(path) && JsonNode.Parse(File.ReadAllText(path)) is JsonObject o)
                return o.Where(kv => kv.Value is JsonValue).ToDictionary(kv => kv.Key, kv => (long)kv.Value!.GetValue<double>());
        }
        catch { }
        return new();
    }

    public static void SaveDurations(string path, Dictionary<string, long> d)
    {
        try
        {
            var o = new JsonObject();
            foreach (var (k, v) in d.OrderBy(kv => kv.Key)) o[k] = v;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, o.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    /// <summary>A case never timed: its steps at the average pace of the timed ones (or 8 s a step), plus the launch.</summary>
    public static long Guess(int steps, double msPerStep) => 10000 + (long)(Math.Max(1, steps) * msPerStep);
}
