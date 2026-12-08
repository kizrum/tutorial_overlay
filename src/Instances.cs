using System;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Threading;

namespace TutorialOverlay;

/// <summary>
/// The one server of this user: where it listens (server.json) and a polite "quit" signal (a named event), so
/// `--stop` closes it the normal way — with its tray icon removed. A process that is killed instead leaves a dead
/// icon in the tray until the mouse passes over it, and its server.json behind (removed on the next start).
/// </summary>
internal static class Instances
{
    public sealed record Info(int Port, int Pid, string? Version);

    public static string File => Path.Combine(Files.AppDir, "server.json");

    /// <summary>
    /// lesson.json: the running lesson as seen from outside the MCP connection (no key, no lease). The plugin's Stop
    /// hook reads it to keep the agent that runs a lesson from ending its turn while the user is in it.
    /// </summary>
    public static string LessonFile => Path.Combine(Files.AppDir, "lesson.json");

    private static string _lessonWritten = "";

    /// <summary>Writes lesson.json when what it says has changed (called from the UI tick, outside the engine lock).</summary>
    public static void WriteLesson(JsonObject lesson)
    {
        var text = lesson.ToJsonString();
        if (text == _lessonWritten) return;
        try
        {
            var tmp = LessonFile + ".tmp";
            System.IO.File.WriteAllText(tmp, text);
            System.IO.File.Move(tmp, LessonFile, true);
            _lessonWritten = text;
        }
        catch (Exception e) { Log.Debug("lesson.json: " + e.Message); }
    }

    public static void RemoveLesson(int pid)
    {
        try
        {
            if (System.IO.File.Exists(LessonFile) && J.Int(JsonNode.Parse(System.IO.File.ReadAllText(LessonFile)), "pid") == pid) System.IO.File.Delete(LessonFile);
        }
        catch { }
    }

    private const string QuitEventName = "TutorialOverlay.Quit";

    /// <summary>The running server, if any (a server.json of a process that is gone is removed on the way).</summary>
    public static Info? Running()
    {
        try
        {
            if (!System.IO.File.Exists(File)) return null;
            var n = JsonNode.Parse(System.IO.File.ReadAllText(File));
            int pid = J.Int(n, "pid") ?? 0;
            if (pid > 0 && Native.ProcessAlive(pid)) return new Info(J.Int(n, "port") ?? 0, pid, J.Str(n, "version"));
            // killed, or crashed: it could not clean up after itself
            System.IO.File.Delete(File);
            Log.Info($"removed server.json of a server that is gone (PID {pid})");
        }
        catch (Exception e) { Log.Debug("server.json: " + e.Message); }
        return null;
    }

    /// <summary>Where the running server is: for a second launch, scripts and agents (port, pid).</summary>
    public static void Announce(int port, string version, DateTime startedAt)
    {
        try
        {
            Files.WriteAtomic(File, new JsonObject
            {
                ["port"] = port, ["pid"] = Environment.ProcessId, ["version"] = version,
                ["url"] = $"http://127.0.0.1:{port}/mcp", ["startedAt"] = startedAt.ToString("s"),
            }.ToJsonString(J.Pretty));
        }
        catch (Exception e) { Log.Warn("server.json not written: " + e.Message); }
    }

    /// <summary>Removes server.json when it is this process's own.</summary>
    public static void Withdraw()
    {
        try
        {
            // only our own: after a restart the new instance has already written its file
            if (System.IO.File.Exists(File) && J.Int(JsonNode.Parse(System.IO.File.ReadAllText(File)), "pid") == Environment.ProcessId) System.IO.File.Delete(File);
        }
        catch (Exception e) { Log.Debug("server.json not removed: " + e.Message); }
    }

    /// <summary>
    /// A second launch: the running server's server.json, waited for up to 10 s. Two launches at the same moment:
    /// the other one holds the lock but may not have written where it listens yet (it does so once its server is
    /// up) — wait for that, or the agent would not know where to connect. Null when it never appears.
    /// </summary>
    public static JsonNode? WaitForAnnounced()
    {
        for (int i = 0; i < 100; i++)
        {
            try
            {
                if (System.IO.File.Exists(File) && JsonNode.Parse(System.IO.File.ReadAllText(File)) is JsonNode n
                    && J.Int(n, "pid") is int p && Native.ProcessAlive(p)) return n;
            }
            catch { }
            Thread.Sleep(100);
        }
        return null;
    }

    // ---- the key every client sends (key.txt, unless --key or TUTORIAL_OVERLAY_KEY gives another)

