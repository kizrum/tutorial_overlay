using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Automation;

namespace TutorialOverlay.Tests;

/// <summary>
/// How an anchor that names no index chooses among look-alikes in a real app, before (the largest) and now
/// (<see cref="TargetChoice"/>), for every name or text that occurs more than once in its window. Run against apps of
/// every toolkit (Win32, WinForms, WPF, WinUI, UWP, Qt, Tk, Electron, Chromium, self-drawn): each case where the two
/// differ is drawn on the window's picture — red the old choice, green the new one — to be looked at.
///
///   dotnet run --project tests -- --choice &lt;process|pid:N&gt; &lt;out dir&gt; [window title part] [report name]       UI Automation names
///   dotnet run --project tests -- --choice-text &lt;process|pid:N&gt; &lt;out dir&gt; [window title part] [report name]  OCR text (self-drawn apps)
/// </summary>
internal static class ChoiceBench
{
    public static int Run(string[] args, bool text)
    {
        if (args.Length < 2) { Console.WriteLine("--choice[-text] <process> <out dir> [window title part]"); return 1; }
        Native.SetProcessDpiAwarenessContext(Native.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        // pid:1234 picks one process among several of a name (test windows of two toolkits run in python.exe each)
        bool byPid = args[0].StartsWith("pid:", StringComparison.OrdinalIgnoreCase);
        string process = byPid ? args[0].Replace(':', '-') : AnchorSpec.NormalizeProcess(args[0])!, dir = args[1];
        string report = args.Length > 3 ? args[3] : process;   // the name the report is saved under
        string? part = args.Length > 2 && args[2].Length > 0 ? args[2] : null;
        Directory.CreateDirectory(dir);
        var pids = byPid ? new[] { int.Parse(args[0][4..]) } : Resolver.Pids(process);
        var win = Resolver.EnumTopWindows()
            .Where(w => pids.Contains(w.Pid) && w.Frame.Width > 1 && w.Frame.Height > 1 && !Native.IsIconic(w.Hwnd))
            .Where(w => part == null || w.Title.Contains(part, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(w => (long)w.Frame.Width * w.Frame.Height).FirstOrDefault();
        if (win == null) { Console.WriteLine($"no visible window of \"{process}\""); return 1; }
        var frame = (RectangleF)Native.FrameRect(win.Hwnd);
        float scale = Native.ScaleAt(new PointF(frame.X + frame.Width / 2, frame.Y + frame.Height / 2));
        using var shot = ScreenCapture.CaptureWindow(win.Hwnd, Rectangle.Round(frame), maxAgeMs: 0);
        if (shot == null) { Console.WriteLine("the window could not be captured"); return 1; }
        var cases = text ? TextCases(shot) : ElementCases(win.Hwnd, frame, scale);
        int differ = cases.Count(c => c.Old != c.New);
        string tag = $"{report}{(text ? "-text" : "")}";
        Console.WriteLine($"{tag}: \"{win.Title}\" {frame.Width}x{frame.Height} @{scale:0.##}: {cases.Count} repeated names, {differ} chosen differently");
        foreach (var c in cases)
            Console.WriteLine($"  {(c.Old == c.New ? "same " : "DIFF ")} \"{c.Name}\" ×{c.Count}  old {c.Old}  new {c.New}{(c.Alike > 1 ? $"  ({c.Alike} alike: repeated)" : "")}");
        if (differ > 0)
        {
            using var pic = new Bitmap(shot);
            using var g = Graphics.FromImage(pic);
            using var font = new Font("Segoe UI", 11f * Math.Max(1f, scale), FontStyle.Bold, GraphicsUnit.Pixel);
            int n = 0;
            foreach (var c in cases.Where(c => c.Old != c.New))
            {
                n++;
                var o = Rel(c.OldRect, frame, text);
                var w = Rel(c.NewRect, frame, text);
                using (var red = new Pen(Color.Red, 3)) g.DrawRectangle(red, o.X, o.Y, o.Width, o.Height);
                using (var green = new Pen(Color.Lime, 3)) g.DrawRectangle(green, w.X, w.Y, w.Width, w.Height);
                g.FillRectangle(Brushes.Black, w.X, w.Y - 18 * scale, 24 * scale, 18 * scale);
                g.DrawString(n.ToString(), font, Brushes.Lime, w.X + 2, w.Y - 18 * scale);
                g.FillRectangle(Brushes.Black, o.X, o.Y - 18 * scale, 24 * scale, 18 * scale);
                g.DrawString(n.ToString(), font, Brushes.Red, o.X + 2, o.Y - 18 * scale);
                Console.WriteLine($"  #{n} = \"{c.Name}\"");
            }
            var file = Path.Combine(dir, tag + ".png");
            pic.Save(file, System.Drawing.Imaging.ImageFormat.Png);
            Console.WriteLine("  picture: " + file);
        }
        return 0;
    }

    private sealed record Case(string Name, int Count, string Old, string New, RectangleF OldRect, RectangleF NewRect, int Alike);

    private static RectangleF Rel(RectangleF r, RectangleF frame, bool picture) => picture ? r : new RectangleF(r.X - frame.X, r.Y - frame.Y, r.Width, r.Height);

    private static string Show(string role, RectangleF r) => $"{(role.Length > 0 ? role : "?")} {r.Width:0}x{r.Height:0}@{r.X:0},{r.Y:0}";

    private static List<Case> ElementCases(IntPtr hwnd, RectangleF frame, float scale)
    {
        var els = new List<(AutomationElement el, Resolver.ElInfo info)>();
        Resolver.Walk(AutomationElement.FromHandle(hwnd), Resolver.NewCacheRequest(), 30, 8000, (e, info, _) =>
        {
            if (info.Rect != null && !info.Offscreen && info.Name.Trim().Length >= 2) els.Add((e, info));
            return true;
        });
        var res = new List<Case>();
        foreach (var grp in els.GroupBy(x => x.info.Name.Trim(), StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
        {
            var list = grp.ToList();
            var old = list.OrderByDescending(x => x.info.Rect!.Value.Width * x.info.Rect!.Value.Height).First();
            var cands = list.Select(x => new TargetChoice.Cand(x.info.Role, x.info.Rect!.Value, Resolver.Acts(x.el))).ToList();
            var (i, alike) = TargetChoice.Choose(cands, frame, scale);
            foreach (var c in cands)
                Console.WriteLine($"      \"{grp.Key}\" {Show(c.Role, c.Rect)} acts={c.Acts} kind={TargetChoice.KindOf(c, frame, scale)} says={TargetChoice.Says(c)}");
            var now = list[i];
            res.Add(new Case(grp.Key, list.Count, Show(old.info.Role, old.info.Rect!.Value), Show(now.info.Role, now.info.Rect!.Value),
                             old.info.Rect!.Value, now.info.Rect!.Value, alike));
        }
        return res;
    }

    private static List<Case> TextCases(Bitmap shot)
    {
        var lines = Ocr.ReadTiled(shot, null, 1f);
        var gray = Template.GrayFull(shot);
        var res = new List<Case>();
        foreach (var grp in lines.Where(l => l.Text.Count(char.IsLetter) >= 3)
                                 .GroupBy(l => l.Text.Trim(), StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
        {
            var f = FindSpec.Parse(new System.Text.Json.Nodes.JsonObject { ["text"] = grp.Key, ["match"] = "exact" })!;
            var found = Finder.MatchAny(lines, f).OrderBy(m => Math.Round(m.Rect.Y / 8)).ThenBy(m => m.Rect.X).ToList();
            if (found.Count < 2) continue;
            var before = Finder.Rank(found, lines, f)[0];
            var after = Finder.Rank(found, lines, f, m => Icons.ControlBox(gray, shot.Width, shot.Height, Rectangle.Round(m.Rect)) != null)[0];
            int boxed = found.Count(m => Icons.ControlBox(gray, shot.Width, shot.Height, Rectangle.Round(m.Rect)) != null);
            foreach (var m in found)
                Console.WriteLine($"      \"{grp.Key}\" at {m.Rect.X:0},{m.Rect.Y:0} {m.Rect.Width:0}x{m.Rect.Height:0}: " +
                                  (Icons.ControlBox(gray, shot.Width, shot.Height, Rectangle.Round(m.Rect)) is Rectangle cb ? $"on a control {cb}" : "no box"));
            res.Add(new Case(grp.Key, found.Count, Show("text", before.Rect), Show(boxed > 0 ? "on a control" : "text", after.Rect),
                             before.Rect, after.Rect, Math.Max(boxed, 1)));
        }
        return res;
    }
}
