using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

namespace TutorialOverlay.Tests;

// Spec parsing and checks: JSON helpers, pixel expressions, hotkeys, the model, lint, scale, the library, saved examples.

public static class JsonTests
{
    public static void TestNumbersFromStringsAndNumbers()
    {
        var o = A.Json("""{"a": 3, "b": "4.5", "c": "x", "d": true}""");
        A.Eq(3.0, J.Num(o, "a"), "number");
        A.Eq(4.5, J.Num(o, "b"), "numeric string");
        A.Eq(null, J.Num(o, "c"), "text");
        A.Eq(true, J.Bool(o, "d"), "bool");
        A.Eq(5, J.Int(A.Json("""{"v": 4.6}"""), "v"), "rounded int");
    }

    public static void TestBoolFromStrings()
    {
        A.Eq(true, J.Bool(A.Json("""{"v": "yes"}"""), "v"), "yes");
        A.Eq(false, J.Bool(A.Json("""{"v": "no"}"""), "v"), "no");
        A.Eq(true, J.Bool(A.Json("""{"v": 1}"""), "v"), "1");
    }

    public static void TestUnwrapDoubleEncoded()
    {
        var o = A.Json("""{"spec": "{\"title\":\"T\"}"}""");
        A.Eq("T", J.Str(J.Unwrap(J.Get(o, "spec")), "title"), "double-encoded object");
        A.Eq(2, J.Items(A.Json("[1, 2]")).Count(), "items of an array");
        A.Eq(1, J.Items(A.Json("""{"x":1}""")).Count(), "single object as one item");
    }

    public static void TestPoints()
    {
        A.Eq(new PointF(1, 2), J.Pt(A.Json("""{"p": [1, 2]}"""), "p"), "array point");
        A.Eq(new PointF(3, 4), J.Pt(A.Json("""{"p": {"x": 3, "y": 4}}"""), "p"), "object point");
    }

    public static void TestColors()
    {
        A.Eq(Color.FromArgb(255, 0x1A, 0xD2, 0x8F).ToArgb(), J.ParseColor("#1AD28F", Color.Black).ToArgb(), "hex");
        A.Eq(Color.FromArgb(255, 0xFF, 0x00, 0xFF).ToArgb(), J.ParseColor("#F0F", Color.Black).ToArgb(), "short hex");
        A.Eq(Color.Black.ToArgb(), J.ParseColor("not a colour", Color.Black).ToArgb(), "fallback");
    }
}

public static class PixelTests
{
    private static bool Eval(string expr, int r, int g, int b) => new PixelCheck { Expr = expr }.Evaluate(Color.FromArgb(r, g, b));

    public static void TestComparisons()
    {
        A.Check(Eval("r>140 && g<100", 200, 50, 0), "and: both true");
        A.Check(!Eval("r>140 && g<100", 200, 150, 0), "and: one false");
        A.Check(Eval("r>250 || b>=100", 0, 0, 100), "or");
        A.Check(Eval("g==128", 0, 128, 0), "equals");
        A.Check(Eval("g!=128", 0, 129, 0), "not equals");
    }

    public static void TestChannelsAndDifference()
    {
        A.Check(Eval("r-g>50", 200, 100, 0), "difference");
        A.Check(Eval("sat>100", 250, 100, 100), "saturation");
        A.Check(Eval("lum<30", 10, 10, 10), "luminance");
        A.Check(!Eval("foo>1", 255, 255, 255), "unknown channel is never true");
    }

    public static void TestColourDistance()
    {
        A.Check(Eval("~#1AD28F:40", 0x1A + 10, 0xD2 - 10, 0x8F), "near the colour");
        A.Check(!Eval("~#1AD28F:10", 0, 0, 0), "far from the colour");
    }
}

