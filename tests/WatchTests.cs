using System.Drawing;
using System.Linq;

namespace TutorialOverlay.Tests;

/// <summary>The observer's judgement (FrameWatch): what it must call out, and what it must let be.</summary>
public static class WatchTests
{
    private static long _seq;

    private static FrameWatch.Drawn D(long at, Rectangle? r, string state = "drawn", string why = "OCR read it", int step = 3, string mark = "s3t0", string name = "Item 25") =>
        new(++_seq, at, mark, name, step, state, r, r, why);

    private static FrameWatch.Truth T(long at, Rectangle? r, bool reliable = true, string name = "Item 25") => new(at, name, r, reliable, "zoo");

    private static string Kinds(FrameWatch w) => string.Join(",", w.Findings.Select(f => f.Kind));

    public static void TestAFrameThatGrowsInPlaceIsCalledOut()
    {
        var w = new FrameWatch();
        w.See(T(0, new Rectangle(100, 100, 300, 36)));
        w.Journal(D(0, new Rectangle(100, 100, 150, 36), why: "OCR read it; framed by pixels"));
        w.Journal(D(1500, new Rectangle(100, 100, 300, 36), why: "OCR read it; framed by UIA"));
        A.Eq("resize", Kinds(w), "the frame grew from the words to the row while the row stood still");
        A.Check(w.Findings[0].What.Contains("framed by UIA"), "the reason of both frames is told");
    }

    public static void TestACaptionFrameThatFindsItsControlIsNotAResize()
    {
        var w = new FrameWatch();
        w.Journal(D(0, new Rectangle(664, 646, 105, 37), why: "UIA is slow: framed by its caption"));
        w.Journal(D(1500, new Rectangle(572, 626, 313, 76), why: "an element (UIA)"));
        A.Eq("", Kinds(w), "UI Automation answered at last: the frame took the control that holds its caption");
        var back = new FrameWatch();
        back.Journal(D(0, new Rectangle(572, 626, 313, 76), why: "an element (UIA)"));
        back.Journal(D(1500, new Rectangle(664, 646, 105, 37), why: "UIA is slow: framed by its caption"));
        A.Eq("resize", Kinds(back), "the way back, from the control to its caption, is still called out");
    }

    public static void TestAFrameThatMovesWithItsTargetIsNot()
    {
        var w = new FrameWatch();
        for (int i = 0; i < 10; i++)
        {
            var r = new Rectangle(100, 500 - i * 36, 300, 36);
            w.See(T(i * 100, r));
            w.Journal(D(i * 100 + 30, r, why: "tracker: followed the text's pixels"));
            w.Tick(i * 100 + 60);
        }
        A.Eq("", Kinds(w), "a list scrolled: the frame followed its row a frame behind");
    }

    public static void TestAFrameLeftBesideItsTargetIsCalledOut()
    {
        var w = new FrameWatch();
        w.Journal(D(0, new Rectangle(100, 640, 300, 36)));
        // the list eased on: the row is 4 rows up, the frame stays
        for (long t = 0; t <= 1000; t += 100) { w.See(T(t, new Rectangle(100, 496, 300, 36))); w.Tick(t); }
        A.Eq("off", Kinds(w), "the frame stayed on Item 28 while Item 25 moved up");
        var quick = new FrameWatch();
        quick.Journal(D(0, new Rectangle(100, 640, 300, 36)));
        quick.See(T(0, new Rectangle(100, 496, 300, 36)));
        quick.Tick(200);
        quick.Journal(D(250, new Rectangle(100, 496, 300, 36)));
        quick.Tick(600);
        A.Eq("", Kinds(quick), "caught up within the lag allowed");
    }

    public static void TestAFrameThatBlinksIsCalledOut()
    {
        var w = new FrameWatch();
        var r = new Rectangle(100, 100, 120, 30);
        w.Journal(D(0, r));
        w.Journal(D(300, null, state: "text not visible"));
        w.Journal(D(500, r));
        A.Eq("blink", Kinds(w), "out for 200 ms and back at the same place");
        var steps = new FrameWatch();
        steps.Journal(D(0, r, step: 3));
        steps.Journal(D(300, null, state: "gone", step: 3));
        steps.Journal(D(500, r, step: 4));
        A.Eq("", Kinds(steps), "the next step framing the same place is no blink");
    }

