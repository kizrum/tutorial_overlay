using System.Collections.Concurrent;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Text.Json.Nodes;

namespace TutorialOverlay;

internal sealed record CardButton(string Id, string Text, string Style, string? Action);

internal sealed class CardModel
{
    public bool Visible;
    public string State = "";
    public int Index, Total;
    public string Title = "", Text = "";
    public string? Why;
    public int Done, Required;
    public bool Completed;
    public bool Prep;                    // step 0: getting the app ready (a dialog to answer) before step 1 begins
    public bool CanBack, CanUndo;
    public string? Hint, HintTitle, Issue;
    public bool HelpPending, Highlighting, Review;
    public bool Checking;                // a target was not in the window that opened: the agent is looking for it
    public List<(string label, bool done)> Checklist = new();
    public List<CardButton> Extra = new();
    public HashSet<string> Controls = new();
    public List<RectangleF> Avoid = new();
    public PointF Focus;                 // where the user is looking (picks the monitor)
    public RectangleF? AppFrame;
    public int StepVersion;
    public object? Lesson;               // the tutorial shown: what the card remembers (an open "why") lasts for one lesson
    public string Agent = "";            // the agent that runs the lesson: "on" (follows events), "off" (does not), "" (none: a replay)
    public DateTime AgentSeen;           // UTC: the agent's last poll or call (how long it has been away)
    public int ReplyOn = -1;             // an answer came for another step (its index) …
    public long ReplyTick;               // … at this moment: the card says where it waits
    public List<ChatLine> Chat = new();  // the step's conversation with the agent
    // the autoplay ("Show me")
    public bool AutoAvailable;           // the lesson allows it and a step is on
    public string AutoState = "off";     // off | intro | starting | acting | verifying | between | paused | finished
    public string? AutoTitle, AutoNote;  // what it is doing, or why control is back with the user
    public bool AutoCanResume, AutoDanger;
    public string? DangerNote;           // a target of this step cannot be undone: said in red on the card
}

/// <summary>
/// All mutable state lives here behind one lock. Tool calls, the click consumer and the UI tick all take it;
/// the UI thread then renders from the snapshot it built.
/// </summary>
internal static partial class Engine
{
    public static readonly object Sync = new();
    public static bool Animate = true;
    public static bool HideWhenInactiveDefault = true;

    private static readonly List<Mark> Free = new();
    private static Tutorial? _tut;
    private static readonly List<Ripple> Ripples = new();
    private static int _freeCounter;
    private static int _stepVersion;
    private static DateTime _lastPixel, _lastCond;
    private static readonly int OwnPid = Environment.ProcessId;
    private static readonly Dictionary<int, (string name, long at)> ProcNames = new();
    /// <summary>PIDs are reused by Windows: a cached name is trusted only this long.</summary>
    private const int ProcNameTtlMs = 5000;
    private static string _lastSignature = "";

    public static Tutorial? Tutorial => _tut;
    /// <summary>Marks the last frame worked on (the current step's targets and free marks): for the frame timing log.</summary>
    public static volatile int MarkCount;

    /// <summary>Where the step card currently is (boxed Rectangle, set by the UI thread; null = hidden).</summary>
    public static volatile object? CardRect;

    // =========================================================== free marks (draw / clear)

    public static List<string> Draw(JsonNode args)
    {
        lock (Sync)
        {
            var ids = new List<string>();
            var defaults = J.Has(args, "anchor") ? AnchorSpec.Parse(J.Get(args, "anchor"), _tut?.Defaults) : _tut?.Defaults;
            var markNodes = J.Items(J.Get(args, "marks")).ToList();
            if (markNodes.Count == 0) markNodes.Add(args);
            foreach (var n in markNodes.SelectMany(Grid.Expand))
            {
                var m = Mark.Parse(n, defaults, J.Str(n, "id") ?? $"m{++_freeCounter}");
                if (!J.Has(n, "anchor") && defaults != null) m.Anchor = defaults;
                if (!J.Has(n, "dismissOnClick") && J.Bool(args, "dismissOnClick") is bool d) m.DismissOnClick = d;
                if ((J.Bool(n, "hideWhenInactive") ?? J.Bool(args, "hideWhenInactive")) is bool h) m.HideInactive = h;
                Free.RemoveAll(x => x.Id == m.Id);
                Free.Add(m);
                ids.Add(m.Id);
            }
            if (J.Bool(args, "replace") == true) Free.RemoveAll(x => !ids.Contains(x.Id));
            return ids;
        }
    }