public static class KeyTests
{
    public static void TestParse()
    {
        var c = Keys.Parse("Ctrl+Alt+Right")!.Value;
        A.Eq(Native.MOD_CONTROL | Native.MOD_ALT, c.Mods, "mods");
        A.Eq(0x27u, c.Vk, "right arrow");
        A.Eq(0x75u, Keys.Parse("F6")!.Value.Vk, "F6");
        A.Eq((uint)'S', Keys.Parse("ctrl+s")!.Value.Vk, "letter");
        A.Eq(0xBBu, Keys.Parse("Ctrl++")!.Value.Vk, "plus key");
        A.Eq(null, Keys.Parse("Ctrl+Foo"), "unknown key");
        A.Eq(null, Keys.Parse("Ctrl"), "modifier only");
    }

    public static void TestFormatRoundTrip()
    {
        foreach (var s in new[] { "Ctrl+Alt+Z", "Shift+F6", "Ctrl+S" })
            A.Eq(Keys.Parse(s), Keys.Parse(Keys.Parse(s)!.Value.ToString()), "round trip " + s);
    }

    public static void TestSettingsHotkeys()
    {
        var s = new Settings().Apply(A.Json("""{"hotkeys": {"done": "Ctrl+Shift+D", "stop": "none"}, "lang": "en", "port": 99999}"""));
        A.Eq(Keys.Parse("Ctrl+Shift+D"), (Chord?)s.Hotkeys["done"], "hotkey replaced");
        A.Check(!s.Hotkeys.ContainsKey("stop"), "'none' turns a hotkey off");
        A.Eq("en", s.Lang, "language");
        A.Eq(null, s.Port, "out-of-range port ignored");
    }
}

public static class ModelTests
{
    public static void TestGridExpands()
    {
        var cells = Grid.Expand(A.Json("""{"id":"c","name":"Step {col}","grid":{"from":[10,20],"step":[24,0],"cells":[1,3]}}""")).ToList();
        A.Eq(2, cells.Count, "two cells");
        A.Eq("c-1-3", J.Str(cells[1], "id"), "cell id");
        A.Eq("Step 3", J.Str(cells[1], "name"), "name template");
        A.Eq(new PointF(58, 20), J.Pt(cells[1], "__cell"), "cell centre = from + (col-1)·step");
    }

    public static void TestStepDefaults()
    {
        var s = Step.Parse(A.Json("""{"title":"T","numbered":true,"targets":[{"anchor":{"process":"x"}},{"anchor":{"process":"x"},"optional":true}]}"""), null, 0);
        A.Eq(2, s.Targets.Count, "targets");
        A.Eq("all_clicked", s.Until.Single().Type, "default condition");
        A.Check(s.Targets.All(t => t.Shapes.Any(x => x.Type == "badge")), "numbered: badges added");
        A.Eq(1, s.Required.Count(), "optional target not required");
    }

    public static void TestAnchorInheritsTutorialApp()
    {
        var d = AnchorSpec.Parse(A.Json("""{"process":"FL64.exe"}"""), null);
        A.Eq("FL64", d.Process, ".exe dropped");
        var a = AnchorSpec.Parse(A.Json("""{"element":{"name":"Channel rack"},"offset":[5,6]}"""), d);
        A.Eq("FL64", a.Process, "inherited process");
        A.Eq(5f, a.Dx, "offset x");
        var screen = AnchorSpec.Parse(A.Json("""{"screen":true,"offset":[100,200]}"""), d);
        A.Check(screen.IsScreen, "screen:true is not inherited");
    }

    public static void TestConditionAliases()
    {
        A.Eq("appear", Condition.Norm("window_opened"), "alias");
        A.Eq("scroll", Condition.Norm("Wheel"), "case-insensitive");
        A.Eq("untill", Condition.Norm("untill"), "unknown stays as is");
        var key = Condition.Parse(A.Json("""{"type":"key","keys":["F6","Ctrl+S"]}"""), null);
        A.Eq(2, key.Keys.Count, "key chords");
        var thrown = false;
        try { Condition.Parse(A.Json("""{"type":"key","keys":"Ctrl+Nope"}"""), null); } catch (ArgumentException) { thrown = true; }
        A.Check(thrown, "bad key name is an error");
    }

