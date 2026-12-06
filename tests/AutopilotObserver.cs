using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Windows.Automation;

namespace TutorialOverlay.Tests;

internal static partial class Autopilot
{
    /// <summary>The observer of the case being played (null between cases).</summary>
    private static Observer? Obs;

    /// <summary>
    /// Watches a case while the robot plays it, as a person looking at the screen would, and writes down everything:
    /// every change of the step, the card and each mark (visibility, place, size), every event of the server, and what
    /// the robot did. Some things a person sees at once are bugs whatever the step's outcome, and are called out the
    /// moment they happen (a line "ANOMALY" on the console, a screenshot, the case fails):
    /// <list type="bullet">
    /// <item>a frame that changes its size while its target stays where it is (it should keep one size);</item>
    /// <item>a mark left where a window was after that window closed;</item>
    /// <item>a mark that is on another control than its target (the robot is about to press "Cancel" for "OK").</item>
    /// </list>
    /// At the end the timeline (<c>…-timeline.log</c>) and the server's log for the case's time (<c>…-server.log</c>)
    /// are written next to the report.
    /// </summary>
    private sealed class Observer : IDisposable
    {
        private readonly Mcp _mcp;
        private readonly string _dir, _case;
        private readonly Thread _thread;
        private volatile bool _stop;
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly DateTime _startedAt = DateTime.Now;
        private readonly List<string> _lines = new();
        private long _seq;
        private int _shots;

        /// <summary>What went wrong, by step index (-1: before the first step).</summary>
        public readonly List<(int step, string what)> Anomalies = new();

        // the last look at the lesson
        private int _step = -1;
        private string? _card;
        private readonly Dictionary<string, (string vis, RectangleF? b)> _marks = new();
        // since when each mark is visible (the observer's clock): a mark that lit up as the window closed is the
        // target under it showing, not one left behind
        private readonly Dictionary<string, long> _visibleSince = new();
        // the robot scrolls a list itself (scroll away and back): a row leaving at the list's edge has its frame cut
        // there — a smaller frame where the row still shows, not a frame that changed its size in place
        public volatile bool RobotScrolls;

        /// <summary>The robot pressed a button or a key just now: what it causes takes a moment.</summary>
        public void Acted() { lock (_watch) _watch.ActedUntil = Now + FrameWatch.ActedMs; }
        // the frame journal against the truth (FrameWatch): every frame the overlay drew, judged as it comes
        private readonly FrameWatch _watch = new();
        // the test's own pictures round each drawn frame, for a strip with every finding (AutopilotEyes.cs)
        private readonly Eyes _eyes;
        private readonly Dictionary<FrameWatch.Finding, string> _strips = new();
        private readonly List<System.Threading.Tasks.Task> _stripping = new();
        private readonly TargetTruth? _truth;
        private readonly Thread? _truthThread;
        private long _jseq = -1;
        private int _findingsSaid;
        private List<string> _names = new();
        private readonly Dictionary<string, Rectangle?> _truthSaid = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>A target framed only by its caption now, the app's UI Automation slow: it is still loading.</summary>
        public bool AppStillLoading() { lock (_watch) return _watch.DrawnWhileSlow(); }
        public List<FrameWatch.Finding> Findings { get { lock (_watch) return _watch.Findings.ToList(); } }
        private static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        // windows that closed: where, when, and the marks of the step that were visible inside them then
        private readonly List<(RectangleF rect, long at, int step, Dictionary<string, RectangleF> inside, string title)> _closed = new();
        private readonly HashSet<string> _staleSaid = new();

        public Observer(Mcp mcp, string dir, string caseName, long seq, string? process = null, string? zooTruth = null)
        {
            _mcp = mcp; _dir = dir; _case = caseName; _seq = seq;
            _eyes = new Eyes(() => { lock (_watch) return _watch.DrawnNow(); });
            if (process != null)
            {
                _truth = new TargetTruth(process, zooTruth, n => { lock (_watch) return _watch.DrawnFor(n); });
                _truthThread = new Thread(TruthLoop) { IsBackground = true, Name = "autopilot truth" };
                _truthThread.Start();
            }
            _thread = new Thread(Loop) { IsBackground = true, Name = "autopilot observer" };
            _thread.Start();
        }