    public static void TestAFrameThatTwitchesIsCalledOut()
    {
        var w = new FrameWatch();
        var a = new Rectangle(100, 100, 120, 30);
        var b = new Rectangle(100, 160, 120, 30);
        w.See(T(0, a));
        w.Journal(D(0, a));
        w.Journal(D(400, b, why: "tracker: followed the text's pixels"));
        w.Journal(D(900, a, why: "OCR read it"));
        A.Check(Kinds(w).Contains("twitch"), $"a step aside and back while the target stood: {Kinds(w)}");
    }

    public static void TestAFrameShownForATargetNotOnScreenIsCalledOut()
    {
        var w = new FrameWatch();
        var r = new Rectangle(100, 100, 300, 36);
        w.Journal(D(0, r));
        for (long t = 0; t <= 1200; t += 100) { w.See(T(t, null)); w.Tick(t); }
        A.Eq("stale", Kinds(w), "the row was scrolled out of the list, the frame stayed");
        var uia = new FrameWatch();
        uia.Journal(D(0, r));
        for (long t = 0; t <= 1200; t += 100) { uia.See(T(t, null, reliable: false)); uia.Tick(t); }
        A.Eq("", Kinds(uia), "UI Automation not finding it is no proof it is gone");
    }

    public static void TestTheRobotsOwnMovesAreExpected()
    {
        var w = new FrameWatch { ExpectMovementUntil = 2000 };
        w.Journal(D(0, new Rectangle(100, 640, 300, 36)));
        w.Journal(D(500, new Rectangle(100, 640, 300, 20)));
        for (long t = 0; t <= 1000; t += 100) { w.See(T(t, new Rectangle(100, 400, 300, 36))); w.Tick(t); }
        A.Eq("", Kinds(w), "while the robot scrolls, a frame cut at the list's edge and a lag are expected");
    }

    public static void TestAFrameRoundTheWordsOfAWideRowIsOnIt()
    {
        var w = new FrameWatch();
        w.Journal(D(0, new Rectangle(110, 105, 70, 20)));
        for (long t = 0; t <= 1000; t += 100) { w.See(T(t, new Rectangle(100, 100, 300, 30))); w.Tick(t); }
        A.Eq("", Kinds(w), "the words inside their row are on the target");
    }

    public static void TestAFrameLeftBehindIsCaughtWhenTheJournalComesLate()
    {
        // the overlay drew the frame at 640; the row moved up at 100; the frame followed only at 1200 — and the
        // observer heard of both frames in one batch at 1300, with no tick in between
        var w = new FrameWatch();
        var old = new Rectangle(100, 640, 300, 36);
        var up = new Rectangle(100, 496, 300, 36);
        w.See(T(0, old));
        w.See(T(100, up));
        for (long t = 200; t <= 1300; t += 250) w.See(T(t, up));
        w.Journal(D(0, old));
        w.Journal(D(1200, up));
        w.Tick(1300);
        A.Eq("off", Kinds(w), "off from 100 to 1200, though no tick saw it");
    }

    public static void TestUiaIsGivenTimeToTellOfAMove()
    {
        var w = new FrameWatch();
        var old = new Rectangle(100, 640, 300, 36);
        var up = new Rectangle(100, 496, 300, 36);
        w.Journal(D(0, old));
        w.See(T(0, old, reliable: false));
        w.See(T(100, up, reliable: false));
        w.Journal(D(700, up));
        w.Tick(800);
        A.Eq("", Kinds(w), "UIA's word on the move may be late: 600 ms off by UIA is no finding");
    }

    public static void TestATargetTheRobotsClickCoveredIsGivenAMoment()
    {
        var w = new FrameWatch();
        var r = new Rectangle(100, 100, 190, 60);
        w.Journal(D(0, r));
        w.See(T(0, r));
        w.ActedUntil = 100 + FrameWatch.ActedMs;      // the right-click at 100 opened a menu over it
        for (long t = 150; t <= 1500; t += 100) { w.See(T(t, null)); w.Tick(t); }
        A.Eq("", Kinds(w), "the step ends a moment after its own click: no finding yet");
        for (long t = 1600; t <= 2300; t += 100) { w.See(T(t, null)); w.Tick(t); }
        A.Eq("stale", Kinds(w), "still there 0.7 s after the moment: a finding");
    }
}
