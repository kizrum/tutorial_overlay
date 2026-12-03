using System.Drawing;

namespace TutorialOverlay.Tests;

/// <summary>
/// A click on what opens a menu counts once something opened: Blender's splash took the click on Add, the menu never
/// opened and the lesson went on to "pick Mesh" in a menu that was not there.
/// </summary>
public static class ClickEffectTests
{
    private static Bitmap Plain(int w, int h)
    {
        var b = new Bitmap(w, h);
        using var g = Graphics.FromImage(b);
        g.Clear(Color.FromArgb(48, 48, 48));
        return b;
    }

    private static Bitmap With(Bitmap src, Rectangle r, Color c)
    {
        var b = (Bitmap)src.Clone();
        using var g = Graphics.FromImage(b);
        using var br = new SolidBrush(c);
        g.FillRectangle(br, r);
        return b;
    }

    public static void TestAMenuIsSomethingOpenedATooltipOrHoverLightIsNot()
    {
        const float scale = 1.5f;
        using var before = Plain(1200, 1000);
        var target = new Rectangle(500, 40, 90, 45);
        var ignore = Rectangle.Inflate(target, 12, 12);

        using var hover = With(before, target, Color.FromArgb(90, 90, 90));
        A.Check(!ClickEffect.Opened(ClickEffect.Changed(before, hover, ignore), scale), "the button's own hover light is not something opened");

        // Blender's "Shortcut: Shift A" tooltip that came up after the swallowed click
        using var tooltip = With(before, new Rectangle(380, 110, 370, 50), Color.FromArgb(20, 20, 20));
        A.Check(!ClickEffect.Opened(ClickEffect.Changed(before, tooltip, ignore), scale), "a tooltip is not a menu");

        using var menu = With(before, new Rectangle(500, 90, 420, 700), Color.FromArgb(24, 24, 24));
        A.Check(ClickEffect.Opened(ClickEffect.Changed(before, menu, ignore), scale), "the Add menu is");

        // a small three-item menu at 150 %: about 260×160 px on screen
        using var small = With(before, new Rectangle(500, 90, 260, 160), Color.FromArgb(230, 230, 230));
        A.Check(ClickEffect.Opened(ClickEffect.Changed(before, small, ignore), scale), "a three-item menu is too");

        A.Eq(0L, ClickEffect.Changed(before, before, ignore), "nothing changed: nothing opened");
    }

    /// <summary>
    /// The click on Add shut Blender's splash, whose corner lay in the area pictured: a big change, but not against Add.
    /// The menu, when it does open, hangs right under it.
    /// </summary>
    public static void TestAPopupShutElsewhereIsNoMenuOpened()
    {
        const float scale = 1.5f;
        using var withSplash = With(Plain(1100, 800), new Rectangle(900, 400, 200, 400), Color.FromArgb(200, 180, 150));
        var target = new Rectangle(340, 50, 115, 85);
        var ignore = Rectangle.Inflate(target, 12, 12);

        using var shut = Plain(1100, 800);
        long far = ClickEffect.ChangedNear(withSplash, shut, ignore, scale);
        A.Check(ClickEffect.Opened(ClickEffect.Changed(withSplash, shut, ignore), scale), "all over the area it is a big change");
        A.Check(!ClickEffect.Opened(far, scale), $"not joined to Add: no menu ({far} px)");

        using var menu = With(withSplash, new Rectangle(345, 140, 420, 600), Color.FromArgb(24, 24, 24));
        A.Check(ClickEffect.Opened(ClickEffect.ChangedNear(withSplash, menu, ignore, scale), scale), "the menu under Add is");
    }

    public static void TestTheAreaStaysInsideTheWindow()
    {
        var win = new Rectangle(0, 0, 2560, 1528);
        var a = ClickEffect.AreaAround(new RectangleF(341, 49, 114, 85), win, 1.5f);
        A.Check(win.Contains(a), "clipped to the window");
        A.Check(a.Contains(new Rectangle(341, 49, 114, 85)), "the target inside it");
        A.Eq(0, a.X, "reaches the window's left edge");
    }
}