    public static void TestTutorialState()
    {
        var t = new Tutorial();
        A.Check(t.Active, "running is active");
        A.Eq("running", t.StateName, "reported name");
        t.State = TutorialState.Waiting;
        A.Check(t.Active, "waiting is active");
        t.State = TutorialState.Stopped;
        A.Check(!t.Active, "stopped is not");
    }
}

public static class LintTests
{
    public static void TestCleanSpecHasNoWarnings()
    {
        var spec = A.Json("""
        { "title": "T", "app": "notepad", "steps": [
            { "id": "a", "title": "Click", "targets": [ { "name": "Bold", "anchor": { "element": [{ "name": "Bold", "role": "Button" }], "offset": [2, 3] },
                                                         "shapes": [{ "type": "circle", "r": 20 }], "check": { "at": [1, 2], "expr": "g>140" } } ],
              "until": [ "all_clicked", { "type": "appear", "title": "Font" }, { "type": "scroll", "in": { "element": { "name": "List" } }, "notches": 3 } ],
              "buttons": [{ "id": "y", "text": "Yes" }], "controls": ["back", "done"] } ] }
        """);
        var w = SpecLint.CheckSpec(spec);
        A.Eq(0, w.Count, "warnings: " + string.Join("; ", w));
    }

    public static void TestTyposAreReportedWithAGuess()
    {
        var spec = A.Json("""{ "title": "T", "steps": [ { "title": "x", "untill": ["all_clicked"], "tagrets": [] , "targets": [ { "ancor": {} } ] } ] }""");
        var w = SpecLint.CheckSpec(spec);
        A.Check(w.Any(x => x.StartsWith("steps[0].untill") && x.Contains("'until'")), "untill → until: " + string.Join("; ", w));
        A.Check(w.Any(x => x.StartsWith("steps[0].tagrets") && x.Contains("'targets'")), "swapped letters → targets");
        A.Check(w.Any(x => x.StartsWith("steps[0].targets[0].ancor") && x.Contains("'anchor'")), "nested target field");
    }

    public static void TestUnknownTypes()
    {
        var spec = A.Json("""{ "steps": [ { "until": [{ "type": "aper" }], "targets": [ { "shapes": [{ "type": "circel" }] } ], "controls": ["dne"] } ] }""");
        var w = SpecLint.CheckSpec(spec);
        A.Check(w.Any(x => x.Contains("unknown condition 'aper'")), "condition type");
        A.Check(w.Any(x => x.Contains("unknown shape 'circel'") && x.Contains("'circle'")), "shape type");
        A.Check(w.Any(x => x.Contains("unknown control 'dne'")), "control");
    }

    /// <summary>"window" is a title or {title, class}: anything else names no window, and the anchor looks in the app's.</summary>
    public static void TestTheWindowIsNamedByItsTitle()
    {
        string W(string window) => string.Join("; ", SpecLint.CheckSteps(A.Json("[{\"title\":\"t\",\"targets\":[{\"anchor\":{\"window\":" + window + ",\"element\":{\"name\":\"x\"}}}]}]"), 0));
        A.Eq("", W("\"Save as\""), "a title");
        A.Eq("", W("{\"title\":\"Save as\",\"class\":\"#32770\"}"), "title and class");
        A.Check(W("{\"titel\":\"Save as\"}").Contains("'title'"), "a typo inside: " + W("{\"titel\":\"Save as\"}"));
        A.Check(W("5").Contains("window"), "not text: " + W("5"));
        var a = AnchorSpec.Parse(A.Json("""{"window":{"title":"Save as","class":"#32770"}}"""), null);
        A.Eq("Save as", a.Window, "the title");
        A.Eq("#32770", a.WindowClass, "the class");
    }

