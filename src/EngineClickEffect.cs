using System;
using System.Drawing;
using System.Linq;
using System.Text.Json.Nodes;

namespace TutorialOverlay;

/// <summary>
/// A click on what opens the next step's menu or window counts once something opened. An app may spend the click on
/// something else — Blender's splash closes on it, and the Add menu never opens — and the lesson moved on to "pick
/// Mesh" in a menu that was not there. The app's own pixels around the target are pictured while the step waits; after
/// the click a new window of the app, or a large change there, is the menu or window. Nothing within a moment: the
/// click is not counted and the card asks for it again.
/// </summary>
internal static partial class Engine
{
    private const int EffectWaitMs = 1200, LateOpenMs = 8000, EffectLookMs = 120, EffectShotEveryMs = 600, EffectShotMaxAgeMs = 2500, EffectShotReuseMs = 300;

    /// <summary>The hint the overlay put on the card for a click that opened nothing (cleared when that is over).</summary>
    private static string? _noEffectHint;

    /// <summary>
    /// Clicking <paramref name="m"/> should open the next step's menu (inMenu) or window (find.in): only a plain click
    /// target of a step that waits for its clicks. "opens" and "check" targets have their own way to tell.
    /// </summary>
    private static bool OpensNext(Tutorial t, Step s, Mark m)
    {
        if (t.State != TutorialState.Running || !ReferenceEquals(t.Current, s) || t.Index + 1 >= t.Steps.Count) return false;
        if (m.Opens != null || m.Check != null || !m.DismissOnClick || m.Anchor.IsScreen) return false;
        if (s.Until.Count != 1 || s.Until[0].Type != "all_clicked") return false;
        var next = t.Steps[t.Index + 1];
        return next.InMenu || next.Targets.Any(x => x.Anchor.Find is { HasIn: true, InMain: false });
    }

    /// <summary>Each frame of an active step: pictures before the click, looks after it.</summary>
    private static void WatchClickEffect(Tutorial t, Step s, DateTime now)
    {
        foreach (var m in s.Targets)
        {
            if (m.LateSince is DateTime late) LookForLateWindow(s, m, late, now);
            if (m.EffectShooting) continue;
            if (m.EffectArmedAt is DateTime armed) { LookForEffect(t, s, m, armed, now); continue; }
            if (m.Satisfied || m.Geo is not { } g || g.A.Root == IntPtr.Zero || !OpensNext(t, s, m)) continue;
            if (m.EffectBefore is { } b && (now - b.At).TotalMilliseconds < EffectShotEveryMs) continue;
            var root = g.A.Root;
            var area = ClickEffect.AreaAround(g.TargetBounds, Native.FrameRect(root), g.A.Scale);
            var tb = Rectangle.Round(g.TargetBounds);
            tb.Inflate((int)(8 * g.A.Scale), (int)(8 * g.A.Scale));
            var ignore = new Rectangle(tb.X - area.X, tb.Y - area.Y, tb.Width, tb.Height);
            var (pids, scale, epoch) = (g.A.Pids, g.A.Scale, m.Epoch);
            m.EffectShooting = true;
            System.Threading.Tasks.Task.Run(() =>
            {
                ClickEffect.Shot? shot = null;
                try
                {
                    shot = ClickEffect.Take(root, area, EffectShotReuseMs);
                    if (shot != null) { shot.Ignore = ignore; shot.Pids = pids; shot.Scale = scale; }
                }
                catch (Exception e) { Log.Debug("click effect: picture failed: " + e.Message); }
                lock (Sync)
                {
                    m.EffectShooting = false;
                    // clicked meanwhile: this picture may already show what the click opened
                    if (shot == null || m.Epoch != epoch || m.EffectArmedAt != null) { shot?.Dispose(); return; }
                    m.EffectBefore?.Dispose();
                    m.EffectBefore = shot;
                }
            });
        }
    }

    /// <summary>On a hit: wait for something to open instead of counting it now. False when it cannot be told.</summary>
    private static bool ArmClickEffect(Tutorial? t, Step? s, Mark m)
    {
        if (t == null || s == null || m.Dismissed || !OpensNext(t, s, m)) return false;
        // no picture from just before, or of another window: count the click as before
        if (m.EffectBefore is not { } b || m.Geo is not { } g || b.Root != g.A.Root || (DateTime.UtcNow - b.At).TotalMilliseconds > EffectShotMaxAgeMs) return false;
        m.EffectArmedAt = DateTime.UtcNow;
        m.EffectCheckedAt = default;
        m.LateSince = null;
        ClearNoEffectHint(s);
        return true;
    }

