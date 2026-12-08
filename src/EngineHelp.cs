using System.Collections.Concurrent;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Text.Json.Nodes;

namespace TutorialOverlay;

/// <summary>Help and status: the card's own hint, help requests from the user, hint() and the status / lesson JSON.</summary>
internal static partial class Engine
{
    // =========================================================== help

    /// <summary>The card's own answer to "help": what to click, and where it is or why it is not marked.</summary>
    private static string LocalHint(Step s, string agent)
    {
        var t = Settings.Current.Text;
        var open = s.Targets.Where(m => !m.Satisfied).ToList();
        var m0 = open.FirstOrDefault(m => m.Visibility == "visible") ?? open.FirstOrDefault();
        string name = m0?.Label ?? s.Title ?? "";
        string text = m0 is { Visibility: "visible" } || open.Count == 0
            ? (open.Count == 0 ? s.Text ?? s.Title ?? "" : string.Format(t.HelpVisible, name))
            : string.Format(t.HelpHidden, name, TargetIssue(s) ?? t.IssueMissing);
        // say honestly whether more help is coming: an agent whose turn is over hears the card only via the chat
        return agent switch
        {
            "listening" => text + " " + t.HelpAgentToo,
            "idle" => text + " " + t.HelpAgentIdle,
            _ => text,
        };
    }

    /// <summary>Why the user can't see this step's targets (null when at least one is visible).</summary>
    /// <summary>
    /// The name of what the step before this one clicked: a target not on screen is most often in the menu or window
    /// that click opens (Blender draws its menus inside its window, so a closed one cannot be told from a missing item).
    /// </summary>
    private static string? PreviousTargetName(Step s)
    {
        if (_tut is not { } tut) return null;
        int i = tut.Steps.IndexOf(s);
        if (i <= 0) return null;
        var m = tut.Steps[i - 1].Targets.FirstOrDefault();
        if (m == null) return null;
        // only when this step lives in what that click opens: after a ticked checkbox in the main window, "open
        // "Enable sound" again" sent the user to a box that opens nothing (Large was covered by a notice)
        bool opened = s.InMenu || m.Opens != null || s.Targets.Any(x => x.Anchor.Find is { HasIn: true, InMain: false });
        return opened ? m.Label ?? m.Id : null;
    }

    private static string? TargetIssue(Step s)
    {
        if (BlockingDialogWindow(s) is { } dialog) return string.Format(dialog.modal ? Settings.Current.Text.IssueDialog : Settings.Current.Text.IssueCover, dialog.title);
        var open = s.Targets.Where(m => !m.Satisfied && (m.HasHitArea || m.HasButtons || m.Check != null)).ToList();
        if (open.Count == 0 || open.Any(m => m.Visibility == "visible")) return null;
        var t = Settings.Current.Text;
        var v = open[0].Visibility;
        // "scroll until it shows": not seen yet is what the step is about; its frame and the mascot already say where
        // to scroll ("I can't see it, open the previous one again" sent the user away from the list)
        if (IsMissing(v) && s.Until.Any(c => c.Type == "scroll" && c.UntilVisible)) return null;
        // the first moments of a step come while the menu or window the previous step opened is still appearing:
        // "I can't see it" / "can't find the element" over an open menu sends the user wrong. As long as the agent
        // is not told either (MissingAfterMs), the card says nothing about a target that is not found yet
        if (IsMissing(v) && (DateTime.UtcNow - s.EnteredAt).TotalMilliseconds < MissingAfterMs) return null;

        // a window the previous step opened that is not there yet ("closed"), or an app whose UI Automation is busy
        // while it opens one ("not answering": Steam's settings, drawn by Chromium, take seconds): only after a while
        // When the previous step's click was to open a window (opens), it may well take longer: Steam's settings,
        // on a Steam just started, came after 6 s — "it is closed, open it again" was false, the click had done it
        bool opening = _tut is { } tu && tu.Index > 0 && ReferenceEquals(tu.Current, s) && tu.Steps[tu.Index - 1].Targets.Any(m => m.Opens != null);
        if ((v.StartsWith("closed") || v == "not answering") && (DateTime.UtcNow - s.EnteredAt).TotalMilliseconds < (opening ? OpeningWindowMs : ExistingAfterMs)) return null;
        return v switch
        {
            "minimized" => t.IssueMinimized,
            "scroll-up" => string.Format(t.ScrollIssue, t.ScrollUp.ToLowerInvariant()),
            "scroll-down" => string.Format(t.ScrollIssue, t.ScrollDown.ToLowerInvariant()),
            "scroll-left" => string.Format(t.ScrollIssue, t.ScrollLeft.ToLowerInvariant()),
            "scroll-right" => string.Format(t.ScrollIssue, t.ScrollRight.ToLowerInvariant()),
            "scroll-unknown" => t.ScrollFind,
            // not seen: "scroll" only where there is something to scroll, otherwise it is just not on screen
            "template not visible" or "text not visible" => open[0].ScrollHint != null ? t.ScrollFind
                : PreviousTargetName(s) is string prev ? string.Format(t.IssueOpenPrevious, open[0].Label ?? open[0].Id, prev) : t.IssueMissing,
            "occluded" => t.IssueOccluded,
            "inactive" => t.IssueInactive,
            "offscreen" => t.IssueOffscreen,
            "process not running" => t.IssueNotRunning,
            "not answering" => t.IssueNotAnswering,
            "elevated" => t.IssueElevated,
            "resolving" or "searching" => null,
            "closed" or "closed:" => t.IssueClosed,
            string c when c.StartsWith("closed:") => string.Format(t.IssueClosedIn, c["closed:".Length..]),
            _ => t.IssueMissing,
        };
    }

