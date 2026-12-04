using System;
using System.Collections.Concurrent;
using System.Drawing;
using System.Linq;
using System.Windows.Automation;

namespace TutorialOverlay;

/// <summary>
/// A text typed into a text box: OCR reads the box's caret glued to the last letter ("Robo|" for "Robot") — not for a
/// moment, the caret is drawn in every picture of the window. The box's own value, asked of UI Automation, is what was
/// typed. Asked only when OCR missed the text, and at most every <see cref="TypedEveryMs"/> per anchor; only the
/// focused box (or the combo box round it) is asked.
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
            // only the box with the keyboard focus: the caret that spoils the read is drawn only there, and walking
            // every element of a window to find text boxes held a web app's search (Steam's store page) for a minute
            var focused = AutomationElement.FocusedElement;
            int pid = Native.ProcessId(root);
            var mine = focused != null && (focused.Current.ProcessId == pid || Native.SameAppProcess(focused.Current.ProcessId, pid));
            var types = new[] { ControlType.Edit, ControlType.Document, ControlType.ComboBox };
            foreach (var el in mine ? new[] { focused!, TreeWalker.ControlViewWalker.GetParent(focused!) } : Array.Empty<AutomationElement>())
            {
                if (el == null || !types.Contains(el.Current.ControlType)) continue;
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

    /// <summary>
    /// The keyboard focus is in a text box of the app (an edit, a document, an editable combo box, or one of them
    /// round the focused part): what autoplay may type into without the letters landing as the app's shortcuts. False
    /// when the app does not tell UI Automation (a drawn UI) — it is not guessed.
    /// </summary>
    internal static bool FocusIsTextBox(IntPtr root)
    {
        try
        {
            var focused = AutomationElement.FocusedElement;
            if (focused == null) return false;
            int pid = Native.ProcessId(root);
            if (focused.Current.ProcessId != pid && !Native.SameAppProcess(focused.Current.ProcessId, pid)) return false;
            var types = new[] { ControlType.Edit, ControlType.Document, ControlType.ComboBox };
            foreach (var el in new[] { focused, TreeWalker.ControlViewWalker.GetParent(focused) })
                if (el != null && types.Contains(el.Current.ControlType)
                    && (el.Current.ControlType != ControlType.ComboBox || el.TryGetCurrentPattern(ValuePattern.Pattern, out _)))
                    return true;
        }
        catch (Exception e) { if (Log.Verbose) Log.Debug("focus is a text box: " + e.Message); }
        return false;
    }

    private static string Shorten(string s) => s.Length <= 40 ? s : s[..40] + "…";
}
