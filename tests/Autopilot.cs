using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;

namespace TutorialOverlay.Tests;

/// <summary>
/// The robot user: plays tutorials in real apps through the running server, the way a person would — it reads where
/// the current step's target is (status), clicks it, presses the step's keys or scrolls, and waits for the step to
/// complete. What a person would run into (a target never found, a click that does nothing, a step that does not
/// complete, a card over the target) is recorded with a screenshot, and every run ends in one HTML report.
///
/// dotnet run --project tests -- --autopilot examples/autopilot [--report DIR] [--case NAME]
///
/// A case file is {name, launch: {exe, args, process, readyTimeoutMs}, spec: {…tutorial…}}. The robot never touches
/// an app that was already open: such a case is skipped. It closes only what it started.
/// It moves the real mouse and presses real keys: nobody may use the computer while it runs.
/// </summary>
internal static partial class Autopilot
{
    private const int StepTimeoutMs = 20000, VisibleTimeoutMs = 8000, AfterActionMs = 4000;

    /// <summary>How long the robot looks at each step before it acts (a person reads the card first): the time the
    /// marks and the card are watched for twitching.</summary>
    private const int WatchBaseMs = 1500;
    /// <summary>How long the robot waits for an answer after pressing Help before it goes on without one.</summary>
    private const int HelpAnswerTimeoutMs = 20000;
    /// <summary>--speed N: the robot's looking and resting pauses divided by N (a long lesson watched faster); waits on the app are not.</summary>
    internal static double Speed = 1;
    private static int WatchMs => (int)(WatchBaseMs / Speed);
    private static int SettleMs => (int)(600 / Speed);

    /// <summary>
    /// --keep-open: the app stays open with what the lesson made (to look at, to listen to), passed or not — a
    /// half-made result is still the user's work, and where the robot stopped is to be seen. The next run of the case
    /// is skipped until the app is closed by hand.
    /// </summary>
    private static bool KeepOpen;

    /// <summary>
    /// --autoplay: the robot presses nothing itself — it starts the lesson's autoplay ("Show me", to the end) and
    /// watches it do every step. Where the autoplay hands the controls back on purpose (what cannot be undone, the
    /// user's choice, a step it leaves to the user) the robot does that step as a person would, then presses
    /// "Continue". Any other pause, or a step completed by someone else than the autoplay, fails the case.
    /// </summary>
    private static bool AutoplayMode;

    /// <summary>
    /// --takeover (with --autoplay): once, while the autoplay moves the pointer, the robot takes the mouse as a person
    /// would. The autoplay must give the controls back at once (user_took_over / user_active) — then "Continue".
    /// </summary>
    private static bool TakeoverTest;
    // added to the case's name (its report files): the same lesson played again by the autoplay
    private static string CaseSuffix = "";