        /// <summary>Where the step's targets really are, a few times a second, apart from the overlay.</summary>
        private void TruthLoop()
        {
            while (!_stop)
            {
                try
                {
                    List<string> names;
                    lock (_watch) names = _names.ToList();
                    foreach (var t in _truth!.Look(names, Now))
                    {
                        lock (_watch) _watch.See(t);
                        lock (_truthSaid)
                            if (!_truthSaid.TryGetValue(t.Name, out var was) || was != t.Rect)
                            {
                                _truthSaid[t.Name] = t.Rect;
                                Line("truth", $"\"{t.Name}\" {(t.Rect is Rectangle r ? FrameWatch.Box(r) : "not on screen")} ({t.Source})");
                            }
                    }
                }
                catch (Exception e) { Line("truth", "error: " + e.Message); }
                Thread.Sleep(250);
            }
        }

        public void Note(string what) => Line("robot", what);

        private void Line(string who, string what)
        {
            var s = $"{DateTime.Now:HH:mm:ss.fff} +{_clock.ElapsedMilliseconds,6} [{who}] {what}";
            lock (_lines) _lines.Add(s);
        }

        public void Anomaly(int step, string what)
        {
            lock (Anomalies) Anomalies.Add((step, what));
            Line("ANOMALY", what);
            Console.WriteLine($"  ANOMALY step {step + 1}: {what}");
            if (_shots < 12)
            {
                _shots++;
                try
                {
                    var st = _mcp.Call("status", new JsonObject()).Json;
                    var vs = J.Get(st, "virtualScreen")?.DeepClone() ?? new JsonArray(0, 0, 1920, 1080);
                    var ans = _mcp.Call("screenshot", new JsonObject { ["rect"] = vs, ["includeOverlay"] = true, ["maxEdge"] = 1600 });
                    if (ans.Image != null)
                    {
                        var name = $"{Safe(_case)}-{step + 1:00}-anomaly-{_shots}.png";
                        File.WriteAllBytes(Path.Combine(_dir, name), ans.Image);
                        Line("ANOMALY", "screenshot " + name);
                    }
                }
                catch { }
            }
        }

        /// <summary>Every frame the overlay drew since the last look, into the timeline and to the judge.</summary>
        private void FeedJournal(JsonNode? st)
        {
            var now = Now;
            List<FrameWatch.Finding> fresh;
            lock (_watch)
            {
                if (RobotScrolls) _watch.ExpectMovementUntil = now + 1000;
                foreach (var e in J.Items(J.Get(st, "journal")))
                {
                    Rectangle? R(string k) => J.Get(e, k) is JsonArray a && a.Count == 4
                        ? new Rectangle((int)(J.AsNum(a[0]) ?? 0), (int)(J.AsNum(a[1]) ?? 0), (int)(J.AsNum(a[2]) ?? 0), (int)(J.AsNum(a[3]) ?? 0)) : null;
                    var d = new FrameWatch.Drawn((long)(J.Num(e, "seq") ?? 0), (long)(J.Num(e, "at") ?? now), J.Str(e, "mark") ?? "?", J.Str(e, "name") ?? "",
                                                 (int)(J.Num(e, "step") ?? -1), J.Str(e, "state") ?? "", R("bounds"), R("target"), J.Str(e, "why"));
                    Line("frame", $"{d.Mark} \"{d.Name}\" {d.State}{(d.Target is Rectangle t ? " " + FrameWatch.Box(t) : "")}{(d.Why != null ? " — " + d.Why : "")}");
                    _watch.Journal(d);
                }
                _watch.Tick(now);
                fresh = _watch.Findings.Skip(_findingsSaid).ToList();
                _findingsSaid = _watch.Findings.Count;
            }
            foreach (var f in fresh)
            {
                Anomaly(f.Step, $"[{f.Kind}] the frame of \"{f.Name}\" {f.What}");
                // a strip of what was seen round it, once the second after it has been seen too
                int n = _stripping.Count + 1;
                lock (_stripping) _stripping.Add(System.Threading.Tasks.Task.Run(() =>
                {
                    Thread.Sleep(1100);
                    if (_eyes.Strip(f.Mark, f.At, _dir, $"{Safe(_case)}-{f.Step + 1:00}-{f.Kind}-{n}") is string file)
                    {
                        lock (_strips) _strips[f] = file;
                        Line("finding", $"[{f.Kind}] frames: {file}");
                    }
                }));
            }
        }

