using System.Runtime.InteropServices;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;

namespace TutorialOverlay.Tests;

/// <summary>
/// The card, pressed as a person presses it: its buttons where the card draws them (status "cardControls"), and its
/// hotkeys. Each press is checked by what the lesson does next — the step it is on, the help it opens, the autoplay
/// that does a step. Whatever does not follow is an anomaly of that step.
/// </summary>
internal static partial class Autopilot
{
    private const uint VK_LEFT = 0x25, VK_DOWN = 0x28;

    /// <summary>The card's controls on screen now: id → (rect, enabled).</summary>
    private static Dictionary<string, (Rectangle r, bool enabled)> CardControls(Mcp mcp)
    {
        var st = mcp.Call("status", new JsonObject { ["journal"] = 1e15 }).Json;
        var d = new Dictionary<string, (Rectangle, bool)>();
        foreach (var c in J.Items(J.Get(st, "cardControls")))
            if (J.Str(c, "id") is string id && J.Get(c, "rect") is JsonArray a && a.Count == 4)
                d[id] = (new Rectangle((int)(J.AsNum(a[0]) ?? 0), (int)(J.AsNum(a[1]) ?? 0), (int)(J.AsNum(a[2]) ?? 0), (int)(J.AsNum(a[3]) ?? 0)),
                         J.Get(c, "enabled")?.GetValue<bool>() != false);
        return d;
    }

    private static int LessonIndex(Mcp mcp) =>
        (int)(J.Num(J.Get(mcp.Call("status", new JsonObject()).Json, "tutorial"), "index") ?? -1);

