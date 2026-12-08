using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

namespace TutorialOverlay.Tests;

/// <summary>The tutorial library: the tray's recent lessons and the settings' search over all of them.</summary>
public static class TutorialLibraryTests
{
    /// <summary>A library of the test's own, in a temporary folder; the user's is never touched.</summary>
    private static void WithLibrary(Action<string> body)
    {
        var root = Path.Combine(Path.GetTempPath(), "to-lib-" + Guid.NewGuid().ToString("N"));
        var dir = Path.Combine(root, "tutorials");
        Directory.CreateDirectory(dir);
        var was = Tutorials.DirForTests;
        Tutorials.DirForTests = dir;
        try { body(dir); }
        finally
        {
            Tutorials.DirForTests = was;
            try { Directory.Delete(root, true); } catch { }
        }
    }

    private static JsonObject Spec(string title, string app, int steps)
    {
        var s = new JsonArray();
        for (int i = 0; i < steps; i++) s.Add(new JsonObject { ["title"] = $"step {i}" });
        return new JsonObject { ["title"] = title, ["app"] = app, ["steps"] = s };
    }

    public static void TestRecentAreTheLastRunNotTheLastSaved()
    {
        WithLibrary(dir =>
        {
            for (int i = 0; i < 8; i++) Tutorials.Save(Spec($"Lesson {i}", "Paint", 3));
            A.Eq(0, Tutorials.Recent(5).Count, "nothing run yet: nothing recent");
            foreach (var n in new[] { "lesson-6", "lesson-1", "lesson-3" })
            {
                Tutorials.MarkRun(n);
                System.Threading.Thread.Sleep(1100);   // the record keeps whole seconds
            }
            var recent = Tutorials.Recent(5).Select(o => J.Str(o, "name")).ToList();
            A.Eq("lesson-3,lesson-1,lesson-6", string.Join(",", recent), "the last run first, only those run");
            Tutorials.MarkRun("Lesson 6");             // by its title too
            A.Eq("lesson-6", J.Str(Tutorials.Recent(5)[0], "name"), "run again: on top");
            A.Check(!Directory.GetFiles(dir).Any(f => f.EndsWith("tutorial-runs.json")), "the record is not a tutorial in the folder");
            A.Eq(8, Tutorials.List().Count, "the record does not show as a lesson");
        });
    }

    public static void TestOnlyFiveAndADeletedOneGoes()
    {
        WithLibrary(_ =>
        {
            for (int i = 0; i < 7; i++) { Tutorials.Save(Spec($"L{i}", "FL64", 2)); Tutorials.MarkRun($"l{i}"); }
            A.Eq(5, Tutorials.Recent(TrayIcon.RecentCount).Count, "the tray lists five");
            var top = J.Str(Tutorials.Recent(5)[0], "name")!;
            Tutorials.Delete(top);
            A.Check(Tutorials.Recent(5).All(o => J.Str(o, "name") != top), "a deleted lesson is not recent");
            A.Check(!JsonNode.Parse(File.ReadAllText(Tutorials.RunsPath))!.AsObject().ContainsKey(top), "nor in the record");
        });
    }

    public static void TestSearchFindsEveryWordInTitleNameOrApp()
    {
        var all = new[]
        {
            new JsonObject { ["title"] = "Фонк на минуту", ["name"] = "фонк-на-минуту", ["app"] = "FL64" },
            new JsonObject { ["title"] = "Пончик в Blender", ["name"] = "пончик-в-blender", ["app"] = "blender" },
            new JsonObject { ["title"] = "Настройка инструмента в FL Studio", ["name"] = "настройка", ["app"] = "FL64" },
        };
        string Names(string q) => string.Join(",", SettingsWindow.Filter(all, q).Select(o => J.Str(o, "name")));
        A.Eq(3, SettingsWindow.Filter(all, "").Count, "empty search: all");
        A.Eq("фонк-на-минуту,настройка", Names("fl64"), "by app, any case");
        A.Eq("пончик-в-blender", Names("ПОНЧИК"), "Cyrillic, any case");
        A.Eq("настройка", Names("fl инструмента"), "every word, in any order");
        A.Eq("", Names("photoshop"), "nothing found");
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