    /// <summary>
    /// Is the agent that runs this lesson there to answer the card? "listening": it polls events right now;
    /// "idle": it is connected but polls nothing (its turn is over: only the user's chat message wakes it);
    /// "gone": no agent holds the server for this lesson (a replay from the library, a client that left).
    /// </summary>
    /// <summary>A ring going out from each unfinished target on screen.</summary>
    private static void PingTargets(Step step, DateTime now, float spread)
    {
        foreach (var m in step.Targets.Where(m => m.Geo != null && !m.Satisfied))
        {
            var h0 = m.Geo!.Hits.FirstOrDefault();
            var c0 = h0 == null ? m.Geo.Center : h0.Circle ? h0.C : new PointF(h0.Rect.X + h0.Rect.Width / 2, h0.Rect.Y + h0.Rect.Height / 2);
            float r0 = h0 == null ? 20 * m.Geo.A.Scale : h0.Circle ? h0.R : Math.Max(h0.Rect.Width, h0.Rect.Height) / 2;
            Ripples.Add(new Ripple { C = c0, R0 = r0, Color = Palette.Accent, T0 = now, Scale = m.Geo.A.Scale * spread });
        }
    }

    private static string AgentState(Tutorial t) =>
        t.Owner == null || McpServer.Lease.Holder != t.Owner ? "gone" : AgentListening() ? "listening" : "idle";

    /// <summary>
    /// An agent is at work: it polls events now, or it polled or called any tool a moment ago (it is answering what the
    /// last poll brought). Seen only from its own calls: nothing is sent to the agent to find out.
    /// </summary>
    internal static bool AgentListening()
    {
        if (Events.Listening(ListenGrace)) return true;
        long ticks = System.Threading.Interlocked.Read(ref McpServer.LastRequestTicks);
        return ticks != 0 && DateTime.UtcNow.Ticks - ticks < ListenGrace.Ticks;
    }

    /// <summary>What lesson.json says (see <see cref="Instances.LessonFile"/>): built under the lock, written outside it.</summary>
    public static JsonObject LessonInfo()
    {
        lock (Sync)
        {
            var t = _tut;
            var o = new JsonObject { ["pid"] = Environment.ProcessId };
            if (t == null) { o["state"] = "none"; return o; }
            o["state"] = t.OutroOpen ? "outro" : t.StateName;
            o["title"] = t.Title;
            o["step"] = t.Index + 1;
            o["total"] = t.Steps.Count;
            long u = System.Threading.Interlocked.Read(ref Events.LastUserTicks);
            if (u != 0) o["lastUserAction"] = new DateTime(u, DateTimeKind.Utc).ToString("yyyy-MM-ddTHH:mm:ssZ");
            o["agent"] = AgentState(t) == "gone" ? "gone" : "connected";
            return o;
        }
    }