    public static int Clear(string? id)
    {
        lock (Sync)
        {
            int n = id == null ? Free.Count : Free.RemoveAll(m => m.Id == id || m.Id.StartsWith(id + "/"));
            if (id == null) Free.Clear();
            return n;
        }
    }

    // =========================================================== tutorial control

    public static JsonObject StartTutorial(JsonNode spec)
    {
        lock (Sync)
        {
            var args0 = spec;
            spec = J.Unwrap(J.Get(spec, "spec")) ?? spec;
            CheckStartAllowed(J.Bool(args0, "replace") == true || J.Bool(spec, "replace") == true);
            string? savedAs = null;
            if (J.Str(spec, "name") is string libName && !J.Has(spec, "steps"))
            {
                var startAt = J.Get(spec, "startAt")?.DeepClone();
                spec = Tutorials.Load(libName);
                if (startAt != null) spec["startAt"] = startAt;
                savedAs = Tutorials.Slug(libName);
            }
            // a repaired version of a saved tutorial ({name, steps}): saving it replaces the one in the library
            bool changed = false;
            if (J.Str(spec, "name") is string fixedOf && J.Has(spec, "steps") && Tutorials.Exists(fixedOf))
            {
                savedAs = Tutorials.Slug(fixedOf);
                changed = true;
            }
            if (spec is not JsonObject) throw new ArgumentException("spec must be an object {title, app, steps:[…]}");
            spec = (JsonObject)spec.DeepClone();
            var warnings = SpecLint.CheckSpec(spec);
            // templates carried by a saved tutorial; pixel offsets measured at another display scale
            int templates = TemplateStore.LoadFrom(spec);
            var defaults0 = DefaultsOf(spec);
            var scaleNote = Rescale((JsonObject)spec, defaults0);
            var look = Settings.Global.Clone().Apply(spec);
            // no "lang": the card speaks the language the steps are written in
            if (J.Str(spec, "lang") == null && J.Str(spec, "language") == null && Loc.LangOf(spec) is string written) look.Lang = written;
            ApplySettings(look);
            var t = new Tutorial
            {
                Title = J.Str(spec, "title") ?? "",
                KeepOpen = J.Bool(spec, "keepOpen") ?? false,
                Toggle = J.Bool(spec, "toggle") ?? false,
                Dim = J.Num(spec, "dim") is double d ? (float)d : null,
                AdvanceDelayMs = J.Int(spec, "advanceDelayMs") ?? 450,
                HideWhenInactive = J.Bool(spec, "hideWhenInactive") ?? Settings.Current.HideWhenInactive ?? HideWhenInactiveDefault,
                Outro = J.Bool(spec, "outro") ?? true,
                Mascot = J.Bool(spec, "mascot") ?? true,
                AutoplayAllowed = J.Bool(spec, "autoplay") ?? true,
                Spec = (JsonObject)spec.DeepClone(),
                SavedAs = savedAs,
                Changed = changed,
            };
            t.Spec.Remove("startAt");
            t.Spec.Remove("replace");
            t.Defaults = defaults0;
            t.Owner = Caller.Value;
            int i = 0;
            foreach (var s in J.Items(J.Get(spec, "steps"))) t.Steps.Add(Step.Parse(s, t.Defaults, i++));
            if (_tut is { Active: true })
            {
                // tell the previous tutorial's agent who took it over (the event goes to every agent)
                bool other = _tut.Owner != t.Owner;
                Events.Emit("tutorial_stopped", new()
                {
                    ["title"] = _tut.Title, ["reason"] = "replaced", ["by"] = other ? (t.Owner == null ? "user" : "another agent") : null,
                    ["newTitle"] = t.Title,
                });
            }
            AutoLessonGone();
            _tut = t;
            if (savedAs != null) Tutorials.MarkRun(savedAs);    // the tray's "Recent"
            Events.Emit("tutorial_started", new() { ["title"] = t.Title, ["total"] = t.Steps.Count, ["app"] = t.Defaults.Process });
            int start = Math.Clamp(J.Int(spec, "startAt") ?? 0, 0, Math.Max(0, t.Steps.Count - 1));
            if (t.Steps.Count == 0) Finish(); else Enter(start);
            var res = TutorialJson();
            if (warnings.Count > 0) res["warnings"] = Warnings(warnings);
            if (scaleNote != null) res["scale"] = scaleNote;
            if (templates > 0) res["templatesLoaded"] = templates;
            return res;
        }
    }

