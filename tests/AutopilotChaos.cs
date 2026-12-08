using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;

namespace TutorialOverlay.Tests;

/// <summary>
/// --chaos [seed]: before some steps the robot does what a person does by the way — goes back a step or two and
/// forward again, leaves the app alone for a while, minimises it and comes back, clicks the window's title bar
/// instead of the target, or (a zoo app) opens the app's own box over the target (F8). The lesson must carry on:
/// the same step, its mark back where it belongs (the observer checks the frames all along), the box asked to be
/// closed. The seed is printed: the same seed plays the same disturbances on the same steps.
/// </summary>
internal static partial class Autopilot
{
    internal static Random? Chaos;
    internal static int ChaosSeed;
    // the case's app, for the disturbances (set by RunCase)
    private static string? _caseProcess, _caseWindow;
    private static bool _caseZoo;

    private static IntPtr AppWindow()
    {
        IntPtr h = IntPtr.Zero;
        if (_caseWindow != null)
            h = Process.GetProcesses().Where(p => { try { return p.MainWindowHandle != IntPtr.Zero && p.MainWindowTitle.Contains(_caseWindow, StringComparison.OrdinalIgnoreCase); } catch { return false; } })
                .Select(p => p.MainWindowHandle).FirstOrDefault();
        if (h == IntPtr.Zero && _caseProcess != null)
            h = Process.GetProcessesByName(_caseProcess).Select(p => p.MainWindowHandle).FirstOrDefault(x => x != IntPtr.Zero);
        return h;
    }