        private void Loop()
        {
            while (!_stop)
            {
                try { Look(); }
                catch (Exception e) { Line("observer", "error: " + e.Message); }
                Thread.Sleep(150);
            }
        }

        // the step the autoplay last handed over on ("Step done. Carry on yourself"), and what was said already
        private int _autoDoneOn = -1;
        private string? _autoSaid;

        /// <summary>
        /// What the card says of the autoplay, against its state: "Step done" belongs to the step it handed over,
        /// and nothing is said of an autoplay that is off. The note once stayed on every later step and lesson.
        /// </summary>
        private void AutoplayNote(JsonNode? auto, int step, string lesson)
        {
            string astate = J.Str(auto, "state") ?? "off";
            string? note = J.Str(auto, "note");
            if (astate == "finished") { if (_autoDoneOn < 0) _autoDoneOn = step; }
            else _autoDoneOn = -1;
            if (lesson != "running" || note == null) { _autoSaid = null; return; }
            string? wrong = astate == "off" ? $"the card speaks of the autoplay while it is off: \"{note}\""
                : astate == "finished" && step != _autoDoneOn ? $"the card still says \"{note}\" on step {step + 1}; the autoplay handed over on step {_autoDoneOn + 1}"
                : null;
            if (wrong != null && wrong != _autoSaid) Anomaly(step, wrong);
            _autoSaid = wrong;
        }

        private void Look()
        {
            // the server's events, as they come (the robot reads them too: the cursor here is the observer's own)
            var ans = _mcp.Call("events", new JsonObject { ["since"] = _seq, ["timeoutMs"] = 0 }).Json;
            var events = J.Items(J.Get(ans, "events")).ToList();
            foreach (var e in events)
            {
                _seq = Math.Max(_seq, (long)(J.Num(e, "seq") ?? _seq));
                var name = J.Str(e, "event");
                if (name is "mouse" or "pointer") continue;
                Line("event", e!.ToJsonString());
                if (name == "window_closed" && J.Get(e, "rect") is JsonArray r && r.Count == 4)
                {
                    var rect = new RectangleF((float)(double)r[0]!, (float)(double)r[1]!, (float)(double)r[2]!, (float)(double)r[3]!);
                    long closedAt = _clock.ElapsedMilliseconds - (DateTime.TryParse(J.Str(e, "ts"), out var ts) ? Math.Max(0, (long)(DateTime.Now - ts).TotalMilliseconds) : 0);
                    var inside = _marks.Where(m => m.Value.vis == "visible" && m.Value.b is RectangleF b && rect.Contains(Centre(b))
                                                   && _visibleSince.TryGetValue(m.Key, out var since) && since < closedAt - 400)
                                       .ToDictionary(m => m.Key, m => m.Value.b!.Value);
                    if (inside.Count > 0) _closed.Add((rect, _clock.ElapsedMilliseconds, _step, inside, J.Str(e, "title") ?? J.Str(e, "class") ?? "?"));
                }
            }

            var st = _mcp.Call("status", new JsonObject { ["journal"] = _jseq < 0 ? 1e15 : _jseq }).Json;
            if (_jseq >= 0) FeedJournal(st);
            _jseq = (long?)J.Num(st, "journalSeq") ?? _jseq;
            var tut = J.Get(st, "tutorial");
            int step = (int?)J.Num(tut, "index") ?? -1;
            string state = J.Str(tut, "state") ?? "none";
            AutoplayNote(J.Get(st, "autoplay"), step, state);
            if (state != "running") { if (_step != -2) Line("lesson", "state " + state); _step = -2; return; }
            var stepNode = J.Get(tut, "step");
            if (step != _step)
            {
                Line("lesson", $"step {step + 1}: {J.Str(stepNode, "title")}");
                _step = step;
                _marks.Clear();
                _visibleSince.Clear();
            }
            lock (_watch) _names = J.Items(J.Get(stepNode, "targets")).Select(t => J.Str(t, "name")).Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n!).ToList();
            // what the card says besides the step (an issue, a hint, a window in the way)
            var card = string.Join(" | ", new[]
            {
                J.Str(stepNode, "issue") is string i ? "issue: " + i : null,
                J.Str(stepNode, "hint") is string h ? "hint: " + h : null,
                J.Get(stepNode, "dialog") is JsonObject d ? $"dialog: \"{J.Str(d, "title")}\" frame {Arr(J.Get(d, "frame"))} close {Arr(J.Get(d, "close"))}" : null,
            }.Where(x => x != null));
            if (card != (_card ?? ""))
            {
                Line("card", card.Length == 0 ? "(nothing besides the step)" : card);
                _card = card;
            }