    private static void LookForEffect(Tutorial t, Step s, Mark m, DateTime armed, DateTime now)
    {
        if ((now - armed).TotalMilliseconds < EffectLookMs || (now - m.EffectCheckedAt).TotalMilliseconds < EffectLookMs) return;
        if (m.EffectBefore is not { } b0) { m.EffectArmedAt = null; m.Dismissed = true; s.History.Push((m, false)); return; }
        var before = b0.CloneShot();
        int epoch = m.Epoch;
        var (pids, root) = (before.Pids, before.Root);
        // a menu opens against what opens it: only a change joined to the target counts (a popup the click shut
        // elsewhere is no menu); a window may come up anywhere
        bool menu = t.Index + 1 < t.Steps.Count && t.Steps[t.Index + 1].InMenu;
        m.EffectShooting = true;
        m.EffectCheckedAt = now;
        System.Threading.Tasks.Task.Run(() =>
        {
            string? how = null;
            long changed = -1;
            try
            {
                if (!Native.IsWindow(before.Root) || Native.IsIconic(before.Root)) how = "window";
                // a menu or window of its own (Win32 menus, WinUI popups, dialogs)
                else if (Resolver.Since.Any(kv => kv.Value >= armed.AddMilliseconds(-150) && kv.Key != before.Root
                                                  && Native.IsWindowVisible(kv.Key) && before.Pids.Contains(Native.ProcessId(kv.Key))))
                    how = "new window";
                // a popup of another process over the area (a web page's drop-down, drawn by the browser's process)
                else if (ClickEffect.NewWindowOver(before)) how = "new window near";
                else
                {
                    using var after = ClickEffect.Take(before.Root, before.Area, 0);
                    if (after == null) how = "unknown";   // cannot look: as it was before, the click counts
                    else
                    {
                        changed = menu ? ClickEffect.ChangedNear(before.Bmp, after.Bmp, before.Ignore, before.Scale)
                                       : ClickEffect.Changed(before.Bmp, after.Bmp, before.Ignore);
                        if (ClickEffect.Opened(changed, before.Scale)) how = "drawn";
                    }
                }
            }
            catch (Exception e) { Log.Debug("click effect: look failed: " + e.Message); how = "unknown"; }
            finally { before.Dispose(); }
            lock (Sync)
            {
                m.EffectShooting = false;
                if (m.Epoch != epoch || m.EffectArmedAt != armed) return;
                bool current = ReferenceEquals(_tut?.Current, s);
                if (how != null)
                {
                    m.EffectArmedAt = null;
                    m.Dismissed = true;
                    if (current) s.History.Push((m, false));
                    ClearNoEffectHint(s);
                    Log.Info($"click effect: {m.Id} opened something ({how}{(changed >= 0 ? $", {changed} px changed" : "")}) after {(DateTime.UtcNow - armed).TotalMilliseconds:0} ms");
                    _stepVersion++;
                }
                else if ((DateTime.UtcNow - armed).TotalMilliseconds > EffectWaitMs)
                {
                    m.EffectArmedAt = null;
                    // a slow app may still open it (Steam's menu came 4.8 s after the click): watched a while longer
                    m.LateSince = armed; m.LatePids = pids; m.LateRoot = root;
                    var loc = Settings.Current.Text;
                    // the words the user sees on it, not the target's id ("s0t0")
                    string what = m.Label ?? m.Anchor.Find?.Text ?? m.Anchor.Path.LastOrDefault()?.Name ?? s.Title;
                    NoteNoEffect(m);
                    Events.Emit("no_effect", new()
                    {
                        ["mark"] = m.Id, ["name"] = m.Label, ["step"] = _tut?.Index, ["waitedMs"] = EffectWaitMs, ["changedPx"] = changed,
                        ["note"] = "the click opened nothing (no menu or window): not counted, the card asks for it again — the app may have spent it on something else (a popup it closed)",
                    });
                    if (current && s.Hint == null)
                    {
                        s.Hint = _noEffectHint = string.Format(loc.ClickNoEffect, what);
                        s.HintTitle = loc.ClickNoEffectTitle;
                    }
                    _stepVersion++;
                }
            }
        });
    }

    /// <summary>
    /// After "the click opened nothing": a window of the app that opens within <see cref="LateOpenMs"/> of that click
    /// is what it opened, late. Steam's menu came 4.8 s after the click; the step went on only when the next step's
    /// target was read in it, 1.4 s later still — and the user, told to click again, shut the menu meanwhile.
    /// </summary>
    private static void LookForLateWindow(Step s, Mark m, DateTime late, DateTime now)
    {
        if ((now - late).TotalMilliseconds > LateOpenMs || m.Satisfied || m.LatePids is not { Length: > 0 } pids) { m.LateSince = null; return; }
        var root = m.LateRoot;
        if (!Resolver.Since.Any(kv => kv.Value >= late.AddMilliseconds(-150) && kv.Key != root
                                      && Native.IsWindowVisible(kv.Key) && pids.Contains(Native.ProcessId(kv.Key)))) return;
        m.LateSince = null;
        m.Dismissed = true;
        s.History.Push((m, false));
        ClearNoEffectHint(s);
        Log.Info($"click effect: {m.Id} opened a window late, {(now - late).TotalMilliseconds:0} ms after the click: counted");
        _stepVersion++;
    }

    private static void ClearNoEffectHint(Step s)
    {
        if (_noEffectHint == null || s.Hint != _noEffectHint) return;
        s.Hint = null;
        s.HintTitle = null;
        _noEffectHint = null;
        _stepVersion++;
    }
}