    public static int Run(string[] args)
    {
        Native.SetProcessDpiAwarenessContext(Native.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);   // physical pixels
        if (args.Length == 0) { Console.Error.WriteLine("usage: --autopilot <case.json | folder> [--report DIR] [--case NAME] [--keep-open] [--speed N] [--no-banner]"); return 1; }
        var target = Path.GetFullPath(args[0]);
        string? only = Opt(args, "--case");
        string[]? autoplayAgain = null;
        // --suite NAME: a set of cases from suites.json beside them ({"quick": {"cases": "a,b", "chaos": true}, …})
        if (Opt(args, "--suite") is string suite)
        {
            var sf = Path.Combine(Directory.Exists(target) ? target : Path.GetDirectoryName(target)!, "suites.json");
            var def = File.Exists(sf) ? J.Get(JsonNode.Parse(File.ReadAllText(sf)), suite) : null;
            if (def == null) { Console.Error.WriteLine($"no suite \"{suite}\" in {sf}"); return 1; }
            only = J.Str(def, "cases") ?? only;
            // autoplayCases: these cases once more, done by the autoplay from the first step (with the hand taking
            // the mouse once): the lesson as "Show me" does it, in the same suite
            autoplayAgain = J.Str(def, "autoplayCases")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (J.Get(def, "chaos")?.GetValue<bool>() == true && !args.Contains("--chaos")) args = args.Append("--chaos").ToArray();
            Console.WriteLine($"suite {suite}: {only}");
        }
        KeepOpen = args.Contains("--keep-open");
        AutoplayMode = args.Contains("--autoplay");
        TakeoverTest = args.Contains("--takeover");
        // --chaos [seed]: disturbances by the way (AutopilotChaos.cs); the seed is printed, to play them again
        int ci = Array.IndexOf(args, "--chaos");
        if (ci >= 0)
        {
            ChaosSeed = ci + 1 < args.Length && int.TryParse(args[ci + 1], out var given) ? given : Environment.TickCount & 0xFFFFF;
            Chaos = new Random(ChaosSeed);
            Console.WriteLine($"chaos seed {ChaosSeed}: --chaos {ChaosSeed} plays the same disturbances again");
        }
        if (Opt(args, "--speed") is string sp && double.TryParse(sp, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var spd) && spd > 0) Speed = spd;
        var files = Directory.Exists(target) ? Directory.GetFiles(target, "*.json").Where(f => Path.GetFileName(f) != "suites.json").OrderBy(f => f).ToList()
            : File.Exists(target) ? new List<string> { target } : new List<string>();
        // --case a,b,c: the cases whose file name has any of these
        var picks = only?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (picks != null) files = files.Where(f => picks.Any(n => Path.GetFileNameWithoutExtension(f).Contains(n, StringComparison.OrdinalIgnoreCase))).ToList();
        if (files.Count == 0) { Console.Error.WriteLine("no case files at " + target); return 1; }
        int robotCases = files.Count;
        if (autoplayAgain != null)
            files.AddRange(files.Where(f => autoplayAgain.Any(n => Path.GetFileNameWithoutExtension(f).Contains(n, StringComparison.OrdinalIgnoreCase))).ToList());

        var reportDir = Opt(args, "--report") ?? Path.Combine(Directory.Exists(target) ? target : Path.GetDirectoryName(target)!,
            "results", DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss"));
        Directory.CreateDirectory(reportDir);

        using var mcp = Mcp.Connect();
        Console.WriteLine($"server {mcp.Url} (version {mcp.ServerVersion}) · {files.Count} case(s) · report {reportDir}");
        Console.WriteLine("the robot moves the mouse and presses keys now: hands off until it is done");

        var results = new List<CaseResult>();
        // the plate on the taskbar: which case, how long, how many left, when all is done (estimates from past runs)
        var durationsPath = Path.Combine(Directory.Exists(target) ? target : Path.GetDirectoryName(target)!, "results", "durations.json");
        var durations = AutopilotBanner.LoadDurations(durationsPath);
        if (!args.Contains("--no-banner"))
        {
            Banner = new AutopilotBanner { LiveFile = Path.Combine(reportDir, "live.json") };
            Banner.Plan(Estimates(files, durations));
            Banner.Doing("waiting for the server");
        }
        // the person's own hands pause the robot (AutopilotHands.cs)
        using var hands = Banner != null && !args.Contains("--no-hands") ? new PersonsHands(Banner) : null;
        // after the plate is up: while another agent holds the server, the plate says who
        mcp.TakeTurn();
        // two agents' ears on the same lesson: one wakes only on decisions, one on any event (the old poll)
        var ears = args.Contains("--no-ears") ? Array.Empty<AgentEar>()
            : new[] { new AgentEar(mcp, "wake: decisions", "decisions", answers: true), new AgentEar(mcp, "any event", null) };
        try
        {
            for (int fi = 0; fi < files.Count; fi++)
            {
                var f = files[fi];
                // past the robot's cases: the autoplay's turn on the same lesson
                bool autoTurn = fi >= robotCases;
                bool wasAuto = AutoplayMode, wasTake = TakeoverTest;
                if (autoTurn) { AutoplayMode = true; TakeoverTest = true; }
                Banner?.StartCase(fi, Path.GetFileNameWithoutExtension(f) + (autoTurn ? " (autoplay)" : ""), null);
                var before = ears.Select(e => e.Snapshot()).ToArray();
                CaseResult r;
                CaseSuffix = autoTurn ? " — by the autoplay" : "";
                try { r = RunCase(mcp, f, reportDir); }
                finally { AutoplayMode = wasAuto; TakeoverTest = wasTake; CaseSuffix = ""; }

                // Stop on the plate: this case is not judged, and no other one starts
                bool stopped = Banner?.StopAsked == true;
                if (stopped) { r.Verdict = "skip"; r.Note = "stopped from the plate"; }
                r.Ears = ears.Select((e, i) => (e.Name, e.Snapshot().Minus(before[i]))).ToList();
                results.Add(r);
                Banner?.Ended(r.Verdict);
                // a pass is how long the case takes; a fail or a skip ends early and would make the next guess too short
                if (r.Verdict == "pass" && !AutoplayMode && !autoTurn) { durations[Path.GetFileName(f)] = r.Ms; AutopilotBanner.SaveDurations(durationsPath, durations); }
                Console.WriteLine($"{(r.Verdict == "pass" ? "PASS" : r.Verdict == "skip" ? "SKIP" : "FAIL")}  {r.Name}" +
                                  (r.Note != null ? "  — " + r.Note : ""));
                foreach (var (name, t) in r.Ears)
                    Console.WriteLine($"      {name,-16} {t.Turns} turns ({t.DecisionTurns} on decisions, {t.IdleTurns} timeouts) · {t.Events} events, {t.Decisions} decisions · heard {t.Latency} · holes {t.Holes}{t.Answers}");
                if (stopped) { Console.WriteLine("STOPPED from the plate: the other cases do not run"); break; }
            }
        }
        finally
        {
            Console.WriteLine("the ears finish their last poll…");
            foreach (var e in ears) e.Stop();
            mcp.TryCall("release", new JsonObject());
        }

        var html = Path.Combine(reportDir, "report.html");
        File.WriteAllText(html, Report(results, mcp));
        int failed = results.Count(r => r.Verdict == "fail");
        Console.WriteLine($"{results.Count(r => r.Verdict == "pass")} passed, {failed} failed, {results.Count(r => r.Verdict == "skip")} skipped · {html}");
        if (Banner != null)
        {
            Banner.Finish(results.Count(r => r.Verdict == "pass"), failed, results.Count(r => r.Verdict == "skip"));
            Banner.Dispose();
            Banner = null;
        }
        return failed;
    }

    /// <summary>
    /// Paused from the plate: the robot waits here, its clocks stopped — a step's time limit does not run out while
    /// nobody is meant to act. Stop is thrown as at any move.
    /// </summary>
    private static void HoldWhilePaused(params Stopwatch[] clocks)
    {
        if (Banner is not { Paused: true }) { Input.Gate(); return; }
        var stopped = clocks.Where(c => c.IsRunning && c != StepClock).ToList();
        foreach (var c in stopped) c.Stop();
        try { Input.Gate(); }
        finally { foreach (var c in stopped) c.Start(); }
    }

    /// <summary>How many times the person's own hands paused the run.</summary>
    internal static int PersonsPauses;

    /// <summary>The step being played: its clock stops while the run is paused, wherever the robot waits.</summary>
    internal static Stopwatch? StepClock;

    /// <summary>
    /// After a pause the person caused: they may have left their own window in front (an editor over the app) —
    /// the robot brings the app back, as a person returning to the lesson would. The step lost 110 s and failed.
    /// </summary>
    internal static void AfterPersonsPause()
    {
        Interlocked.Increment(ref PersonsPauses);
        if (_caseProcess != null && RaiseAppWindow(_caseProcess) is string which)
        {
            Console.WriteLine($"  after the pause: \"{which}\" brought forward");
            Obs?.Note($"after the pause: brought \"{which}\" forward");
        }
    }

    /// <summary>Stop pressed on the plate: thrown at the robot's next move, ends the case and the run.</summary>
    internal sealed class StopRun : Exception { public StopRun() : base("stopped from the plate") { } }

    /// <summary>The taskbar plate of this run (null with --no-banner).</summary>
    internal static AutopilotBanner? Banner;

    /// <summary>
    /// How long each case should take: its last passing run; a case never timed, its steps at the average pace of
    /// the timed ones (8 s a step before any is timed). Autoplay runs are not timed (they go at another pace).
    /// </summary>
    private static long[] Estimates(List<string> files, Dictionary<string, long> durations)
    {
        int Steps(string f)
        {
            try { return J.Items(J.Get(JsonNode.Parse(File.ReadAllText(f)), "spec")?["steps"]).Count(); } catch { return 1; }
        }
        var timed = files.Where(f => durations.ContainsKey(Path.GetFileName(f))).ToList();
        int timedSteps = timed.Sum(Steps);
        double pace = timedSteps > 0 ? Math.Max(2000, (timed.Sum(f => durations[Path.GetFileName(f)]) - 10000.0 * timed.Count) / timedSteps) : 8000;
        return files.Select(f => durations.TryGetValue(Path.GetFileName(f), out var ms) ? ms : AutopilotBanner.Guess(Steps(f), pace)).ToArray();
    }

    private static string? Opt(string[] a, string name)
    {
        int i = Array.IndexOf(a, name);
        return i >= 0 && i + 1 < a.Length ? a[i + 1] : null;
    }

    // ================================================================ one case

    internal sealed class StepResult
    {
        public int Index;
        public string Title = "";
        public string Action = "";
        public string Verdict = "pass";          // pass | fail | skip
        public string? Note;
        public List<string> Warnings = new();
        public string? Shot;                     // file name in the report folder
        public long Ms;
    }

    internal sealed class CaseResult
    {
        public string Name = "", File = "";
        public string Verdict = "pass";
        public string? Note;
        public List<StepResult> Steps = new();
        public long Ms;
        /// <summary>What each agent's ear heard during the case (<see cref="AgentEar"/>).</summary>
        public List<(string Name, AgentEar.Tally Tally)> Ears = new();
    }

    private static CaseResult RunCase(Mcp mcp, string file, string reportDir)
    {
        var res = new CaseResult { File = file, Name = Path.GetFileNameWithoutExtension(file) };
        var sw = Stopwatch.StartNew();
        JsonObject c;
        try { c = JsonNode.Parse(File.ReadAllText(file))!.AsObject(); }
        catch (Exception e) { res.Verdict = "fail"; res.Note = "unreadable case: " + e.Message; return res; }
        res.Name = (J.Str(c, "name") ?? res.Name) + CaseSuffix;
        var spec = c["spec"]?.AsObject();
        if (spec == null) { res.Verdict = "fail"; res.Note = "no spec"; return res; }
        spec = spec.DeepClone().AsObject();
        spec["outro"] ??= false;              // the end card would wait for a person
        var launch = c["launch"] as JsonObject;
        var process = J.Str(launch, "process") ?? J.Str(spec, "app");
        Banner?.Name(res.Name, process);
        var started = new List<Process>();
        DateTime launchedAt = DateTime.Now;
        // attach: an app that lives in the tray (Steam) is used as it runs; only the windows the lesson opened are
        // closed afterwards, the app itself is left running
        bool attach = J.Get(launch, "attach")?.GetValue<bool>() == true;
        var shownBefore = attach && process != null ? ShownWindows(process) : new HashSet<IntPtr>();
        // sandbox: {dir, files: {name: text}} — a folder the lesson may change (Explorer): made fresh before, removed after
        var sandbox = J.Str(J.Get(launch, "sandbox"), "dir") is string sd ? Environment.ExpandEnvironmentVariables(sd) : null;
        // truth: true — a zoo app reports where its controls are (testapps/README.md "Truth"): the robot names the
        // file in the run's folder, the observer reads it
        string? truthFile = J.Get(launch, "truth") is JsonValue tv && tv.TryGetValue<bool>(out var wantTruth)
            ? (wantTruth ? Path.Combine(reportDir, (process ?? "app") + "-truth.json") : null)
            : J.Str(launch, "truth");
        string truthArg = truthFile != null && J.Get(launch, "truth") is JsonValue tb && tb.TryGetValue<bool>(out _) ? $" --truth \"{truthFile}\"" : "";

        try
        {
            // ---- launch, never into an app the user has open
            if (!attach && process != null && Process.GetProcessesByName(process).Length > 0)
            {
                res.Verdict = "skip";
                res.Note = $"{process} is already open — close it first (the robot never touches an app it did not start)";
                return res;
            }
            if (sandbox != null) MakeSandbox(sandbox, J.Get(launch, "sandbox"));
            if (J.Str(launch, "exe") is string exe)
            {
                launchedAt = DateTime.Now.AddSeconds(-1);
                Process.Start(new ProcessStartInfo(Environment.ExpandEnvironmentVariables(exe),
                    Environment.ExpandEnvironmentVariables(J.Str(launch, "args") ?? "") + truthArg) { UseShellExecute = true });
            }

            // ---- ready: launch.ready resolves (an app whose first screen varies), else the first step's target
            Banner?.WaitingForApp();
            int readyMs = (int?)J.Num(launch, "readyTimeoutMs") ?? 15000;
            var ready = Stopwatch.StartNew();
            JsonNode? val = null;
            bool readyByAnchor = J.Get(launch, "ready") != null;
            if (J.Get(launch, "ready") is JsonNode readyAnchor)
            {
                bool up = false;
                while (!up && ready.ElapsedMilliseconds < readyMs)
                {
                    up = Resolve(mcp, readyAnchor, spec) is { point: not null };
                    if (!up) { BringToFront(process, J.Str(launch, "window")); Thread.Sleep(700); }
                }
                if (!up) { res.Verdict = "fail"; res.Note = "launch.ready never resolved"; return res; }
                // ---- dismiss: what the app may or may not show when it starts (a warning, a welcome screen, a panel
                // left open last time) is closed before the lesson, each in turn, waiting a little for it to show
                foreach (var d in J.Items(J.Get(launch, "dismiss")))
                {
                    var an = J.Get(d, "anchor");
                    int waitMs = (int?)J.Num(d, "waitMs") ?? 3000;
                    var w = Stopwatch.StartNew();
                    do
                    {
                        if (Resolve(mcp, an, spec) is { point: double[] dp })
                        {
                            int dx = (int)Math.Round(dp[0]), dy = (int)Math.Round(dp[1]);
                            Input.Hover(dx, dy);
                            Input.ClickHere(dx, dy);
                            Thread.Sleep(1200);
                            break;
                        }
                        Thread.Sleep(400);
                    } while (w.ElapsedMilliseconds < waitMs);
                }
            }
            while (!readyByAnchor && ready.ElapsedMilliseconds < readyMs)
            {
                val = mcp.Call("validate", new JsonObject { ["spec"] = spec.DeepClone() }).Json;
                if (J.Get(val, "steps") is JsonArray st && st.Count > 0 && FirstStepOk(st[0])) break;
                // Windows may open the app behind the window in front (it limits focus stealing): a person clicks it
                // to the front, the robot raises it the same way
                var why = val?.ToJsonString() ?? "";
                if (why.Contains("occluded") || why.Contains("inactive"))
                {
                    if (RaiseAppWindow(process) is string raised) Console.WriteLine($"  the first step's window is behind another: \"{raised}\" brought forward");
                    else BringToFront(process, J.Str(launch, "window"));
                }
                Thread.Sleep(700);
            }
            if (!readyByAnchor && (J.Get(val, "steps") is not JsonArray vs || vs.Count == 0 || !FirstStepOk(vs[0])))
            {
                res.Verdict = "fail";
                // each target's own reason, whole: a cut JSON hid "element not found" behind the first 300 characters
                var reasons = J.Items(J.Get(J.Items(J.Get(val, "steps")).FirstOrDefault(), "targets"))
                    .Select(t => $"{J.Str(t, "name") ?? J.Str(t, "anchor")}: {J.Str(t, "reason") ?? "?"}{(J.Str(t, "slow") != null ? " (UIA slow)" : "")}");
                res.Note = "the first step's target never resolved in " + readyMs / 1000 + " s — " + string.Join("; ", reasons);
                return res;
            }
            if (J.Num(val, "errors") is > 0) res.Note = "validate: " + J.Num(val, "errors") + " error(s)";

            // ---- play
            var startAns = mcp.Call("start_tutorial", new JsonObject { ["spec"] = spec.DeepClone() });
            if (startAns.IsError) { res.Verdict = "fail"; res.Note = "start_tutorial: " + Short(startAns.Text, 300); return res; }
            long seq = (long?)J.Num(startAns.Json, "seq") ?? (long?)J.Num(mcp.Call("status", new JsonObject()).Json, "lastEventSeq") ?? 0;
            var steps = J.Items(spec["steps"]).ToList();
            Obs = new Observer(mcp, reportDir, res.Name, seq, process, truthFile);
            (_caseProcess, _caseWindow, _caseZoo) = (process, J.Str(launch, "window"), truthFile != null);
            // askHelp: [step indices] — on those steps the robot first asks for help, as a person who is stuck does
            var askHelp = J.Items(J.Get(c, "askHelp")).Select(n => (int?)J.AsNum(n)).Where(n => n != null).Select(n => n!.Value).ToHashSet();
            // missAside: [step indices] — on those steps (a target in a menu) the robot first clicks beside the menu,
            // as a person who misses does: the menu closes, its item's mark must go out with it; then it opens the
            // menu again the way the step before did
            MissAside = J.Items(J.Get(c, "missAside")).Select(n => (int?)J.AsNum(n)).Where(n => n != null).Select(n => n!.Value).ToHashSet();
            // scrollAway: [step indices] — list rows: once picked, the robot goes back to the step, scrolls the row out
            // of the list and clicks another row (the row's mark must be gone), then scrolls back and picks it again
            var scrollAway = J.Items(J.Get(c, "scrollAway")).Select(n => (int?)J.AsNum(n)).Where(n => n != null).Select(n => n!.Value).ToHashSet();
            if (AutoplayMode) { WatchAutoplay(mcp, spec, steps, ref seq, reportDir, res); return res; }
            // the card, pressed as a person (AutopilotCard.cs): cardTour — round the card's buttons and hotkeys on that
            // step; showMe — "Show me" does the step; closeAtEnd — the last step is closed with the card's ✕
            HashSet<int> Indices(string key) => J.Items(J.Get(c, key)).Select(n => (int?)J.AsNum(n)).Where(n => n != null).Select(n => n!.Value).ToHashSet();
            var cardTour = Indices("cardTour");
            var showMe = Indices("showMe");
            var replace = Indices("replaceStep");
            // showAll: the step on which the robot presses "Do them all" on the card and from then on only watches
            // (taking the mouse once while the autoplay moves it, then "Continue" on the card)
            int showAll = (int?)J.Num(c, "showAll") ?? -1;
            // cover / minimise: [step indices] — on those steps that disturbance comes, chaos or not: the app's own box
            // over the target (F8), or the window the person is in minimised and brought back
            var cover = Indices("cover");
            var minimise = Indices("minimise");
            bool closeAtEnd = J.Get(c, "closeAtEnd")?.GetValue<bool>() == true;
            for (int i = 0; i < steps.Count; i++)
            {
                var pre = new StepResult { Index = i, Title = J.Str(steps[i], "title") ?? $"step {i + 1}", Action = "" };
                if (cardTour.Contains(i) || showMe.Contains(i) || replace.Contains(i) || i == showAll || closeAtEnd && i == steps.Count - 1)
                {
                    if (WaitForStep(mcp, i, 8000) == null) { pre.Verdict = "fail"; pre.Note = "the lesson never reached this step"; res.Steps.Add(pre); res.Verdict = "fail"; res.Note ??= $"step {i + 1}: {pre.Note}"; break; }
                    Thread.Sleep(SettleMs);
                    Banner?.Step(i, steps.Count, pre.Title);
                }
                if (i == showAll)
                {
                    WatchAutoplay(mcp, spec, steps, ref seq, reportDir, res, from: i, byCard: true, takeover: true);
                    break;
                }
                if (closeAtEnd && i == steps.Count - 1)
                {
                    pre.Action = "close";
                    CloseWithCross(mcp, i, pre);
                    res.Steps.Add(pre);
                    break;
                }
                Disturb(mcp, i, steps[i], pre, cover.Contains(i) ? "cover" : minimise.Contains(i) ? "minimise" : null);
                if (replace.Contains(i)) ReplaceStep(mcp, i, steps[i]!.AsObject(), pre);
                if (cardTour.Contains(i)) CardTour(mcp, i, pre);
                if (showMe.Contains(i) && ShowMe(mcp, i, pre))
                {
                    pre.Action = pre.Action.TrimStart(' ', '·');
                    res.Steps.Add(pre);
                    continue;
                }
                var sr = PlayStep(mcp, steps[i]!.AsObject(), spec, i > 0 ? steps[i - 1]!.AsObject() : null, i, ref seq, reportDir, res.Name, askHelp.Contains(i), MissAside.Contains(i));
                if (pre.Action.Length > 0) sr.Action += pre.Action;
                sr.Warnings.InsertRange(0, pre.Warnings);
                if (sr.Verdict != "fail" && scrollAway.Contains(i)) ScrollAwayAndBack(mcp, i, sr);
                res.Steps.Add(sr);
                if (sr.Verdict == "fail") { res.Verdict = "fail"; res.Note ??= $"step {i + 1}: {sr.Note}"; break; }
            }
        }
        catch (Exception e) { res.Verdict = "fail"; res.Note = e.GetType().Name + ": " + e.Message; }
        finally
        {
            // what the observer saw wrong goes to its step, and a case with any of it is not a pass
            if (Obs is { } obs)
            {
                Obs = null;
                obs.Note($"case ends: {res.Verdict}{(res.Note != null ? " — " + res.Note : "")}");
                obs.Dispose();
                foreach (var (si, what) in obs.Anomalies)
                    if (res.Steps.FirstOrDefault(x => x.Index == si) is { } sr) sr.Warnings.Add("ANOMALY: " + what);
                if (obs.Anomalies.Count > 0 && res.Verdict == "pass")
                {
                    res.Verdict = "fail";
                    res.Note = $"{obs.Anomalies.Count} anomaly(ies) seen, first at step {obs.Anomalies[0].step + 1}: {obs.Anomalies[0].what}";
                }
                else if (obs.Anomalies.Count > 0) res.Note += $" · {obs.Anomalies.Count} anomaly(ies) seen";
            }
            mcp.TryCall("stop_tutorial", new JsonObject { ["outro"] = false });
            Banner?.Closing();
            // asked to be kept: the app stays as the lesson left it (and its sandbox with it)
            bool keep = KeepOpen && res.Verdict != "skip";
            if (keep) res.Note ??= "kept open (--keep-open)";
            else if (attach && process != null) CloseShown(process, shownBefore);
            else if (process != null) CloseStarted(process, launchedAt);
            if (sandbox != null && !keep) { Thread.Sleep(800); try { Directory.Delete(sandbox, true); } catch { } }
            res.Ms = sw.ElapsedMilliseconds;
        }
        return res;
    }

    /// <summary>The robot's hands stay off: the autoplay does the lesson; the robot only steps in where it is asked to.</summary>
    /// <param name="from">the step it starts on (the steps before it the robot did)</param>
    /// <param name="byCard">started with the card's "Do them all", and "Continue" pressed on the card — as a person
    /// does; else through the agent's tool</param>
    /// <param name="takeover">once, the robot takes the mouse while the autoplay moves it</param>
    private static void WatchAutoplay(Mcp mcp, JsonObject spec, List<JsonNode?> steps, ref long seq, string reportDir, CaseResult res,
                                      int from = 0, bool byCard = false, bool takeover = false)
    {
        takeover |= TakeoverTest;
        var card = new StepResult { Index = from, Title = "the card" };
        if (byCard)
        {
            if (!PressCard(mcp, "auto_all", card)) { res.Verdict = "fail"; res.Note = $"step {from + 1}: " + string.Join("; ", card.Warnings); return; }
            // the first use asks to confirm what the autoplay does
            if (WaitControl(mcp, "auto_go", 1500) != null) PressCard(mcp, "auto_go", card);
            Console.WriteLine($"      step {from + 1}: \"Do them all\" pressed on the card; the robot's hands are off");
        }
        else
        {
            var start = mcp.Call("autoplay", new JsonObject { ["action"] = "start", ["steps"] = "all" });
            if (start.IsError) { res.Verdict = "fail"; res.Note = "autoplay: " + Short(start.Text, 200); return; }
            Console.WriteLine("      the autoplay does the lesson; the robot's hands are off");
        }
        // "Continue" after the autoplay handed the controls back: the card's button, or the agent's tool
        void Resume()
        {
            if (!byCard) { mcp.Call("autoplay", new JsonObject { ["action"] = "resume" }); return; }
            if (!PressCard(mcp, "auto_resume", card)) { Obs?.Anomaly(Math.Max(from, 0), "the autoplay handed the controls back, but the card has no \"Continue\": " + string.Join("; ", card.Warnings)); return; }
            // the card's press reaches the autoplay a moment later: the pause read right after was the old one
            var wait = Stopwatch.StartNew();
            while (wait.ElapsedMilliseconds < 3000 && J.Str(J.Get(mcp.Call("status", new JsonObject()).Json, "autoplay"), "state") == "paused") Thread.Sleep(100);
            if (wait.ElapsedMilliseconds >= 3000) Obs?.Anomaly(Math.Max(from, 0), "\"Continue\" pressed on the card, but the autoplay stayed paused for 3 s");
        }
        var sw = Stopwatch.StartNew();
        long limit = 60000L + StepTimeoutMs * (long)(steps.Count - from);
        var by = new Dictionary<int, string>();
        int shownIndex = -1;
        var stepSw = Stopwatch.StartNew();
        StepResult? cur = null;
        long tookAt = 0;          // --takeover: when the robot's hand went on the mouse (sw ms)
        bool tookBack = false;
        int personsPauses = PersonsPauses;
        var raiser = new Raiser();
        while (sw.ElapsedMilliseconds < limit)
        {
            HoldWhilePaused(sw, stepSw);
            if (takeover && tookAt == 0 && shownIndex >= Math.Min(from + 1, steps.Count - 1))
            {
                var a0 = J.Str(J.Get(mcp.Call("status", new JsonObject()).Json, "autoplay"), "state");
                if (a0 == "acting")
                {
                    // a hand on the mouse while the autoplay drives: a nudge of 40 px, as a person grabbing it
                    Native.GetCursorPos(out var at);
                    Input.Hover(at.X + 40, at.Y + 25);
                    tookAt = sw.ElapsedMilliseconds;
                    Console.WriteLine($"      the robot takes the mouse while the autoplay moves it (step {shownIndex + 1})");
                }
            }
            foreach (var ev in Events(mcp, ref seq))
            {
                var e = J.Str(ev, "event");
                if (e == "step_completed" && J.Num(ev, "index") is double ci) by[(int)ci] = J.Str(ev, "by") ?? "?";
                else if (e == "autoplay_action") Console.WriteLine($"      step {(int)(J.Num(ev, "step") ?? -1) + 1}: autoplay {J.Str(ev, "kind")} «{J.Str(ev, "target")}» at {J.Num(ev, "x")},{J.Num(ev, "y")}");
                else if (e == "autoplay_paused") Console.WriteLine($"      step {(int)(J.Num(ev, "step") ?? -1) + 1}: autoplay paused — {J.Str(ev, "reason")} {J.Str(ev, "target")}");
                else if (e == "help" && J.Str(ev, "source") == "autoplay")
                {
                    Console.WriteLine($"      step {(int)(J.Num(ev, "step") ?? -1) + 1}: the autoplay can't find «{J.Str(J.Get(ev, "target"), "label")}» and asked the agent");
                    cur?.Warnings.Add("the autoplay asked the agent: can't find the target");
                }
                else if (e == "target_not_found" && cur != null) cur.Warnings.Add($"target_not_found: {J.Str(ev, "anchor")}");
            }
            var st = mcp.Call("status", new JsonObject()).Json;
            var tut = J.Get(st, "tutorial");
            var state = J.Str(tut, "state");
            int idx = (int)(J.Num(tut, "index") ?? -1);
            raiser.Check(tut, idx);
            if (idx != shownIndex && idx >= 0 && idx < steps.Count && state == "running")
            {
                if (cur != null) { cur.Ms = stepSw.ElapsedMilliseconds; }
                cur = new StepResult { Index = idx, Title = J.Str(steps[idx], "title") ?? $"step {idx + 1}", Action = "autoplay" };
                Banner?.Step(idx, steps.Count, cur.Title);
                res.Steps.Add(cur);
                stepSw.Restart();
                shownIndex = idx;
                Thread.Sleep(SettleMs);
                Shoot(mcp, cur, reportDir, res.Name);
            }
            if (state is not "running" and not "waiting") break;
            var auto = J.Get(st, "autoplay");
            var astate = J.Str(auto, "state");
            if (astate == "paused")
            {
                var reason = J.Str(auto, "reason");
                if (takeover && tookAt > 0 && !tookBack && reason is "user_took_over" or "user_active")
                {
                    tookBack = true;
                    long ms = sw.ElapsedMilliseconds - tookAt;
                    Console.WriteLine($"      the controls came back ({reason}) {ms} ms after the hand went on the mouse");
                    cur?.Warnings.Add($"takeover: the controls came back ({reason}) after {ms} ms");
                    if (ms > 1500) { res.Verdict = "fail"; res.Note = $"the autoplay gave the controls back only {ms} ms after the user took the mouse"; return; }
                    Shoot(mcp, cur!, reportDir, res.Name, "takeover");
                    Thread.Sleep(2500);       // a person reads the card, then presses "Continue automatically"
                    Resume();
                    continue;
                }
                // the person at the computer touched the mouse (the run paused for them too): the autoplay rightly
                // gave the controls back — "Continue", as they would
                if (reason is "user_took_over" or "user_active" && (PersonsPauses != personsPauses || raiser.JustRaised))
                {
                    raiser.RaisedAt = -1;
                    personsPauses = PersonsPauses;
                    cur?.Warnings.Add($"the person's own hands (or the robot raising the app) paused the autoplay ({reason}); continued");
                    Resume();
                    continue;
                }
                if (reason is "danger" or "choice" or "cant_do" or "password" && cur != null)
                {
                    // handed back on purpose: the robot does this step itself, as the user would, then "Continue"
                    cur.Warnings.Add($"the autoplay handed the controls back ({reason}{(J.Str(auto, "target") is string tg ? ": " + tg : "")}); the robot did the step");
                    Shoot(mcp, cur, reportDir, res.Name, "handback");
                    var own = PlayStep(mcp, steps[idx]!.AsObject(), spec, idx > 0 ? steps[idx - 1]!.AsObject() : null, idx, ref seq, reportDir, res.Name);
                    if (own.Verdict == "fail") { cur.Verdict = "fail"; cur.Note = own.Note; res.Verdict = "fail"; res.Note = $"step {idx + 1}: {own.Note}"; return; }
                    cur.Action = "autoplay · handed back · " + own.Action;
                    by[idx] = "user";   // its step_completed was read by PlayStep: the robot did it, as the user
                    if (idx + 1 < steps.Count)
                    {
                        Thread.Sleep(800);
                        Resume();
                    }
                    continue;
                }
                cur ??= new StepResult { Index = idx, Title = "?" };
                cur.Verdict = "fail";
                cur.Note = $"the autoplay stopped: {reason} {J.Str(auto, "target")}";
                Shoot(mcp, cur, reportDir, res.Name);
                res.Verdict = "fail";
                res.Note = $"step {idx + 1}: {cur.Note}";
                return;
            }
            if (astate is "off" or "finished" && state == "running")
            {
                res.Verdict = "fail";
                res.Note = $"step {idx + 1}: the autoplay ended ({astate}) while the lesson still runs";
                return;
            }
            Thread.Sleep(250);
        }
        if (cur != null) cur.Ms = stepSw.ElapsedMilliseconds;
        foreach (var ev in Events(mcp, ref seq))
            if (J.Str(ev, "event") == "step_completed" && J.Num(ev, "index") is double ci) by[(int)ci] = J.Str(ev, "by") ?? "?";
        if (sw.ElapsedMilliseconds >= limit) { res.Verdict = "fail"; res.Note = $"the lesson did not end in {limit / 1000} s"; return; }
        if (takeover && !tookBack) { res.Verdict = "fail"; res.Note = tookAt == 0 ? "--takeover: never caught the autoplay moving the pointer" : "--takeover: the autoplay did not give the controls back"; return; }
        foreach (var w in card.Warnings) res.Steps.FirstOrDefault(x => x.Index == from)?.Warnings.Add(w);
        for (int i = from; i < steps.Count; i++)
        {
            var r = res.Steps.LastOrDefault(x => x.Index == i);
            string who = by.TryGetValue(i, out var b) ? b : "nobody";
            if (r != null) r.Warnings.Add("completed by " + who);
            bool handed = r?.Action.Contains("handed back") == true;
            if (who != "autoplay" && !handed)
            {
                res.Verdict = "fail";
                res.Note ??= $"step {i + 1} was completed by {who}, not the autoplay";
            }
        }
        Console.WriteLine("      completed by: " + string.Join(", ", Enumerable.Range(from, steps.Count - from).Select(i => $"{i + 1}={(by.TryGetValue(i, out var w) ? w : "-")}")));
    }

    /// <summary>
    /// The first step can begin: each target found — or only slow to find, its app answering UI Automation late (Steam
    /// takes 3-4 s some days). An agent starts then too, and the overlay stands the mark on the target's caption until
    /// UIA answers; waiting for UIA made the robot give up on Steam after 40 s with Steam open and ready.
    /// </summary>
    private static bool FirstStepOk(JsonNode? step) =>
        !J.Items(J.Get(step, "targets")).Any() || J.Items(J.Get(step, "targets")).All(t =>
            J.Get(t, "ok")?.GetValue<bool>() == true
            || (J.Str(t, "slow") != null || J.Str(t, "reason")?.Contains("did not answer UI Automation") == true)
               && J.Str(t, "reason")?.Contains("window not found") != true);

    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] private static extern void keybd_event(byte vk, byte scan, uint flags, IntPtr extra);