            foreach (var t in J.Items(J.Get(stepNode, "targets")))
            {
                var id = J.Str(t, "id") ?? "?";
                var vis = J.Str(t, "visibility") ?? "";
                RectangleF? b = J.Get(t, "bounds") is JsonArray ba && ba.Count == 4
                    ? new RectangleF((float)(double)ba[0]!, (float)(double)ba[1]!, (float)(double)ba[2]!, (float)(double)ba[3]!) : null;
                _marks.TryGetValue(id, out var was);
                if (was.vis != vis || !Same(was.b, b))
                    Line("mark", $"{id} \"{J.Str(t, "name")}\" {vis}{(b is RectangleF bb ? $" {Box(bb)}" : "")}{(J.Get(t, "satisfied")?.GetValue<bool>() == true ? " (done)" : "")}");
                if (vis == "visible" && was.vis != "visible") _visibleSince[id] = _clock.ElapsedMilliseconds;
                _marks[id] = (vis, b);
            }

            // a mark still where a window was, a while after that window closed
            foreach (var c in _closed.Where(c => c.step == step && _clock.ElapsedMilliseconds - c.at > 800).ToList())
            {
                foreach (var (id, b0) in c.inside)
                    if (_marks.TryGetValue(id, out var now) && now.vis == "visible" && now.b is RectangleF nb && c.rect.Contains(Centre(nb))
                        && _staleSaid.Add(step + "/" + id))
                        Anomaly(step, $"the mark {id} {Box(nb)} stayed where the window \"{c.title}\" {Box(c.rect)} was, {_clock.ElapsedMilliseconds - c.at} ms after it closed");
                _closed.Remove(c);
            }
        }

        /// <summary>
        /// Before the robot presses: the control under its aim, as UI Automation names it. A named control of another
        /// name than the target ("Cancel" for "OK") means the mark is on the wrong control.
        /// </summary>
        public void CheckAim(int step, int x, int y, string? target, bool again = false)
        {
            if (string.IsNullOrWhiteSpace(target)) return;
            try
            {
                // asked on a thread of its own and given a moment: the point may be on the overlay's own window,
                // whose answer can wait on the very lesson the robot is playing (it hung the robot for a minute)
                var ask = System.Threading.Tasks.Task.Run<(string name, string type, int pid)?>(() =>
                {
                    var e = AutomationElement.FromPoint(new System.Windows.Point(x, y));
                    if (e == null) return null;
                    return (e.Current.Name ?? "", e.Current.ControlType.ProgrammaticName.Replace("ControlType.", ""), e.Current.ProcessId);
                });
                if (!ask.Wait(1500)) { Line("aim", $"{x},{y}: UI Automation did not answer in time"); return; }
                if (ask.Result is not { } el) return;
                var name = el.name;
                var type = el.type;
                var proc = TryName(el.pid);
                if (proc.StartsWith("tutorial-overlay", StringComparison.OrdinalIgnoreCase) || proc.StartsWith("TutorialOverlay", StringComparison.OrdinalIgnoreCase))
                {
                    Line("aim", $"{x},{y}: the overlay's own window answers there");
                    return;
                }
                Line("aim", $"{x},{y}: {type} \"{name}\" for \"{target}\"");
                if (type is not ("Button" or "MenuItem" or "ListItem" or "CheckBox" or "RadioButton" or "TabItem" or "TreeItem" or "Hyperlink")) return;
                if (name.Length == 0) return;
                string n = Plain(name), t = Plain(target);
                if (n.Contains(t) || t.Contains(n)) return;
                // a browser's accessibility tree trails what it draws (a menu just opened over "Settings" still
                // answered "Settings"): asked once more a moment later before it counts
                if (!again)
                {
                    System.Threading.Thread.Sleep(400);
                    CheckAim(step, x, y, target, again: true);
                    return;
                }
                Anomaly(step, $"the robot aims at {type} \"{name}\" for the target \"{target}\" ({x},{y}): the mark is on another control");
            }
            catch { }
        }

