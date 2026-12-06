using System.Collections.Concurrent;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Text.Json.Nodes;

namespace TutorialOverlay;

/// <summary>Per-frame lesson flow and the step card: evaluating the current step, building the card, the prep note, sequence steps.</summary>
internal static partial class Engine
{
    private static void EvaluateTutorial(Tutorial t, DateTime now, int fgPid)
    {
        if (t.State == TutorialState.Waiting) { CheckWaiting(t, now); return; }
        if (t.State != TutorialState.Running) return;
        var s = t.Current;
        if (s == null) return;
        if (t.AdvanceAt is DateTime at)
        {
            if (now >= at) Next();
            return;
        }
        // frozen while the user is elsewhere: a minimised / backgrounded app must not look "closed"
        if (!StepActive(t, s, fgPid)) return;
        WatchClickEffect(t, s, now);
        if ((now - _lastCond).TotalMilliseconds < 100) return;
        _lastCond = now;

        foreach (var c in s.Until)
        {
            switch (c.Type)
            {
                case "all_clicked":
                    var req = s.Required.ToList();
                    c.Met = req.Count > 0 && req.All(m => m.Satisfied);
                    break;
                case "count":
                    c.Met = s.Targets.Sum(m => m.Hits) >= Math.Max(1, c.Count);
                    break;
                case "uia":
                    EvalUia(c);
                    break;
                case "appear":
                case "disappear":
                {
                    // a text's window is resolved as the anchor without its find; the text itself by the finder
                    var r = Resolver.Get(c.Anchor!.Find != null ? c.Anchor.WithoutFind().Key : c.Anchor.Key);
                    if (r == null || r.Reason == "searching") break;        // no verdict yet
                    // a window minimised is not a window closed: "Close the settings" was done when the user (or a
                    // reminder taking the focus) put Steam's settings on the taskbar. No verdict until it is back
                    if (c.Type == "disappear" && r.Found && Native.IsWindow(r.Root) && Native.IsIconic(r.Root)) break;
                    bool present = r.Found && Native.IsWindow(r.Root) && !Native.IsIconic(r.Root);
                    // a text that shows up (typed into a box, a status line that changes): its window alone is not it
                    if (c.Anchor.Find != null)
                    {
                        var fr = Finder.Get(c.Anchor.Key);
                        if (fr == null) break;                                  // not read yet: no verdict
                        // read in this window: a reading kept from a window since closed (the app restarted) is not it
                        present &= fr.Found && (fr.In == IntPtr.Zero || fr.In == r.Root);
                    }
                    if (present) c.SeenPresent = true;
                    c.Met = c.Type == "appear" ? present : c.SeenPresent && !present;
                    break;
                }
                case "pixel":
                {
                    if ((now - _lastPixel).TotalMilliseconds > 20) break;  // piggy-back on the pixel cadence
                    var ag = AnchorNow(c.Pixel!.Anchor!, out _);
                    if (ag == null) break;
                    var pt = c.Pixel.At is PointF pa ? new PointF(ag.P.X + pa.X, ag.P.Y + pa.Y) : ag.P;
                    if (!ShowsAnchorWindow(pt, ag) || c.PixelSampling) break;
                    // read off the UI thread and outside the lock; the verdict counts from the next evaluation
                    c.PixelSampling = true;
                    var (px, cond, step, entered) = (c.Pixel, c, s, s.EnteredAt);
                    System.Threading.Tasks.Task.Run(() =>
                    {
                        var color = ScreenCapture.Sample(pt, px.Radius);
                        lock (Sync)
                        {
                            cond.PixelSampling = false;
                            if (!ReferenceEquals(_tut?.Current, step) || step.EnteredAt != entered) return;   // another visit
                            cond.Met = px.Evaluate(color);
                        }
                    });
                    break;
                }
            }
        }
        foreach (var c in s.Until) if (!c.Met) c.SeenUnmet = true;
        var active = s.Until.Where(c => c.Type != "manual" && (!s.Review || c.SeenUnmet)).ToList();
        if (active.Count == 0) return;
        var met = active.FirstOrDefault(c => c.Met);
        bool done = s.UntilAll ? active.All(c => c.Met) : met != null;
        if (done) Complete(s.UntilAll ? "all" : met!.Type switch { "all_clicked" => "targets", var x => x });
    }

