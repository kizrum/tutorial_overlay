using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;

namespace TutorialOverlay.Tests;

/// <summary>Files.WriteAtomic: the library's run record, settings and saved lessons all go through it.</summary>
public static class FilesTests
{
    /// <summary>
    /// Another process (an antivirus scanning the file just written, the search indexer) holds the file for a moment:
    /// the write waits it out instead of failing. It failed at once before, and the callers swallow the failure — the
    /// run record lost entries now and then, and the tray's "Recent" list was wrong.
    /// </summary>
    public static void TestWriteAtomicWaitsOutABriefLock()
    {
        var dir = Path.Combine(Path.GetTempPath(), "to-files-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "runs.json");
            File.WriteAllText(path, "old");
            using var held = new ManualResetEventSlim();
            var holder = new Thread(() =>
            {
                // read and nothing else shared: the file can be neither replaced nor deleted while this is open
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                held.Set();
                Thread.Sleep(150);
            });
            holder.Start();
            held.Wait();
            Files.WriteAtomic(path, "new");
            holder.Join();
            A.Eq("new", File.ReadAllText(path), "the write went through once the file was let go");
            A.Eq(1, Directory.GetFiles(dir).Length, "no temporary file left behind");
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    /// <summary>A file held for good: after the retries the write fails as before, and leaves no temporary file.</summary>
    public static void TestWriteAtomicGivesUpOnALastingLock()
    {
        var dir = Path.Combine(Path.GetTempPath(), "to-files-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "runs.json");
            File.WriteAllText(path, "old");
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                bool threw = false;
                try { Files.WriteAtomic(path, "new"); } catch (IOException) { threw = true; } catch (UnauthorizedAccessException) { threw = true; }
                A.Check(threw, "a lasting lock still fails the write");
            }
            A.Eq("old", File.ReadAllText(path), "the old file is untouched");
            A.Eq(1, Directory.GetFiles(dir).Length, "no temporary file left behind");
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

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
