using System;
using System.IO;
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
}