    private static void BuildCard(CardModel card, Tutorial? t, int fgPid)
    {
        card.StepVersion = _stepVersion;
        card.Lesson = t;
        card.Agent = t?.Owner == null ? "" : AgentState(t) == "listening" ? "on" : "off";
        long seen = Math.Max(Events.LastListenTicks, System.Threading.Interlocked.Read(ref McpServer.LastRequestTicks));
        card.AgentSeen = seen == 0 ? default : new DateTime(seen, DateTimeKind.Utc);
        if (t is { OutroOpen: true })
        {
            BuildOutroCard(card, t, fgPid);
            return;
        }
        if (t == null || !t.Active) return;
        var s = t.Current;
        // the card follows the same rule as the marks: only while the user is in the app
        if (t.HideWhenInactive && s != null && !StepActive(t, s, fgPid)) return;
        if (t.HideWhenInactive && s == null && t.Defaults.Process != null && !AppActive(Array.Empty<int>(), t.Defaults.Process, fgPid)) return;
        var appGeo = t.Defaults.Process != null ? AnchorNow(t.Defaults, out _) : null;
        card.Visible = true;
        // menus / dialogs / plugin windows of the app: the card must not cover them either
        var vs = Native.VirtualScreen();
        foreach (var w in Resolver.Popups)
            if (w.Frame.IntersectsWith(vs)) card.Avoid.Add(w.Frame);
        card.State = t.StateName;
        card.Index = t.Index;
        card.Total = t.Steps.Count;
        card.AppFrame = appGeo?.Bounds;
        card.Completed = t.AdvanceAt != null;
        if (t.State == TutorialState.Waiting || s == null)
        {
            card.Title = t.Title.Length > 0 ? t.Title : Settings.Current.Text.Tutorial;
            card.Text = "";
            card.Controls = new HashSet<string> { "stop" };
            // the user is never left before a spinner with no way on: finish now, straight to the end card
            if (t.State == TutorialState.Waiting)
                card.Extra = new List<CardButton> { new("wait_finish", Settings.Current.Text.WaitFinish, "primary", "wait_finish") };
            if (t.State == TutorialState.Waiting && t.WaitUnheard) card.Hint = Settings.Current.Text.ContinueUnheard;
        }
        else
        {
            card.Title = s.Title;
            card.Text = s.Text;
            card.Why = s.Why;
            var req = s.Required.ToList();
            card.Required = req.Count;
            card.Done = req.Count(m => m.Satisfied);
            card.CanBack = t.Index > 0;
            card.CanUndo = s.History.Count > 0;
            if (s.Checklist ?? req.Count(m => m.Label != null) >= 2)
                for (int i = 0; i < req.Count; i++) card.Checklist.Add((req[i].Label ?? string.Format(Settings.Current.Text.Target, i + 1), req[i].Satisfied));
            card.Extra = s.Buttons;
            card.Chat = s.Chat.ToList();
            card.ReplyOn = _replyOn;
            card.ReplyTick = _replyTick;
            card.Hint = s.Hint;
            card.HintTitle = s.HintTitle;
            card.HelpPending = s.HelpPending;
            card.Checking = s.Checking;
            // a step of the plan not written yet: its title, and that the assistant is preparing it
            if (s.Later != null) { card.Checking = true; card.Hint ??= Settings.Current.Text.LaterPreparing; }
            card.Highlighting = s.HighlightUntil != null;
            card.Issue = TargetIssue(s);
            card.Review = s.Review && !s.Until.Any(c => c.SeenUnmet && c.Type != "manual");
            card.Controls = s.Controls ?? new HashSet<string> { "back", "undo", "skip", "done", "stop", "help" };
            if (BlockingDialogWindow(s) is { } dialog) ShowDialogFirst(card, t, s, dialog);
            NotePrep(t, card.Prep ? BlockingDialog(s) : null);
            var firstVisible = s.Targets.FirstOrDefault(m => m.Geo != null);
            if (firstVisible != null) card.Focus = firstVisible.Geo!.Center;
            AutoCard(card, t, s);
            if (s.Targets.FirstOrDefault(m => m.DangerSeen != null && !m.Satisfied) is { } dm && !card.AutoDanger)
                card.DangerNote = string.Format(Settings.Current.Text.DangerCard, dm.DangerNote ?? DangerWhat(dm.DangerSeen!, Settings.Current.Text));
        }
        if (card.Focus == default && appGeo?.Bounds is RectangleF ab) card.Focus = new PointF(ab.X + ab.Width / 2, ab.Y + ab.Height / 2);
    }