    public static void TestDrawArguments()
    {
        A.Eq(0, SpecLint.CheckDraw(A.Json("""{"anchor":{"process":"x"},"shapes":[{"type":"label","text":"hi"}],"id":"m"}""")).Count, "clean draw");
        A.Check(SpecLint.CheckDraw(A.Json("""{"shapes":[],"dismisOnClick":false}""")).Any(x => x.Contains("'dismissOnClick'")), "draw typo");
    }

    public static void TestDistance()
    {
        A.Eq(1, SpecLint.Distance("tagrets", "targets"), "transposition is one edit");
        A.Eq(1, SpecLint.Distance("untill", "until"), "one extra letter");
    }
}

public static class ScaleTests
{
    public static void TestPixelFieldsScaled()
    {
        var steps = A.Json("""
        [ { "title": "x", "anchor": { "process": "p", "offset": [10, 20], "hwnd": 1234 },
            "targets": [ { "shapes": [{ "type": "circle", "x": 4, "y": 6, "r": 10, "thickness": 3 }], "grid": { "from": [2, 2], "step": [10, 0], "cols": 4 } } ],
            "until": [ { "type": "trace", "path": [[0, 0], [100, 50]], "tolerance": 24 }, { "type": "drag", "from": { "anchor": { "process": "p" }, "rect": [0, 0, 10, 10] } } ] } ]
        """);
        SpecScale.Apply(steps, 2);
        var s = steps[0]!;
        A.Eq("[20,40]", s["anchor"]!["offset"]!.ToJsonString(), "anchor offset");
        A.Eq(1234.0, J.Num(s["anchor"], "hwnd"), "hwnd untouched");
        var sh = s["targets"]![0]!["shapes"]![0]!;
        A.Eq(8.0, J.Num(sh, "x"), "shape x");
        A.Eq(20.0, J.Num(sh, "r"), "radius");
        A.Eq(3.0, J.Num(sh, "thickness"), "line width (already DPI-scaled) untouched");
        A.Eq("[20,0]", s["targets"]![0]!["grid"]!["step"]!.ToJsonString(), "grid step");
        A.Eq(4.0, J.Num(s["targets"]![0]!["grid"], "cols"), "count untouched");
        A.Eq("[[0,0],[200,100]]", s["until"]![0]!["path"]!.ToJsonString(), "trace path");
        A.Eq(24.0, J.Num(s["until"]![0], "tolerance"), "tolerance (scaled at run time) untouched");
        A.Eq("[0,0,20,20]", s["until"]![1]!["from"]!["rect"]!.ToJsonString(), "drag rect inside an object");
        A.Eq("p", J.Str(s["until"]![1]!["from"]!["anchor"], "process"), "anchor object itself untouched");
    }

    public static void TestArrowDirectionUntouched()
    {
        var n = A.Json("""[{ "shapes": [{ "type": "arrow", "from": "nw" }] }]""");
        SpecScale.Apply(n, 1.5);
        A.Eq("nw", J.Str(n[0]!["shapes"]![0], "from"), "direction word");
    }
}

public static class LibraryTests
{
    public static void TestSlug()
    {
        A.Eq("fl-studio-урок-1", Tutorials.Slug("  FL Studio: урок #1 "), "letters of any script kept");
        A.Eq("con-1", Tutorials.Slug("Con"), "reserved device name");
        A.Eq("nul-1", Tutorials.Slug("NUL"), "reserved, any case");
        A.Check(Tutorials.Slug(new string('a', 100)).Length <= 60, "length limit");
    }

    public static void TestTemplatesUsedBySpec()
    {
        var spec = A.Json("""
        { "steps": [ { "anchor": { "find": { "template": "kick" } },
                       "targets": [ { "anchor": { "find": "snare" } }, { "anchor": { "find": { "text": "Kick" } } } ] } ],
          "templates": { "old": "AAAA" } }
        """);
        var ids = TemplateStore.UsedBy(spec);
        A.Check(ids.SetEquals(new[] { "kick", "snare" }), "template ids: " + string.Join(",", ids));
    }