    /// <summary>Waits until the lesson is on step <paramref name="want"/>; false if it is not within ms.</summary>
    private static bool WaitIndex(Mcp mcp, int want, int ms)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms)
        {
            if (LessonIndex(mcp) == want) return true;
            Thread.Sleep(120);
        }
        return false;
    }

    /// <summary>Waits for a card control to be there (it may take a frame or two to show); null if it is not.</summary>
    private static (Rectangle r, bool enabled)? WaitControl(Mcp mcp, string id, int ms = 2500, bool gone = false)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms)
        {
            var cs = CardControls(mcp);
            bool has = cs.TryGetValue(id, out var c);
            if (gone ? !has : has) return gone ? (Rectangle.Empty, true) : c;
            Thread.Sleep(120);
        }
        return null;
    }

    /// <summary>Presses a card control as a person: the hand goes there, a look, a click. False if it is not shown.</summary>
    private static bool PressCard(Mcp mcp, string id, StepResult r)
    {
        if (WaitControl(mcp, id) is not { } c) { r.Warnings.Add($"card: no \"{id}\" on the card"); return false; }
        // a person looks, then presses: the button stood still a moment. A card that changed its layout under the
        // hand (a box found over the target a second into the step) moved Help away just as it was pressed
        var still = Stopwatch.StartNew();
        while (still.ElapsedMilliseconds < 3000)
        {
            Thread.Sleep(400);
            if (CardControls(mcp).TryGetValue(id, out var again) && again.r == c.r) break;
            if (WaitControl(mcp, id) is not { } moved) { r.Warnings.Add($"card: \"{id}\" went from the card"); return false; }
            c = moved;
        }
        if (!c.enabled) { r.Warnings.Add($"card: \"{id}\" is greyed out"); return false; }
        int x = c.r.X + c.r.Width / 2, y = c.r.Y + c.r.Height / 2;
        Obs?.Note($"card: press \"{id}\" at {x},{y}");
        Input.Hover(x, y);
        Thread.Sleep(120);
        // the press must land on the card. Windows' own notice ("New notification", bottom right) came up over the
        // card; pressed, it brought VS Code forward and the autoplay never started. A person waits for it to go
        var covered = Stopwatch.StartNew();
        string? cover = null;
        // (the pointer moved off it meanwhile: Windows keeps a hovered notice up)
        bool away = false;
        while ((cover = NotTheCard(x, y)) != null && covered.ElapsedMilliseconds < 8000)
        {
            if (!away) { Input.Hover(Math.Max(10, x - 600), Math.Max(10, y - 500)); away = true; }
            Thread.Sleep(250);
        }
        if (away) { Input.Hover(x, y); Thread.Sleep(150); }
        if (covered.ElapsedMilliseconds > 300)
            Obs?.Note(cover == null ? $"card: \"{id}\" was covered by another window for {covered.ElapsedMilliseconds} ms; pressed once it went"
                                    : $"card: \"{id}\" still covered by {cover} after 8 s; pressed anyway");
        if (cover != null) r.Warnings.Add($"card: \"{id}\" covered by {cover}");
        Input.Click(x, y);
        return true;
    }

    /// <summary>What other window is under the point, or null when it is the card (the overlay's own).</summary>
    private static string? NotTheCard(int x, int y)
    {
        var under = WindowFromPoint(new POINT { X = x, Y = y });
        var root = under == IntPtr.Zero ? IntPtr.Zero : GetAncestor(under, 2);
        GetWindowThreadProcessId(root, out var upid);
        string who = upid == 0 ? "nothing" : SafeProcessName((int)upid);
        return who.Contains("tutorial", StringComparison.OrdinalIgnoreCase) ? null : $"{who} \"{Title(root)}\"";
    }

    private static string SafeProcessName(int pid) { try { return Process.GetProcessById(pid).ProcessName; } catch { return "?"; } }
    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(POINT p);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr h, uint flags);

    /// <summary>
    /// cardTour: on this step, before acting, the robot goes round the card as a curious person does — opens the
    /// "why", goes back a step and forward again with the card's buttons and with its hotkeys, opens Help and cancels
    /// it. The lesson must end up on the same step, with its mark (the observer checks the frames meanwhile).
    /// </summary>
    private static void CardTour(Mcp mcp, int index, StepResult r)
    {
        Obs?.Note($"card tour on step {index + 1}");
        void Expect(int want, string after)
        {
            if (!WaitIndex(mcp, want, 4000))
                Obs?.Anomaly(index, $"after {after} the lesson is on step {LessonIndex(mcp) + 1}, not {want + 1}");
            Thread.Sleep(SettleMs);
        }

        // the "why" opens and closes
        if (CardControls(mcp).ContainsKey("why"))
        {
            var before = CardControls(mcp);
            PressCard(mcp, "why", r);
            Thread.Sleep(600);
            var open = CardControls(mcp);
            if (open.TryGetValue("why", out var w1) && before.TryGetValue("why", out var w0) && w1.r == w0.r && open.Count == before.Count
                && open.Values.Select(v => v.r).SequenceEqual(before.Values.Select(v => v.r)))
                r.Warnings.Add("card: the why row did not change the card");
            PressCard(mcp, "why", r);
            Thread.Sleep(400);
        }
        if (index > 0)
        {
            // back and forward with the card's own buttons
            if (PressCard(mcp, "back", r)) Expect(index - 1, "the card's ← (back)");
            if (PressCard(mcp, "skip", r)) Expect(index, "the card's skip");
            // and with the hotkeys
            Input.Chord(Native.MOD_CONTROL | Native.MOD_ALT, VK_LEFT);
            Expect(index - 1, "Ctrl+Alt+←");
            Input.Chord(Native.MOD_CONTROL | Native.MOD_ALT, VK_DOWN);
            Expect(index, "Ctrl+Alt+↓");
        }
        // Help opens its choices, Cancel closes them
        if (PressCard(mcp, "help", r))
        {
            if (WaitControl(mcp, "help_cancel") == null)
                Obs?.Anomaly(index, "Help on the card opened no choices (the card shows: " + string.Join(", ", CardControls(mcp).Keys) + ")");
            else
            {
                PressCard(mcp, "help_cancel", r);
                if (WaitControl(mcp, "help_cancel", gone: true) == null) Obs?.Anomaly(index, "Cancel did not close the card's help choices");
            }
        }
        r.Action += " · card tour";
        Obs?.Note("card tour done");
    }

    /// <summary>
    /// showMe: the robot does not do this step itself — it presses "Show me" on the card and the autoplay does it.
    /// True when the step was done that way (the robot then goes on to the next one).
    /// </summary>
    private static bool ShowMe(Mcp mcp, int index, StepResult r)
    {
        if (!PressCard(mcp, "auto_step", r)) return false;
        // the first use asks to confirm what the autoplay does
        if (WaitControl(mcp, "auto_go", 1500) != null) PressCard(mcp, "auto_go", r);
        var sw = Stopwatch.StartNew();
        var raiser = new Raiser();
        while (sw.ElapsedMilliseconds < StepTimeoutMs)
        {
            // the person's own hands paused the run: this wait stops with it (it failed while they typed elsewhere)
            HoldWhilePaused(sw);
            var tut = J.Get(mcp.Call("status", new JsonObject()).Json, "tutorial");
            raiser.Check(tut, index);
            // the robot raised the app and the autoplay took it for a hand: "Continue", as a person would
            if (raiser.JustRaised && J.Str(J.Get(mcp.Call("status", new JsonObject()).Json, "autoplay"), "state") == "paused"
                && WaitControl(mcp, "auto_resume", 500) != null)
            {
                raiser.RaisedAt = -1;
                PressCard(mcp, "auto_resume", r);
            }
            if (Past(tut, index))
            {
                r.Action += " · Show me (the autoplay did it)";
                Obs?.Note($"Show me: the autoplay did step {index + 1} in {sw.ElapsedMilliseconds} ms");
                return true;
            }
            Thread.Sleep(150);
        }
        Obs?.Anomaly(index, $"Show me was pressed, but the step was not done in {StepTimeoutMs / 1000} s");
        return false;
    }

    /// <summary>closeAtEnd: on the last step the robot closes the lesson with the card's ✕: the lesson must stop.</summary>
    private static void CloseWithCross(Mcp mcp, int index, StepResult r)
    {
        if (!PressCard(mcp, "close", r)) return;
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 4000)
        {
            var state = J.Str(J.Get(mcp.Call("status", new JsonObject()).Json, "tutorial"), "state");
            if (state is null or "stopped" or "done" or "idle") { r.Action += " · closed with ✕"; Obs?.Note($"the card's ✕ stopped the lesson ({state ?? "none"})"); return; }
            Thread.Sleep(150);
        }
        Obs?.Anomaly(index, "the card's ✕ did not stop the lesson");
    }

    /// <summary>
    /// replaceStep: the robot, as the agent, replaces this step's target (retarget: the same anchor, a new name and
    /// title, as an agent does after the user said the step was wrong). The card must show the new title, the mark
    /// must find its target again; then the robot does the step as usual.
    /// </summary>
    private static void ReplaceStep(Mcp mcp, int index, JsonObject step, StepResult r)
    {
        var target = J.Items(J.Get(step, "targets")).FirstOrDefault();
        if (J.Get(target, "anchor") is not JsonNode anchor) { r.Warnings.Add("replaceStep: the step has no target to replace"); return; }
        string title = "Replaced: " + (J.Str(step, "title") ?? $"step {index + 1}");
        var ans = mcp.Call("retarget", new JsonObject
        {
            ["step"] = index, ["target"] = "0", ["anchor"] = anchor.DeepClone(),
            ["label"] = J.Str(target, "name") ?? J.Str(target, "label"), ["title"] = title,
        });
        if (ans.IsError) { Obs?.Anomaly(index, "retarget was refused: " + Short(ans.Text, 160)); return; }
        Obs?.Note($"the agent replaced the step's target: \"{title}\"");
        var sw = Stopwatch.StartNew();
        bool titled = false, shown = false;
        while (sw.ElapsedMilliseconds < 6000 && !(titled && shown))
        {
            var st = J.Get(J.Get(mcp.Call("status", new JsonObject()).Json, "tutorial"), "step");
            titled = J.Str(st, "title") == title;
            shown = J.Items(J.Get(st, "targets")).Any(t => J.Str(t, "visibility") == "visible");
            Thread.Sleep(150);
        }
        if (!titled) Obs?.Anomaly(index, "after retarget the card does not show the new title");
        if (!shown) Obs?.Anomaly(index, "after retarget the step's mark did not find its target again");
        r.Action += " · replaced by the agent";
    }
}