    /// <summary>The user says they can't find the target / don't understand the step.</summary>
    /// <param name="sketch">areas the user circled with the pencil; disposed here</param>
    public static void RequestHelp(string reason, string source, string? text = null, Sketch? sketch = null)
    {
        JsonObject? drawn = null;
        if (sketch != null)
        {
            try { drawn = SketchJson(sketch); }
            finally { sketch.Dispose(); }
        }
        lock (Sync)
        {
            var t = _tut;
            var s = t is { State: TutorialState.Running } ? t.Current : null;
            if (s == null) return;
            var agent = AgentState(t!);
            // the user's own words start (or go on with) the step's conversation; the answer comes into it
            if (!s.Ask(reason, text, J.Str(drawn, "image"), J.Arr(drawn, "strokes")?.Count ?? 0, agent == "listening",
                       Settings.Current.Text.HelpAgentIdle, DateTime.UtcNow))
            {
                // the card answers at once with what the overlay knows itself: the user is never left waiting on an
                // agent that is thinking, gone, or was never there; a hint from the agent replaces it
                s.Hint = LocalHint(s, agent);
                s.HintTitle = Settings.Current.Text.HelpTitle;
            }
            s.HighlightUntil = DateTime.UtcNow.AddSeconds(6); s.NextPing = default;
            s.Sketch = sketch is { Empty: false } ? sketch.Strokes.ToList() : null;
            s.SketchAt = DateTime.UtcNow;
            if (reason == "cant_find") { s.HighlightUntil = DateTime.UtcNow.AddSeconds(6); s.NextPing = default; }
            Native.GetCursorPos(out var cur);
            Events.Emit("help", new()
            {
                ["reason"] = reason, ["source"] = source, ["text"] = text, ["step"] = t!.Index, ["id"] = s.Id, ["title"] = s.Title,
                ["heard"] = agent == "listening",
                ["sketch"] = drawn,
                ["targets"] = new JsonArray(s.Targets.Select(m => (JsonNode)MarkJson(m)).ToArray()),
                ["issue"] = TargetIssue(s),
                ["blockingDialog"] = BlockingDialog(s),
                ["recentMisses"] = new JsonArray(s.Misses.Select(x => (JsonNode)x.DeepClone()).ToArray()),
                ["cursor"] = new JsonArray(cur.X, cur.Y),
                ["foreground"] = ForegroundInfo(),
                ["advice"] = reason switch
                {
                    "cant_find" => "targets are being highlighted for 6 s; consider screenshot(includeOverlay) to verify placement, then hint() or re-draw",
                    "other" when drawn != null => "the user described the problem in their own words (text) and circled the area they mean (sketch: " +
                        "bounds/strokes in screen pixels, the UIA element at its centre, and sketch.image — a PNG of that area with the circling, open it with Read); " +
                        "answer with hint(), fix the step, or ask via hint",
                    "other" => "the user described the problem in their own words (text); answer with hint(), fix the step, or ask via hint",
                    _ => "explain the step in simpler words with hint(text), or split it with append_steps/insertAt",
                },
            });
            _stepVersion++;
        }
    }

    /// <summary>The pencil sketch for the agent: where it is, what is under it, and a picture of it.</summary>
    private static JsonObject SketchJson(Sketch sk)
    {
        var b = sk.Bounds();
        var c = new PointF(b.X + b.Width / 2, b.Y + b.Height / 2);
        // offsets against the step's first target, so a misplaced mark can be moved to where the user points
        var anchor = _tut?.Current?.Targets.FirstOrDefault()?.Anchor;
        JsonObject at;
        try { at = PointInfo(c, anchor, out _); }
        catch (Exception ex) { at = new JsonObject { ["x"] = (int)c.X, ["y"] = (int)c.Y, ["error"] = ex.Message }; }
        return new JsonObject
        {
            ["bounds"] = J.RectJson(b),
            ["center"] = J.PtJson(c),
            ["strokes"] = new JsonArray(sk.Strokes.Select(s => (JsonNode)StrokeJson(s)).ToArray()),
            ["atCenter"] = at,
            ["image"] = sk.SaveImage(),
        };
    }