    /// <summary>
    /// Raises the app's window: the one titled <paramref name="title"/> (apps hosted by another process, such as
    /// Calculator in ApplicationFrameHost), else the process's main window. A key tap first (see <see cref="TapForFocus"/>).
    /// </summary>
    private static void BringToFront(string? process, string? title)
    {
        IntPtr h = IntPtr.Zero;
        if (title != null)
            h = Process.GetProcesses().Where(p => { try { return p.MainWindowHandle != IntPtr.Zero && p.MainWindowTitle.Contains(title, StringComparison.OrdinalIgnoreCase); } catch { return false; } })
                .Select(p => p.MainWindowHandle).FirstOrDefault();
        if (h == IntPtr.Zero && process != null)
            h = Process.GetProcessesByName(process).Select(p => p.MainWindowHandle).FirstOrDefault(x => x != IntPtr.Zero);
        if (h == IntPtr.Zero) return;
        if (IsIconic(h)) ShowWindow(h, 9);   // SW_RESTORE
        TapForFocus();
        SetForegroundWindow(h);
    }

    /// <summary>
    /// A tap of a key no app knows, before raising a window: Windows lets the process that had the last input bring
    /// another window to the front. Not Alt: Explorer's command bar took a lone Alt for its access keys and put the
    /// keyboard focus on "New", so the Delete the lesson asked for next deleted nothing.
    /// </summary>
    internal static void TapForFocus()
    {
        keybd_event(0x88, 0, 0, IntPtr.Zero);   // 0x88–0x8F: unassigned virtual keys
        keybd_event(0x88, 0, 2, IntPtr.Zero);
    }

    /// <summary>The sandbox folder made anew: whatever a failed run left in it is gone, the given files are there.</summary>
    private static void MakeSandbox(string dir, JsonNode? spec)
    {
        // only a folder of its own under the temp folder: the robot deletes it after the run
        var temp = Path.GetFullPath(Path.GetTempPath());
        var full = Path.GetFullPath(dir);
        if (!full.StartsWith(temp, StringComparison.OrdinalIgnoreCase) || full.TrimEnd('\\').Length <= temp.TrimEnd('\\').Length)
            throw new InvalidOperationException($"sandbox must be a folder inside {temp}: {full}");
        if (Directory.Exists(full)) Directory.Delete(full, true);
        Directory.CreateDirectory(full);
        if (J.Get(spec, "files") is JsonObject files)
            foreach (var (name, text) in files) File.WriteAllText(Path.Combine(full, name), J.AsStr(text) ?? "");
    }