    private static JsonArray Warnings(List<string> w) =>
        new(w.Take(30).Select(x => (JsonNode)x).Concat(w.Count > 30 ? new JsonNode[] { $"… and {w.Count - 30} more" } : Array.Empty<JsonNode>()).ToArray());

    /// <summary>The tutorial-wide default anchor: spec.anchor, or spec.app / spec.process (+ spec.window).</summary>
    public static AnchorSpec DefaultsOf(JsonNode? spec)
    {
        var d = AnchorSpec.Parse(J.Get(spec, "anchor") ?? new JsonObject { ["process"] = J.Str(spec, "app") ?? J.Str(spec, "process") }, null);
        if (J.Str(spec, "window") is string w && d.Window == null) d.Window = w;
        return d;
    }

    /// <summary>Display scale of the monitor the app's main (largest) window is on; null when the app is not running.</summary>
    public static float? AppScale(AnchorSpec defaults)
    {
        if (defaults.IsScreen) return null;
        var a = defaults.WithoutFind();
        a.Path = new List<ElementSpec>();
        var wins = Resolver.MatchingWindows(a);
        if (wins.Count == 0) return null;
        var main = wins.Select(h => Native.FrameRect(h)).OrderByDescending(r => (long)r.Width * r.Height).First();
        return Native.ScaleAt(new PointF(main.X + main.Width / 2f, main.Y + main.Height / 2f));
    }

    /// <summary>Saved specs remember the display scale their pixel offsets were measured at.</summary>
    public static void StampScale(JsonObject spec, AnchorSpec defaults)
    {
        if (J.Num(spec, "scale") != null) return;
        if (AppScale(defaults) is float s) spec["scale"] = Math.Round(s, 3);
    }

    /// <summary>Converts the spec's pixel fields when it was made at another display scale; a note for the result, or null.</summary>
    private static string? Rescale(JsonObject spec, AnchorSpec defaults)
    {
        if (J.Num(spec, "scale") is not double was || was <= 0) return null;
        if (AppScale(defaults) is not float now) return $"made at scale {was:0.##}; the app is not running, so offsets are used as they are";
        double k = now / was;
        if (Math.Abs(k - 1) < 0.02) return null;
        int n = SpecScale.Apply(J.Get(spec, "steps"), k) + SpecScale.Apply(J.Get(spec, "anchor"), k);
        spec["scale"] = Math.Round(now, 3);
        Log.Info($"spec made at scale {was:0.##}, display is {now:0.##}: {n} pixel values ×{k:0.###}");
        return $"made at scale {was:0.##}, display is {now:0.##}: {n} pixel offsets multiplied by {k:0.###}";
    }