    public static void TestTemplateFileNamesKeepIdsApart()
    {
        A.Check(TemplateStore.FileOf("C5") != TemplateStore.FileOf("c5"), "case matters");
        A.Check(TemplateStore.FileOf("a/b") != TemplateStore.FileOf("a-b"), "punctuation matters");
    }
}

/// <summary>
/// The local examples/ folder: real tutorials kept on this computer only (gitignored — tutorial specs never go into
/// the repository). Where it is absent these tests have nothing to check and pass.
/// </summary>
public static class ExampleTests
{
    private static string? Dir()
    {
        for (int up = 0; up < 8; up++)
        {
            var dir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, string.Concat(Enumerable.Repeat("../", up)), "examples"));
            if (Directory.Exists(dir) && File.Exists(Path.Combine(dir, "..", "TutorialOverlay.csproj"))) return dir;
        }
        return null;
    }

    /// <summary>The examples are real, working tutorials: the lint must find nothing in them.</summary>
    public static void TestExamplesHaveNoUnknownFields()
    {
        if (Dir() is not string dir) return;
        var problems = new List<string>();
        foreach (var f in Directory.GetFiles(dir, "*.json"))
        {
            var n = JsonNode.Parse(File.ReadAllText(f));
            var w = J.Has(n, "steps") || J.Has(n, "spec") ? SpecLint.CheckSpec(J.Get(n, "spec") ?? n) : SpecLint.CheckSteps(J.Get(n, "steps") ?? n, 0);
            problems.AddRange(w.Select(x => $"{Path.GetFileName(f)}: {x}"));
        }
        A.Check(problems.Count == 0, string.Join("\n    ", problems.Prepend("")));
    }

    /// <summary>Pixel offsets fit one display scale: every example must say which, or another screen breaks it.</summary>
    public static void TestExamplesSayTheirScale()
    {
        if (Dir() is not string dir) return;
        var missing = Directory.GetFiles(dir, "*.json").Where(f => J.Num(JsonNode.Parse(File.ReadAllText(f)), "scale") is not > 0).Select(Path.GetFileName).ToList();
        A.Check(missing.Count == 0, "no \"scale\" in: " + string.Join(", ", missing));
    }
}

public static class VolatileNameTests
{
    public static void TestNumbersThatChangeAreFlagged()
    {
        A.Check(Engine.VolatileNote("Ln 36, Col 1") != null, "cursor position");
        A.Check(Engine.VolatileNote("10:54 PM") != null, "time");
        A.Check(Engine.VolatileNote("3 unread messages")?.Contains("unread messages") == true, "suggests the steady part");
    }

    public static void TestShortcutsAndPlainNamesAreNot()
    {
        A.Check(Engine.VolatileNote("Split Terminal (Ctrl+Shift+5)") == null, "shortcut digits");
        A.Check(Engine.VolatileNote("Run (F5)") == null, "function key");
        A.Check(Engine.VolatileNote("Explorer (Ctrl+Shift+E)") == null, "no digits");
        A.Check(Engine.VolatileNote(null) == null, "no name");
    }
}

public static class MissingTargetTests
{
    public static void TestOnlyUnresolvedAnchorsCountAsMissing()
    {
        foreach (var v in new[] { "element not found", "window not found", "text not visible", "template not visible", "no visible window" })
            A.Check(Engine.IsMissing(v), v);
        // resolved but not shown right now: the window is there, the target too — nothing to report
        foreach (var v in new[] { "visible", "occluded", "inactive", "offscreen", "scroll-down", "later", "resolving", "minimized", "searching" })
            A.Check(!Engine.IsMissing(v), v);
    }
}