    private static JsonObject StrokeJson(PointF[] pts)
    {
        float l = pts.Min(p => p.X), t = pts.Min(p => p.Y), r = pts.Max(p => p.X), btm = pts.Max(p => p.Y);
        float size = Math.Max(r - l, btm - t);
        float gap = MathF.Sqrt((pts[0].X - pts[^1].X) * (pts[0].X - pts[^1].X) + (pts[0].Y - pts[^1].Y) * (pts[0].Y - pts[^1].Y));
        int step = Math.Max(1, (int)Math.Ceiling(pts.Length / 48.0));
        var kept = pts.Where((_, i) => i % step == 0 || i == pts.Length - 1);
        return new JsonObject
        {
            ["bounds"] = J.RectJson(RectangleF.FromLTRB(l, t, r, btm)),
            // a loop around something vs. a line / underline / pointer
            ["shape"] = size < 12 ? "dot" : gap < size * 0.35f ? "loop" : "line",
            ["from"] = J.PtJson(pts[0]), ["to"] = J.PtJson(pts[^1]),
            ["points"] = new JsonArray(kept.Select(p => (JsonNode)new JsonArray((int)p.X, (int)p.Y)).ToArray()),
        };
    }

    private static void AddSketchVisuals(List<PointF[]> strokes, Scene sc, List<RectangleF> avoid)
    {
        foreach (var pts in strokes.Where(p => p.Length > 0))
        {
            float k = Native.ScaleAt(pts[0]);
            var b = RectangleF.FromLTRB(pts.Min(p => p.X), pts.Min(p => p.Y), pts.Max(p => p.X), pts.Max(p => p.Y));
            sc.Prims.Add((new Prim { Kind = PrimKind.Stroke, Points = pts, Rect = b, Color = Palette.Accent, Width = 4 * k, Scale = k }, 1f));
            avoid.Add(b);
        }
    }

    private const double SketchShownSeconds = 6;

    /// <summary>The agent's answer on the card (cleared when the step changes).</summary>
    private static int _replyOn = -1;
    private static long _replyTick;

    public static JsonObject SetHint(JsonNode args)
    {
        lock (Sync)
        {
            var t = RequireOwned();
            if (J.Int(args, "expectIndex") is int e && e != t.Index)
            {
                // the user moved on before the answer came: an answer to their question still reaches them, in the
                // conversation of the step it is about (the card says where; going back there shows it). A hint
                // nobody asked for is stale on another step: refused, as before
                var past = e >= 0 && e < t.Steps.Count ? t.Steps[e] : null;
                var loc = Settings.Current.Text;
                if (past == null || !past.AnswerLate(J.Str(args, "text"), J.Str(args, "title"), DateTime.UtcNow, loc.CantFind, loc.DontGet))
                    throw new InvalidOperationException($"current step is {t.Index}, not {e}");
                past.Sketch = null;
                _replyOn = e;
                _replyTick = Environment.TickCount64;
                _stepVersion++;
                var r = TutorialJson();
                r["deliveredTo"] = e;
                r["note"] = $"the user is on step {t.Index} now: your answer waits in step {e}'s conversation, and the card tells them so";
                return r;
            }
            var s = t.Current ?? throw new InvalidOperationException("no current step");
            // the step has a conversation: the answer goes into it (the card's own hint, if any, is done with)
            s.Answer(J.Str(args, "text"), J.Str(args, "title"));
            s.Sketch = null;
            if (J.Bool(args, "highlight") == true) { s.HighlightUntil = DateTime.UtcNow.AddSeconds(J.Int(args, "seconds") ?? 6); s.NextPing = default; }
            _stepVersion++;
            return TutorialJson();
        }
    }

    // =========================================================== status

    public static JsonObject Status()
    {
        lock (Sync)
        {
            var o = new JsonObject
            {
                ["tutorial"] = TutorialJson(),
                ["marks"] = new JsonArray(Free.Select(m => (JsonNode)MarkJson(m)).ToArray()),
                ["virtualScreen"] = J.RectJson(Native.VirtualScreen()),
                ["foreground"] = ForegroundInfo(),
                ["card"] = CardRect is Rectangle cr ? J.RectJson(cr) : null,
                ["lastEventSeq"] = Events.LastSeq,
                ["autoplay"] = AutoplayJson(),
            };
            return o;
        }
    }

    private static JsonObject ForegroundInfo()
    {
        var fg = Native.GetForegroundWindow();
        int pid = fg == IntPtr.Zero ? 0 : Native.ProcessId(fg);
        return new JsonObject { ["hwnd"] = $"0x{fg.ToInt64():X}", ["title"] = Native.WindowTitle(fg), ["process"] = pid == 0 ? null : ProcName(pid) };
    }