    public static JsonObject AppendSteps(JsonNode args)
    {
        lock (Sync)
        {
            if (_tut == null || !_tut.Active) throw new InvalidOperationException("no active tutorial (start_tutorial first)");
            RequireOwned();
            int i = _tut.Steps.Count, added = 0;
            int? insertAt = J.Int(args, "insertAt");
            var raw = J.Items(J.Get(args, "steps") ?? args).Select(x => x.DeepClone()).ToList();
            var warnings = SpecLint.CheckSteps(new JsonArray(raw.Select(x => x.DeepClone()).ToArray()), i);
            // steps measured at another display scale (args.scale) are converted to the tutorial's
            if (J.Num(_tut.Spec, "scale") is double now && J.Num(args, "scale") is double was && was > 0 && Math.Abs(now / was - 1) >= 0.02)
                foreach (var r in raw) SpecScale.Apply(r, now / was);
            if (_tut.Spec["steps"] is not JsonArray specSteps) _tut.Spec["steps"] = specSteps = new JsonArray();
            _tut.Changed = true;
            // a step with the id of one still ahead (or of the current one, while it is a step written later) takes
            // its place: the plan stays as it was announced, only filled in
            var replaced = new JsonArray();
            long? waited = null;
            bool refill = false;
            raw = raw.Where(r =>
            {
                if (J.Str(r, "id") is not string id) return true;
                int j = _tut.Steps.FindIndex(x => x.Id == id);
                if (j < 0 || j < _tut.Index || (j == _tut.Index && _tut.Steps[j].Later == null && _tut.State != TutorialState.Waiting)) return true;
                if (j == _tut.Index && _tut.State == TutorialState.Waiting) return true;
                var old = _tut.Steps[j];
                var step = Step.Parse(r, _tut.Defaults, j);
                step.AheadSent = true;
                _tut.Steps[j] = step;
                if (j < specSteps.Count) specSteps[j] = r.DeepClone();
                replaced.Add((JsonNode)id);
                if (j == _tut.Index)
                {
                    waited = (long)(DateTime.UtcNow - old.EnteredAt).TotalMilliseconds;
                    refill = true;
                }
                return false;
            }).ToList();
            if (_tut.State == TutorialState.Waiting && _tut.WaitingSince is DateTime ws && raw.Count > 0)
                waited = (long)(DateTime.UtcNow - ws).TotalMilliseconds;
            var parsed = raw.Select(s => Step.Parse(s, _tut.Defaults, i++)).ToList();
            if (insertAt is int at && at > _tut.Index && at <= _tut.Steps.Count)
            {
                _tut.Steps.InsertRange(at, parsed);
                for (int k = 0; k < raw.Count; k++) specSteps.Insert(Math.Min(at + k, specSteps.Count), raw[k].DeepClone());
            }
            else
            {
                _tut.Steps.AddRange(parsed);
                foreach (var r in raw) specSteps.Add(r.DeepClone());
            }
            added = parsed.Count;
            Events.Emit("steps_appended", new() { ["added"] = added, ["total"] = _tut.Steps.Count, ["replaced"] = replaced.Count > 0 ? replaced.DeepClone() : null });
            if (_tut.State == TutorialState.Waiting && added > 0) { _tut.State = TutorialState.Running; Enter(_tut.Index + 1); }
            else if (refill) Enter(_tut.Index, "filled");
            _stepVersion++;
            var res = TutorialJson();
            if (replaced.Count > 0) res["replaced"] = replaced;
            if (waited is long w)
            {
                res["userWaitedMs"] = w;
                if (w >= 3000)
                    res["note"] = $"the user waited {w / 1000} s for this step. Write the whole lesson up front; a step that cannot " +
                                  "be known yet goes in as {id, title, later} and is filled when plan_ahead comes, before the user gets there";
            }
            if (warnings.Count > 0) res["warnings"] = Warnings(warnings);
            return res;
        }
    }

    public static JsonObject GotoStep(JsonNode args)
    {
        lock (Sync)
        {
            var t = RequireOwned();
            int idx = J.Str(args, "id") is string id ? t.Steps.FindIndex(s => s.Id == id) : J.Int(args, "index") ?? -1;
            if (J.Str(args, "relative") is string rel) idx = t.Index + (rel == "back" || rel == "prev" ? -1 : 1);
            if (idx < 0 || idx >= t.Steps.Count) throw new ArgumentException($"no such step (have {t.Steps.Count})");
            t.State = TutorialState.Running;
            Enter(idx, "agent");
            return TutorialJson();
        }
    }