    private delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc p, IntPtr l);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);

    /// <summary>
    /// While the robot waits on the autoplay: the card says the app fell behind another window (VS Code came forward by
    /// itself while "Do this step" waited, and the robot waited the full 20 s), so a person brings it back — after 1.5 s
    /// of it, three times at most.
    /// </summary>
    internal sealed class Raiser
    {
        private long _since = -1, _at = -1;
        private int _n;

        /// <summary>When the robot last raised the app (TickCount64), -1 never: a pause of the autoplay for "a hand"
        /// right after it is the robot's own doing, and "Continue" is pressed as a person would.</summary>
        internal long RaisedAt = -1;

        internal bool JustRaised => RaisedAt >= 0 && Environment.TickCount64 - RaisedAt < 3000;

        internal void Check(JsonNode? tutorial, int index)
        {
            var targets = J.Items(J.Get(J.Get(tutorial, "step"), "targets")).Where(t => J.Get(t, "satisfied")?.GetValue<bool>() != true).ToList();
            long now = Environment.TickCount64;
            // only another app in front: a window of the app's own over the spot ("Tools" over "Apply") is the
            // autoplay's to close — raised, the main window came forward and the autoplay took it for a hand
            if (targets.Count == 0 || !targets.All(t => J.Str(t, "visibility") is "inactive")) { _since = -1; return; }
            if (_since < 0) _since = now;
            if (now - _since < 1500 || (_at >= 0 && now - _at < 1500) || _n >= 3 || _caseProcess == null) return;
            _at = now;
            _n++;
            RaisedAt = now;
            if (RaiseAppWindow(_caseProcess) is string which)
            {
                Console.WriteLine($"      step {index + 1}: the card says the target is behind a window: \"{which}\" brought forward");
                Obs?.Note($"brought \"{which}\" forward while the autoplay waited (the target was {J.Str(targets[0], "visibility")})");
            }
        }
    }

    /// <summary>
    /// The app's window that should be in front, brought there: with another app in front, the app's top window; with
    /// one of the app's own windows in front, the next of its windows below it (the one that fell behind). Its title,
    /// or null when there was nothing to raise.
    /// </summary>
    private static string? RaiseAppWindow(string process)
    {
        var pids = Process.GetProcessesByName(process).Select(p => (uint)p.Id).ToHashSet();
        var mine = new List<IntPtr>();
        EnumWindows((h, _) =>
        {
            if (IsWindowVisible(h) && GetWindowThreadProcessId(h, out var pid) != 0 && pids.Contains(pid) && Title(h).Length > 0) mine.Add(h);
            return true;
        }, IntPtr.Zero);
        // an app hosted by another process (Calculator in ApplicationFrameHost) has no window of its own: the one with
        // the case's window title. Without it the robot never raised Calculator, and "Do this step" waited 20 s
        if (mine.Count == 0 && _caseWindow is string want)
            EnumWindows((h, _) =>
            {
                if (IsWindowVisible(h) && Title(h).Equals(want, StringComparison.OrdinalIgnoreCase)) mine.Add(h);
                return true;
            }, IntPtr.Zero);
        if (mine.Count == 0) return null;
        var fg = GetForegroundWindowRaw();
        var pick = mine.Contains(fg) ? mine.FirstOrDefault(h => h != fg) : mine[0];
        if (pick == IntPtr.Zero) return null;
        // as a click on its taskbar button does: restored if minimised, raised, given the focus — checked, since
        // Windows may refuse the focus to a process that is not in front (Steam's settings stayed behind)
        if (IsIconic(pick)) ShowWindow(pick, 9);   // SW_RESTORE
        for (int i = 0; i < 3 && GetForegroundWindowRaw() != pick; i++)
        {
            TapForFocus();
            BringWindowToTop(pick);
            SetForegroundWindow(pick);
            if (GetForegroundWindowRaw() != pick) SwitchToThisWindow(pick, true);
            Thread.Sleep(150);
        }
        return Title(pick) + (GetForegroundWindowRaw() == pick ? "" : " (Windows kept it behind)");
    }

    private static string Title(IntPtr h)
    {
        var sb = new System.Text.StringBuilder(256);
        GetWindowText(h, sb, sb.Capacity);
        return sb.ToString();
    }

    [DllImport("user32.dll", EntryPoint = "GetForegroundWindow")] private static extern IntPtr GetForegroundWindowRaw();
    [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr h);
    [DllImport("user32.dll")] private static extern void SwitchToThisWindow(IntPtr h, bool altTab);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr h, System.Text.StringBuilder s, int n);

    /// <summary>The process's top-level windows on screen now.</summary>
    private static HashSet<IntPtr> ShownWindows(string process)
    {
        var pids = Process.GetProcessesByName(process).Select(p => (uint)p.Id).ToHashSet();
        var res = new HashSet<IntPtr>();
        EnumWindows((h, _) => { if (IsWindowVisible(h) && GetWindowThreadProcessId(h, out var pid) != 0 && pids.Contains(pid)) res.Add(h); return true; }, IntPtr.Zero);
        return res;
    }

    /// <summary>Closes (WM_CLOSE, as the cross does) the windows of an attached app that were not on screen before.</summary>
    private static void CloseShown(string process, HashSet<IntPtr> before)
    {
        foreach (var h in ShownWindows(process).Where(h => !before.Contains(h)))
            PostMessage(h, 0x0010, IntPtr.Zero, IntPtr.Zero);
    }

    /// <summary>Closes the app's windows the robot opened (started after the launch), then kills what is left.</summary>
    private static void CloseStarted(string process, DateTime since)
    {
        var mine = Process.GetProcessesByName(process).Where(p => { try { return p.StartTime >= since; } catch { return false; } }).ToList();
        foreach (var p in mine) { try { p.CloseMainWindow(); } catch { } }
        // an app that asks "Save changes?" is killed: nothing the robot did is worth keeping. The next case must not
        // find it still exiting ("already open")
        foreach (var p in mine) { try { if (!p.WaitForExit(3000)) { p.Kill(true); p.WaitForExit(10000); } } catch { } }
    }

    // ================================================================ one step

    private static HashSet<int> MissAside = new();

    /// <summary>How long a mark of a menu item may stay after a click beside the menu closed it.</summary>
    private const int MarkAfterMenuClosedMs = 1200;

    private static StepResult PlayStep(Mcp mcp, JsonObject spec, JsonObject specRoot, JsonObject? prev, int index, ref long seq, string reportDir, string caseName, bool askHelp = false, bool missAside = false)
    {
        var r = new StepResult { Index = index, Title = J.Str(spec, "title") ?? $"step {index + 1}" };
        Banner?.Step(index, J.Items(specRoot["steps"]).Count(), r.Title);
        var sw = Stopwatch.StartNew();
        // a pause anywhere in the step (the hand halted mid-move by a person's own input) stops this clock too
        StepClock = sw;
        var until = J.Items(spec["until"]).Select(u => u is JsonValue ? new JsonObject { ["type"] = u!.GetValue<string>() } : u!.AsObject()).ToList();
        string kind = until.Select(u => J.Str(u, "type")).FirstOrDefault(t => t is "key" or "scroll" or "drag" or "trace" or "count" or "manual") ?? "click";
        r.Action = kind;
        // a step that asks to write something: its condition is that the words show up (appear, find text), its
        // target is where to write. The robot clicks into it and types them — once: typed twice, they are wrong
        string? typing = kind != "click" ? null : until.Where(u => J.Str(u, "type") == "appear")
            .Select(u => J.Str(J.Get(J.Get(u, "anchor") ?? u, "find"), "text")).FirstOrDefault(t => t != null);
        if (typing != null) r.Action = "type";

        Obs?.Note($"step {index + 1} \"{r.Title}\": {kind}");
        JsonObject? status = WaitForStep(mcp, index, 5000);
        if (status == null)
        {
            // gone past it before the robot could act: it completed by itself — a step that asks something of the
            // user must not (its condition was met by what was there before, or by a stale reading)
            if (Past(J.Get(mcp.Call("status", new JsonObject()).Json, "tutorial"), index))
            {
                r.Action = "completed by itself";
                Obs?.Anomaly(index, $"the step \"{r.Title}\" completed by itself, before the robot did anything");
                return r;
            }
            r.Verdict = "fail"; r.Note = "the lesson never reached this step"; return r;
        }

        // stuck on this step: read the card, press Help (the card's hotkey), wait for the agent's answer in the card,
        // read it — then go on as usual. How long the answer took is what a person would wait.
        if (askHelp)
        {
            Thread.Sleep(SettleMs);
            Watch(mcp, WatchMs, r);
            Input.Chord(Native.MOD_CONTROL | Native.MOD_ALT, 'H');
            var asked = Stopwatch.StartNew();
            string? hint = null;
            while (asked.ElapsedMilliseconds < HelpAnswerTimeoutMs)
            {
                hint = J.Str(J.Get(J.Get(mcp.Call("status", new JsonObject()).Json, "tutorial"), "step"), "hint");
                if (hint != null) break;
                Thread.Sleep(100);
            }
            var line = hint != null ? $"help: the card answered in {asked.ElapsedMilliseconds} ms — \"{Short(hint, 120)}\""
                                    : $"help: no answer in the card after {HelpAnswerTimeoutMs / 1000} s";
            Console.WriteLine($"      step {index + 1}: {line}");
            r.Warnings.Add(line);
            r.Action = kind + " · asked for help";
            if (hint != null) Watch(mcp, WatchMs, r);   // reads the answer before acting on it
        }

        // a step the user only looks at (Done on the card): look as a person does — read it, then point at each
        // target in turn. Nothing is clicked, so a mark that moves meanwhile (a hovered field lit up and the frame
        // or a group's outline followed it) is twitching. Then Done on the robot's behalf.
        if (kind == "manual" && J.Items(J.Get(J.Get(J.Get(status, "tutorial"), "step"), "targets")).Any())
        {
            Thread.Sleep(SettleMs);
            status = Watch(mcp, WatchMs, r) ?? status;
            Shoot(mcp, r, reportDir, caseName);
            foreach (var t in J.Items(J.Get(J.Get(J.Get(status, "tutorial"), "step"), "targets")).ToList())
            {
                if (J.Str(t, "visibility") is not "visible" || Center(t) is not (int tx, int ty)) continue;
                Input.Hover(tx, ty);
                var before = r.Warnings.Count;
                Watch(mcp, 1500, r);
                for (int w = before; w < r.Warnings.Count; w++) r.Warnings[w] += $" — with the hand on {J.Str(t, "name") ?? J.Str(t, "id")}";
            }
            r.Action = "manual · looked at each target";
            mcp.Call("complete_step", new JsonObject { ["expectIndex"] = index, ["immediate"] = true });
            WaitPast(mcp, index, 3000);
            r.Ms = sw.ElapsedMilliseconds;
            return r;
        }
        if (kind is "count" or "manual")
        {
            r.Verdict = "skip";
            r.Note = $"the robot cannot do '{kind}' yet: completed on its behalf";
            Shoot(mcp, r, reportDir, caseName);
            mcp.Call("complete_step", new JsonObject { ["expectIndex"] = index, ["immediate"] = true });
            WaitPast(mcp, index, 3000);
            r.Ms = sw.ElapsedMilliseconds;
            return r;
        }

        bool shot = false, typed = false;
        int actions = 0;
        // a checklist (a row of steps, a melody in the piano roll) is one click per target: the step gets a click
        // and a few seconds for each, on top of the usual allowance
        int targetCount = J.Items(J.Get(J.Get(J.Get(status, "tutorial"), "step"), "targets")).Count();
        int maxActions = kind is "drag" or "trace" ? 2 : Math.Max(6, targetCount + 3);
        long stepTimeout = StepTimeoutMs + 3000L * Math.Max(0, targetCount - 3)
                           // scrolling a notch at a time until the target shows takes a while in a long list
                           + (until.Any(u => J.Str(u, "type") == "scroll" && J.Str(u, "until") == "visible") ? 20000 : 0);
        // what the card told the user was wrong while the robot waited for the target ("I can't see …"): if the
        // target then shows up where it was, that was a false alarm the user read
        string? cardSaid = null;
        bool cardSaidNoted = false;
        long raisedAt = -10000; int raises = 0;
        long? dialogSeen = null;
        long dialogClickAt = -10000;
        int dialogClicks = 0;
        bool dialogShot = false, dialogNoted = false;
        while (sw.ElapsedMilliseconds < stepTimeout)
        {
            HoldWhilePaused(sw);
            // what went wrong is in the events: a target that is not where it should be, a click that did nothing
            foreach (var ev in Events(mcp, ref seq))
            {
                var e = J.Str(ev, "event");
                if (e is "target_not_found" && J.Num(ev, "step") == index)
                {
                    r.Verdict = "fail";
                    r.Note = $"target_not_found: {J.Str(ev, "anchor")} ({J.Str(ev, "reason")}, {J.Str(ev, "where")})";
                }
                else if (e is "no_effect" && (J.Num(ev, "step") ?? index) == index)
                    r.Warnings.Add("no_effect: " + Short(ev!.ToJsonString(), 160));
                else if (e is "miss" && J.Num(ev, "step") == index)
                    r.Warnings.Add($"miss at {J.Num(ev, "x")},{J.Num(ev, "y")}");
            }
            if (r.Verdict == "fail") { Shoot(mcp, r, reportDir, caseName); return r; }

            status = mcp.Call("status", new JsonObject()).Json?.AsObject();
            var tut = J.Get(status, "tutorial");
            if (Past(tut, index)) break;
            var step = J.Get(tut, "step");
            // a window in the way (step 0, "close it, then we start"; or a dialog mid-lesson): a person closes it
            // where the lesson points, its close button, and leaves the step alone until it is gone
            if (J.Get(step, "dialog") is JsonObject dlg)
            {
                dialogSeen ??= sw.ElapsedMilliseconds;
                if (J.Get(dlg, "close") is JsonArray cr && cr.Count == 4 && dialogClicks < 3)
                {
                    if (!dialogShot) { Thread.Sleep(SettleMs); Shoot(mcp, r, reportDir, caseName, "prep"); dialogShot = true; }
                    if (sw.ElapsedMilliseconds - dialogClickAt > 2500)
                    {
                        Input.Click((int)((double)cr[0]! + (double)cr[2]! / 2), (int)((double)cr[1]! + (double)cr[3]! / 2));
                        dialogClicks++;
                        dialogClickAt = sw.ElapsedMilliseconds;
                    }
                }
                else if (dialogClicks >= 3 || sw.ElapsedMilliseconds - dialogSeen > 4000)
                {
                    r.Verdict = "fail";
                    r.Note = dialogClicks >= 3 ? $"the window in the way (\"{J.Str(dlg, "title")}\") stayed after {dialogClicks} clicks on its close button"
                                               : $"the window in the way (\"{J.Str(dlg, "title")}\") has no close button marked: the user is told to close it but not where";
                    Shoot(mcp, r, reportDir, caseName);
                    return r;
                }
                Thread.Sleep(300);
                continue;
            }
            if (dialogSeen != null && !dialogNoted)
            {
                dialogNoted = true;
                Console.WriteLine($"  step {index + 1}: a window in the way closed by its marked close button ({dialogClicks} click(s))");
            }
            var targets = J.Items(J.Get(step, "targets")).Where(t => J.Get(t, "satisfied")?.GetValue<bool>() != true).ToList();
            var visible = targets.FirstOrDefault(t => J.Str(t, "visibility") is "visible");
            if (J.Str(step, "issue") is string said) cardSaid ??= said;
            if (visible != null && cardSaid != null && !cardSaidNoted)
            {
                cardSaidNoted = true;
                r.Warnings.Add($"the card said \"{cardSaid}\", then the target showed up where it was (a false alarm the user read)");
            }

            if (kind == "click" && targets.Count > 0 && visible == null)
            {
                // the card says the app is behind another window, or another window covers the spot: a person brings
                // the right window forward (Steam's settings fell behind its main window; the zoo app opened behind
                // Steam). Once a second at most, three times
                if (targets.All(t => J.Str(t, "visibility") is "inactive" or "occluded") && sw.ElapsedMilliseconds - raisedAt > 1500 && raises < 3 && _caseProcess != null)
                {
                    raisedAt = sw.ElapsedMilliseconds;
                    raises++;
                    if (RaiseAppWindow(_caseProcess) is string which)
                    {
                        Console.WriteLine($"  step {index + 1}: the card says the target is behind a window: \"{which}\" brought forward");
                        Obs?.Note($"brought \"{which}\" forward (the target was {J.Str(targets[0], "visibility")})");
                    }
                }
                if (sw.ElapsedMilliseconds > VisibleTimeoutMs)
                {
                    r.Verdict = "fail";
                    r.Note = "target not visible: " + string.Join("; ", targets.Select(t => $"{J.Str(t, "name") ?? J.Str(t, "id")} — {J.Str(t, "visibility")}"));
                    Shoot(mcp, r, reportDir, caseName);
                    return r;
                }
                Thread.Sleep(300);
                continue;
            }

            if (!shot)
            {
                Thread.Sleep(SettleMs);   // the marks and the card settle (the mascot flies in)
                status = Watch(mcp, WatchMs, r) ?? status;
                var tut2 = J.Get(status, "tutorial");
                if (Past(tut2, index)) break;   // completed while it watched (a condition met by itself)
                visible = J.Items(J.Get(J.Get(tut2, "step"), "targets"))
                    .FirstOrDefault(t => J.Get(t, "satisfied")?.GetValue<bool>() != true && J.Str(t, "visibility") is "visible") ?? visible;
                LookChecks(status!, visible, r);
                Shoot(mcp, r, reportDir, caseName);
                shot = true;
            }

            // done what it can; wait for the step to notice (a drawn path is tried twice, a click as often as there are
            // targets, plus a few retries)
            if (actions >= maxActions) { Thread.Sleep(300); continue; }
            actions++;
            switch (kind)
            {
                case "key":
                    var keys = until.First(u => J.Str(u, "type") == "key");
                    var chordText = J.Get(keys, "keys") is JsonArray ka ? J.AsStr(ka[0]) : J.Str(keys, "keys") ?? J.Str(keys, "key");
                    if (TutorialOverlay.Keys.Parse(chordText) is not Chord chord) { r.Verdict = "fail"; r.Note = "unreadable keys: " + chordText; return r; }
                    // a step that marks where to press (Blender's keys act on the area under the pointer): the hand
                    // goes there first
                    if (visible != null && Center(visible) is (int hx, int hy)) Input.Hover(hx, hy);
                    Input.Chord(chord.Mods, chord.Vk);
                    break;
                case "scroll":
                    var sc = until.First(u => J.Str(u, "type") == "scroll");
                    // over the area the condition names (in/area/over/anchor), else over the target
                    var area = J.Get(sc, "in") ?? J.Get(sc, "area") ?? J.Get(sc, "over") ?? (J.Get(sc, "anchor") is JsonNode sa ? new JsonObject { ["anchor"] = sa.DeepClone() } : null);
                    var at = (area != null ? RegionPoint(mcp, area, specRoot) : null)
                             ?? (visible != null ? Center(visible) : null) ?? Center(J.Items(J.Get(step, "targets")).FirstOrDefault()) ?? ScreenCenter(status!);
                    var sdir = (J.Str(sc, "direction") ?? J.Str(sc, "dir") ?? "down").ToLowerInvariant();
                    bool untilShown = J.Str(sc, "until") == "visible";
                    int notches = untilShown ? 40 : (int?)J.Num(sc, "notches") ?? (int?)J.Num(sc, "count") ?? 3;
                    // a mouse has one wheel: sideways is Shift + the wheel, down = right (as a person does it)
                    bool sideways = sdir is "left" or "right";
                    int sign = sdir is "up" or "left" ? 1 : -1;
                    var held = HoldKeys(sc);
                    if (sideways && !held.Contains(0x10)) held.Add(0x10);
                    if (!untilShown) { Input.Wheel(at.x, at.y, sign * 120 * notches, false, held); break; }
                    // "until it shows": a person turns the wheel a notch at a time and stops when it is there (a
                    // whole turn at once went past it: Qt's list moves three rows a notch; WinUI's took no -600 at once
                    // and moves under a row a notch)
                    for (int n = 0; n < notches; n++)
                    {
                        Input.Wheel(at.x, at.y, sign * 120, false, held);
                        Thread.Sleep(500);   // the text is read again every ~200 ms, the step then completes
                        if (Past(J.Get(mcp.Call("status", new JsonObject()).Json?.AsObject(), "tutorial"), index)) break;
                    }
                    break;
                case "drag":
                    var dg = until.First(u => J.Str(u, "type") == "drag");
                    var p0 = RegionPoint(mcp, J.Get(dg, "from"), specRoot);
                    var p1 = RegionPoint(mcp, J.Get(dg, "to"), specRoot);
                    if (p0 == null || p1 == null) { r.Verdict = "fail"; r.Note = $"drag: {(p0 == null ? "from" : "to")} does not resolve"; Shoot(mcp, r, reportDir, caseName); return r; }
                    Input.Drag(new List<(int, int)> { p0.Value, p1.Value }, J.Str(dg, "button") ?? "left", HoldKeys(dg));
                    break;
                case "trace":
                    var tr = until.First(u => J.Str(u, "type") == "trace");
                    var anchorNode = J.Get(tr, "anchor") ?? StripRegion(tr);
                    var basePt = AnchorPoint(mcp, anchorNode, specRoot);
                    if (basePt == null) { r.Verdict = "fail"; r.Note = "trace: its anchor does not resolve"; Shoot(mcp, r, reportDir, caseName); return r; }
                    // the hand follows the line the overlay draws: a curve through the points unless smooth is false
                    // (straight segments between them would be a broken line the tolerance happens to forgive)
                    var pts = Engine.Densify(Condition.ParsePoints(J.Get(tr, "path") ?? J.Get(tr, "points"))
                            .Select(p => new PointF(basePt.Value.x + p.X, basePt.Value.y + p.Y)).ToList(),
                            J.Get(tr, "smooth")?.GetValue<bool>() ?? true, 6)
                        .Select(p => ((int)Math.Round(p.X), (int)Math.Round(p.Y))).ToList();
                    Input.Drag(pts, J.Str(tr, "button") ?? "left", HoldKeys(tr));
                    break;
                default:
                    if (visible == null) { Thread.Sleep(300); continue; }   // a step with no target waits for its condition
                    var (x, y) = Center(visible)!.Value;
                    if (missAside && Bounds(visible) is { } mb)
                    {
                        missAside = false;
                        MissBesideTheMenu(mcp, visible, mb, prev, specRoot, index, r);
                        sw.Restart();   // the step starts over for the hand: its time limit counts from the reopened menu
                        actions--;
                        continue;
                    }
                    // the way there matters in menus: many open a submenu on hover, so a hand that cuts across the
                    // neighbours opens theirs. Out of the menu bar a person goes down first (sideways along the bar
                    // opens the next menu), into a submenu right first along its row, then down.
                    bool inMenu = J.Get(spec, "inMenu")?.GetValue<bool>() == true;
                    bool fromMenu = J.Get(prev, "inMenu")?.GetValue<bool>() == true;
                    var way = !inMenu ? Input.Way.Straight : fromMenu ? Input.Way.AcrossThenDown : Input.Way.DownThenAcross;
                    if (way != Input.Way.Straight) r.Action = "click · " + (way == Input.Way.AcrossThenDown ? "into a submenu" : "into a menu");
                    // a person aims at where the mark is when they press, not where it was a moment ago: hover, look
                    // again, correct the aim. A mark that moved meanwhile, with nothing moving the app, is twitching.
                    // an arrow at the target is the way to go there (move the mouse along it, then click): from its
                    // tail, along its curve, as a person traces what the arrow draws
                    var path = J.Items(J.Get(visible, "path")).Select(q => (x: (int)Math.Round(J.AsNum(q?[0]) ?? 0), y: (int)Math.Round(J.AsNum(q?[1]) ?? 0))).ToList();
                    if (path.Count >= 2)
                    {
                        Input.Hover(path[0].x, path[0].y);
                        Input.Pause();
                        Input.Follow(path.Append((x, y)).ToList());
                        r.Action += " · along the arrow";
                    }
                    else Input.Hover(x, y, way);
                    Input.Pause();
                    var targetId = J.Str(visible, "id");
                    var tutNow = J.Get(mcp.Call("status", new JsonObject()).Json, "tutorial");
                    // a submenu that opens on hover: pointing was the whole step, as for a person
                    if (Past(tutNow, index)) { r.Action += " · done on hover, no click"; break; }
                    var now = J.Items(J.Get(J.Get(tutNow, "step"), "targets"))
                        .FirstOrDefault(t => J.Str(t, "id") == targetId && J.Str(t, "visibility") is "visible");
                    // the mark went out of sight while the hand went there (shown a moment at the step's start, then
                    // found under a notice): a person does not press where nothing is marked — they look again
                    if (now == null)
                    {
                        Obs?.Note($"the mark of \"{J.Str(visible, "name")}\" is no longer shown: looking again, no click");
                        Thread.Sleep(300);
                        continue;
                    }
                    if (Center(now) is (int nx, int ny))
                    {
                        // a frame that grew to the control the hover lit up (a menu row) holds the old one: not a twitch
                        bool grew = Bounds(visible) is { } ob && Bounds(now) is { } nb2
                                    && ob.X >= nb2.X - 3 && ob.Y >= nb2.Y - 3 && ob.Right <= nb2.Right + 3 && ob.Bottom <= nb2.Bottom + 3;
                        if (grew && (Math.Abs(nx - x) > 4 || Math.Abs(ny - y) > 4)) r.Action += " · frame grew to the lit row";
                        else if (Math.Abs(nx - x) > 4 || Math.Abs(ny - y) > 4)
                            r.Warnings.Add($"the mark of {J.Str(visible, "name") ?? targetId} moved from {x},{y} to {nx},{ny} while the hand was on it (twitching)");
                        (x, y) = (nx, ny);
                    }
                    Obs?.CheckAim(index, x, y, J.Str(visible, "name"));
                    Obs?.Note($"click {TargetButton(spec, visible)} at {x},{y} on \"{J.Str(visible, "name")}\" (frame {J.Get(now ?? visible, "bounds")?.ToJsonString()})");
                    Input.ClickHere(x, y, TargetButton(spec, visible));
                    // the click as it happened: the aim, the pointer when it pressed, and what the overlay made of it
                    Thread.Sleep(400);
                    var heard = Events(mcp, ref seq).Where(e => J.Str(e, "event") is "hit" or "miss" or "unhit")
                        .Select(e => $"{J.Str(e, "event")}{(J.Num(e, "x") is double ex ? $" at {ex},{J.Num(e, "y")}" : "")}" +
                                     (J.Str(e, "nearest") is string nr ? $" (nearest {nr}, {J.Num(e, "distance")} px)" : "") +
                                     (J.Str(e, "mark") is string mk ? $" ({mk})" : ""));
                    var b0 = Bounds(now ?? visible);
                    var press = Input.LastPress;
                    bool inside = b0 is { } bb && bb.Contains(press.x, press.y);
                    var line = $"click: aim {x},{y} · pointer {press.x},{press.y}{(press != (x, y) ? " ≠ aim" : "")} · target {(b0 is { } bx ? $"{bx.X:0},{bx.Y:0} {bx.Width:0}x{bx.Height:0}" : "?")}" +
                               $"{(inside ? "" : " · OUTSIDE the target")} · overlay: {string.Join("; ", heard.DefaultIfEmpty("nothing"))}";
                    Console.WriteLine($"      step {index + 1}: {line}");
                    Obs?.Note(line);
                    r.Warnings.Add(line);
                    // pressed inside the frame, and the overlay heard neither a hit nor a miss: the click was not
                    // taken for the app's (a WebView2 drop-down list is another process's window)
                    if (inside && !heard.Any())
                        Obs?.Anomaly(index, $"the click at {press.x},{press.y} inside the frame of \"{J.Str(visible, "name")}\" was not heard by the overlay (no hit, no miss)");
                    if (typing is string text && !typed)
                    {
                        // a field to write in: clicked into, the text typed as a person types it, key by key
                        Thread.Sleep(300);
                        Obs?.Note($"type \"{text}\"");
                        Input.Type(text);
                        typed = true;
                    }
                    break;
            }
            WaitPast(mcp, index, AfterActionMs, kind == "click" ? J.Items(J.Get(step, "targets")).Count() - targets.Count : int.MaxValue);
        }

        status = mcp.Call("status", new JsonObject()).Json?.AsObject();
        if (!Past(J.Get(status, "tutorial"), index))
        {
            r.Verdict = "fail";
            r.Note = $"the step did not complete after {actions} action(s) in {stepTimeout / 1000} s" +
                     (r.Warnings.Count > 0 ? " (" + string.Join("; ", r.Warnings) + ")" : "");
            Shoot(mcp, r, reportDir, caseName);
        }
        r.Ms = sw.ElapsedMilliseconds;
        return r;
    }

    // ---- where a condition's places are: the server resolves them, exactly as the lesson will

    /// <summary>
    /// The resolved point and bounds of an anchor: a one-step lesson with it as the target, validated by the server
    /// (with the lesson's own defaults, such as its app).
    /// </summary>
    private static (double[]? point, double[]? bounds, double[]? visible)? Resolve(Mcp mcp, JsonNode? anchor, JsonObject specRoot)
    {
        if (anchor == null) return null;
        var probe = new JsonObject { ["title"] = "probe", ["steps"] = new JsonArray(new JsonObject
        {
            ["title"] = "probe", ["targets"] = new JsonArray(new JsonObject { ["anchor"] = anchor.DeepClone() }),
        }) };
        foreach (var k in new[] { "app", "process", "window", "anchor" })
            if (specRoot[k] is JsonNode v) probe[k] = v.DeepClone();
        var t = J.Items(J.Get(J.Items(J.Get(mcp.Call("validate", new JsonObject { ["spec"] = probe }).Json, "steps")).FirstOrDefault(), "targets")).FirstOrDefault();
        static double[]? Arr(JsonNode? n) => n is JsonArray a && a.Count >= 2 ? a.Select(x => (double)x!).ToArray() : null;
        var pt = Arr(J.Get(t, "point"));
        return pt == null ? null : (pt, Arr(J.Get(t, "bounds")), Arr(J.Get(t, "visible")));
    }

    /// <summary>
    /// A click beside the menu the target is in (well right of the item, where no menu is): the menu closes. The
    /// item's mark must go out with it within <see cref="MarkAfterMenuClosedMs"/> — a frame left glowing where the
    /// menu was is an anomaly. Then the menu is opened again by the step before's target, as a person would.
    /// </summary>
    private static void MissBesideTheMenu(Mcp mcp, JsonNode visible, RectangleF mb, JsonObject? prev, JsonObject specRoot, int index, StepResult r)
    {
        var name = J.Str(visible, "name");
        var id = J.Str(visible, "id");
        int ax = (int)(mb.Right + Math.Max(250, mb.Width)), ay = (int)(mb.Y + mb.Height / 2);
        var scr = System.Windows.Forms.Screen.FromPoint(new Point(ax, ay)).Bounds;
        if (ax > scr.Right - 20) ax = (int)Math.Max(scr.Left + 20, mb.X - Math.Max(250, mb.Width));
        Obs?.Note($"a click beside the menu at {ax},{ay}: the mark of \"{name}\" must go out with the menu");
        Input.Click(ax, ay);
        var sw = Stopwatch.StartNew();
        string? lastVis = "visible";
        while (sw.ElapsedMilliseconds < 3000)
        {
            Thread.Sleep(150);
            var t = J.Items(J.Get(J.Get(J.Get(mcp.Call("status", new JsonObject()).Json, "tutorial"), "step"), "targets"))
                .FirstOrDefault(x => J.Str(x, "id") == id);
            lastVis = J.Str(t, "visibility");
            if (lastVis != "visible") break;
        }
        if (lastVis == "visible")
        {
            Obs?.Anomaly(index, $"the mark of \"{name}\" still glows {sw.ElapsedMilliseconds} ms after a click beside its menu closed it");
            r.Warnings.Add($"the mark of {name} stayed after its menu was closed by a click beside it");
        }
        else
        {
            if (sw.ElapsedMilliseconds > MarkAfterMenuClosedMs)
                Obs?.Anomaly(index, $"the mark of \"{name}\" went out only {sw.ElapsedMilliseconds} ms after its menu closed");
            Obs?.Note($"the mark of \"{name}\" went out in {sw.ElapsedMilliseconds} ms ({lastVis})");
        }
        r.Action = "click beside the menu · then " + r.Action;
        // open the menu again the way the step before did — as a person who reads the card: the lesson may first go
        // back to that step ("open it again: click View"); clicked before it did, the click was the old step's and
        // the lesson waited on a menu that was already open
        int Index() => (int?)J.Num(J.Get(mcp.Call("status", new JsonObject()).Json, "tutorial"), "index") ?? index;
        var back = Stopwatch.StartNew();
        while (back.ElapsedMilliseconds < 2500 && Index() == index) Thread.Sleep(150);
        bool wentBack = Index() == index - 1;
        Obs?.Note(wentBack ? "the lesson went back to the step that opens the menu" : "the lesson stayed on the step");
        var opener = J.Items(J.Get(prev, "targets")).FirstOrDefault();
        if (AnchorPoint(mcp, J.Get(opener, "anchor"), specRoot) is (int ox, int oy))
        {
            Thread.Sleep(400);
            Obs?.Note($"opening the menu again at {ox},{oy}");
            Input.Click(ox, oy);
            var fwd = Stopwatch.StartNew();
            while (fwd.ElapsedMilliseconds < 4000 && Index() != index) Thread.Sleep(150);
            if (Index() != index)
            {
                Obs?.Anomaly(index, "the menu was opened again, but the lesson did not come back to its item's step");
                r.Warnings.Add("after the menu was opened again the lesson stayed on the step before");
            }
        }
    }

    /// <summary>
    /// After a list row's step is done, what a person who goes back does: the lesson back on that step (Ctrl+Alt+←),
    /// the list scrolled until the row is out of it, another row clicked. The row's mark must be gone both times —
    /// not held on the look-alike row now in its place ("Item 22"), not moved to the same words elsewhere ("Status:
    /// Item 25" under the toolbar) and not staying there when they change ("Status: Item 23"). Whether the row is
    /// really out is read independently (find_text in the list's column). Then it is scrolled back and picked again.
    /// </summary>
    private static void ScrollAwayAndBack(Mcp mcp, int index, StepResult r)
    {
        if (Obs is { } o) o.RobotScrolls = true;
        try { ScrollAwayAndBackNow(mcp, index, r); }
        finally { if (Obs is { } o2) o2.RobotScrolls = false; }
    }

    private static void ScrollAwayAndBackNow(Mcp mcp, int index, StepResult r)
    {
        JsonNode? Tut() => J.Get(mcp.Call("status", new JsonObject()).Json, "tutorial");
        int Index() => (int?)J.Num(Tut(), "index") ?? -1;
        JsonNode? Target() => J.Items(J.Get(J.Get(Tut(), "step"), "targets")).FirstOrDefault();
        bool Shown(JsonNode? t) => J.Str(t, "visibility") == "visible";
        Obs?.Note("back to the list row's step, as a person who goes back");
        Input.Chord(Native.MOD_CONTROL | Native.MOD_ALT, 0x25);
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 3000 && Index() != index) Thread.Sleep(150);
        if (Index() != index) { r.Warnings.Add("scroll away: Ctrl+Alt+← did not bring the step back"); return; }
        JsonNode? t0 = null;
        while (sw.ElapsedMilliseconds < 6000 && !Shown(t0 = Target())) Thread.Sleep(200);
        if (!Shown(t0) || Bounds(t0) is not { } b || Center(t0) is not (int x, int y))
        {
            r.Warnings.Add("scroll away: the row's mark was not shown again after going back");
            return;
        }
        string name = J.Str(t0, "name") ?? "the row";
        // the list's column: the row's own words read there, not the same words elsewhere on the window
        var column = new JsonArray(b.X - 30, b.Y - 400, b.Width + 60, 800);
        // contains, not exact: Qt's focus line before the selected row reads as a letter ("I Item 25"), and an exact
        // read said the row was gone while it stood there — the overlay was right to keep its mark
        bool RowOnScreen() => J.Items(J.Get(mcp.Call("find_text", new JsonObject { ["text"] = name, ["match"] = "contains", ["rect"] = column.DeepClone() }).Json, "matches")).Any();
        void Expect(string after)
        {
            var w = Stopwatch.StartNew();
            JsonNode? t = Target();
            while (w.ElapsedMilliseconds < 2500 && Shown(t)) { Thread.Sleep(200); t = Target(); }
            if (!Shown(t)) { Obs?.Note($"the mark of \"{name}\" went out {w.ElapsedMilliseconds} ms {after}"); return; }
            if (RowOnScreen()) { Obs?.Note($"\"{name}\" still in the list {after}: its mark may show"); return; }
            Obs?.Anomaly(index, $"the mark of \"{name}\" is shown at {J.Get(t, "bounds")?.ToJsonString()} {after}, though the row is out of the list");
            r.Warnings.Add($"the mark of {name} stayed or moved {after}");
        }
        // up until the row has left the list (it was scrolled down to) — three notches at least (nine rows): WPF's
        // selected row, blue with a dotted focus frame, is not read at all, and the robot took it as gone before it
        // scrolled once while the overlay rightly held its mark there
        for (int n = 0; n < 12 && (n < 3 || RowOnScreen()); n++) { Input.Wheel(x, y, 120, false); Thread.Sleep(250); }
        if (RowOnScreen()) { r.Warnings.Add("scroll away: the row would not leave the list"); return; }
        Thread.Sleep(600);
        Expect("after its row was scrolled out of the list");
        // another row clicked: the app may show its words elsewhere now ("Status: Item 23")
        var other = J.Items(J.Get(mcp.Call("find_text", new JsonObject { ["rect"] = column.DeepClone() }).Json, "lines"))
            .FirstOrDefault(l => J.Str(l, "text") is string s && !s.Contains(name, StringComparison.OrdinalIgnoreCase)
                                 && System.Text.RegularExpressions.Regex.IsMatch(s, @"\d"));
        if (J.Get(other, "rect") is JsonArray orr && orr.Count == 4)
        {
            int ox = (int)((double)orr[0]! + (double)orr[2]! / 2), oy = (int)((double)orr[1]! + (double)orr[3]! / 2);
            Obs?.Note($"another row clicked: \"{J.Str(other, "text")}\" at {ox},{oy}");
            Input.Click(ox, oy);
            Thread.Sleep(800);
            Expect($"after another row (\"{J.Str(other, "text")}\") was picked");
        }
        // back down to it, and picked again: the lesson goes on from there
        for (int n = 0; n < 16 && !(RowOnScreen() && Shown(Target())); n++) { Input.Wheel(x, y, -120, false); Thread.Sleep(300); }
        // a list that eases into place keeps moving after the last notch (Drawn's runs on ~1 s): the hand waits for the
        // mark to stand still, goes there and looks again before it presses, as in a step
        var again = Stopwatch.StartNew();
        (int x, int y)? still = null, was = null;
        while (again.ElapsedMilliseconds < 5000)
        {
            var t1 = Target();
            var now = Shown(t1) ? Center(t1) : null;
            if (now is { } n1 && was is { } w1 && Math.Abs(n1.x - w1.x) <= 3 && Math.Abs(n1.y - w1.y) <= 3) { still = n1; break; }
            was = now;
            Thread.Sleep(400);
        }
        if (still is (int ax, int ay))
        {
            Input.Hover(ax, ay);
            Input.Pause();
            if (Shown(Target()) && Center(Target()) is (int bx, int by)) (ax, ay) = (bx, by);
            Obs?.Note($"\"{name}\" back in the list: picked again at {ax},{ay}");
            Input.ClickHere(ax, ay);
        }
        else r.Warnings.Add($"scroll away: the mark of {name} did not settle after scrolling back");
        var fwd = Stopwatch.StartNew();
        while (fwd.ElapsedMilliseconds < 4000 && Index() == index) Thread.Sleep(150);
        if (Index() == index)
        {
            Obs?.Anomaly(index, $"\"{name}\" scrolled back into the list, but picking it did not complete the step again");
            r.Warnings.Add($"after scrolling back, {name} could not be picked again");
        }
        r.Action += " · back, scrolled away, another row, picked again";
    }

    private static (int x, int y)? AnchorPoint(Mcp mcp, JsonNode? anchor, JsonObject specRoot) =>
        Resolve(mcp, anchor, specRoot) is { point: double[] p } ? ((int)Math.Round(p[0]), (int)Math.Round(p[1])) : null;

    /// <summary>A region's own anchor fields, without its rect / radius (they are the region's, not the anchor's).</summary>
    private static JsonObject StripRegion(JsonNode n)
    {
        var o = n.DeepClone().AsObject();
        foreach (var k in new[] { "rect", "radius", "type", "path", "points", "button", "hold", "holding", "smooth", "ordered", "tolerance", "coverage", "show" }) o.Remove(k);
        return o;
    }

    /// <summary>
    /// Where the hand goes for a drag's from / to or a scroll's area, as the server checks it: the rect's centre
    /// (rect is relative to the anchor point), the anchor point (radius, or nothing to frame), else the centre of
    /// what the anchor frames.
    /// </summary>
    private static (int x, int y)? RegionPoint(Mcp mcp, JsonNode? region, JsonObject specRoot)
    {
        if (region == null) return null;
        var anchor = J.Get(region, "anchor") ?? StripRegion(region);
        if (Resolve(mcp, anchor, specRoot) is not { point: double[] p } res) return null;
        if (J.Get(region, "rect") is JsonArray rr && rr.Count >= 4)
            return ((int)Math.Round(p[0] + (double)rr[0]! + (double)rr[2]! / 2), (int)Math.Round(p[1] + (double)rr[1]! + (double)rr[3]! / 2));
        if (J.Num(region, "radius") != null) return ((int)Math.Round(p[0]), (int)Math.Round(p[1]));
        // the middle of what the anchor names as the server sees it: the found text, the element, the measured spot —
        // not "bounds", which for a text is the whole element it is looked for in
        if (res.visible is { Length: >= 4 } v) return ((int)Math.Round(v[0] + v[2] / 2), (int)Math.Round(v[1] + v[3] / 2));
        return ((int)Math.Round(p[0]), (int)Math.Round(p[1]));
    }

    /// <summary>"hold": ["Shift"] / "Ctrl+Alt": the keys the drag must keep down, as virtual-key codes.</summary>
    private static List<uint> HoldKeys(JsonNode cond)
    {
        var res = new List<uint>();
        foreach (var k in J.Items(J.Get(cond, "hold") ?? J.Get(cond, "holding")))
            foreach (var part in (J.AsStr(k) ?? "").Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                uint vk = part.ToLowerInvariant() switch
                {
                    "shift" => 0x10, "ctrl" or "control" => 0x11, "alt" => 0x12, "win" => 0x5B, "space" => 0x20,
                    _ => TutorialOverlay.Keys.Parse(part)?.Vk ?? 0,
                };
                if (vk != 0) res.Add(vk);
            }
        return res;
    }

    /// <summary>The mouse button a target wants ("button": left | right | middle | any), from the lesson.</summary>
    private static string TargetButton(JsonObject step, JsonNode target)
    {
        var id = J.Str(target, "id") ?? "";
        var list = J.Items(step["targets"]).ToList();
        var spec = list.FirstOrDefault(t => J.Str(t, "id") == id);
        if (spec == null && System.Text.RegularExpressions.Regex.Match(id, @"t(\d+)$") is { Success: true } m && int.Parse(m.Groups[1].Value) < list.Count)
            spec = list[int.Parse(m.Groups[1].Value)];
        var b = (J.Str(spec, "button") ?? "left").ToLowerInvariant();
        return b is "right" or "middle" ? b : "left";
    }

    /// <summary>The lesson is past this step: a later index, or the lesson is over.</summary>
    private static bool Past(JsonNode? tut, int index)
    {
        var state = J.Str(tut, "state");
        if (state is "finished" or "stopped" or "none" or "done" or "outro" or "waiting") return true;
        return (J.Num(tut, "index") ?? -1) > index || J.Get(tut, "completing")?.GetValue<bool>() == true && (J.Num(tut, "index") ?? -1) == index;
    }

    private static JsonObject? WaitForStep(Mcp mcp, int index, int ms)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms)
        {
            var s = mcp.Call("status", new JsonObject()).Json?.AsObject();
            var tut = J.Get(s, "tutorial");
            if (J.Num(tut, "index") == index && J.Str(tut, "state") == "running" && J.Get(tut, "completing")?.GetValue<bool>() != true) return s;
            Thread.Sleep(200);
        }
        return null;
    }

    private static void WaitPast(Mcp mcp, int index, int ms, int satisfiedBefore = int.MaxValue)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms)
        {
            var tut = J.Get(mcp.Call("status", new JsonObject()).Json, "tutorial");
            if (Past(tut, index)) return;
            // a checklist completes on its last target: the click did its part when one more target is satisfied
            if (Satisfied(tut) > satisfiedBefore) return;
            Thread.Sleep(200);
        }
    }

    private static int Satisfied(JsonNode? tut) =>
        J.Items(J.Get(J.Get(tut, "step"), "targets")).Count(t => J.Get(t, "satisfied")?.GetValue<bool>() == true);

    private static List<JsonNode?> Events(Mcp mcp, ref long seq)
    {
        var ans = mcp.Call("events", new JsonObject { ["since"] = seq, ["timeoutMs"] = 0 }).Json;
        var list = J.Items(J.Get(ans, "events")).Select(e => (JsonNode?)e).ToList();
        foreach (var e in list) seq = Math.Max(seq, (long)(J.Num(e, "seq") ?? seq));
        return list;
    }

    /// <summary>
    /// Looks at the step for a while before acting, as a person reads the card first, and samples where the marks and
    /// the card are. Nothing moves the app meanwhile, so a mark or the card that moves, or a target that blinks
    /// between visible and hidden, is the overlay twitching. Returns the last status.
    /// </summary>
    private static JsonObject? Watch(Mcp mcp, int ms, StepResult r)
    {
        var marks = new Dictionary<string, List<double[]>>();
        var card = new List<double[]>();
        var vis = new Dictionary<string, List<string>>();
        JsonObject? last = null;
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms)
        {
            last = mcp.Call("status", new JsonObject()).Json?.AsObject();
            foreach (var t in J.Items(J.Get(J.Get(J.Get(last, "tutorial"), "step"), "targets")))
            {
                var id = J.Str(t, "id") ?? "?";
                var v = J.Str(t, "visibility") ?? "";
                if (!vis.TryGetValue(id, out var vl)) vis[id] = vl = new List<string>();
                if (vl.Count == 0 || vl[^1] != v) vl.Add(v);
                if (J.Get(t, "bounds") is JsonArray b && b.Count == 4)
                {
                    if (!marks.TryGetValue(id, out var ml)) marks[id] = ml = new List<double[]>();
                    ml.Add(b.Select(x => (double)x!).ToArray());
                }
            }
            if (J.Get(last, "card") is JsonArray c && c.Count == 4) card.Add(c.Select(x => (double)x!).ToArray());
            Thread.Sleep(100);
        }
        static double Spread(List<double[]> l) =>
            l.Count < 2 ? 0 : Enumerable.Range(0, 4).Max(i => l.Max(a => a[i]) - l.Min(a => a[i]));
        foreach (var (id, l) in marks)
            if (Spread(l) > 2)
            {
                static string Box(double[] a) => $"[{a[0]:0},{a[1]:0},{a[2]:0},{a[3]:0}]";
                r.Warnings.Add($"the mark of {id} moved {Spread(l):0} px while nothing moved the app (twitching): {string.Join(" → ", l.Select(Box).Distinct())}");
            }
        if (Spread(card) > 2) r.Warnings.Add($"the card moved {Spread(card):0} px while it should rest");
        foreach (var (id, l) in vis)
            if (l.Count > 1) r.Warnings.Add($"{id} blinked between {string.Join(" → ", l)}");
        return last;
    }

    /// <summary>What a person would see wrong: a target off screen, the card over the target.</summary>
    private static void LookChecks(JsonObject status, JsonNode? target, StepResult r)
    {
        if (target == null || J.Get(target, "bounds") is not JsonArray b || b.Count < 4) return;
        var t = (x: (double)b[0]!, y: (double)b[1]!, w: (double)b[2]!, h: (double)b[3]!);
        if (J.Get(status, "virtualScreen") is JsonArray vs && vs.Count == 4)
        {
            double vx = (double)vs[0]!, vy = (double)vs[1]!, vw = (double)vs[2]!, vh = (double)vs[3]!;
            if (t.x < vx || t.y < vy || t.x + t.w > vx + vw || t.y + t.h > vy + vh) r.Warnings.Add("the target is partly off screen");
        }
        if (J.Get(status, "card") is JsonArray cr && cr.Count == 4)
        {
            double cx = (double)cr[0]!, cy = (double)cr[1]!, cw = (double)cr[2]!, ch = (double)cr[3]!;
            double ix = Math.Max(0, Math.Min(t.x + t.w, cx + cw) - Math.Max(t.x, cx)), iy = Math.Max(0, Math.Min(t.y + t.h, cy + ch) - Math.Max(t.y, cy));
            if (ix * iy > 0.2 * t.w * t.h) r.Warnings.Add("the card covers the target");
        }
    }

    /// <summary>
    /// Where a person clicks a target: its point — the start of a block when the frame runs on from it (a clip in the
    /// playlist, a note in the piano roll: clicked in the middle, FL put it a few beats late) — else its frame's centre.
    /// </summary>
    private static (int x, int y)? Center(JsonNode? target)
    {
        // a server that says where a person clicks the target: the middle of the found text / element, or its spot
        if (J.Get(target, "aim") is JsonArray aim && aim.Count >= 2) return ((int)Math.Round((double)aim[0]!), (int)Math.Round((double)aim[1]!));
        if (J.Get(target, "point") is JsonArray p && p.Count >= 2 && Bounds(target) is { } b
            && b.Contains((float)(double)p[0]!, (float)(double)p[1]!))
            return ((int)(double)p[0]!, (int)(double)p[1]!);
        return J.Get(target, "center") is JsonArray c && c.Count >= 2 ? ((int)(double)c[0]!, (int)(double)c[1]!) : null;
    }

    private static System.Drawing.RectangleF? Bounds(JsonNode? target) =>
        J.Get(target, "bounds") is JsonArray b && b.Count == 4
            ? new System.Drawing.RectangleF((float)(double)b[0]!, (float)(double)b[1]!, (float)(double)b[2]!, (float)(double)b[3]!) : null;

    private static (int x, int y) ScreenCenter(JsonObject status) =>
        J.Get(status, "virtualScreen") is JsonArray v && v.Count == 4
            ? ((int)((double)v[0]! + (double)v[2]! / 2), (int)((double)v[1]! + (double)v[3]! / 2)) : (500, 500);

    /// <summary>A picture of the screen with the overlay's marks, card and mascot, for the report.</summary>
    private static void Shoot(Mcp mcp, StepResult r, string dir, string caseName, string? kind = null)
    {
        try
        {
            var st = mcp.Call("status", new JsonObject()).Json;
            var vs = J.Get(st, "virtualScreen")?.DeepClone() ?? new JsonArray(0, 0, 1920, 1080);
            var ans = mcp.Call("screenshot", new JsonObject { ["rect"] = vs, ["includeOverlay"] = true, ["maxEdge"] = 1280 });
            if (ans.Image == null) return;
            var name = $"{Safe(caseName)}-{r.Index + 1:00}-{(r.Verdict == "fail" ? "fail" : kind ?? "step")}.png";
            File.WriteAllBytes(Path.Combine(dir, name), ans.Image);
            if (kind == null) r.Shot = name;
        }
        catch { /* a missing picture never fails a case */ }
    }

    private static string Safe(string s) => new(s.Select(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_').ToArray());
    private static string Short(string? s, int n) => s == null ? "" : s.Length <= n ? s : s[..n] + "…";

    // ================================================================ report

    private static string Report(List<CaseResult> results, Mcp mcp)
    {
        static string H(string? s) => WebUtility.HtmlEncode(s ?? "");
        var sb = new StringBuilder();
        sb.Append("<!doctype html><meta charset=utf-8><meta name=viewport content='width=device-width,initial-scale=1'><title>Autopilot report</title><style>")
          .Append(":root{color-scheme:light dark;--bg:#fff;--fg:#1b1d21;--dim:#6a6f78;--line:#d9dce1;--ok:#1a7f37;--bad:#c62828;--skip:#9a6700}")
          .Append("@media(prefers-color-scheme:dark){:root{--bg:#16181c;--fg:#e6e8eb;--dim:#9aa0a8;--line:#2c3036;--ok:#4cc26a;--bad:#ff6b6b;--skip:#e3b341}}")
          .Append("body{margin:0;padding:24px 16px;background:var(--bg);color:var(--fg);font:14px/1.5 system-ui,'Segoe UI',sans-serif;max-width:1100px;margin:auto}")
          .Append("h1{font-size:20px;margin:0 0 4px}.meta{color:var(--dim);margin-bottom:20px}")
          .Append("details{border:1px solid var(--line);border-radius:6px;margin:10px 0;padding:8px 12px}summary{cursor:pointer;font-weight:600}")
          .Append(".pass{color:var(--ok)}.fail{color:var(--bad)}.skip{color:var(--skip)}.note{color:var(--dim);font-weight:400}")
          .Append(".step{display:grid;grid-template-columns:minmax(0,1fr) minmax(0,360px);gap:12px;border-top:1px solid var(--line);padding:10px 0}")
          .Append(".step img{width:100%;border:1px solid var(--line);border-radius:4px}ul{margin:4px 0;padding-left:18px}")
          .Append("@media(max-width:700px){.step{grid-template-columns:1fr}}</style>");
        int pass = results.Count(r => r.Verdict == "pass"), fail = results.Count(r => r.Verdict == "fail"), skip = results.Count(r => r.Verdict == "skip");
        sb.Append($"<h1>Autopilot: {pass} passed, {fail} failed, {skip} skipped</h1>")
          .Append($"<div class=meta>{DateTime.Now:yyyy-MM-dd HH:mm} · server {H(mcp.Url)} · version {H(mcp.ServerVersion)}</div>");
        foreach (var c in results)
        {
            sb.Append($"<details{(c.Verdict == "fail" ? " open" : "")}><summary><span class={c.Verdict}>{c.Verdict.ToUpperInvariant()}</span> {H(c.Name)} ")
              .Append($"<span class=note>· {c.Steps.Count} step(s) · {c.Ms / 1000.0:0.0} s{(c.Note != null ? " · " + H(c.Note) : "")}</span></summary>");
            if (c.Ears.Count > 0)
                sb.Append("<ul class=note>").Append(string.Concat(c.Ears.Select(e =>
                    $"<li>agent ear, {H(e.Name)}: {e.Tally.Turns} turns ({e.Tally.DecisionTurns} on decisions, {e.Tally.IdleTurns} timeouts) · " +
                    $"{e.Tally.Events} events, {e.Tally.Decisions} decisions · heard {H(e.Tally.Latency)} · holes {e.Tally.Holes}</li>"))).Append("</ul>");
            foreach (var s in c.Steps)
            {
                sb.Append($"<div class=step><div><b class={s.Verdict}>{s.Index + 1}. {H(s.Title)}</b> <span class=note>({H(s.Action)}, {s.Ms} ms)</span>");
                if (s.Note != null) sb.Append($"<div>{H(s.Note)}</div>");
                if (s.Warnings.Count > 0) sb.Append("<ul>").Append(string.Concat(s.Warnings.Select(w => $"<li>{H(w)}</li>"))).Append("</ul>");
                sb.Append("</div>");
                sb.Append(s.Shot != null ? $"<a href='{H(s.Shot)}'><img src='{H(s.Shot)}' alt='step {s.Index + 1}'></a>" : "<div></div>");
                sb.Append("</div>");
            }
            sb.Append("</details>");
        }
        return sb.ToString();
    }

    // ================================================================ the MCP client

    internal sealed class Answer
    {
        public JsonNode? Json;
        public string Text = "";
        public byte[]? Image;
        public bool IsError;
    }

    internal sealed class Mcp : IDisposable
    {
        private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(120) };
        private string? _session;
        private int _id;
        public string Url = "", ServerVersion = "?";

        public static Mcp Connect()
        {
            var dir = Files.AppDir;
            var server = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "server.json")));
            var key = Environment.GetEnvironmentVariable("TUTORIAL_OVERLAY_KEY") ?? File.ReadAllText(Path.Combine(dir, "key.txt")).Trim();
            var m = new Mcp { Url = J.Str(server, "url") ?? $"http://127.0.0.1:{J.Num(server, "port")}/mcp", ServerVersion = J.Str(server, "version") ?? "?" };
            m._http.DefaultRequestHeaders.Add("X-Overlay-Key", key);
            var init = m.Rpc("initialize", new JsonObject
            {
                ["protocolVersion"] = "2025-06-18", ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "autopilot", ["version"] = "1" },
            });
            if (J.Str(J.Get(init, "serverInfo"), "version") is string v) m.ServerVersion = v;
            m.Notify("notifications/initialized");
            return m;
        }

        /// <summary>Waits for the server if another agent holds it (a Claude session that ran a lesson).</summary>
        public void TakeTurn()
        {
            var a = Call("status", new JsonObject());
            if (!a.IsError || !a.Text.StartsWith("busy")) return;
            Console.WriteLine("the server is held by another agent: waiting for it (up to 5 min) — " + a.Text);
            var who = System.Text.RegularExpressions.Regex.Match(a.Text, @"it is (held by [^.]*\))").Groups[1].Value;
            Banner?.Server(who.Length > 0 ? who : "held by another agent");
            try
            {
            // each wait shorter than the HTTP timeout (120 s): one long wait timed out the request and crashed the run
            for (int i = 0; i < 4; i++)
            {
                var w = Call("wait_for_turn", new JsonObject { ["timeoutMs"] = 80000 });
                if (J.Get(w.Json, "granted")?.GetValue<bool>() == true) return;
            }
            throw new Exception("the server stayed busy for 5 min");
            }
            finally { Banner?.Server(null); }
        }

        /// <summary>
        /// Called from several threads at once (the robot, the observer, the agents' ears) — never one at a time: an
        /// ear's long poll for events (30 s) held a shared lock and the robot stood still for that long.
        /// </summary>
        public Answer Call(string tool, JsonObject args)
        {
            var result = Rpc("tools/call", new JsonObject { ["name"] = tool, ["arguments"] = args });
            Banner?.Beat();
            var a = new Answer { IsError = J.Get(result, "isError")?.GetValue<bool>() == true };
            foreach (var part in J.Items(J.Get(result, "content")))
            {
                if (J.Str(part, "type") == "text") a.Text += J.Str(part, "text");
                else if (J.Str(part, "type") == "image" && J.Str(part, "data") is string d) a.Image = Convert.FromBase64String(d);
            }
            try { a.Json = a.Text.Length > 0 && a.Text[0] is '{' or '[' ? JsonNode.Parse(a.Text) : null; } catch { }
            return a;
        }

        public void TryCall(string tool, JsonObject args)
        {
            try { Call(tool, args); } catch { }
        }

        private void Notify(string method)
        {
            using var req = Request(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method });
            _http.Send(req).Dispose();
        }

        private JsonNode? Rpc(string method, JsonObject prms)
        {
            int id = Interlocked.Increment(ref _id);
            using var req = Request(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = prms });
            using var resp = _http.Send(req);
            if (resp.Headers.TryGetValues("Mcp-Session-Id", out var sid)) _session ??= sid.First();
            var body = new StreamReader(resp.Content.ReadAsStream()).ReadToEnd();
            JsonNode? msg = null;
            if (resp.Content.Headers.ContentType?.MediaType == "text/event-stream")
            {
                foreach (var line in body.Split('\n'))
                    if (line.StartsWith("data:") && JsonNode.Parse(line[5..].Trim()) is JsonNode n && J.Num(n, "id") == id) msg = n;
            }
            else if (body.Length > 0) msg = JsonNode.Parse(body);
            if (!resp.IsSuccessStatusCode && msg == null) throw new Exception($"{method}: HTTP {(int)resp.StatusCode} {Short(body, 200)}");
            if (J.Get(msg, "error") is JsonNode err) throw new Exception($"{method}: {J.Str(err, "message")}");
            return J.Get(msg, "result");
        }

        private HttpRequestMessage Request(JsonObject body)
        {
            var req = new HttpRequestMessage(HttpMethod.Post, Url) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
            req.Headers.Accept.ParseAdd("application/json");
            req.Headers.Accept.ParseAdd("text/event-stream");
            if (_session != null) req.Headers.Add("Mcp-Session-Id", _session);
            return req;
        }

        public void Dispose()
        {
            try
            {
                if (_session != null)
                {
                    using var req = new HttpRequestMessage(HttpMethod.Delete, Url);
                    req.Headers.Add("Mcp-Session-Id", _session);
                    _http.Send(req).Dispose();
                }
            }
            catch { }
            _http.Dispose();
        }
    }

    // ================================================================ the robot's hands

    private static class Input
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }
        [StructLayout(LayoutKind.Sequential)]
        private struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr dwExtraInfo; }
        [StructLayout(LayoutKind.Explicit)]
        private struct InputUnion { [FieldOffset(0)] public MOUSEINPUT mi; [FieldOffset(0)] public KEYBDINPUT ki; }
        [StructLayout(LayoutKind.Sequential)]
        private struct INPUT { public uint type; public InputUnion u; }

        [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint n, INPUT[] inputs, int size);
        [DllImport("user32.dll")] private static extern int GetSystemMetrics(int i);
        [DllImport("user32.dll")] private static extern uint MapVirtualKey(uint code, uint type);

        private const uint MOUSE = 0, KEYBOARD = 1, KEYEVENTF_KEYUP = 2, KEYEVENTF_UNICODE = 4;
        private const uint MOVE = 0x0001, ABSOLUTE = 0x8000, VIRTUALDESK = 0x4000;
        private const uint WHEEL = 0x0800, HWHEEL = 0x1000, KEYUP = 0x02, EXTENDED = 0x01;

        /// <summary>Down / up flags of a mouse button.</summary>
        private static (uint down, uint up) Button(string b) => b switch
        {
            "right" => (0x08, 0x10),
            "middle" => (0x20, 0x40),
            _ => (0x02, 0x04),
        };

        /// <summary>
        /// Keys whose code is shared with the number pad: sent without the "extended" flag, Delete arrives as the
        /// pad's "." (Blender: View Selected), Home as the pad's 7, an arrow as the pad's digit.
        /// </summary>
        private static bool Extended(uint vk) => vk is >= 0x21 and <= 0x28 or 0x2D or 0x2E or 0x5B or 0x5C or 0x6F or 0x90 or 0xA3 or 0xA5;

        /// <summary>A person looks before acting: the pause after the hand arrives (or before keys), so hover
        /// effects, the mascot and the card react as they would to a real user.</summary>
        private static int HumanPauseMs => (int)(1000 / Speed);   // on top of WatchMs: about 2.5 s per step

        private static void Send(params INPUT[] i)
        {
            // the plate's Pause holds the hand before its next move or press; Stop ends the run there. A release
            // (a button or a key let go) always goes through: nothing stays held down while the robot waits
            bool release = i.All(x => x.type == KEYBOARD ? (x.u.ki.dwFlags & KEYUP) != 0 : (x.u.mi.dwFlags & (0x04 | 0x10 | 0x40)) != 0);
            if (!release) Gate();
            SendInput((uint)i.Length, i, Marshal.SizeOf<INPUT>());
            // a press (not a move): the observer gives what it causes a moment
            if (i.Any(x => x.type == KEYBOARD || (x.u.mi.dwFlags & (0x02 | 0x08 | 0x20 | 0x800)) != 0)) Obs?.Acted();
        }

        /// <summary>Waits while the run is paused from the plate; throws <see cref="StopRun"/> once Stop was pressed.</summary>
        public static void Gate()
        {
            if (Banner is not { } b) return;
            if (b.StopAsked) throw new StopRun();
            // the watchdog: no progress for long — the case ends here, saying on what, instead of a silent wait
            if (b.GaveUp is string on) throw new Exception($"no progress for {AutopilotBanner.GiveUpS} s on: {on}");
            if (!b.Paused) return;
            // the step's time limit does not run out while nobody is meant to act
            var clock = StepClock;
            bool wasRunning = clock?.IsRunning == true;
            if (wasRunning) clock!.Stop();
            try
            {
                while (b.Paused && !b.StopAsked) Thread.Sleep(100);
                if (b.StopAsked) throw new StopRun();
                if (b.PausedByPerson) { b.PausedByPerson = false; AfterPersonsPause(); }
            }
            finally { if (wasRunning) clock!.Start(); }
        }
        private static INPUT M(uint flags, uint data = 0) => new() { type = MOUSE, u = new InputUnion { mi = new MOUSEINPUT { dwFlags = flags, mouseData = data } } };
        private static INPUT K(uint vk, bool up) => new()
        {
            type = KEYBOARD,
            u = new InputUnion { ki = new KEYBDINPUT { wVk = (ushort)vk, wScan = (ushort)MapVirtualKey(vk, 0), dwFlags = (up ? KEYUP : 0) | (Extended(vk) ? EXTENDED : 0) } },
        };

        /// <summary>Moves there like a hand (a few steps, so hover effects and the mascot's eyes see it) and clicks
        /// with the given button (left, right, middle).</summary>
        public static void Click(int x, int y, string button = "left")
        {
            var (down, up) = Button(button);
            MoveTo(x, y);
            Thread.Sleep(HumanPauseMs);
            Send(M(down));
            Thread.Sleep(60);
            Send(M(up));
        }

        /// <summary>
        /// Presses a button at the first point, keeps the hold keys and the button down while the hand follows the
        /// points (densely, as a hand moves: every few pixels), and lets go at the last one.
        /// </summary>
        public static void Drag(List<(int x, int y)> points, string button, List<uint> hold)
        {
            if (points.Count == 0) return;
            var (down, up) = Button(button.ToLowerInvariant());
            MoveTo(points[0].x, points[0].y);
            Thread.Sleep(HumanPauseMs);
            foreach (var k in hold) { Send(K(k, false)); Thread.Sleep(40); }
            Send(M(down));
            Thread.Sleep(120);   // a press, then motion: apps tell a drag from a click by it
            var (px, py) = points[0];
            foreach (var (x, y) in points.Skip(1))
            {
                double len = Math.Sqrt((x - px) * (x - px) + (y - py) * (y - py));
                int n = Math.Max(1, (int)(len / 6));
                for (int i = 1; i <= n; i++)
                {
                    MoveRaw(px + (x - px) * i / n, py + (y - py) * i / n);
                    Thread.Sleep(8);
                }
                (px, py) = (x, y);
            }
            Thread.Sleep(120);
            Send(M(up));
            foreach (var k in Enumerable.Reverse(hold)) { Thread.Sleep(40); Send(K(k, true)); }
        }

        /// <summary>Moves the hand through the points without pressing, densely (every few pixels), as a hand traces a line.</summary>
        public static void Follow(List<(int x, int y)> points)
        {
            if (points.Count == 0) return;
            var (px, py) = points[0];
            foreach (var (x, y) in points.Skip(1))
            {
                double len = Math.Sqrt((x - px) * (x - px) + (y - py) * (y - py));
                int n = Math.Max(1, (int)(len / 6));
                for (int i = 1; i <= n; i++)
                {
                    MoveRaw(px + (x - px) * i / n, py + (y - py) * i / n);
                    Thread.Sleep(8);
                }
                (px, py) = (x, y);
            }
        }

        public enum Way { Straight, DownThenAcross, AcrossThenDown }

        /// <summary>Moves the hand there, straight or in two legs (see <see cref="Way"/>), without pressing.</summary>
        public static void Hover(int x, int y, Way way = Way.Straight)
        {
            Native.GetCursorPos(out var from);
            if (way == Way.DownThenAcross) MoveTo(from.X, y);
            else if (way == Way.AcrossThenDown) MoveTo(x, from.Y);
            MoveTo(x, y);
        }

        public static void Pause() => Thread.Sleep(HumanPauseMs);

        /// <summary>A click right away, after the hand has already looked (a short move if the aim changed).</summary>
        /// <summary>Where the pointer really was when the last click pressed (GetCursorPos, physical pixels).</summary>
        public static (int x, int y) LastPress;

        public static void ClickHere(int x, int y, string button = "left")
        {
            var (down, up) = Button(button);
            MoveTo(x, y);
            Thread.Sleep(80);
            Native.GetCursorPos(out var at);
            LastPress = (at.X, at.Y);
            Send(M(down));
            Thread.Sleep(60);
            Send(M(up));
        }

        public static void Wheel(int x, int y, int delta, bool horizontal, List<uint>? hold = null)
        {
            MoveTo(x, y);
            Thread.Sleep(HumanPauseMs);
            foreach (var k in hold ?? new()) { Send(K(k, false)); Thread.Sleep(40); }
            int notches = Math.Abs(delta) / 120;
            for (int i = 0; i < notches; i++)
            {
                Send(M(horizontal ? HWHEEL : WHEEL, unchecked((uint)(Math.Sign(delta) * 120))));
                Thread.Sleep(90);
            }
            foreach (var k in Enumerable.Reverse(hold ?? new())) { Thread.Sleep(40); Send(K(k, true)); }
        }

        /// <summary>Text typed key by key (as Unicode characters: no keyboard layout gets in the way).</summary>
        public static void Type(string text)
        {
            foreach (var ch in text)
            {
                Send(new INPUT { type = KEYBOARD, u = new InputUnion { ki = new KEYBDINPUT { wScan = ch, dwFlags = KEYEVENTF_UNICODE } } },
                     new INPUT { type = KEYBOARD, u = new InputUnion { ki = new KEYBDINPUT { wScan = ch, dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP } } });
                Thread.Sleep(60);
            }
        }

        public static void Chord(uint mods, uint vk)
        {
            var down = new List<uint>();
            if ((mods & Native.MOD_CONTROL) != 0) down.Add(0x11);
            if ((mods & Native.MOD_ALT) != 0) down.Add(0x12);
            if ((mods & Native.MOD_SHIFT) != 0) down.Add(0x10);
            if ((mods & Native.MOD_WIN) != 0) down.Add(0x5B);
            Thread.Sleep(HumanPauseMs);
            foreach (var k in down) { Send(K(k, false)); Thread.Sleep(30); }
            Send(K(vk, false));
            Thread.Sleep(60);
            Send(K(vk, true));
            foreach (var k in Enumerable.Reverse(down)) { Thread.Sleep(30); Send(K(k, true)); }
        }

        private static void MoveTo(int x, int y)
        {
            Native.GetCursorPos(out var from);
            for (int i = 1; i <= 8; i++)
            {
                MoveRaw(from.X + (x - from.X) * i / 8, from.Y + (y - from.Y) * i / 8);
                Thread.Sleep(15);
            }
        }

        /// <summary>
        /// A real mouse move (SendInput, absolute on the virtual desktop). SetCursorPos would put the pointer there
        /// too, but no input passes the hooks: the overlay would never see a drag or a stroke being drawn.
        /// </summary>
        private static void MoveRaw(int x, int y)
        {
            int vx = GetSystemMetrics(76), vy = GetSystemMetrics(77), vw = GetSystemMetrics(78), vh = GetSystemMetrics(79);
            int ax = (int)Math.Round((x - vx) * 65535.0 / Math.Max(1, vw - 1));
            int ay = (int)Math.Round((y - vy) * 65535.0 / Math.Max(1, vh - 1));
            Send(new INPUT { type = MOUSE, u = new InputUnion { mi = new MOUSEINPUT { dx = ax, dy = ay, dwFlags = MOVE | ABSOLUTE | VIRTUALDESK } } });
        }
    }
}
