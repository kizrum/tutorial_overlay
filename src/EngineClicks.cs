using System.Collections.Concurrent;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Text.Json.Nodes;

namespace TutorialOverlay;

/// <summary>The user's clicks (click-consumer thread): hits on targets, misses, and pinning a target to the window it opened in.</summary>
internal static partial class Engine
{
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
            if (step != null && step.Targets.Any(m => m.OpensArmedAt != null || m.EffectArmedAt != null)) return;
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
        m.HitPoint = pt; m.HitPointAt = DateTime.UtcNow;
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
        // what opens the next step's menu or window: counted once something opened
        else if (inStep && ArmClickEffect(t, step, m)) kind = "hit";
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
        if (m.EffectArmedAt != null) ev["waitingFor"] = "the menu or window it opens";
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
        // the user is at this step's item (its mark is shown), not somewhere else with that menu open — or the lesson
        // came back here by itself because that menu closed: opening it again is what the card asked for, even when
        // the menu's own title, pressed, could not be read meanwhile (WPF: "View" unreadable while its menu is open)
        if (items.Count == 0 || !(s.SeenThisVisit || s.CameBackAuto || s.Targets.Any(m => m.Geo != null))) return;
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
}