    public static JsonObject CompleteStep(JsonNode args)
    {
        lock (Sync)
        {
            var t = RequireOwned();
            if (J.Int(args, "expectIndex") is int e && e != t.Index)
                throw new InvalidOperationException($"current step is {t.Index}, not {e}");
            if (t.State == TutorialState.Running && t.AdvanceAt == null) Complete("agent", immediate: J.Bool(args, "immediate") ?? false);
            return TutorialJson();
        }
    }

    /// <summary>
    /// The agent ends the tutorial. Every step done (a keepOpen tutorial waiting for more): it finishes like any
    /// tutorial, with the end card (done, save, repeat) — the user is told, not left with a card that vanishes.
    /// Midway, or with outro:false: stopped, the card hidden.
    /// </summary>
    public static JsonObject StopTutorial(JsonNode? args = null)
    {
        lock (Sync)
        {
            if (_tut is { Active: true } && (J.Bool(args, "outro") ?? _tut.State == TutorialState.Waiting))
            {
                RequireOwned();
                FinishNow(_tut, "agent");
                _stepVersion++;
                return TutorialJson();
            }
            if (_tut is { Active: true })
            {
                RequireOwned();
                _tut.State = TutorialState.Stopped;
                AutoLessonGone();
                ApplySettings(Settings.Global);
                Events.Emit("tutorial_stopped", new() { ["title"] = _tut.Title, ["index"] = _tut.Index, ["reason"] = "agent" });
            }
            _stepVersion++;
            return TutorialJson();
        }
    }

    /// <summary>Card buttons and hotkeys land here (UI thread).</summary>
    public static void UserAction(string action, string source, string? buttonId = null)
    {
        lock (Sync)
        {
            var t = _tut;
            if (t is { OutroOpen: true } && action is "stop" or "close")
            {
                Outro("outro_close", source);
                return;
            }
            if (t == null || !t.Active) return;
            if (action.StartsWith("autoplay"))
            {
                try
                {
                    AutoplayCommand(action switch
                    {
                        "autoplay" => "toggle", "autoplay_step" => "start_step", "autoplay_all" => "start_all",
                        "autoplay_stop" => "stop", "autoplay_resume" => "resume", "autoplay_intro_ok" => "intro_ok",
                        "autoplay_intro_cancel" => "intro_cancel", _ => "stop",
                    }, "user");
                }
                catch (Exception e) { Log.Info("autoplay: " + e.Message); }
                return;
            }
            // the user's own move on the card takes the controls back (the autoplay has already paused at their hand)
            if (Auto.On && action is "done" or "next" or "back" or "skip" or "undo" or "help" or "cant_find" or "dont_understand" or "stop")
                End(action, "user");
            switch (action)
            {
                case "done":
                case "next":
                    if (t.State == TutorialState.Running && t.AdvanceAt == null) Complete(source);
                    break;
                case "back":
                    Events.Emit("step_back", new() { ["from"] = t.Index, ["to"] = Math.Max(0, t.Index - 1), ["source"] = source });
                    t.State = TutorialState.Running;
                    Enter(Math.Max(0, t.Index - 1), source);
                    break;
                case "skip":
                    if (t.State != TutorialState.Running) break;
                    Events.Emit("step_skipped", new() { ["index"] = t.Index, ["id"] = t.Current?.Id, ["source"] = source });
                    Next();
                    break;
                case "undo":
                    Undo(source);
                    break;
                case "help":
                case "cant_find":
                    RequestHelp("cant_find", source);
                    break;
                case "dont_understand":
                    RequestHelp("dont_understand", source);
                    break;
                case "stop":
                    t.State = TutorialState.Stopped;
                    ApplySettings(Settings.Global);
                    Events.Emit("tutorial_stopped", new() { ["title"] = t.Title, ["index"] = t.Index, ["reason"] = source });
                    _stepVersion++;
                    break;
            }
        }
    }

