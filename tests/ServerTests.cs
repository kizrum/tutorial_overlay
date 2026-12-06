using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

namespace TutorialOverlay.Tests;

// The server around the lesson: events, files, the client lease, tool annotations.

public static class EventTests
{
    public static void TestSinceAndGap()
    {
        Events.ResetForTests();
        for (int i = 0; i < 5; i++) Events.Emit("t", new JsonObject { ["i"] = i });
        var got = Events.Since(2, out bool gap);
        A.Eq(3, got.Count, "after seq 2");
        A.Check(!gap, "no gap");
        got = Events.Since(0, out gap, max: 2);
        A.Eq(2, got.Count, "limited");
        A.Eq(5L, (long)got[^1]["seq"]!, "newest kept");
        A.Check(gap, "gap when limited");
    }

    public static void TestGapWhenOlderThanTheRing()
    {
        Events.ResetForTests();
        for (int i = 0; i < 1005; i++) Events.Emit("t");
        Events.Since(0, out bool gap, max: 2000);
        A.Check(gap, "the first events fell out of the buffer");
        Events.Since(1004, out gap);
        A.Check(!gap, "recent ones are all there");
    }

    private static (List<JsonObject> list, bool gap) Wait(long since, int ms, string? wake) =>
        Events.WaitSince(since, ms, System.Threading.CancellationToken.None, Events.WakeSet(wake == null ? null : JsonValue.Create(wake)))
              .GetAwaiter().GetResult();

    public static void TestWakeOnDecisionsBringsTheRestAlong()
    {
        Events.ResetForTests();
        Events.Emit("hit"); Events.Emit("step_completed"); Events.Emit("step_started");
        var task = Events.WaitSince(0, 5000, System.Threading.CancellationToken.None, Events.WakeSet(JsonValue.Create("decisions")));
        System.Threading.Thread.Sleep(150);
        A.Check(!task.IsCompleted, "the overlay's own progress does not end the poll");
        Events.Emit("help", new JsonObject { ["reason"] = "cant_find" });
        A.Check(task.Wait(2000), "help ends it at once");
        var (list, gap) = task.Result;
        A.Eq(4, list.Count, "the events before help come along");
        A.Eq("hit", (string?)list[0]["event"], "in order");
        A.Eq("help", (string?)list[^1]["event"], "help last");
        A.Check(!gap, "no gap");
    }

    public static void TestWakeTimeoutReturnsWhatCame()
    {
        Events.ResetForTests();
        Events.Emit("step_started");
        var (list, _) = Wait(0, 300, "decisions");
        A.Eq(1, list.Count, "at the timeout, the events that did not wake it");
        var (none, _) = Wait(1, 200, "decisions");
        A.Eq(0, none.Count, "nothing new: empty");
    }

    public static void TestWakeWithoutFilterIsTheOldPoll()
    {
        Events.ResetForTests();
        Events.Emit("step_started");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var (list, _) = Wait(0, 5000, null);
        A.Check(sw.ElapsedMilliseconds < 1000 && list.Count == 1, "any event ends it");
        (list, _) = Wait(0, 5000, "all");
        A.Eq(1, list.Count, "'all' too");
    }

    public static void TestWakeSetNames()
    {
        var s = Events.WakeSet(JsonValue.Create("decisions, step_completed"))!;
        A.Check(s.Contains("help") && s.Contains("target_not_found") && s.Contains("step_completed"), "decisions plus a name");
        A.Check(!s.Contains("hit"), "not hit");
        A.Check(Events.WakeSet(null) == null && Events.WakeSet(JsonValue.Create("")) == null, "nothing: no filter");
        foreach (var must in new[] { "help", "continue_requested", "button", "outro", "target_not_found", "no_effect", "miss", "tutorial_waiting", "tutorial_finished", "tutorial_stopped" })
            A.Check(Events.Decisions.Contains(must), must + " wakes the agent");
    }

    public static void TestWakeReturnsBeforeEventsFallOut()
    {
        Events.ResetForTests();
        var task = Events.WaitSince(0, 5000, System.Threading.CancellationToken.None, Events.WakeSet(JsonValue.Create("decisions")));
        for (int i = 0; i < 205; i++) Events.Emit("window_opened");
        A.Check(task.Wait(2000), "a pile of progress events ends the poll");
        var (list, gap) = task.Result;
        A.Check(!gap && list.Count >= 200 && (long)list[0]["seq"]! == 1, $"none of them cut off ({list.Count}, gap {gap})");
    }

    public static void TestEmitMovesFields()
    {
        Events.ResetForTests();
        var data = new JsonObject { ["a"] = 1 };
        Events.Emit("t", data);
        A.Eq(0, data.Count, "fields moved into the event");
        A.Eq(1, J.Int(Events.Since(0)[0], "a"), "event has the field");
    }
}