        private static string TryName(int pid)
        {
            try { return Process.GetProcessById(pid).ProcessName; } catch { return ""; }
        }

        private static string Plain(string s) => new(s.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());

        public void Dispose()
        {
            _stop = true;
            _thread.Join(3000);
            _truthThread?.Join(3000);
            lock (_stripping) System.Threading.Tasks.Task.WaitAll(_stripping.ToArray(), 4000);
            _eyes.Dispose();
            try
            {
                List<string> lines;
                lock (_lines) lines = _lines.ToList();
                File.WriteAllLines(Path.Combine(_dir, $"{Safe(_case)}-timeline.log"), lines);
                File.WriteAllLines(Path.Combine(_dir, $"{Safe(_case)}-server.log"), ServerLog(_startedAt.AddSeconds(-2), DateTime.Now.AddSeconds(1)));
                var found = Findings;
                if (found.Count > 0)
                    File.WriteAllText(Path.Combine(_dir, $"{Safe(_case)}-findings.json"), new JsonArray(found.Select(f => (JsonNode)new JsonObject
                    {
                        ["at"] = DateTimeOffset.FromUnixTimeMilliseconds(f.At).ToLocalTime().ToString("HH:mm:ss.fff"),
                        ["step"] = f.Step + 1, ["kind"] = f.Kind, ["mark"] = f.Mark, ["name"] = f.Name, ["what"] = f.What, ["why"] = f.Why,
                        ["drawn"] = f.Drawn is Rectangle d ? new JsonArray(d.X, d.Y, d.Width, d.Height) : null,
                        ["truth"] = f.Truth is Rectangle t ? new JsonArray(t.X, t.Y, t.Width, t.Height) : null,
                        ["frames"] = _strips.TryGetValue(f, out var strip) ? strip : null,
                    }).ToArray()).ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            }
            catch (Exception e) { Console.WriteLine("  (timeline not written: " + e.Message + ")"); }
        }

        /// <summary>The server's log lines (the file it writes, and the one rotated before it) of the case's time.</summary>
        private static IEnumerable<string> ServerLog(DateTime from, DateTime to)
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TutorialOverlay", "logs");
            var lines = new List<string>();
            foreach (var f in new[] { "overlay.log.1", "overlay.log" })
            {
                var p = Path.Combine(dir, f);
                if (!File.Exists(p)) continue;
                using var fs = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var rd = new StreamReader(fs, Encoding.UTF8);
                bool on = false;
                while (rd.ReadLine() is string l)
                {
                    // "[2026-12-04 01:46:40.649] …": lines without a time stamp belong to the line before
                    if (l.Length > 25 && l[0] == '[' && DateTime.TryParse(l.Substring(1, 23), out var at)) on = at >= from && at <= to;
                    if (on && !l.Contains("tool status:")) lines.Add(l);
                }
            }
            return lines;
        }

        private static PointF Centre(RectangleF r) => new(r.X + r.Width / 2, r.Y + r.Height / 2);
        private static bool Same(RectangleF? a, RectangleF? b) =>
            a is RectangleF x && b is RectangleF y ? Math.Abs(x.X - y.X) < 1 && Math.Abs(x.Y - y.Y) < 1 && Math.Abs(x.Width - y.Width) < 1 && Math.Abs(x.Height - y.Height) < 1 : a == null && b == null;
        private static string Box(RectangleF r) => $"[{r.X:0},{r.Y:0} {r.Width:0}x{r.Height:0}]";
        private static string Arr(JsonNode? n) => n is JsonArray a ? "[" + string.Join(",", a.Select(x => J.AsNum(x)?.ToString("0") ?? "?")) + "]" : "-";
    }
}