    /// <summary>Clickable on-screen buttons (shape "button") and custom card buttons.</summary>
    public static void ButtonPressed(string markId, string buttonId, string? action, string source)
    {
        lock (Sync)
        {
            var t = _tut;
            var m = Free.FirstOrDefault(x => x.Id == markId) ?? t?.Current?.Targets.FirstOrDefault(x => x.Id == markId);
            Events.Emit("button", new() { ["id"] = buttonId, ["mark"] = markId, ["action"] = action, ["step"] = t?.Active == true ? t.Index : null, ["source"] = source });
            if (m != null && !m.Dismissed && t?.Current?.Targets.Contains(m) == true)
            {
                m.Dismissed = true;
                t.Current.History.Push((m, false));
            }
            switch (action)
            {
                case "dismiss" or "close" or "hide":
                    if (m != null) m.Dismissed = true;
                    break;
                case "done" or "next" or "back" or "skip" or "undo" or "stop":
                    UserAction(action, source);
                    break;
                case "outro_save" or "outro_overwrite" or "outro_keep" or "outro_repeat" or "outro_continue" or "outro_close":
                    Outro(action, source);
                    break;
                case "wait_finish":
                    if (t is { State: TutorialState.Waiting }) { FinishNow(t, "user"); _stepVersion++; }
                    break;
            }
        }
    }

    public static void ApplySettings(Settings s)
    {
        Settings.Current = s;
        Palette.Accent = s.Accent;
        Danger.Extra = s.DangerWords;
    }

    private static Tutorial Require() => _tut is { Active: true } t ? t : throw new InvalidOperationException("no active tutorial");

    private static void Enter(int idx, string? source = null)
    {
        var t = _tut!;
        bool back = t.Index >= 0 && idx < t.Index;
        t.Index = idx;
        t.AdvanceAt = null;
        t.CompletedHow = null;
        var s = t.Steps[idx];
        s.ResetRuntime();
        foreach (var m in s.Targets) m.DangerSeen = DangerOf(m);
        s.EnteredAt = DateTime.UtcNow;
        Finder.StepSince = s.EnteredAt;
        Finder.StepGraceMs = Finder.GraceFor(back);
        Finder.ContinueIn = PreviousWindow(t, idx);
        // coming back must not bounce straight forward again because the step's goal is already true
        s.Review = back;
        _stepVersion++;
        Events.Emit("step_started", new()
        {
            ["index"] = idx, ["total"] = t.Steps.Count, ["id"] = s.Id, ["title"] = s.Title,
            ["targets"] = s.Targets.Count, ["until"] = new JsonArray(s.Until.Select(c => (JsonNode)c.Type).ToArray()), ["source"] = source,
        });
        // the plan: the user is on a step not written yet — fill it now; one coming soon — fill it before they get there
        if (s.Later != null)
            Events.Emit("step_needed", new()
            {
                ["index"] = idx, ["id"] = s.Id, ["title"] = s.Title, ["later"] = s.Later,
                ["advice"] = "the user is on this step now and sees only its title: append_steps with this id fills it in place",
            });
        PlanAhead(t, idx);
    }

    /// <summary>How many steps ahead a step written later is announced: time for the agent to fill it.</summary>
    internal const int PlanAheadSteps = 2;

    /// <summary>Tells the agent about the plan's later steps that are coming within <see cref="PlanAheadSteps"/>.</summary>
    private static void PlanAhead(Tutorial t, int idx)
    {
        for (int k = idx + 1; k <= idx + PlanAheadSteps && k < t.Steps.Count; k++)
        {
            var n = t.Steps[k];
            if (n.Later == null || n.AheadSent) continue;
            n.AheadSent = true;
            Events.Emit("plan_ahead", new()
            {
                ["index"] = k, ["id"] = n.Id, ["title"] = n.Title, ["later"] = n.Later, ["stepsAway"] = k - idx,
                ["advice"] = "the user reaches this step soon: look at what it needs now (inspect) and fill it with append_steps by its id",
            });
        }
    }

