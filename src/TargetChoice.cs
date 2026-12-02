using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;

namespace TutorialOverlay;

/// <summary>
/// Which of several look-alikes an anchor means when the author pinned none (no index, no pick): "Open" is the dialog's
/// title bar and its button, "Save" a toolbar group and the button in it. The answer must not depend on how the app was
/// built — one toolkit reports the button as a Button, another as a Pane, a third reports nothing it can do — so the
/// deciding sign is what the user sees: a control is something the size of a control. What UI Automation says the
/// element does (it can be pressed, toggled, selected, expanded) and its role only add to that.
/// </summary>
internal static class TargetChoice
{
    /// <summary>Controls a caption names and the user clicks as a whole: a menu item, a button, a tab, a list row.</summary>
    internal static readonly HashSet<string> ClickableRoles = new(StringComparer.Ordinal)
    {
        "MenuItem", "Button", "SplitButton", "TabItem", "ListItem", "TreeItem", "CheckBox", "RadioButton", "Hyperlink", "ComboBox", "DataItem",
    };

    /// <summary>The window's own frame, never a target by name: its title bar carries the window's title.</summary>
    private static readonly HashSet<string> ChromeRoles = new(StringComparer.Ordinal) { "TitleBar", "Window" };

    /// <summary>What the toolkit itself says is no control: a label, a heading, a picture (the heading "Settings" above
    /// the button "Settings", a group's caption "Open" beside the button "Open").</summary>
    private static readonly HashSet<string> NotControlRoles = new(StringComparer.Ordinal) { "Text", "Image", "Separator", "StatusBar", "ToolTip" };

    /// <summary>
    /// What the toolkit says the element is, most trusted first: 0 its role names a control (Button, MenuItem, …);
    /// 1 its role says nothing (Pane, Custom, Group, "") but it claims to act; 2 says nothing at all (a Win32 button
    /// reported as a Pane — its size made it a control); 3 its role names a label or a picture. The role outranks
    /// what the element claims to do: Qt claims Invoke for its groups, toolbars and labels too, WinForms for none.
    /// </summary>
    internal static int Says(Cand c) =>
        ClickableRoles.Contains(c.Role) || SetRoles.Contains(c.Role) ? 0 : NotControlRoles.Contains(c.Role) ? 3 : c.Acts ? 1 : 2;

    /// <summary>Controls the user sets rather than clicks (Paint's tall Size slider is a control as much as its Size
    /// button): a target too.</summary>
    private static readonly HashSet<string> SetRoles = new(StringComparer.Ordinal) { "Slider", "Spinner", "Edit" };

    internal enum Kind { Control = 0, Plain = 1, Chrome = 2 }

    /// <summary>One look-alike: its role (as UI Automation names it, "" if none), screen rectangle, and whether UI
    /// Automation says it can be pressed, toggled, selected or expanded.</summary>
    internal sealed record Cand(string Role, RectangleF Rect, bool Acts = false);

    /// <param name="window">the window the element is in (screen)</param>
    /// <param name="scale">the monitor's scale (1 at 100 %): a control's size is judged in lines of text</param>
    internal static Kind KindOf(Cand c, RectangleF window, float scale)
    {
        if (ChromeRoles.Contains(c.Role)) return Kind.Chrome;
        // said to be a label or a picture: never a control, however small (two labels of one name: the largest, as before)
        if (Says(c) == 3) return Kind.Plain;
        float line = 20f * Math.Max(1f, scale);
        bool fullWidth = window.Width > 0 && c.Rect.Width >= window.Width * 0.9f;
        // a bar across the whole window (a toolbar, a header, a status bar) holds controls; it is not one — unless the
        // toolkit says it is pressed and it is one line high: a layout stretched a button across (Qt does)
        if (fullWidth) return Says(c) == 0 && c.Rect.Height <= line * 2.5f ? Kind.Control : Kind.Plain;
        float area = c.Rect.Width * c.Rect.Height;
        bool small = area <= Math.Max(window.Width * window.Height * 0.15f, line * line * 4);
        // the size of a control: nothing needs to say what it does (a Win32 button reported as a Pane, an element of a
        // self-drawn app)
        if (small && c.Rect.Height <= line * 3.5f) return Kind.Control;
        // bigger, but UI Automation says it is pressed or picked (a file's tile with its picture, a card in a list)
        if (small && Says(c) <= 1) return Kind.Control;
        return Kind.Plain;
    }

    /// <summary>
    /// The look-alike meant, by index into <paramref name="cs"/> (tree order), and how many of the best kind there
    /// are (more than 1: the author should pin one). Controls first, the first of them in tree order (what reading
    /// order is for a text); without a control, the largest — two same-named panes in a self-drawn app (FL Studio),
    /// as before.
    /// </summary>
    internal static (int chosen, int alike) Choose(IReadOnlyList<Cand> cs, RectangleF window, float scale)
    {
        if (cs.Count == 0) return (-1, 0);
        if (cs.Count == 1) return (0, 1);
        // a look-alike inside a bigger one, neither said to be a control, is a part of it — its header strip (FL
        // Studio's "Channel rack" is a pane with a pane of that name along its top): the bigger one is meant
        bool Part(int i) => Says(cs[i]) >= 2 && Enumerable.Range(0, cs.Count).Any(j => j != i && Says(cs[j]) >= 2
            && RectangleF.Inflate(cs[j].Rect, 1, 1).Contains(cs[i].Rect) && Area(cs[j]) > Area(cs[i]) * 1.5f);
        var live = Enumerable.Range(0, cs.Count).Where(i => !Part(i)).ToList();
        var kinds = cs.Select(c => KindOf(c, window, scale)).ToList();
        var best = live.Min(i => kinds[i]);
        var idx = live.Where(i => kinds[i] == best).ToList();
        if (best == Kind.Control)
        {
            int says = idx.Min(i => Says(cs[i]));
            var top = idx.Where(i => Says(cs[i]) == says).ToList();
            return (top[0], top.Count);
        }
        int largest = idx.OrderByDescending(i => Area(cs[i])).First();
        return (largest, idx.Count);
    }

    private static float Area(Cand c) => c.Rect.Width * c.Rect.Height;
}