    /// <summary>The centre of the step's first visible target, waited for up to <paramref name="ms"/>; null if none shows.</summary>
    private static (int, int)? VisibleTarget(Mcp mcp, int ms)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            var st = mcp.Call("status", new JsonObject()).Json;
            if (Center(J.Items(J.Get(J.Get(J.Get(st, "tutorial"), "step"), "targets")).FirstOrDefault(t => J.Str(t, "visibility") == "visible")) is { } c) return c;
            if (sw.ElapsedMilliseconds >= ms) return null;
            Thread.Sleep(150);
        }
    }

    private static bool TargetSeen(Mcp mcp, int ms) => VisibleTarget(mcp, ms) != null;

    /// <summary>The foreground window when it is the case's app's; else its main window.</summary>
    private static IntPtr ForegroundOfApp()
    {
        var fg = Native.GetForegroundWindow();
        if (fg != IntPtr.Zero && _caseProcess != null && Native.ProcessId(fg) is int pid && pid != 0)
        {
            try { if (string.Equals(Process.GetProcessById(pid).ProcessName, _caseProcess, StringComparison.OrdinalIgnoreCase)) return fg; }
            catch { }
        }
        return AppWindow();
    }

    /// <summary>The step's targets are in the app's main window (not in a menu or a box a step opened, which any
    /// key or click of a disturbance would close).</summary>
    private static bool TargetsInMain(JsonNode? status) =>
        J.Items(J.Get(J.Get(J.Get(status, "tutorial"), "step"), "targets")).All(t => J.Get(t, "in") is null || J.Str(t, "in") == "main");

    private const int HTCAPTION = 2;

    private static void Disturb(Mcp mcp, int index, JsonNode? step, StepResult r, string? force = null)
    {
        if (force == null && (Chaos is null || index == 0)) return;
        // the draw happens on every step, so a seed plays the same whatever the steps
        var rng = Chaos ?? new Random(index);
        double roll = rng.NextDouble();
        int pick = rng.Next(1000), n = 1 + rng.Next(2), idleMs = 5000 + rng.Next(4000);
        if (force == null && roll > 0.4) return;
        // not on a step inside a menu a step opened (any key or click closes it, and the step's target with it), nor
        // on a step without a target (a key the app waits for: a click elsewhere ends what it waits in)
        if (J.Get(step, "inMenu")?.GetValue<bool>() == true || !J.Items(J.Get(step, "targets")).Any()) return;
        var status = WaitForStep(mcp, index, 8000);
        if (status == null || !TargetsInMain(status)) return;
        Thread.Sleep(SettleMs);
        var kinds = new List<string> { "back", "idle", "minimise", "miss" };
        // the box over the target (a zoo app's own, F8): the overlay must see what covers it and mark its close
        // Not over a target named like the box's own words: a lesson that names "Notice" by its text finds the box's
        // title as well as the button, and the two cannot be told apart by any means a lesson has
        var noticeWords = new[] { "Notice", "Something happened", "Close" };
        bool sameWords = J.Items(J.Get(step, "targets")).Any(t => noticeWords.Contains(J.Str(t, "name") ?? J.Str(J.Get(J.Get(t, "anchor"), "find"), "text"), StringComparer.OrdinalIgnoreCase));
        if (_caseZoo && !sameWords) kinds.Add("cover");
        string kind = force ?? kinds[pick % kinds.Count];
        void Say(string what)
        {
            Console.WriteLine($"      step {index + 1}: disturbance (seed {ChaosSeed}): {what}");
            Obs?.Note($"disturbance: {what}");
            r.Warnings.Add("disturbance: " + what);
        }
        void Back(string after)
        {
            if (!WaitIndex(mcp, index, 6000))
                Obs?.Anomaly(index, $"after {after} the lesson is on step {LessonIndex(mcp) + 1}, not {index + 1}");
            Thread.Sleep(SettleMs);
        }
        switch (kind)
        {
            case "back":
                n = Math.Min(n, index);
                Say($"back {n} step(s) with Ctrl+Alt+←, then forward with Ctrl+Alt+↓");
                for (int k = 1; k <= n; k++)
                {
                    Input.Chord(Native.MOD_CONTROL | Native.MOD_ALT, VK_LEFT);
                    if (!WaitIndex(mcp, index - k, 4000)) { Obs?.Anomaly(index, $"Ctrl+Alt+← did not go back to step {index - k + 1}"); break; }
                    Thread.Sleep(SettleMs);
                }
                while (LessonIndex(mcp) is int at && at >= 0 && at < index)
                {
                    Input.Chord(Native.MOD_CONTROL | Native.MOD_ALT, VK_DOWN);
                    if (!WaitIndex(mcp, at + 1, 4000)) break;
                    Thread.Sleep(SettleMs);
                }
                Back("going back and forward");
                break;
            case "idle":
                Say($"the hands off for {idleMs / 1000.0:0.0} s");
                Thread.Sleep(idleMs);
                if (LessonIndex(mcp) != index) Obs?.Anomaly(index, $"while nobody touched anything the lesson moved to step {LessonIndex(mcp) + 1}");
                break;
            case "minimise":
            {
                // the window the person is in (Steam's settings are a window of their own): minimised and brought back
                // itself — restoring the app's main window left the settings down, and the lesson rightly lost its target
                // a window that has shown what it holds: Steam's settings, minimised while still loading, came
                // back black for good — no person minimises a window before it has even drawn
                if (!TargetSeen(mcp, 6000)) { Obs?.Note("minimise: the target was never seen, the window left alone"); return; }
                // nor while it is still loading: Steam's settings read their captions at once, but their UI Automation
                // stays slow for seconds — minimised then, the window came back black or deaf to clicks
                var loading = Stopwatch.StartNew();
                while (Obs?.AppStillLoading() == true && loading.ElapsedMilliseconds < 10000) Thread.Sleep(250);
                if (Obs?.AppStillLoading() == true) { Obs?.Note("minimise: the app still loading after 10 s, the window left alone"); return; }
                var h = ForegroundOfApp();
                if (h == IntPtr.Zero) return;
                Say("the app minimised for 2 s, then back");
                // as a person does it: the title bar's "_" and the taskbar send WM_SYSCOMMAND — a bare ShowWindow
                // skipped what Steam's settings window (SDL + Chromium) repaints on, and it came back black
                PostMessage(h, 0x0112, (IntPtr)0xF020, IntPtr.Zero);    // SC_MINIMIZE
                Thread.Sleep(2000);
                var hidden = mcp.Call("status", new JsonObject()).Json;
                if (J.Items(J.Get(J.Get(J.Get(hidden, "tutorial"), "step"), "targets")).Any(t => J.Str(t, "visibility") == "visible"))
                    Obs?.Anomaly(index, "the app is minimised, but a mark is still shown");
                PostMessage(h, 0x0112, (IntPtr)0xF120, IntPtr.Zero);    // SC_RESTORE
                Thread.Sleep(200);
                TapForFocus();
                Native.SetForegroundWindow(h);
                Thread.Sleep(1500);
                Back("minimising the app");
                break;
            }
            case "miss":
            {
                var h = AppWindow();
                if (h == IntPtr.Zero || !Native.GetWindowRect(h, out var wr)) return;
                // a bare spot of the title bar, as Windows itself names it: two thirds across a narrow window
                // (Calculator) is its "_" button, and the "miss" minimised the app instead
                int w = wr.Right - wr.Left, y = wr.Top + 14, x = wr.Left + w * 2 / 3;
                while (x > wr.Left + w / 4 && DialogClose.HitTest(h, x, y) != HTCAPTION) x -= 8;
                if (DialogClose.HitTest(h, x, y) != HTCAPTION) { Obs?.Note($"miss: no bare title bar found at y {y}, no click"); return; }
                Say($"a click on the title bar at {x},{y}, not on the target");
                Input.Click(x, y);
                Thread.Sleep(800);
                Back("a click beside the target");
                break;
            }
            case "cover":
            {
                // the target seen first (the step may have just begun)
                if (VisibleTarget(mcp, 4000) is not (int tx, int ty)) { Obs?.Note("cover: the target was never seen, no box opened"); return; }
                Say("the app's notice box opened over the target (F8)");
                Input.Hover(tx, ty);
                Thread.Sleep(300);
                Input.Chord(0, 0x77);      // F8
                Thread.Sleep(1000);
                // the step goes on: the robot's step finds the target covered and closes the box by its marked close
                break;
            }
        }
    }
}