    /// <summary>
    /// The app waits on a dialog the step knows nothing about: the step's own text would describe a screen the user
    /// cannot reach yet, so the card asks to deal with the dialog instead — "let's get ready" before the first step.
    /// </summary>
    private static void ShowDialogFirst(CardModel card, Tutorial t, Step s, Blocker dialog)
    {
        var loc = Settings.Current.Text;
        bool notStarted = IsPrep(t, s);
        card.Prep = notStarted;
        card.Title = notStarted ? loc.PrepareTitle : loc.DialogTitle;
        card.Text = string.Format(dialog.modal ? loc.PrepareText : notStarted ? loc.PrepareTextCover : loc.CoverText, dialog.title);
        card.Why = null;
        card.Issue = null;
        card.Hint = null;
        card.HintTitle = null;
        card.Checklist.Clear();
        card.Extra = new();
        card.Review = false;
        // "done" or "skip" would move the tutorial on while the app is still stuck on the dialog
        card.Controls = new HashSet<string> { "stop", "help" };
    }

    private static (Tutorial t, string dialog)? _prep;

    /// <summary>Step 0 began (a dialog to answer before step 1) or ended: the agent hears about both.</summary>
    private static void NotePrep(Tutorial t, string? dialog)
    {
        if (dialog != null && _prep is not { } p0)
        {
            _prep = (t, dialog);
            Events.Emit("prepare_started", new() { ["dialog"] = dialog, ["note"] = "step 0: the app waits on this dialog; the card asks the user to answer or close it before step 1" });
        }
        else if (dialog == null && _prep is { } p && ReferenceEquals(p.t, t))
        {
            _prep = null;
            Events.Emit("prepare_done", new() { ["dialog"] = p.dialog, ["note"] = "the dialog is gone: step 1 is shown" });
            // step 1 begins now, not when the lesson was started under the dialog: its first moments (the mascot
            // walking over, the grace before "I can't see it") are its own
            if (t.Index == 0 && t.Current is { } cur) { cur.EnteredAt = DateTime.UtcNow; Finder.StepSince = cur.EnteredAt; }
        }
        else if (_prep is { } q && !ReferenceEquals(q.t, t)) _prep = null;
    }

    // =========================================================== sequence

    /// <summary>
    /// Sequence steps show only the first unfinished target. If that target's window vanishes (the context menu
    /// was closed without choosing) the previous click is taken back, so the chain starts over.
    /// </summary>
    private static void ApplySequence(Step s, DateTime now)
    {
        int k = s.Targets.FindIndex(m => !m.Satisfied && !m.Optional);
        for (int i = k + 1; k >= 0 && i < s.Targets.Count; i++)
        {
            s.Targets[i].Geo = null;
            s.Targets[i].Visibility = "later";
        }
        if (k <= 0) { s.SeqMissingSince = null; return; }
        var cur = s.Targets[k];
        var prev = s.Targets[k - 1];
        bool gone = cur.Visibility.Contains("not found") || cur.Visibility is "no visible window" or "closed" or "hidden";
        if (!gone || cur.OpensArmedAt != null || prev.Check != null) { s.SeqMissingSince = null; return; }
        s.SeqMissingSince ??= now;
        if ((now - s.SeqMissingSince.Value).TotalMilliseconds < 1200) return;   // menus take a moment to appear
        s.SeqMissingSince = null;
        prev.Dismissed = false;
        prev.ShownAt = null;
        Events.Emit("sequence_reset", new()
        {
            ["step"] = _tut?.Index, ["from"] = cur.Id, ["back"] = prev.Id, ["reason"] = cur.Visibility,
            ["note"] = "the follow-up target's window disappeared (menu closed?) — the previous target is shown again",
        });
        _stepVersion++;
    }
}
