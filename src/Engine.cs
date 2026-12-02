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

    // =========================================================== clicks (click-consumer thread)

    private static void HandleClick(InputEvent c)
    {
        var pt = new PointF(c.X, c.Y);
        var (_, rootPid, childPid) = Native.HitWindow(pt);
        if (rootPid == OwnPid || childPid == OwnPid) return;   // card / buttons handle themselves
        NoteInput();

        lock (Sync)
        {
            var t = _tut;
            var step = t is { State: TutorialState.Running, AdvanceAt: null } ? t.Current : null;
            var candidates = (step?.Targets ?? Enumerable.Empty<Mark>()).Concat(Free);
            Mark? best = null; float bestD = float.MaxValue;
            foreach (var m in candidates)
            {
                var g = m.Geo;
                if (g == null || g.Hits.Count == 0) continue;
                if (m.Button != "any" && m.Button != c.Button) continue;
                if (!m.Anchor.IsScreen && !g.A.Pids.Contains(rootPid) && !g.A.Pids.Contains(childPid)) continue;
                float tol = 5 * g.A.Scale;
                foreach (var h in g.Hits)
                    if (h.Contains(pt, tol))
                    {
                        float d = h.Distance(pt);
                        if (d < bestD) { bestD = d; best = m; }
                    }
            }

            if (best != null)
            {
                // a modal dialog of the app is open: the click never reaches the main window
                if (step != null && step.Targets.Contains(best) && BlockingDialog(step) is string dialog)
                {
                    Events.Emit("blocked", new() { ["step"] = t!.Index, ["mark"] = best.Id, ["dialog"] = dialog, ["x"] = c.X, ["y"] = c.Y });
                    return;
                }
                OnHit(best, step, pt, c.Button);
                return;
            }
            if (step != null && step.Targets.Any(m => m.OpensArmedAt != null)) return;
            // a window in the way is being dealt with (its close button pressed): no miss on a step not begun yet
            if (step != null && BlockingDialogWindow(step) != null) return;
            if (step != null && step.Targets.Any(m => m.Geo != null && (m.Geo.A.Pids.Contains(rootPid) || m.Geo.A.Pids.Contains(childPid))))
            {
                var nearest = step.Targets.Where(m => m.Geo != null && m.Geo.Hits.Count > 0 && !m.Satisfied)
                    .Select(m => (m, d: m.Geo!.Hits.Min(h => h.Distance(pt)))).OrderBy(x => x.d).FirstOrDefault();
                var ev = new JsonObject { ["step"] = t!.Index, ["x"] = c.X, ["y"] = c.Y, ["button"] = c.Button };
                if (nearest.m != null)
                {
                    ev["nearest"] = nearest.m.Id;
                    ev["distance"] = (int)nearest.d;
                    ev["rel"] = J.PtJson(new PointF(pt.X - nearest.m.Geo!.A.P.X, pt.Y - nearest.m.Geo.A.P.Y));
                    if (nearest.m.Geo.A.Bounds is RectangleF ab) ev["relToBounds"] = J.PtJson(new PointF(pt.X - ab.X, pt.Y - ab.Y));
                    if (nearest.d <= 5 * nearest.m.Geo.A.Scale && nearest.m.Button != "any" && nearest.m.Button != c.Button)
                    {
                        ev["wrongButton"] = true;
                        ev["expectedButton"] = nearest.m.Button;
                    }
                }
                Events.Emit("miss", ev);
                NoteAutoplayInput("miss");
                step.MissPulseAt = DateTime.UtcNow.AddMilliseconds(830);
                step.Misses.Add((JsonObject)ev.DeepClone());
                if (step.Misses.Count > 8) step.Misses.RemoveAt(0);
            }
        }
    }

    private static void OnHit(Mark m, Step? step, PointF pt, string button)
    {
        var t = _tut;
        bool inStep = step != null && step.Targets.Contains(m);
        bool toggle = m.ToggleEffective(inStep ? step : null, inStep ? t : null);
        var g = m.Geo!;
        m.Hits++;
        string kind;
        if (m.Opens != null && !m.Satisfied)
        {
            // the click only counts once the window / pane it should open actually shows up
            kind = "hit";
            m.OpensArmedAt = DateTime.UtcNow;
            m.OpensBefore = Resolver.MatchingWindows(m.Opens);
            m.OpensPresentBefore = Resolver.Get(m.Opens.Key)?.Found == true;
        }
        else if (m.Check != null) kind = "hit";
        else if (!m.Dismissed)
        {
            kind = "hit";
            if (m.DismissOnClick)
            {
                m.Dismissed = true;
                if (inStep) step!.History.Push((m, false));
            }
        }
        else if (toggle)
        {
            kind = "unhit";
            m.Dismissed = false;
            if (inStep) step!.History.Push((m, true));
        }
        else kind = "hit";

        var h = g.Hits[0];
        Ripples.Add(new Ripple
        {
            C = h.Circle ? h.C : new PointF(h.Rect.X + h.Rect.Width / 2, h.Rect.Y + h.Rect.Height / 2),
            R0 = h.Circle ? h.R : Math.Min(h.Rect.Width, h.Rect.Height) / 2,
            Color = kind == "unhit" ? Palette.Warn : Palette.Success, T0 = DateTime.UtcNow, Scale = g.A.Scale,
        });
        var ev = new JsonObject
        {
            ["mark"] = m.Id, ["name"] = m.Label, ["x"] = (int)pt.X, ["y"] = (int)pt.Y, ["button"] = button,
            ["rel"] = J.PtJson(new PointF(pt.X - g.A.P.X, pt.Y - g.A.P.Y)), ["hits"] = m.Hits,
        };
        if (inStep)
        {
            ev["step"] = t!.Index;
            ev["done"] = step!.Required.Count(x => x.Satisfied);
            ev["required"] = step.Required.Count();
        }
        if (m.Check != null) ev["checkPending"] = true;
        if (m.OpensArmedAt != null) ev["waitingFor"] = m.Opens!.Describe();
        Events.Emit(kind, ev);
        NoteAutoplayInput(kind);
        if (kind == "hit" && inStep) PinToItsWindow(m, t!, step!, "clicked");
    }

    /// <summary>
    /// A text found in the window the previous step's click opened (OPTIONS → its menu, "Audio settings" → the
    /// settings) lives there: pinned before the user clicks it. Should the user close that window and open another
    /// with the same words (the menu's "Theme settings" while the step means the settings' Theme tab), the mark does
    /// not move there — the card says to open the right window. Found in the main window or one open for long, it is
    /// not pinned: nothing says that is its home.
    /// </summary>
    private static void PinToOpenedWindow(Step s, Tutorial t)
    {
        foreach (var m in s.Targets)
        {
            if (m.Satisfied || !Pinnable(m.Anchor) || Finder.Get(m.Anchor.Key) is not { Found: true } fr || fr.Root == IntPtr.Zero) continue;
            bool openedByPrevious = Resolver.Since.TryGetValue(fr.Root, out var opened)
                                    // the click that ended the last step opens it a moment before or just after the
                                    // step begins (Blender's file view came 39 ms late and went unpinned)
                                    && opened <= s.EnteredAt.AddMilliseconds(OpenedAfterStepMs) && opened >= s.EnteredAt.AddMilliseconds(-Finder.OpenedBeforeStepMs);
            bool previousOnesWindow = Finder.ContinueIn is { } ci && ci.InMatches(CleanTitle(Native.WindowTitle(fr.Root)), Native.ClassName(fr.Root));
            if (!openedByPrevious && !previousOnesWindow) continue;
            PinToItsWindow(m, t, s, openedByPrevious ? "opened by the previous step" : "the previous step's window");
            if (openedByPrevious) m.PinnedToOpened = true;
        }
    }

    /// <summary>
    /// The items of the menu this step opens, when the next step is in it (inMenu) and this one waits only for its
    /// click. Many menus open a submenu on hover (Blender, Windows menus, WinUI): the user points at "Mesh", the
    /// submenu is there, and nobody clicks — the step must not wait for a click that never comes.
    /// </summary>
    private static IEnumerable<Mark> NextMenuItems(Tutorial? t, Step? s)
    {
        if (t is not { State: TutorialState.Running } || s == null || t.Index + 1 >= t.Steps.Count) return Enumerable.Empty<Mark>();
        var next = t.Steps[t.Index + 1];
        if (!next.InMenu || s.Until.Count != 1 || s.Until[0].Type != "all_clicked") return Enumerable.Empty<Mark>();
        if (s.Targets.Any(m => m.Opens != null || m.Check != null)) return Enumerable.Empty<Mark>();
        // an item, by its words or its element: a bare window says nothing about the menu being open
        return next.Required.Where(m => !m.Anchor.IsScreen && (m.Anchor.Find != null || m.Anchor.Path.Count > 0));
    }

    /// <summary>
    /// The step's menu is open without a click: the next step's items were not there during this visit and now all
    /// are. Seen absent first, so a menu item that was already on screen (another menu left open, the same words
    /// elsewhere) never completes the step by itself, and coming back to it does not bounce forward.
    /// </summary>
    private static void OpenedWithoutClick(Tutorial t, Step s)
    {
        var items = NextMenuItems(t, s).ToList();
        // the user is at this step's item (its mark is shown), not somewhere else with that menu open
        if (items.Count == 0 || !(s.SeenThisVisit || s.Targets.Any(m => m.Geo != null))) return;
        int found = 0;
        foreach (var m in items)
        {
            var (ok, at, verdict) = m.Anchor.Find != null
                ? (Finder.Get(m.Anchor.Key) is { } fr ? (fr.Found, fr.At, true) : (false, default, false))
                : (Resolver.Get(m.Anchor.Key) is { } rr ? (rr.Found, rr.At, rr.Reason != "searching") : (false, default, false));
            if (!verdict || at < s.EnteredAt) return;          // no fresh word on it yet
            if (ok) found++;
        }
        var now = DateTime.UtcNow;
        // all of them away, and for a while: OCR losing a word that stays on screen for a read is not a closed menu
        if (found == 0) s.NextAbsentSince ??= now; else s.NextAbsentSince = null;
        if (s.NextAbsentSince is DateTime since && (now - since).TotalMilliseconds >= NextAbsentMs) s.NextSeenAbsent = true;
        if (s.NextSeenAbsent && found == items.Count)
        {
            Log.Info($"step {t.Index}: the next step's items showed up without a click (a menu opened on hover)");
            Complete("opened", immediate: true);
        }
    }

    private const int NextAbsentMs = 400;

    private const int GoneBackMs = 1500, MaxAutoBackDepth = 2, AutoBackAgainSec = 60;

    /// <summary>
    /// The step's target was on screen and is gone — not scrolled, not covered, not another app: the menu or window
    /// the previous step's click opened has closed (a wrong item picked, Esc, a click beside it). Nothing on this step
    /// can be done until it is open again, so the lesson goes back to the step that opens it and says why. Entered
    /// that way, a step whose own target is gone too goes back again — down to what is on screen.
    /// </summary>
    private static void BackIfContainerGone(Tutorial t, Step s, DateTime now)
    {
        if (t.Index <= 0) return;
        var req = s.Targets.Where(m => !m.Satisfied && !m.Optional).ToList();
        if (req.Count == 0) return;
        if (req.Any(m => m.Geo != null || m.Visibility == "visible")) { s.SeenThisVisit = true; s.LostSince = null; return; }
        // Going back on its own must never trap the user, so it is narrow:
        // only a target known to live in something that comes and goes — a menu (inMenu), the popup the previous
        // step's click opened, a window of its own (find.in). A button of the main window that OCR misses for a
        // moment never sends anyone back.
        bool transient = s.InMenu || req.Any(m => m.PinnedToOpened || m.Anchor.Find is { HasIn: true, InMain: false });
        if (!transient) { s.LostSince = null; return; }
        // gone for real: its window closed, or its words are not at its place any more (the same word, only
        // unreadable — a new theme, a tooltip — is not gone)
        bool gone = req.All(m => m.Visibility is "closed" || m.Visibility.StartsWith("closed:")
                                 || m.Visibility is "text not visible" or "template not visible" && Finder.Get(m.Anchor.Key)?.InkLeft != true);
        // seen and then gone — never "not found yet": a menu item OCR cannot read looks just like a closed menu, and
        // sending the user back for that would loop. Entered by going back, up to two steps deep
        bool known = s.SeenThisVisit || s.CameBackAuto && s.AutoBackDepth < MaxAutoBackDepth;
        var prev = t.Steps[t.Index - 1];
        bool opener = prev.DoneHow is "targets" or "key";
        if (!gone || !known || !opener) { s.LostSince = null; return; }
        s.LostSince ??= now;
        if ((now - s.LostSince.Value).TotalMilliseconds < GoneBackMs) return;
        string what = req[0].Label ?? req[0].Id, by = prev.Targets.FirstOrDefault() is { } pm ? pm.Label ?? pm.Id : prev.Title;
        var loc = Settings.Current.Text;
        // once per minute from a step: sent back, the user came forward and it is gone again — maybe it is not
        // gone at all and only unreadable. Say what to do instead of going round; Done and Skip still move on
        if (now - s.AutoBackAt < TimeSpan.FromSeconds(AutoBackAgainSec))
        {
            if (s.Hint == null) { s.Hint = string.Format(loc.IssueOpenPrevious, what, by); s.HintTitle = loc.ReopenTitle; _stepVersion++; }
            return;
        }
        s.AutoBackAt = now;
        Events.Emit("step_back", new() { ["from"] = t.Index, ["to"] = t.Index - 1, ["source"] = "auto", ["reason"] = "target_gone", ["target"] = what });
        int depth = s.CameBackAuto ? s.AutoBackDepth + 1 : 1;
        Enter(t.Index - 1, "auto");
        var p = t.Current!;
        p.CameBackAuto = true;
        p.AutoBackDepth = depth;
        p.Hint = string.Format(loc.ReopenText, what, by);
        p.HintTitle = loc.ReopenTitle;
        _stepVersion++;
    }

    /// <summary>The window (find.in, not main) of the nearest earlier step's target, if it has one.</summary>
    private static FindSpec? PreviousWindow(Tutorial t, int idx)
    {
        for (int i = idx - 1; i >= 0; i--)
        {
            var f = t.Steps[i].Targets.Select(m => m.Anchor.Find).FirstOrDefault(x => x is { HasIn: true });
            if (f != null) return f.InMain ? null : f;
            if (t.Steps[i].Targets.Count > 0) return null;   // a step whose window is not known: no guess past it
        }
        return null;
    }

    private const int OpenedAfterStepMs = 1500;

    /// <summary>A text named only by its app, without find.in: the kind a window can be learned for.</summary>
    private static bool Pinnable(AnchorSpec a) =>
        a.Find is { Text: not null, HasIn: false } && a.Process != null && a.Window == null && a.Title == null
        && a.WindowClass == null && a.Hwnd == null && a.Path.Count == 0;

    /// <summary>
    /// A text named only by its app, clicked where it was found: from now on it is looked for in that window only —
    /// the main one, or one with the same title start and class ("Settings" of "Settings - Look and feel"; a menu by
    /// its class). Going back or replaying the saved lesson then never takes the same words elsewhere: the "Theme
    /// settings" item of a menu for the Theme tab of the settings, the "Options" heading of a dialog for the menu.
    /// </summary>
    private static void PinToItsWindow(Mark m, Tutorial t, Step s, string how)
    {
        var a = m.Anchor;
        if (!Pinnable(a) || a.Find is not { } f) return;
        string oldKey = a.Key;
        if (Finder.Get(oldKey) is not { Found: true } fr) return;
        if (fr.Root == IntPtr.Zero) f.InMain = true;
        else
        {
            if (!Native.IsWindow(fr.Root)) return;
            var title = CleanTitle(Native.WindowTitle(fr.Root)).Trim();
            int dash = title.IndexOf(" - ", StringComparison.Ordinal);
            // the part before " - " names the window; after it, the page or document it shows now (FL's settings
            // tabs, an editor's file) — it changes while the window stays the same
            f.InTitle = title.Length == 0 ? null : dash > 0 ? title[..dash].Trim() : title;
            f.InClass = Native.ClassName(fr.Root);
        }
        // what was found stays found under the new key: no blink while the next search runs
        Finder.Carry(oldKey, a.Key);
        _stepVersion++;
        int si = t.Steps.IndexOf(s), k = s.Targets.IndexOf(m);
        if (si >= 0 && k >= 0 && t.Spec["steps"] is JsonArray specSteps && specSteps.Count == t.Steps.Count
            && specSteps[si] is JsonObject rawStep && J.Get(rawStep, "targets") is JsonArray rawTargets
            && rawTargets.Count == s.Targets.Count && rawTargets[k] is JsonObject rawTarget
            && J.Get(rawTarget, "anchor") is JsonObject rawAnchor && J.Get(rawAnchor, "find") is JsonObject rawFind)
            rawFind["in"] = f.InJson();
        Events.Emit("target_pinned", new() { ["step"] = si, ["target"] = m.Id, ["in"] = f.InJson(), ["how"] = how, ["anchor"] = a.Describe() });
    }

    /// <summary>
    /// A titled window of the same app is in front of the window the step's targets live in — typically a modal
    /// dialog ("Pattern 2 name"): clicks on the main window are swallowed by the app until it is closed.
    /// Context menus have no title and sequence targets inside the dialog are fine.
    /// </summary>
    private static string? BlockingDialog(Step s) => BlockingDialogWindow(s)?.title;

    // the card, the dialog frame and help all ask within one frame: work it out once per frame (and per step)
    private static (Step step, long tick, Blocker? value)? _dialogMemo;

    private static Blocker? BlockingDialogWindow(Step s)
    {
        long tick = Environment.TickCount64;
        if (_dialogMemo is { } dm && ReferenceEquals(dm.step, s) && tick - dm.tick < 25) return dm.value;
        var v = ComputeBlockingDialog(s);
        _dialogMemo = (s, tick, v);
        return v;
    }

    private static IntPtr _lastAppFgWindow;
    private static readonly Dictionary<string, string> SeenState = new();
    private static readonly Dictionary<string, string> RecordedState = new();   // --record: a picture when a mark's state changes

    /// <summary>The current step's targets as they are now (for --record): read without the lock, a moment's race is fine.</summary>
    internal static JsonArray MarkStates()
    {
        var arr = new JsonArray();
        try
        {
            if (_tut is { } t && t.Current is { } s)
            {
                arr.Add((JsonNode)new JsonObject { ["step"] = t.Index, ["title"] = s.Title, ["hint"] = s.Hint });
                foreach (var m in s.Targets.ToList())
                    arr.Add((JsonNode)new JsonObject
                    {
                        ["id"] = m.Id, ["name"] = m.Label, ["state"] = m.Visibility, ["satisfied"] = m.Satisfied,
                        ["at"] = m.Geo is { } g ? J.PtJson(g.A.P) : null, ["anchor"] = m.Anchor.Describe(),
                    });
            }
        }
        catch { }
        return arr;
    }   // verbose log: a mark's visibility as it changes

    /// <summary>
    /// The foreground window, except that a screenshot tool in front does not count: while the user snips the
    /// screen, the app's window that was in front before (a dialog, say) still is as far as the step is concerned.
    /// </summary>
    private static IntPtr AppForegroundWindow()
    {
        var fg = GetForegroundWindow();
        if (fg == IntPtr.Zero) return fg;
        int pid = Native.ProcessId(fg);
        if (pid != 0 && CaptureTools.Contains(ProcName(pid)))
            return _lastAppFgWindow != IntPtr.Zero && Native.IsWindowVisible(_lastAppFgWindow) ? _lastAppFgWindow : fg;
        _lastAppFgWindow = fg;
        return fg;
    }

    /// <summary>A dialog found in the way on this step: it stays in the way while it is open, wherever focus goes.</summary>
    private static (Step step, IntPtr hwnd, bool modal)? _stickyDialog;

    private static Blocker? ComputeBlockingDialog(Step s)
    {
        // Blender hands focus to the window under the pointer: with the pointer off the dialog, the main window was
        // "in front" for a moment, the card dropped "close it first" and the target's mark came up behind the dialog
        if (_stickyDialog is { } sd && ReferenceEquals(sd.step, s))
        {
            var sfr = Native.FrameRect(sd.hwnd);
            // a modal dialog is in the way wherever focus goes; a window that only covered the app is out of the way
            // once the app is brought over it (the user clicked the app: what lay under that window is in reach again)
            if (Native.IsWindow(sd.hwnd) && Native.IsWindowVisible(sd.hwnd) && !Native.IsIconic(sd.hwnd) && (sd.modal || OnTop(sd.hwnd, sfr))
                && !LessonsOwnWindow(sd.hwnd))
                return new Blocker(sd.hwnd, CleanTitle(Native.WindowTitle(sd.hwnd)), sfr, sd.modal);
            _stickyDialog = null;
        }
        var found = ComputeBlockingDialogNow(s);
        if (found is { } f) _stickyDialog = (s, f.hwnd, f.modal);
        return found;
    }

    private static Blocker? ComputeBlockingDialogNow(Step s)
    {
        var fg = AppForegroundWindow();
        if (fg == IntPtr.Zero) return null;
        if (LessonsOwnWindow(fg)) return null;
        // the window a target is looked for in is never in the way, even while its mark is out of sight for a moment
        if (s.Targets.Any(m => !m.Satisfied && Resolver.Get((m.Anchor.Find != null ? m.Anchor.WithoutFind() : m.Anchor).Key) is { Found: true } wr && wr.Root == fg))
            return null;
        var roots = s.Targets.Where(m => m.Geo != null && !m.Satisfied).Select(m => m.Geo!.A.Root).Where(r => r != IntPtr.Zero).ToHashSet();
        int[] pids = s.Targets.Where(m => m.Geo != null).SelectMany(m => m.Geo!.A.Pids).ToArray();
        if (roots.Count == 0 && _tut?.Defaults is { Process: not null } d && AnchorNow(d, out _) is AnchorGeo main0)
        {
            // a step without visible targets (e.g. "press F4"): compare against the app's main window
            roots.Add(main0.Root);
            pids = main0.Pids;
        }
        if (roots.Count == 0 || roots.Contains(fg)) return null;
        int pid = Native.ProcessId(fg);
        if (!pids.Contains(pid)) return null;
        // a sequence step that points into this very window is not "blocked" by it
        if (s.Targets.Any(m => !m.Satisfied && m.Geo?.A.Root == fg)) return null;
        var title = CleanTitle(Native.WindowTitle(fg));
        if (title.Length == 0) return null;
        var frame = Native.FrameRect(fg);
        var main = Native.FrameRect(roots.First());
        if ((long)frame.Width * frame.Height >= (long)main.Width * main.Height * 0.6) return null;   // another big window, not a dialog
        // a modal dialog (Windows disables the window it belongs to): the app ignores clicks until it is answered.
        // Any other window in front is in the way only when it covers a target (Blender's render window over the
        // viewport) or, before the lesson starts, when it lies over the app the lesson works in (Steam's "Special
        // Offers", popped up by itself at start): that is the preparation, step 1 begins once it is closed
        bool modal = !roots.All(Native.IsWindowEnabled);
        if (!modal)
        {
            var targetRects = s.Targets.Where(m => m.Geo != null && !m.Satisfied).Select(m => m.Geo!.TargetBounds).Where(r => r.Width > 0 && r.Height > 0).ToList();
            bool coversTarget = targetRects.Any(r => r.IntersectsWith(frame));
            var over = Rectangle.Intersect(frame, main);
            bool coversApp = _tut is { } tt && IsPrep(tt, s) && (long)over.Width * over.Height * 4 >= (long)frame.Width * frame.Height;
            if (!coversTarget && !coversApp) return null;
            // the step's first moments: the window a target lives in may not be resolved yet (it is never in the
            // way). Undecided, the step's marks wait too: they must not flash up and go again under "close it first"
            if (!coversTarget && (DateTime.UtcNow - s.EnteredAt).TotalMilliseconds < PrepSettleMs) { _dialogUndecided = s; return null; }
        }
        return new Blocker(fg, title, frame, modal);
    }

    private const int PrepSettleMs = 600;
    private static Step? _dialogUndecided;

    private static bool DialogUndecided(Step s, DateTime now) => ReferenceEquals(_dialogUndecided, s) && (now - s.EnteredAt).TotalMilliseconds < PrepSettleMs;

    /// <summary>Before the lesson's first step has begun: nothing done on it yet.</summary>
    private static bool IsPrep(Tutorial t, Step s) => t.Index == 0 && ReferenceEquals(t.Current, s) && s.History.Count == 0 && !s.Targets.Any(m => m.Satisfied);

    /// <summary>Whether the screen shows <paramref name="hwnd"/> over its frame (our own windows looked through).</summary>
    private static bool OnTop(IntPtr hwnd, Rectangle frame) => OnTop(hwnd, new[]
    {
        new PointF(frame.X + frame.Width / 2f, frame.Y + frame.Height / 2f),
        new PointF(frame.X + frame.Width * 0.25f, frame.Y + frame.Height * 0.25f), new PointF(frame.X + frame.Width * 0.75f, frame.Y + frame.Height * 0.25f),
        new PointF(frame.X + frame.Width * 0.25f, frame.Y + frame.Height * 0.75f), new PointF(frame.X + frame.Width * 0.75f, frame.Y + frame.Height * 0.75f),
    });

    private static bool OnTop(IntPtr hwnd, IEnumerable<PointF> spots)
    {
        bool any = false;
        foreach (var p in spots)
        {
            var hit = Native.HitWindow(p);
            if (hit.rootPid == Environment.ProcessId) continue;
            any = true;
            if (hit.root == hwnd) return true;
        }
        return !any;
    }

    /// <summary>The close button of a window in the way, when the overlay has found it and it is in sight.</summary>
    private static RectangleF? CloseSpot(Blocker d) =>
        DialogClose.For(d.hwnd, d.frame) is RectangleF r && OnTop(d.hwnd, new[] { new PointF(r.X + r.Width / 2, r.Y + r.Height / 2) }) ? r : null;

    /// <summary>
    /// A window the lesson itself led to: a target of this or an earlier step lives in it (find.in, written or pinned —
    /// the settings the steps OPTIONS → Audio settings → Theme opened), the step's own condition names it, or the
    /// previous step's click opened it. It is never "a dialog to answer first", even on a step with no target of its
    /// own: asking to close it would undo what the lesson just did. A dialog open before the lesson, or one that
    /// popped up by itself ("Save changes?"), still is.
    /// </summary>
    private static bool LessonsOwnWindow(IntPtr hwnd)
    {
        if (_tut is not { } t) return false;
        // a target of this or an earlier step was shown in it: the lesson works there. Explorer's folder window is
        // small beside the desktop, the biggest window of its process, and passed for a dialog over it
        if (t.MarkedWindows.Contains(hwnd)) return true;
        return LedTo(t, CleanTitle(Native.WindowTitle(hwnd)), Native.ClassName(hwnd),
                     Resolver.Since.TryGetValue(hwnd, out var opened) ? opened : null);
    }

    /// <summary><see cref="LessonsOwnWindow"/> by the window's title, class and when it opened (no screen: tests).</summary>
    internal static bool LedTo(Tutorial t, string title, string cls, DateTime? opened)
    {
        if (t.Index < 0 || t.Current is not { } cur) return false;
        // a target of this or an earlier step lives in it
        if (t.Steps.Take(t.Index + 1).SelectMany(s => s.Targets)
            .Any(m => m.Anchor.Find is { HasIn: true, InMain: false } f && f.InMatches(title, cls))) return true;
        // the step itself is about it ("type a name in Preset name", until it disappears)
        bool Names(AnchorSpec? a) => a != null && title.Length > 0
            && (a.Window != null && a.Window != t.Defaults.Window && title.Contains(a.Window, StringComparison.OrdinalIgnoreCase)
                || a.Title != null && title.Contains(a.Title, StringComparison.OrdinalIgnoreCase)
                || a.WindowClass != null && cls.Equals(a.WindowClass, StringComparison.OrdinalIgnoreCase));
        if (cur.Until.Any(c => Names(c.Anchor))) return true;
        // a target of this or an earlier step is anchored in it by its title ("window": "Save as")
        if (t.Steps.Take(t.Index + 1).SelectMany(s => s.Targets).Any(m => Names(m.Anchor))) return true;
        if (opened is not DateTime at) return false;
        bool RightAfter(Step s) => s.CompletedAt is DateTime done
                                   && at >= done.AddMilliseconds(-1000) && at <= done.AddMilliseconds(Finder.OpenedBeforeStepMs);
        // this step's own keys opened it as it was done (Ctrl+S → "Save as"): the ✓ moment, or the lesson waits for
        // the steps that go on in it
        if (cur.CompletedAt >= cur.EnteredAt && RightAfter(cur)) return true;
        if (t.Index == 0) return false;
        // the previous step's click opened it (Save preset… → Preset name): the lesson led there
        if (at <= cur.EnteredAt.AddMilliseconds(500) && at >= cur.EnteredAt.AddMilliseconds(-Finder.OpenedBeforeStepMs)) return true;
        // or the previous step's keys or click did, and this step came long after (appended once the window was
        // seen). Closing it would undo what the lesson just did
        return RightAfter(t.Steps[t.Index - 1]);
    }

    /// <summary>Window titles may carry control or invisible characters (FL Studio's do): spaces instead, once.</summary>
    private static string CleanTitle(string title)
    {
        var sb = new System.Text.StringBuilder(title.Length);
        foreach (var ch in title)
        {
            var cat = char.GetUnicodeCategory(ch);
            bool junk = char.IsControl(ch) || cat is System.Globalization.UnicodeCategory.Format or System.Globalization.UnicodeCategory.PrivateUse
                        or System.Globalization.UnicodeCategory.Surrogate or System.Globalization.UnicodeCategory.OtherNotAssigned;
            char c = junk || char.IsWhiteSpace(ch) ? ' ' : ch;
            if (c == ' ' && (sb.Length == 0 || sb[^1] == ' ')) continue;
            sb.Append(c);
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// A window in the way is the step's action for now, marked by the same rules as any target (docs/tutorials.md,
    /// "Which mark for what"): the window is framed whole — a rectangle round it says which window — and its close
    /// button, when found, is framed at its own size like every button: what to press. Both in the accent colour,
    /// "do this now"; nothing of it is yellow — yellow means "careful, not that", never what to press.
    /// </summary>
    private static void AddDialogVisuals(Step s, Scene sc, List<RectangleF> avoid)
    {
        if (BlockingDialogWindow(s) is not { } d) return;
        var center = new PointF(d.frame.X + d.frame.Width / 2f, d.frame.Y + d.frame.Height / 2f);
        float k = Native.ScaleAt(center);
        var close = CloseSpot(d);
        var r = (RectangleF)d.frame;
        r.Inflate(6 * k, 6 * k);
        sc.Prims.Add((new Prim { Kind = PrimKind.Rect, Rect = r, Color = Palette.Accent, Width = 3f * k, Radius = 8 * k, Scale = k, Glow = close == null }, 1f));
        avoid.Add(r);
        if (close is RectangleF c)
        {
            c.Inflate(3 * k, 3 * k);   // as 'auto' frames a button: its own box, pad 3
            sc.Prims.Add((new Prim { Kind = PrimKind.Rect, Rect = c, Color = Palette.Accent, Width = 3.5f * k, Radius = 8 * k, Scale = k, Glow = true }, 1f));
            avoid.Add(c);
        }
        // the mascot stands by the dialog and says this itself; a caption of its own only when there is no mascot
        if (_tut is { Mascot: true } && Settings.Current.Mascot) return;
        var text = close != null ? Settings.Current.Text.DialogCloseMark : Settings.Current.Text.DialogMark;
        float px = 15 * k;
        var sz = Theme.Measure(text, Theme.Font(px), 360 * k);
        float w = sz.Width + 24 * k + 4 * k, h = sz.Height + 16 * k;
        var mon = Native.MonitorRectAt(center);
        float x = Math.Clamp(center.X - w / 2, mon.Left + 4 * k, mon.Right - w - 4 * k);
        float y = r.Top - 10 * k - h;
        if (y < mon.Top + 4 * k) y = r.Bottom + 10 * k;
        var box = new RectangleF(x, y, w, h);
        sc.Prims.Add((new Prim { Kind = PrimKind.Label, Rect = box, Text = text, Size = px, Color = Palette.Accent, Scale = k, Radius = 8 * k }, 1f));
        avoid.Add(box);
    }
}
