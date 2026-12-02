using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;

namespace TutorialOverlay.Tests;

// Which of several look-alikes an anchor means: by what the user sees (a control's size, a box round the words),
// not by the role a toolkit happens to report.

public static class TargetChoiceTests
{
    // the "Open" file dialog as TutorialOverlay saw it (screen pixels, 100 %)
    private static readonly RectangleF Dialog = new(23, 47, 1258, 789);
    private static readonly RectangleF TitleBar = new(24, 59, 1256, 35);
    private static readonly RectangleF OpenButton = new(972, 770, 132, 39);

    private static int Pick(params TargetChoice.Cand[] cs) => TargetChoice.Choose(cs, Dialog, 1f).chosen;

    public static void TestTheButtonNotTheTitleBarOfTheSameName()
    {
        // the bug: "the largest" took the title bar "Open" over the button "Open"
        A.Eq(1, Pick(new("TitleBar", TitleBar), new("Button", OpenButton)), "title bar vs button");
        A.Eq(0, Pick(new("Button", OpenButton), new("TitleBar", TitleBar)), "in either tree order");
    }

    public static void TestARoleTheToolkitGotWrongStillCounts()
    {
        // Paint's "Open" dialog reports its button as a Pane that says nothing it can do: its size makes it a control
        A.Eq(1, Pick(new("TitleBar", TitleBar), new("Pane", OpenButton)), "a Pane the size of a button");
        A.Eq(1, Pick(new("", TitleBar), new("", OpenButton)), "no role at all (a self-drawn app): a full-width bar loses");
    }

    public static void TestAFullWidthBarHoldsControlsAndIsNotOne()
    {
        var bar = new RectangleF(24, 177, 1256, 47);   // the dialog's command bar
        A.Eq(TargetChoice.Kind.Plain, TargetChoice.KindOf(new("ToolBar", bar), Dialog, 1f), "a bar across the window");
        A.Eq(1, Pick(new("ToolBar", bar), new("Button", new RectangleF(29, 180, 137, 39))), "the button in it");
    }

    public static void TestABigTileThatActsIsAControl()
    {
        var tile = new RectangleF(1033, 885 - 400, 158, 202);   // a file's tile with its picture
        A.Eq(TargetChoice.Kind.Plain, TargetChoice.KindOf(new("Pane", tile), Dialog, 1f), "too tall for a button, says nothing");
        A.Eq(TargetChoice.Kind.Control, TargetChoice.KindOf(new("ListItem", tile), Dialog, 1f), "a list item");
        A.Eq(TargetChoice.Kind.Control, TargetChoice.KindOf(new("Pane", tile, Acts: true), Dialog, 1f), "UI Automation says it is picked");
        var page = new RectangleF(30, 230, 1200, 500);
        A.Eq(TargetChoice.Kind.Plain, TargetChoice.KindOf(new("ListItem", page, Acts: true), Dialog, 1f), "half the window is no control");
    }

    public static void TestTheButtonNotTheHeadingOrCaptionAboveIt()
    {
        // WinForms / WPF bench: the heading "Settings" (Text) comes first in the tree, the button "Settings" after
        var heading = new TargetChoice.Cand("Text", new RectangleF(345, 485, 129, 53));
        var button = new TargetChoice.Cand("Button", new RectangleF(345, 560, 165, 35));
        A.Eq(1, Pick(heading, button), "the button, not the heading");
        // what says nothing (a Win32 button as a Pane) still beats a label
        A.Eq(1, Pick(heading, new TargetChoice.Cand("Pane", new RectangleF(345, 560, 165, 35))), "a Pane beats a Text");
        var (_, alike) = TargetChoice.Choose(new[] { heading, button }, Dialog, 1f);
        A.Eq(1, alike, "one button: nothing to pin");
    }

    public static void TestQtClaimsEverythingActsTheRoleDecides()
    {
        // Qt bench (150 %): every element claims Invoke; its roles are right. A layout stretched the button across
        var window = new RectangleF(606, 281, 1354, 947);
        var bar = new TargetChoice.Cand("ToolBar", new RectangleF(622, 331, 1317, 48), Acts: true);
        var save = new TargetChoice.Cand("Button", new RectangleF(625, 334, 121, 42), Acts: true);
        A.Eq(1, TargetChoice.Choose(new[] { bar, save }, window, 1.5f).chosen, "the button Save, not the toolbar Save");
        var label = new TargetChoice.Cand("Text", new RectangleF(639, 430, 1284, 42), Acts: true);
        var stretched = new TargetChoice.Cand("Button", new RectangleF(639, 481, 1284, 42), Acts: true);
        A.Eq(1, TargetChoice.Choose(new[] { label, stretched }, window, 1.5f).chosen, "the stretched button, not the label");
    }

    public static void TestTwoControlsTakeTheFirstAndSaySo()
    {
        var (chosen, alike) = TargetChoice.Choose(new TargetChoice.Cand[]
        {
            new("Button", new RectangleF(100, 300, 80, 30)), new("Button", new RectangleF(400, 300, 80, 30)),
        }, Dialog, 1f);
        A.Eq(0, chosen, "the first in tree order");
        A.Eq(2, alike, "two alike: the author should pin one");
    }

