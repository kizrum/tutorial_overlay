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
    private DateTime _caseStart = DateTime.Now, _lastBeat = DateTime.Now;
    private long[] _estimates = Array.Empty<long>();       // ms per case, the cases in run order
    private string? _final;

    /// <summary>Pause on the plate: the robot holds before its next move (<see cref="Autopilot"/>'s input gate).</summary>
    public volatile bool Paused;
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
    }

    /// <summary>The run's cases and how long each is expected to take (ms).</summary>
    public void Plan(long[] estimates) { lock (_lock) { _estimates = estimates; _total = estimates.Length; } }

    public void StartCase(int index, string name, string? app)
    {
        lock (_lock) { _index = index; _case = name; _app = app ?? ""; _caseStart = DateTime.Now; _doing = T("launching the app", "запускает приложение"); }
    }

    public void Doing(string what) { lock (_lock) _doing = what; }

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
        Thread.Sleep(4000);
    }

    public void Dispose()
    {
        try { _form?.BeginInvoke(new Action(() => { _buttons?.Close(); _form.Close(); })); } catch { }
        _ui.Join(2000);
    }

    private string T(string en, string ru) => _ru ? ru : en;

    /// <summary>Where the plate was last drawn (screen): the buttons stand at its right.</summary>
    internal volatile object? PlateRectBox;
    internal Rectangle PlateRect { get => PlateRectBox is Rectangle r ? r : Rectangle.Empty; set => PlateRectBox = value; }

    private static string Clock(TimeSpan t) => t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";

    /// <summary>The plate's two lines and the share of the run done, as of now.</summary>
    private (string head, string line, float done, bool alive) Lines()
    {
        lock (_lock)
        {
            if (_final != null) return (_final, "", 1, true);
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
            // 1: which case, where, how long; 2: what it does now, what is left, when all is done
            string head = string.Join("  ·  ", new[] { $"{_index + 1}/{_total}  {_case}", _app.Length > 0 ? _app : null, Clock(ran) }.Where(x => x != null));
            string line = string.Join("  ·  ", new[]
            {
                StopAsked ? T("stopping: the case ends at the robot's next move", "останавливается: случай закончится на следующем движении робота")
                    : Paused ? T("PAUSED — the robot waits; the mouse is yours", "ПАУЗА — робот ждёт, мышь ваша") : null,
                alive || Paused ? null : T($"no word from the robot for {quiet:0} s", $"робот молчит {quiet:0} с"),
                after > 0 ? T($"{after} more", $"ещё {after}") : T("the last one", "последний"),
                // a countdown to the end of the run, by the estimates (it stands still while a case runs past its own)
                T("ends in ", "до конца ") + Clock(TimeSpan.FromMilliseconds(left)),
                _doing.Length > 0 ? _doing : null,
            }.Where(x => x != null));
            return (head, line, (float)behind / all, alive);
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
            var (head, line, done, alive) = _b.Lines();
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
                using var fmt = new StringFormat(StringFormatFlags.NoWrap) { Trimming = StringTrimming.EllipsisCharacter };
                float x = pad + dot + 7 * s, tw = rect.Width - x - pad;
                using var text = new SolidBrush(Palette.Text);
                using var muted = new SolidBrush(Color.FromArgb(200, Palette.Text));
                g.DrawString(head, fHead, text, new RectangleF(x, y, tw, lh + 1), fmt);
                if (line.Length > 0) g.DrawString(line, fLine, muted, new RectangleF(x, y + lh, tw, ll + 1), fmt);
            }
            Native.PresentLayered(Handle, bmp, rect);
            _b.PlateRect = rect;
            // the taskbar is topmost too: stay above it (once a second is enough, like the mascot)
            if (++_raise % 4 == 1)
                Native.SetWindowPos(Handle, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
        }
        private int _raise;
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
            int h = _pause.Contains(e.Location) ? 0 : _stop.Contains(e.Location) ? 1 : -1;
            if (h != _hover) { _hover = h; Draw(); }
        }

        protected override void OnMouseLeave(EventArgs e) { _hover = -1; Draw(); base.OnMouseLeave(e); }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            if (_pause.Contains(e.Location) && !_b.StopAsked) _b.Paused = !_b.Paused;
            else if (_stop.Contains(e.Location)) { _b.StopAsked = true; _b.Paused = false; }
            Draw();
        }

        private void Draw()
        {
            var plate = _b.PlateRect;
            if (plate.IsEmpty) return;
            float s = Native.ScaleAt(new PointF(plate.Left + 20, plate.Top + 10));
            int gap = (int)(6 * s), bw = (int)(118 * s), h = plate.Height;
            var rect = new Rectangle(plate.Right + gap, plate.Top, bw * 2 + gap, h);
            _pause = new Rectangle(0, 0, bw, h);
            _stop = new Rectangle(bw + gap, 0, bw, h);
            var font = Theme.Font(Math.Clamp(h * 0.32f, 9 * s, 14 * s), true);
            using var bmp = new Bitmap(rect.Width, rect.Height, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                Theme.Quality(g);
                g.Clear(Color.Transparent);
                void Button(Rectangle r, string label, Color fill, bool hover)
                {
                    var box = new RectangleF(r.X + 0.5f, r.Y + 0.5f, r.Width - 1, r.Height - 1);
                    using var path = Theme.Rounded(box, 6 * s);
                    using var b = new SolidBrush(Color.FromArgb(hover ? 255 : 235, fill));
                    using var edge = new Pen(Palette.Line, 1);
                    g.FillPath(b, path);
                    g.DrawPath(edge, path);
                    using var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                    using var text = new SolidBrush(Palette.Text);
                    g.DrawString(label, font, text, box, fmt);
                }
                bool paused = _b.Paused;
                Button(_pause, paused ? _b.T("▶  Resume", "▶  Продолжить") : _b.T("❚❚  Pause", "❚❚  Пауза"),
                       paused ? Palette.Accent : Palette.Ink, _hover == 0);
                Button(_stop, _b.StopAsked ? _b.T("Stopping…", "Стоп…") : _b.T("■  Stop", "■  Стоп"),
                       Color.FromArgb(255, 150, 45, 45), _hover == 1);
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
