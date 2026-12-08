using System;
using System.IO;
using System.Linq;
using System.Text;

namespace TutorialOverlay;

/// <summary>File helpers shared by settings, the tutorial library and the template store.</summary>
internal static class Files
{
    /// <summary>%LOCALAPPDATA%\TutorialOverlay: everything the program keeps for this user lives under it.</summary>
    public static string AppDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TutorialOverlay");

    public static string ConfigFile => Path.Combine(AppDir, "config.json");
    public static string KeyFile => Path.Combine(AppDir, "key.txt");
    public static string LogsDir => Path.Combine(AppDir, "logs");
    public static string HelpDir => Path.Combine(AppDir, "help");
    public static string TutorialsDir => Path.Combine(AppDir, "tutorials");

    /// <summary>
    /// Writes through a temporary file and a rename, so a crash or a full disk never leaves a half-written file
    /// in place of the old one.
    /// </summary>
    public static void WriteAtomic(string path, string text) => WriteAtomic(path, new UTF8Encoding(false).GetBytes(text));

    public static void WriteAtomic(string path, byte[] data)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(dir);
        var tmp = Path.Combine(dir, $".{Path.GetFileName(path)}.{Environment.ProcessId}.tmp");
        File.WriteAllBytes(tmp, data);
        // Another process may hold the file for a moment (an antivirus scanning the file just written, the search
        // indexer): the swap is tried again a few times, ~0.5 s in all, before the write fails. It failed at once
        // before, the callers swallow the failure, and the library's run record lost entries now and then.
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                if (File.Exists(path)) File.Replace(tmp, path, null, ignoreMetadataErrors: true);
                else File.Move(tmp, path);
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && attempt < RetryDelaysMs.Length)
            {
                System.Threading.Thread.Sleep(RetryDelaysMs[attempt]);
            }
            catch
            {
                try { File.Delete(tmp); } catch { }   // no temporary file left behind when the write gives up
                throw;
            }
        }
    }

    private static readonly int[] RetryDelaysMs = { 20, 40, 80, 120, 240 };

    /// <summary>Deletes the oldest files matching <paramref name="pattern"/>: keeps at most <paramref name="keep"/> and nothing older than <paramref name="maxAge"/>.</summary>
    public static int Prune(string dir, string pattern, int keep, TimeSpan maxAge)
    {
        if (!Directory.Exists(dir)) return 0;
        int removed = 0;
        var files = new DirectoryInfo(dir).GetFiles(pattern).OrderByDescending(f => f.LastWriteTimeUtc).ToList();
        for (int i = 0; i < files.Count; i++)
        {
            if (i < keep && DateTime.UtcNow - files[i].LastWriteTimeUtc <= maxAge) continue;
            try { files[i].Delete(); removed++; } catch { }
        }
        return removed;
    }
}