    public static void TestWithoutAControlTheLargestAsBefore()
    {
        // two panes of one name side by side, neither the size of a control — the bigger one, as it always was
        var window = new RectangleF(0, 0, 2560, 1528);
        var (chosen, alike) = TargetChoice.Choose(new TargetChoice.Cand[]
        {
            new("Pane", new RectangleF(10, 10, 900, 600)), new("Pane", new RectangleF(1000, 10, 1400, 900)),
        }, window, 1f);
        A.Eq(1, chosen, "the bigger pane");
        A.Eq(2, alike, "both plain");
        // two labels of one name (Steam shows the user's name twice): labels are no controls — the bigger, as before
        var (lbl, _) = TargetChoice.Choose(new TargetChoice.Cand[]
        {
            new("Text", new RectangleF(2158, 18, 131, 26)), new("Text", new RectangleF(628, 59, 238, 37)),
        }, window, 1.5f);
        A.Eq(1, lbl, "the bigger label");
    }

    public static void TestFLStudiosPanelNotItsHeaderStrip()
    {
        // FL Studio bench (150 %): "Channel rack" is a pane, with a pane of the same name along its top. Lessons anchor
        // on the panel (offsets and text searches inside it): the panel, as "the largest" always gave
        var window = new RectangleF(0, 0, 2571, 1540);
        var panel = new TargetChoice.Cand("Pane", new RectangleF(418, 125, 1901, 189));
        var strip = new TargetChoice.Cand("Pane", new RectangleF(424, 131, 1889, 39));
        A.Eq(0, TargetChoice.Choose(new[] { panel, strip }, window, 1.5f).chosen, "the panel, not its header");
        A.Eq(1, TargetChoice.Choose(new[] { strip, panel }, window, 1.5f).chosen, "in either order");
        var browser = new TargetChoice.Cand("Pane", new RectangleF(4, 125, 402, 1400));
        var bstrip = new TargetChoice.Cand("Pane", new RectangleF(7, 126, 396, 35));
        A.Eq(0, TargetChoice.Choose(new[] { browser, bstrip }, window, 1.5f).chosen, "the browser panel");
        // a control said to be one inside a bar of its name stays the choice (WinForms "Save")
        var bar = new TargetChoice.Cand("Pane", new RectangleF(285, 320, 1326, 75));
        var save = new TargetChoice.Cand("Button", new RectangleF(300, 335, 135, 35));
        A.Eq(1, TargetChoice.Choose(new[] { bar, save }, new RectangleF(283, 280, 1328, 889), 1.5f).chosen, "the button in the bar");
    }

    public static void TestScaleMakesControlsTaller()
    {
        var b = new RectangleF(972, 770, 198, 100);   // a tall button at 200 %
        A.Eq(TargetChoice.Kind.Plain, TargetChoice.KindOf(new("", b), Dialog, 1f), "100 px is not a button at 100 %");
        A.Eq(TargetChoice.Kind.Control, TargetChoice.KindOf(new("", b), new RectangleF(0, 0, 2560, 1600), 2f), "it is at 200 %");
    }

    // ---- text: the words a control holds win over the same words in a title or a heading

    /// <summary>A grey picture: a title "Open" at the top with nothing round it, and a button "Open" in a box below.</summary>
    private static (System.Drawing.Bitmap shot, Rectangle title, Rectangle button) TitleAndButton()
    {
        int w = 400, h = 200;
        var bmp = new System.Drawing.Bitmap(w, h);
        using (var gr = System.Drawing.Graphics.FromImage(bmp))
        {
            gr.Clear(Color.FromArgb(40, 40, 40));
            // the button's box: a lighter background with edges above, below and at both sides
            gr.FillRectangle(new SolidBrush(Color.FromArgb(90, 90, 90)), 150, 130, 100, 40);
        }
        var title = new Rectangle(20, 10, 48, 16);
        var button = new Rectangle(176, 142, 48, 16);
        void Ink(Rectangle t)
        {
            for (int y = t.Y; y < t.Bottom; y++)
                for (int x = t.X; x < t.Right; x += 3) bmp.SetPixel(x, y, Color.FromArgb(230, 230, 230));
        }
        Ink(title);
        Ink(button);
        return (bmp, title, button);
    }

    public static void TestTheWordsOnAButtonBeforeTheSameWordsInATitle()
    {
        var (shot, title, button) = TitleAndButton();
        using (shot)
        {
            var g = Template.GrayFull(shot);
            bool OnControl(RectangleF r) => Icons.ControlBox(g, shot.Width, shot.Height, Rectangle.Round(r)) != null;
            A.Check(!OnControl(title), "the title has no box round it");
            A.Check(OnControl(button), "the button's words sit in its box");

            var f = FindSpec.Parse(A.Json("{\"text\":\"Open\"}"))!;
            var found = new List<TextMatch> { new("Open", title, 0), new("Open", button, 0) };
            var lines = new List<OcrLine>();
            A.Eq((RectangleF)button, Finder.Rank(found, lines, f, m => OnControl(m.Rect))[0].Rect, "the button");
            A.Eq((RectangleF)title, Finder.Rank(found, lines, f)[0].Rect, "without the pixels: reading order, as before");
            var pinned = FindSpec.Parse(A.Json("{\"text\":\"Open\",\"index\":0}"))!;
            A.Eq((RectangleF)title, Finder.Rank(found, lines, pinned, m => OnControl(m.Rect))[0].Rect, "an index keeps reading order");
        }
    }
}