    private static JsonObject TutorialJson()
    {
        var t = _tut;
        if (t == null) return new JsonObject { ["state"] = "none" };
        var o = new JsonObject
        {
            ["state"] = t.StateName, ["title"] = t.Title, ["index"] = t.Index, ["total"] = t.Steps.Count,
            ["app"] = t.Defaults.Process, ["completing"] = t.AdvanceAt != null, ["owner"] = OwnerLabel(t),
            ["savedAs"] = t.SavedAs,   // the library name: a lesson repaired on the way is saved back under it
        };
        // the plan's steps not written yet: what is left to fill, and where
        var later = new JsonArray(t.Steps.Select((x, k) => (x, k)).Where(p => p.x.Later != null && p.k >= t.Index)
            .Select(p => (JsonNode)new JsonObject { ["index"] = p.k, ["id"] = p.x.Id, ["title"] = p.x.Title, ["later"] = p.x.Later }).ToArray());
        if (later.Count > 0) o["later"] = later;
        var s = t.Current;
        if (s != null && t.Active)
            o["step"] = new JsonObject
            {
                ["id"] = s.Id, ["title"] = s.Title, ["text"] = s.Text, ["checking"] = s.Checking ? true : null,
                ["hint"] = s.Hint,   // what the card answers now (the agent's hint, or the overlay's own)
                ["issue"] = TargetIssue(s),   // what the card tells the user is wrong with the targets ("I can't see …")
                // a window in the way (step 0 before step 1, or a dialog mid-lesson): its close button when found
                ["dialog"] = BlockingDialogWindow(s) is { } dlg ? new JsonObject
                {
                    ["title"] = dlg.title, ["modal"] = dlg.modal, ["frame"] = J.RectJson(dlg.frame),
                    ["close"] = CloseSpot(dlg) is RectangleF cs ? J.RectJson(cs) : null,
                } : null,
                ["targets"] = new JsonArray(s.Targets.Select(m => (JsonNode)MarkJson(m)).ToArray()),
                ["until"] = new JsonArray(s.Until.Select(c => (JsonNode)c.ToJson()).ToArray()),
                ["undoDepth"] = s.History.Count,
            };
        if (t.Active)
            // who completed each step so far: the user, the autoplay, the agent (complete_step), or the app by itself
            o["completedBy"] = new JsonArray(t.Steps.Take(Math.Max(0, t.Index + (t.AdvanceAt != null ? 1 : 0))).Select(x => (JsonNode?)x.CompletedBy).ToArray());
        return o;
    }

    private static JsonObject MarkJson(Mark m)
    {
        var o = new JsonObject
        {
            // a clicked-away mark is resolved and on screen, but nothing is drawn for it: say so
            ["id"] = m.Id, ["name"] = m.Label, ["anchor"] = m.Anchor.Describe(), ["visibility"] = m.Dismissed && m.Visibility == "visible" ? "dismissed" : m.Visibility,
            ["dismissed"] = m.Dismissed, ["satisfied"] = m.Satisfied, ["hits"] = m.Hits,
        };
        if (m.ViaStandIn) o["via"] = "caption";   // UIA is slow: framed by its words until the element answers
        if (m.Check != null) o["check"] = new JsonObject { ["expr"] = m.Check.Expr, ["ok"] = m.CheckOk };
        if (m.Geo != null)
        {
            o["point"] = J.PtJson(m.Geo.A.P);
            o["center"] = J.PtJson(m.Geo.Center);
            // where a person clicks it: the middle of the target as drawn (the found text, the element, or its caption
            // while a slow element has not answered yet) — "point" is the anchor's origin (an element's top-left
            // corner) and "center" the middle of the whole mark with its label; an anchor at a spot (an offset,
            // another origin) is clicked at that spot
            var tb = m.Geo.TargetBounds;
            o["aim"] = J.PtJson(!m.Anchor.HasPoint && tb.Width > 0 && tb.Height > 0
                ? new PointF(tb.X + tb.Width / 2, tb.Y + tb.Height / 2) : m.Geo.A.P);
            if (m.Geo.A.Bounds is RectangleF b) o["anchorBounds"] = J.RectJson(b);
            o["bounds"] = J.RectJson(m.Geo.Bounds);
            // an arrow at the target is the way the hand goes (a G-move in Blender): its line, tail to tip, as drawn
            if (m.Geo.Prims.FirstOrDefault(p => p.Kind == PrimKind.Arrow) is Prim arrow)
                o["path"] = new JsonArray(arrow.ArrowLine().Select(q => (JsonNode)J.PtJson(q)).ToArray());
        }
        return o;
    }
}
