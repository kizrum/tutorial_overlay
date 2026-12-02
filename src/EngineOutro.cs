using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;

namespace TutorialOverlay;

/// <summary>
/// The end of a tutorial: a card that offers to save it to the library, go through it again,
/// or ask the agent for the next lesson. Plus the library tools.
/// </summary>
internal static partial class Engine
{
    /// <summary>"Continue learning" is offered only while an agent is around to answer it.</summary>
    private static readonly TimeSpan AgentRecent = TimeSpan.FromMinutes(30);

    private static bool AgentConnected()
    {
        long ticks = Interlocked.Read(ref McpServer.LastRequestTicks);
        return ticks != 0 && DateTime.UtcNow - new DateTime(ticks, DateTimeKind.Utc) < AgentRecent;
    }

    /// <summary>
    /// How long after its last events poll or tool call an agent still counts as following the lesson: long enough
    /// for it to think over an event and answer, short enough for the card to tell soon that its turn is over.
    /// </summary>
    internal static readonly TimeSpan ListenGrace = TimeSpan.FromSeconds(45);

    private static void BuildOutroCard(CardModel card, Tutorial t, int fgPid)
    {
        if (t.HideWhenInactive && t.Defaults.Process != null && !AppActive(Array.Empty<int>(), t.Defaults.Process, fgPid)) return;
        var loc = Settings.Current.Text;
        card.Visible = true;
        var vs = Native.VirtualScreen();
        foreach (var w in Resolver.Popups)
            if (w.Frame.IntersectsWith(vs)) card.Avoid.Add(w.Frame);
        card.State = "outro";
        card.Index = t.Steps.Count - 1;
        card.Total = t.Steps.Count;
        card.Completed = true;           // full progress bar and the green tick next to the header
        card.Title = loc.OutroTitle;
        card.Text = string.Format(loc.OutroText, t.Title.Length > 0 ? t.Title : loc.Tutorial, t.Steps.Count);
        var buttons = new List<CardButton>();
        if (t.ConfirmOverwrite)
        {
            // Save on a repaired saved tutorial: say first that the old version goes
            card.HintTitle = loc.OutroOverwriteTitle;
            card.Hint = string.Format(loc.OutroOverwriteText, t.Title.Length > 0 ? t.Title : t.SavedAs);
            buttons.Add(new CardButton("outro_overwrite", loc.OutroOverwrite, "primary", "outro_overwrite"));
            buttons.Add(new CardButton("outro_keep", loc.OutroKeep, "secondary", "outro_keep"));
        }
        else
        {
            bool canSave = t.SavedAs == null || t.Changed;
            if (t.SavedAs != null && t.Changed) { card.HintTitle = loc.OutroChangedTitle; card.Hint = loc.OutroChangedText; }
            else if (t.SavedAs != null) { card.HintTitle = loc.OutroSavedTitle; card.Hint = loc.OutroSavedText; }
            if (canSave) buttons.Add(new CardButton("outro_save", loc.OutroSave, "primary", "outro_save"));
            if (AgentConnected()) buttons.Add(new CardButton("outro_continue", loc.OutroContinue, canSave ? "secondary" : "primary", "outro_continue"));
            // shown by the autoplay (most of it): what sticks is going through it with one's own hands
            bool shown = t.Steps.Count(x => x.CompletedBy == "autoplay") * 2 >= t.Steps.Count && t.Steps.Count > 0;
            if (shown && card.Hint == null) card.Hint = loc.AutoFinished;
            buttons.Add(new CardButton("outro_repeat", shown ? loc.AutoRepeatSelf : loc.OutroRepeat, "secondary", "outro_repeat"));
            buttons.Add(new CardButton("outro_close", loc.OutroClose, "ghost", "outro_close"));
        }
        card.Extra = buttons;
        card.Controls = new HashSet<string> { "stop" };
        var appGeo = t.Defaults.Process != null ? AnchorNow(t.Defaults, out _) : null;
        card.AppFrame = appGeo?.Bounds;
        if (appGeo?.Bounds is RectangleF ab) card.Focus = new PointF(ab.X + ab.Width / 2, ab.Y + ab.Height / 2);
    }

