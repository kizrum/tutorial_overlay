using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

namespace TutorialOverlay.Tests;

/// <summary>
/// Screen-independent tests. Each public static void method named Test* runs; a failed Check throws.
/// Exit code = number of failed tests.
/// </summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--ocr-bench") return OcrBench.Run(args.Skip(1).ToArray());
        if (args.Length > 0 && args[0] == "--ocr-read") return OcrBench.ReadOut(args.Skip(1).ToArray());
        if (args.Length > 0 && args[0] == "--focus-dots") return OcrBench.FocusDots(args.Skip(1).ToArray());
        if (args.Length > 0 && args[0] == "--ocr-capture") return OcrBench.Capture(args.Skip(1).ToArray());
        if (args.Length > 0 && args[0] == "--autopilot") return Autopilot.Run(args.Skip(1).ToArray());
        if (args.Length > 0 && args[0] == "--shapes") return ShapeGallery.Run(args.Skip(1).ToArray());
        if (args.Length > 0 && args[0] == "--mascot") return MascotFilm.Run(args.Skip(1).ToArray());
        if (args.Length > 0 && args[0] == "--choice") return ChoiceBench.Run(args.Skip(1).ToArray(), text: false);
        if (args.Length > 0 && args[0] == "--choice-text") return ChoiceBench.Run(args.Skip(1).ToArray(), text: true);
        var filter = args.Length > 0 ? args[0] : null;
        var tests = typeof(Program).Assembly.GetTypes()
            .SelectMany(t => t.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static))
            .Where(m => m.Name.StartsWith("Test") && m.GetParameters().Length == 0)
            .Where(m => filter == null || $"{m.DeclaringType!.Name}.{m.Name}".Contains(filter, StringComparison.OrdinalIgnoreCase))
            .OrderBy(m => m.DeclaringType!.Name).ThenBy(m => m.Name)
            .ToList();
        int failed = 0;
        foreach (var t in tests)
        {
            var name = $"{t.DeclaringType!.Name}.{t.Name}";
            try
            {
                t.Invoke(null, null);
                Console.WriteLine($"  ok    {name}");
            }
            catch (System.Reflection.TargetInvocationException e)
            {
                failed++;
                Console.WriteLine($"  FAIL  {name}: {e.InnerException?.Message}");
            }
        }
        Console.WriteLine(failed == 0 ? $"all {tests.Count} passed" : $"{failed} of {tests.Count} failed");
        return failed;
    }
}

internal static class A
{
    public static void Check(bool cond, string what)
    {
        if (!cond) throw new Exception(what);
    }

    public static void Eq<T>(T expected, T actual, string what)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"{what}: expected <{expected}>, got <{actual}>");
    }

    public static JsonNode Json(string s) => JsonNode.Parse(s)!;
}
