using System;
using System.Collections.Concurrent;
using System.Drawing;
using System.Linq;
using System.Windows.Automation;

namespace TutorialOverlay;

/// <summary>
/// A text typed into a text box: OCR reads the box's caret glued to the last letter ("Robo|" for "Robot") — not for a
/// moment, the caret is drawn in every picture of the window. The box's own value, asked of UI Automation, is what was
/// typed. Asked only when OCR missed the text, and at most every <see cref="TypedEveryMs"/> per anchor: walking a
/// window's elements costs more than a read.
/// </summary>
internal static partial class Finder
{
    private const int TypedEveryMs = 1000;
    private static readonly ConcurrentDictionary<string, (long at, RectangleF? box)> TypedLook = new();

    /// <param name="area">the area searched (screen); the answer is relative to it, as a match in its picture</param>
    private static RectangleF? TypedIn(string key, IntPtr root, FindSpec f, RectangleF area)
    {
        long now = Environment.TickCount64;
        if (TypedLook.TryGetValue(key, out var last) && now - last.at < TypedEveryMs) return last.box;
        RectangleF? box = null;
        try
        {
            var cond = new AndCondition(
                new PropertyCondition(AutomationElement.IsValuePatternAvailableProperty, true),
                new OrCondition(new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit),
                                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document),
                                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ComboBox)));
            foreach (AutomationElement el in AutomationElement.FromHandle(root).FindAll(TreeScope.Descendants, cond))
            {
                if (!el.TryGetCurrentPattern(ValuePattern.Pattern, out var vp)) continue;
                var value = ((ValuePattern)vp).Current.Value ?? "";
                if (value.Length == 0 || value.Length > 2000) continue;
                var line = new OcrLine();
                line.Words.AddRange(value.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(w => new OcrWord(w, RectangleF.Empty)));
                if (MatchAny(new() { line }, f).Count == 0) continue;
                var r = el.Current.BoundingRectangle;
                var sr = new RectangleF((float)r.X, (float)r.Y, (float)r.Width, (float)r.Height);
                if (sr.Width <= 0 || !area.IntersectsWith(sr)) continue;
                box = new RectangleF(sr.X - area.X, sr.Y - area.Y, sr.Width, sr.Height);
                if (Log.Verbose) Log.Debug($"find text \"{f.TextShown}\": typed in a text box ({el.Current.ControlType.ProgrammaticName} \"{Shorten(value)}\")");
                break;
            }
        }
        catch (Exception e) { if (Log.Verbose) Log.Debug("typed text: " + e.Message); }
        TypedLook[key] = (now, box);
        return box;
    }

    private static string Shorten(string s) => s.Length <= 40 ? s : s[..40] + "…";
}