public static class FileTests
{
    public static void TestWriteAtomicCreatesAndReplaces()
    {
        var dir = Path.Combine(Path.GetTempPath(), "to-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            var f = Path.Combine(dir, "sub", "x.json");
            Files.WriteAtomic(f, "one");
            A.Eq("one", File.ReadAllText(f), "created (with its folder)");
            Files.WriteAtomic(f, "two");
            A.Eq("two", File.ReadAllText(f), "replaced");
            A.Eq(1, Directory.GetFiles(Path.Combine(dir, "sub")).Length, "no temporary file left");
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    public static void TestPruneKeepsNewest()
    {
        var dir = Path.Combine(Path.GetTempPath(), "to-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            for (int i = 0; i < 5; i++)
            {
                var f = Path.Combine(dir, $"sketch-{i}.png");
                File.WriteAllText(f, "");
                File.SetLastWriteTimeUtc(f, DateTime.UtcNow.AddMinutes(-i));
            }
            var old = Path.Combine(dir, "sketch-old.png");
            File.WriteAllText(old, "");
            File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-30));
            File.WriteAllText(Path.Combine(dir, "other.txt"), "");
            A.Eq(3, Files.Prune(dir, "sketch-*.png", 3, TimeSpan.FromDays(14)), "two over the limit and one too old");
            A.Check(File.Exists(Path.Combine(dir, "sketch-0.png")) && !File.Exists(old), "newest kept, old removed");
            A.Check(File.Exists(Path.Combine(dir, "other.txt")), "other files untouched");
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}

public static class EventRestartTests
{
    public static void TestSinceFromBeforeARestart()
    {
        Events.ResetForTests();
        Events.Emit("ready");
        var got = Events.Since(500, out bool gap);
        A.Eq(1, got.Count, "everything there is");
        A.Check(gap, "flagged");
        var (list, gap2) = Events.WaitSince(500, 5000, System.Threading.CancellationToken.None).GetAwaiter().GetResult();
        A.Eq(1, list.Count, "long-poll returns at once instead of waiting");
        A.Check(gap2, "flagged too");
    }
}

public static class LeaseTests
{
    private sealed class Clock { public DateTime Now = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc); }

    public static void TestOneClientAtATime()
    {
        var c = new Clock();
        var l = new ClientLease(() => c.Now);
        A.Check(l.TryUse("a", out _), "first agent takes the server");
        A.Check(!l.TryUse("b", out var busy) && busy!.Contains("another agent"), "second agent is refused");
        A.Check(l.TryUse("a", out _), "the holder keeps using it");
        A.Eq("a", l.Holder, "holder");
    }

    public static void TestReleaseLetsTheNextOneIn()
    {
        var l = new ClientLease();
        l.TryUse("a", out _);
        A.Check(!l.Release("b", "x"), "only the holder can release");
        A.Check(l.Release("a", "session ended"), "holder releases");
        A.Check(l.TryUse("b", out _), "next agent gets it");
    }

    public static void TestSilentHolderExpires()
    {
        var c = new Clock();
        var l = new ClientLease(() => c.Now);
        l.TryUse("a", out _);
        c.Now += ClientLease.IdleTimeout - TimeSpan.FromSeconds(1);
        A.Check(!l.TryUse("b", out _), "still within the idle time");
        c.Now += TimeSpan.FromSeconds(2);
        A.Check(l.TryUse("b", out _), "silent holder expired");
    }

    public static void TestHolderWithATutorialKeptLonger()
    {
        var c = new Clock();
        var l = new ClientLease(() => c.Now) { HolderHasTutorial = s => s == "a" };
        l.TryUse("a", out _);
        c.Now += ClientLease.IdleTimeout + TimeSpan.FromMinutes(1);
        A.Check(!l.TryUse("b", out _), "the user is still on a's tutorial");
        c.Now += ClientLease.TutorialTimeout;
        A.Check(l.TryUse("b", out _), "but not forever");
    }

    public static void TestOpenStreamKeepsTheHolder()
    {
        var c = new Clock();
        var l = new ClientLease(() => c.Now);
        l.TryUse("a", out _);
        l.StreamOpened("a");
        c.Now += ClientLease.TutorialTimeout + TimeSpan.FromHours(1);
        A.Check(!l.TryUse("b", out _), "a quiet agent whose client is still connected keeps the server");
        A.Check(!l.ReleaseIfDisconnected("a", "x"), "not released while its stream is open");
    }

    public static void TestSilentConnectedHolderHandsOverToOneWhoWaits()
    {
        var c = new Clock();
        var log = new List<string>();
        var l = new ClientLease(() => c.Now);
        l.Changed += (now, was, why) => log.Add($"{now ?? "-"}<{was ?? "-"}:{why}");
        l.TryUse("a", out _);
        l.StreamOpened("a");
        c.Now += ClientLease.HandOverAfter - TimeSpan.FromSeconds(5);
        A.Check(!l.TryUse("b", out _), "a was heard from 85 s ago: still its");
        c.Now += TimeSpan.FromSeconds(4);
        A.Check(!l.TryUse("b", out _), "89 s");
        c.Now += TimeSpan.FromSeconds(2);
        A.Check(l.TryUse("b", out _), "91 s silent while b waits: b gets it");
        A.Check(log.Contains("-<a:holder went silent"), string.Join("|", log));
    }

    public static void TestSilentHolderWithATutorialIsNotHandedOver()
    {
        var c = new Clock();
        var l = new ClientLease(() => c.Now) { HolderHasTutorial = s => s == "a" };
        l.TryUse("a", out _);
        l.StreamOpened("a");
        c.Now += TimeSpan.FromMinutes(10);
        A.Check(!l.TryUse("b", out _), "first ask");
        c.Now += TimeSpan.FromSeconds(1);
        A.Check(!l.TryUse("b", out _), "the user is on a's tutorial: a keeps it");
    }

    public static void TestNobodyWaitingKeepsAQuietHolder()
    {
        var c = new Clock();
        var l = new ClientLease(() => c.Now);
        l.TryUse("a", out _);
        l.StreamOpened("a");
        c.Now += TimeSpan.FromMinutes(10);
        A.Check(!l.TryUse("b", out _), "b's first ask after a long quiet: nobody was waiting, a keeps it");
        A.Eq("a", l.Holder, "holder");
    }

    public static void TestClosedStreamFreesTheServer()
    {
        var l = new ClientLease();
        l.TryUse("a", out _);
        l.StreamOpened("a");
        l.StreamOpened("a");
        l.StreamClosed("a");
        A.Check(l.HasStream("a"), "one of two streams still open");
        l.StreamClosed("a");
        A.Check(l.ReleaseIfDisconnected("a", "client disconnected"), "last stream closed: released");
        A.Check(l.TryUse("b", out _), "next agent gets it at once");
    }

    public static void TestReconnectWithinGraceKeepsIt()
    {
        var l = new ClientLease();
        l.TryUse("a", out _);
        l.StreamOpened("a");
        l.StreamClosed("a");
        l.StreamOpened("a");          // reconnected before the grace check
        A.Check(!l.ReleaseIfDisconnected("a", "client disconnected"), "kept");
        A.Eq("a", l.Holder, "holder");
    }

    public static void TestChangeEvents()
    {
        var log = new List<string>();
        var l = new ClientLease();
        l.Changed += (now, was, why) => log.Add($"{now ?? "-"}<{was ?? "-"}:{why}");
        l.TryUse("a", out _);
        l.TryUse("b", out _);
        l.Release("a", "session ended");
        A.Eq("a<-:first request|-<a:session ended", string.Join("|", log), "events");
    }
}

public static class ToolAnnotationTests
{
    /// <summary>Plugin directories flag tools without a title and a read-only or destructive hint.</summary>
    public static void TestEveryToolIsAnnotated()
    {
        var tools = TutorialOverlay.Tools.List();
        A.Check(tools.Count > 0, "tools listed");
        foreach (var t in tools)
        {
            var name = J.Str(t, "name")!;
            var ann = t!["annotations"];
            A.Check(!string.IsNullOrWhiteSpace(J.Str(t, "title")), name + ": title");
            A.Check(ann?["readOnlyHint"] != null, name + ": readOnlyHint");
            if (ann!["readOnlyHint"]!.GetValue<bool>() == false) A.Check(ann["destructiveHint"] != null, name + ": destructiveHint");
            A.Eq(false, ann["openWorldHint"]!.GetValue<bool>(), name + ": local only");
        }
    }

    public static void TestOnlyLibraryChangesAreDestructive()
    {
        var destructive = TutorialOverlay.Tools.List()
            .Where(t => t!["annotations"]!["destructiveHint"]?.GetValue<bool>() == true)
            .Select(t => J.Str(t, "name")).OrderBy(n => n).ToArray();
        A.Eq("delete_tutorial,save_tutorial", string.Join(",", destructive), "destructive tools");
        foreach (var n in new[] { "status", "describe", "screenshot", "find_text", "events", "list_tutorials" })
            A.Check(TutorialOverlay.Tools.List().First(t => J.Str(t, "name") == n)!["annotations"]!["readOnlyHint"]!.GetValue<bool>(), n + " read-only");
    }
}