    /// <summary>The server's key from key.txt; a new random one is written there on the first start.</summary>
    public static string LoadOrCreateKey()
    {
        var f = Files.KeyFile;
        try
        {
            if (System.IO.File.Exists(f))
            {
                var k = System.IO.File.ReadAllText(f).Trim();
                if (k.Length >= 16) return k;
            }
            var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24)).Replace('+', '-').Replace('/', '_').TrimEnd('=');
            Files.WriteAtomic(f, key);
            Log.Info($"generated a new key in {f}");
            return key;
        }
        catch (Exception e)
        {
            throw new InvalidOperationException("cannot read or create " + f + ": " + e.Message);
        }
    }

    /// <summary>The key a client reads from key.txt; a server just started writes it a moment later, so wait up to 5 s.</summary>
    public static string WaitForKey()
    {
        var f = Files.KeyFile;
        for (int i = 0; i < 50; i++)
        {
            try { if (System.IO.File.Exists(f) && System.IO.File.ReadAllText(f).Trim() is { Length: >= 16 } k) return k; } catch (IOException) { }
            Thread.Sleep(100);
        }
        throw new InvalidOperationException("no key in " + f);
    }

    private static EventWaitHandle? _quit;

    /// <summary>Waits for a quit request in the background; <paramref name="onQuit"/> runs when one comes.</summary>
    public static void ListenForQuit(Action onQuit)
    {
        try { _quit = new EventWaitHandle(false, EventResetMode.AutoReset, QuitEventName); }
        catch (Exception e) { Log.Warn("quit signal not available: " + e.Message); return; }
        var h = _quit;
        new Thread(() =>
        {
            h.WaitOne();
            Log.Info("asked to quit (--stop)");
            onQuit();
        }) { IsBackground = true, Name = "quit-listener" }.Start();
    }

    /// <summary>Asks the server to quit. False when nothing listens (not running, or a build without this).</summary>
    public static bool RequestQuit()
    {
        try
        {
            using var h = EventWaitHandle.OpenExisting(QuitEventName);
            return h.Set();
        }
        catch (WaitHandleCannotBeOpenedException) { return false; }
        catch (Exception e) { Log.Warn("quit request: " + e.Message); return false; }
    }

    // ---- tray guard: when the server is killed, take its icon (and server.json) away at once

    /// <summary>
    /// Starts the tray guard for this server. Two hops (server → launcher → guard, the launcher exiting at once)
    /// leave the guard outside the server's process tree, so "kill the tree" (taskkill /T, a tool stopping its
    /// background job) does not take it along; its standard streams are its own, so it never holds a pipe that
    /// an agent reads the server's events from.
    /// </summary>
    public static void StartTrayGuard()
    {
        try { Spawn("--tray-guard-spawn", Environment.ProcessId); }
        catch (Exception e) { Log.Warn("tray guard not started: " + e.Message); }
    }

    private static void Spawn(string mode, int pid)
    {
        var psi = new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        psi.ArgumentList.Add(mode);
        psi.ArgumentList.Add(pid.ToString());
        using var p = System.Diagnostics.Process.Start(psi);
    }

    /// <summary>--tray-guard-spawn PID: start the guard and leave (that cuts it off the server's tree).</summary>
    public static int GuardSpawn(int pid)
    {
        try { Spawn("--tray-guard", pid); return 0; }
        catch { return 1; }
    }

    /// <summary>--tray-guard PID: wait for the server to end; then remove its tray icon and server.json if it left them.</summary>
    public static int Guard(int pid)
    {
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById(pid);
            p.WaitForExit();
        }
        catch (ArgumentException) { }          // already gone
        // the icon has a fixed GUID, so this process (same exe) may remove it; after a normal exit it is gone already
        ShellTrayIcon.RemoveStale();
        try
        {
            if (System.IO.File.Exists(File) && J.Int(JsonNode.Parse(System.IO.File.ReadAllText(File)), "pid") == pid) System.IO.File.Delete(File);
        }
        catch { }
        RemoveLesson(pid);
        return 0;
    }

    /// <summary>--stop: politely stop the running server and wait for it to go. Exit code 0 stopped, 2 none running, 3 still running.</summary>
    public static int StopCommand()
    {
        var target = Running();
        if (!RequestQuit())
        {
            Console.Error.WriteLine(target == null ? "TutorialOverlay is not running"
                : $"TutorialOverlay (PID {target.Pid}) does not listen for a stop request (an older build): close it from its tray icon");
            return target == null ? 2 : 3;
        }
        if (target == null) { Console.Error.WriteLine("asked TutorialOverlay to quit"); return 0; }
        for (int i = 0; i < 100 && Native.ProcessAlive(target.Pid); i++) Thread.Sleep(100);
        bool gone = !Native.ProcessAlive(target.Pid);
        Console.Error.WriteLine(gone ? $"TutorialOverlay (PID {target.Pid}) stopped" : $"TutorialOverlay (PID {target.Pid}) is still running after 10 s");
        return gone ? 0 : 3;
    }
}