    private static void Complete(string how, bool immediate = false)
    {
        var t = _tut!;
        var s = t.Current!;
        t.CompletedHow = how;
        s.DoneHow = how;
        // who did it: the agent (complete_step), the autoplay, the user on the card (Done / its hotkey), else whoever
        // acted last — the condition is met on the frame loop, a moment after the click or keys that met it
        string by = how switch
        {
            "agent" => "agent",
            "autoplay" => "autoplay",
            "card" or "hotkey" or "button" or "tray" => "user",
            // the autoplay at work on this step (a submenu that opened on its hover): its doing, input or not
            _ => Events.InputBy ?? (Auto.State is "acting" or "verifying" ? "autoplay" : RecentInputBy()),
        };
        s.CompletedBy = by;
        s.CompletedAt = DateTime.UtcNow;
        Events.Emit("step_completed", new() { ["index"] = t.Index, ["id"] = s.Id, ["title"] = s.Title, ["how"] = how, ["by"] = by });
        Log.Info($"step {t.Index + 1} completed ({how}) · by {by}");
        int delay = immediate ? 0 : s.AdvanceDelayMs ?? t.AdvanceDelayMs;
        t.AdvanceAt = DateTime.UtcNow.AddMilliseconds(delay);
        _stepVersion++;
    }

    private static void Next()
    {
        var t = _tut!;
        if (t.Index + 1 < t.Steps.Count) Enter(t.Index + 1);
        else Finish();
    }

    private static void Finish()
    {
        var t = _tut!;
        t.AdvanceAt = null;
        if (t.KeepOpen)
        {
            t.State = TutorialState.Waiting;
            t.WaitingSince = DateTime.UtcNow;
            Events.Emit("tutorial_waiting", new() { ["title"] = t.Title, ["completed"] = t.Steps.Count });
        }
        else FinishNow(t, null);
        _stepVersion++;
    }

    private static void FinishNow(Tutorial t, string? reason)
    {
        t.State = TutorialState.Finished;
        t.OutroOpen = t.Outro;
        // the end card keeps the tutorial's look until it is closed
        if (!t.OutroOpen) ApplySettings(Settings.Global);
        var ev = new JsonObject { ["title"] = t.Title, ["total"] = t.Steps.Count, ["outro"] = t.Outro, ["savedAs"] = t.SavedAs };
        if (reason != null) ev["reason"] = reason;
        Events.Emit("tutorial_finished", ev);
    }

    /// <summary>
    /// How long the card waits for append_steps with no request at all from the agent. An agent that is still
    /// preparing the next lesson calls tools (screenshot, find_text, validate…), and each call restarts the wait;
    /// one that has gone quiet or away must not leave the user before a spinner forever.
    /// </summary>
    private static readonly TimeSpan WaitForSteps = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The same wait when the request went unheard: the user has to go to the chat and write to the agent first, and
    /// the agent then writes the lesson. The card says so, and "Finish" ends the wait at any time.
    /// </summary>
    private static readonly TimeSpan WaitForUnheard = TimeSpan.FromMinutes(10);

    private static void CheckWaiting(Tutorial t, DateTime now)
    {
        long ticks = System.Threading.Interlocked.Read(ref McpServer.LastRequestTicks);
        var last = ticks == 0 ? t.WaitingSince : new DateTime(Math.Max(ticks, t.WaitingSince.Ticks), DateTimeKind.Utc);
        if (t.WaitUnheard && AgentListening()) t.WaitUnheard = false;   // the agent is back
        if (now - last < (t.WaitUnheard ? WaitForUnheard : WaitForSteps)) return;
        FinishNow(t, "no_more_steps");
        _stepVersion++;
    }

    private static void Undo(string source)
    {
        var s = _tut?.Current;
        if (s == null || s.History.Count == 0) return;
        var (m, prev) = s.History.Pop();
        m.Dismissed = prev;
        Events.Emit("undo", new() { ["mark"] = m.Id, ["step"] = _tut!.Index, ["dismissed"] = prev, ["source"] = source });
        if (_tut.AdvanceAt != null) { _tut.AdvanceAt = null; _tut.CompletedHow = null; }
        _stepVersion++;
    }
}