    /// <summary>A choice on the end card (under Sync).</summary>
    private static void Outro(string action, string source)
    {
        var t = _tut;
        if (t == null || !t.OutroOpen) return;
        // Save on a saved tutorial repaired on the way replaces the version in the library: the card asks first
        if (action == "outro_save" && t.SavedAs != null && t.Changed && !t.ConfirmOverwrite)
        {
            t.ConfirmOverwrite = true;
            _stepVersion++;
            return;
        }
        if (action == "outro_keep") { t.ConfirmOverwrite = false; _stepVersion++; return; }
        t.ConfirmOverwrite = false;
        if (action == "outro_overwrite") action = "outro_save";
        Events.Emit("outro", new() { ["choice"] = action.Replace("outro_", ""), ["title"] = t.Title, ["source"] = source });
        switch (action)
        {
            case "outro_save":
                try
                {
                    StampScale(t.Spec, t.Defaults);
                    var r = Tutorials.Save(t.Spec, t.SavedAs);
                    t.SavedAs = r.Name;
                    t.Changed = false;
                    Tutorials.MarkRun(r.Name);    // just gone through: it is among the recent ones
                    var ev = new JsonObject { ["name"] = r.Name, ["path"] = r.Path, ["title"] = t.Title, ["source"] = source };
                    if (r.Replaced) ev["replaced"] = true;
                    if (r.MissingTemplates.Count > 0) ev["missingTemplates"] = new JsonArray(r.MissingTemplates.Select(x => (JsonNode)x).ToArray());
                    Events.Emit("tutorial_saved", ev);
                }
                catch (Exception e)
                {
                    Log.Warn("save tutorial: " + e.Message);
                    Events.Emit("tutorial_save_failed", new() { ["error"] = e.Message });
                }
                break;
            case "outro_repeat":
                var spec = (JsonObject)t.Spec.DeepClone();
                var saved = t.SavedAs;
                StartTutorial(spec);
                // going through it again is still that agent's tutorial
                if (_tut != null) { _tut.SavedAs = saved; _tut.Changed = t.Changed; _tut.Owner = t.Owner; }
                break;
            case "outro_continue":
                // the card waits ("preparing the next step") until the agent appends steps
                t.OutroOpen = false;
                t.State = TutorialState.Waiting;
                t.WaitingSince = DateTime.UtcNow;
                // nobody polls events (the agent's turn is over): the card says to write to it in the chat, and
                // waits long enough for that message to wake the agent
                t.WaitUnheard = !AgentListening();
                Events.Emit("continue_requested", new()
                {
                    ["title"] = t.Title, ["completed"] = t.Steps.Count, ["app"] = t.Defaults.Process, ["savedAs"] = t.SavedAs,
                    ["heard"] = !t.WaitUnheard,
                    ["advice"] = "the user wants to keep learning: append_steps with the next lesson (they continue on this card)",
                });
                break;
            default:
                t.OutroOpen = false;
                ApplySettings(Settings.Global);
                break;
        }
        _stepVersion++;
    }

    // =========================================================== library tools

    public static JsonObject SaveTutorial(JsonNode args)
    {
        lock (Sync)
        {
            JsonObject spec;
            if (J.Unwrap(J.Get(args, "spec")) is JsonObject given) spec = given;
            else if (_tut != null) spec = _tut.Spec;
            else throw new InvalidOperationException("pass spec, or run a tutorial first");
            var defaults = _tut != null && ReferenceEquals(spec, _tut.Spec) ? _tut.Defaults : DefaultsOf(spec);
            StampScale(spec, defaults);
            var r = Tutorials.Save(spec, J.Str(args, "name"));
            if (_tut != null && ReferenceEquals(spec, _tut.Spec))
            {
                _tut.SavedAs = r.Name; _tut.Changed = false; _tut.ConfirmOverwrite = false; _stepVersion++;
                Tutorials.MarkRun(r.Name);    // the lesson just run: among the recent ones
            }
            var saved = new JsonObject { ["name"] = r.Name, ["path"] = r.Path, ["title"] = J.Str(spec, "title"), ["source"] = "agent" };
            if (r.Replaced) saved["replaced"] = true;
            Events.Emit("tutorial_saved", saved);
            var res = new JsonObject { ["name"] = r.Name, ["path"] = r.Path, ["steps"] = J.Items(J.Get(spec, "steps")).Count() };
            if (r.Replaced) res["replaced"] = "a saved tutorial with this name was overwritten";
            if (r.MissingTemplates.Count > 0)
                res["missingTemplates"] = $"{string.Join(", ", r.MissingTemplates)}: never captured here, saved without them — capture with template() and save again";
            return res;
        }
    }
}
