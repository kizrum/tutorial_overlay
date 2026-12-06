using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Linq;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Threading;

namespace TutorialOverlay;

/// <summary>Following a found text between OCR reads: its own pixels looked for around where it was, scrolling and content watched.</summary>
internal static partial class Finder
{
    // =========================================================== following a found text between OCR reads

    /// <summary>The look of a found text (its own pixels) and where it is now on screen.</summary>
    private sealed class Track
    {
        public byte[] Px = Array.Empty<byte>();
        public int[] Ink = Array.Empty<int>();   // the letters' own pixels: what makes it this word, not background
        public int W, H;
        public Rectangle Screen;       // where the text is now
        public RectangleF View;        // the area it lives in (the element / within): never followed outside it
        public IntPtr Root;
        public DateTime MovedAt, MovedBefore;   // its last two steps: two within a second is a scroll, one a jump
        /// <summary>Followed as it scrolled (two steps within the last second), not one jump right before it was lost.</summary>
        public bool Scrolling => (DateTime.UtcNow - MovedBefore).TotalSeconds < 1;
        public DateTime RestUntil;     // after a failed search: a short pause instead of searching 30 times a second
        // the content around a text that stays put: it scrolling past means this is a pinned copy (a sticky header)
        public byte[]? PrevImg;
        public Rectangle PrevRegion;
        public DateTime PrevAt;
        public int ContentAcc;         // px the content moved past it (+ down), since it last moved itself
        public DateTime ContentAt;

        /// <summary>A pinned copy disappearing: the real line went the way the content was going.</summary>
        public string? Went() =>
            Math.Abs(ContentAcc) >= H && (DateTime.UtcNow - ContentAt).TotalSeconds < 3 ? (ContentAcc > 0 ? "down" : "up") : null;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();

    /// <summary>The anchor's app is the foreground one (anchors without a process always count).</summary>
    private static bool AppInFront(AnchorSpec a)
    {
        if (a.Process == null) return true;
        int pid = Native.ProcessId(GetForegroundWindow());
        // cached name lookup: a Process object per anchor per pass is needless garbage
        return pid != 0 && Engine.ProcName(pid).Equals(a.Process, StringComparison.OrdinalIgnoreCase);
    }

    private static readonly ConcurrentDictionary<string, Track> Tracks = new();
    /// <summary>The last follower of a text that was lost: its letters, to tell "repainted" from "gone" later.</summary>
    private static readonly ConcurrentDictionary<string, Track> LostTracks = new();
    private const int TrackMs = 33;
    private const float TrackMaxScore = 0.16f;
    private const int RestMs = 250;

    /// <summary>Pixels clearly off the background (the median): the letters.</summary>
    private static int[] InkOf(byte[] px)
    {
        if (px.Length == 0) return Array.Empty<int>();
        var sorted = (byte[])px.Clone();
        Array.Sort(sorted);
        int bg = sorted[sorted.Length / 2];
        var ink = new List<int>();
        for (int i = 0; i < px.Length; i++) if (Math.Abs(px[i] - bg) > 40) ink.Add(i);
        // hardly any ink (very faint text): fall back to every pixel
        return ink.Count >= 12 ? ink.ToArray() : Enumerable.Range(0, px.Length).ToArray();
    }

    /// <param name="shotArea">where <paramref name="shot"/> was taken (screen)</param>
    /// <param name="view">the whole area the text lives in</param>
    private static void StartTracking(string key, Bitmap shot, RectangleF m, RectangleF shotArea, RectangleF view, IntPtr root)
    {
        var crop = Rectangle.Intersect(Rectangle.Round(m), new Rectangle(0, 0, shot.Width, shot.Height));
        if (crop.Width < 6 || crop.Height < 6) return;
        using var part = shot.Clone(crop, PixelFormat.Format32bppArgb);
        var px = Template.GrayFull(part);
        var t = new Track
        {
            Px = px, Ink = InkOf(px), W = crop.Width, H = crop.Height, Root = root, View = view,
            Screen = new Rectangle((int)shotArea.X + crop.X, (int)shotArea.Y + crop.Y, crop.Width, crop.Height),
        };
        // re-confirmed in the same place: keep what was seen of the content scrolling past it
        if (Tracks.TryGetValue(key, out var old) && Math.Abs(old.Screen.Y - t.Screen.Y) <= 3 && Math.Abs(old.Screen.X - t.Screen.X) <= 3)
        {
            t.ContentAcc = old.ContentAcc; t.ContentAt = old.ContentAt; t.MovedAt = old.MovedAt; t.MovedBefore = old.MovedBefore;
        }
        Tracks[key] = t;
    }

    /// <summary>
    /// OCR runs a few times a second — too slow for a highlight to ride along with scrolling text. In between,
    /// the text's own pixels are looked for around where it was, ~30 times a second (plain pixel matching on a
    /// small piece of screen, cheap): a still text costs one comparison, a moving one is followed smoothly, and
    /// the next OCR read confirms it is still the right word. A doubtful match moves nothing.
    /// </summary>
    private static void TrackLoop()
    {
        while (!_stop)
        {
            var wanted = _wanted.Select(a => a.Key).ToHashSet();
            foreach (var key in Tracks.Keys.Where(k => !wanted.Contains(k)).ToList()) Tracks.TryRemove(key, out _);
            foreach (var (key, tr) in Tracks.ToArray())
            {
                try { Follow(key, tr); }
                catch (Exception e) { Log.Debug("tracker: " + e.Message); }
            }
            Thread.Sleep(Tracks.IsEmpty ? 150 : TrackMs);
        }
    }

    private static void Follow(string key, Track tr)
    {
        if (Get(key) is not { Found: true } cur || Native.IsIconic(tr.Root) || DateTime.UtcNow < tr.RestUntil) return;
        // the screen must show the app's own window where the text is (not another window on top, not minimised)
        var mid = new PointF(tr.Screen.X + tr.Screen.Width / 2f, tr.Screen.Y + tr.Screen.Height / 2f);
        if (Native.HitWindow(mid).root != tr.Root) return;
        // look around the last place: far up and down (scrolling), a little sideways
        int my = Math.Max(160, tr.H * 6), mx = Math.Max(40, tr.W / 3);
        var region = Rectangle.Intersect(Rectangle.Inflate(tr.Screen, mx, my), Rectangle.Round(tr.View));
        region.Intersect(Native.FrameRect(tr.Root));
        if (region.Width < tr.W || region.Height < tr.H) return;
        // the app's own pixels, not the screen: our frame and mascot drawn over the word (unless hidden from
        // capture) would not match the word's picture, and the tracker would chase its own reflection
        using var shot = ScreenCapture.CaptureWindow(tr.Root, region, 30);
        if (shot == null || shot.Width != region.Width || shot.Height != region.Height) return;
        var img = Template.GrayFull(shot);
        int iw = shot.Width, ih = shot.Height;
        int lx = tr.Screen.X - region.X, ly = tr.Screen.Y - region.Y;
        // compared on the letters only: mostly-background templates otherwise "match" any near-empty spot, and a
        // changed background (selection, current-line highlight) would otherwise hide the very word
        float Score(int x, int y, int step)
        {
            if (x < 0 || y < 0 || x + tr.W > iw || y + tr.H > ih) return 1;
            long sad = 0, n = 0;
            for (int i = 0; i < tr.Ink.Length; i += step)
            {
                int o = tr.Ink[i], ty = o / tr.W, tx = o % tr.W;
                sad += Math.Abs(img[(y + ty) * iw + x + tx] - tr.Px[o]);
                n++;
            }
            return n == 0 ? 1 : sad / (float)(n * 255);
        }
        // still where it was: only keep an eye on whether the content scrolls past it
        float here = Score(lx, ly, 1);
        // the look before this one, taken where the text stood then: a move is checked against it below
        byte[]? prevImg = tr.PrevImg;
        var prevRegion = tr.PrevRegion;
        if (here < TrackMaxScore * 0.5f) { WatchContent(tr, img, iw, ih, region, ly, false); return; }
        WatchContent(tr, img, iw, ih, region, ly, true);
        int bx = -1, by = -1;
        float best = float.MaxValue;
        void Scan(int x0, int x1)
        {
            for (int y = 0; y + tr.H <= ih; y += 2)
                for (int x = Math.Max(0, x0); x <= Math.Min(iw - tr.W, x1); x += 2)
                {
                    float v = Score(x, y, 3);
                    if (v < best) { best = v; bx = x; by = y; }
                }
        }
        // scrolling moves text up or down: its own column first (a few hundred positions), the whole
        // neighbourhood only if that finds nothing good
        Scan(lx - 4, lx + 4);
        if (best > TrackMaxScore * 1.3f) Scan(0, iw - tr.W);
        // nothing fits better, and the old place still looks like the word on another background (the pointer
        // hovers the tab and highlights it, or a neighbour): it is there — OCR checks it, the mark stays meanwhile.
        // Scrolled away, the old place shows something else entirely and this does not hold
        if (best > TrackMaxScore && here < TrackMaxScore * 2.5f)
        {
            tr.RestUntil = DateTime.UtcNow.AddMilliseconds(RestMs);
            return;
        }
        if (best > TrackMaxScore * 1.3f) { FollowFar(key, tr, cur); return; }
        if (bx < 0) return;
        int fx = bx, fy = by;
        best = float.MaxValue;
        for (int y = by - 2; y <= by + 2; y++)
            for (int x = bx - 2; x <= bx + 2; x++)
            {
                float v = Score(x, y, 1);
                if (v < best) { best = v; fx = x; fy = y; }
            }
        if (best > TrackMaxScore) { if (here >= TrackMaxScore * 2.5f) Lost(key, tr, cur); else tr.RestUntil = DateTime.UtcNow.AddMilliseconds(RestMs); return; }
        var moved = new Rectangle(region.X + fx, region.Y + fy, tr.W, tr.H);
        // the pointer rests on the text (a hand on a menu row, no wheel, no button held): the row lighting up under it
        // is no move. Steam's menu row turns another colour, the letters' picture fits a spot a row lower better, and
        // the frame jumped there as the hand arrived. A scroll comes with the wheel or a drag; OCR still decides
        // A text that really moves takes its surroundings along: a scroll shifts the rows round it by as much. A row
        // lighting up under the hand changes in place, and the letters' picture only fits a neighbour better: Steam's
        // frame rode along row by row as the hand went down the menu. With no earlier look to compare, the hand over
        // the window and nothing scrolling it (no wheel, button or scroll key) is taken as no move. OCR still decides
        bool? along = moved.Location == tr.Screen.Location ? null
            : ContentMoved(prevImg, prevRegion, img, region, moved.X - tr.Screen.X, moved.Y - tr.Screen.Y);
        if (moved.Location != tr.Screen.Location && (Hovered(tr) || along == false || along == null && PointerOver(tr)))
        {
            tr.RestUntil = DateTime.UtcNow.AddMilliseconds(RestMs);
            return;
        }
        // the old place only looks a little different (the pointer hovers the tab, it got selected): a spot that
        // fits only somewhat better is a neighbouring row, not the word gone there — stay, OCR decides
        if (moved.Location != tr.Screen.Location && here <= TrackMaxScore && best > here * 0.6f)
        {
            tr.RestUntil = DateTime.UtcNow.AddMilliseconds(RestMs);
            return;
        }
        if (moved.Location == tr.Screen.Location || Jitter(moved.X - tr.Screen.X, moved.Y - tr.Screen.Y, tr.H))
        {
            // it is where it was, only looks a little different (hovered, selected, redrawn): the full search found
            // nothing new — rest instead of repeating it 30 times a second until the look changes back
            tr.RestUntil = DateTime.UtcNow.AddMilliseconds(RestMs);
            return;
        }
        tr.ContentAcc = 0;
        tr.PrevImg = null;
        tr.Screen = moved;
        tr.MovedBefore = tr.MovedAt;
        tr.MovedAt = DateTime.UtcNow;
        var frame = Native.FrameRect(tr.Root);
        var c = new PointF(moved.X + moved.Width / 2f, moved.Y + moved.Height / 2f);
        // the rest of what was found (the control's box, the window) moves along: only the place changes
        Results[key] = cur with { Rel = new PointF(c.X - frame.X, c.Y - frame.Y), LastRel = cur.Rel, At = DateTime.UtcNow, Why = "tracker: followed the text's pixels" };
    }

    /// <summary>The pointer is on the followed text's line (its box, a line's height round it), no wheel turned and no
    /// button held a moment ago: what changes there now is the hover's doing.</summary>
    private static bool Hovered(Track tr)
    {
        if (!Native.GetCursorPos(out var p)) return false;
        if (!Rectangle.Inflate(tr.Screen, Math.Max(tr.H * 2, 40), tr.H).Contains(p.X, p.Y)) return false;
        if ((DateTime.UtcNow - WheelAt).TotalMilliseconds < WheelSettleMs) return false;
        bool held = (Native.GetAsyncKeyState(0x01) & 0x8000) != 0 || (Native.GetAsyncKeyState(0x02) & 0x8000) != 0;
        return !held;
    }

    /// <summary>A wheel turned a moment ago, or a button or a scrolling key held now: something that scrolls.</summary>
    private static bool ScrollInputNow(DateTime now)
    {
        if ((now - WheelAt).TotalMilliseconds < 2000) return true;
        foreach (int vk in new[] { 0x01, 0x02, 0x20, 0x21, 0x22, 0x23, 0x24, 0x26, 0x28 })
            if ((Native.GetAsyncKeyState(vk) & 0x8000) != 0) { _scrollKeyAt = now; return true; }
        // a smooth scroll goes on after the key or the button is let go
        return (now - _scrollKeyAt).TotalMilliseconds < 1500;
    }
    private static DateTime _scrollKeyAt;

    /// <summary>The pointer is over the followed text's window, no wheel turned and no button held a moment ago.</summary>
    private static bool PointerOver(Track tr)
    {
        if (!Native.GetCursorPos(out var p)) return false;
        if (Native.HitWindow(new PointF(p.X, p.Y)).root != tr.Root) return false;
        if ((DateTime.UtcNow - WheelAt).TotalMilliseconds < WheelSettleMs) return false;
        // buttons (a drag scrolls) and the keys that scroll: space, PgUp/PgDn, End/Home, arrows
        foreach (int vk in new[] { 0x01, 0x02, 0x20, 0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28 })
            if ((Native.GetAsyncKeyState(vk) & 0x8000) != 0) return false;
        return true;
    }

    /// <summary>
    /// A step of the follower that is a hover animation, not a move: menus and lists scroll up and down, but a hovered
    /// item slides or indents sideways (up to half a line), and its highlight shifts the best fit by a pixel or two
    /// up or down. Followed, each such step made the mark shake. A real scroll is not lost: the offset is measured
    /// from where the mark stays, so it grows past this and is followed then; a sideways scroll moves further at once.
    /// </summary>
    internal static bool Jitter(int dx, int dy, int lineHeight) =>
        dy == 0 ? Math.Abs(dx) <= Math.Max(6, lineHeight / 2) : Math.Abs(dy) <= 2 && Math.Abs(dx) <= 3;

    /// <summary>
    /// A fast flick moves the text further than the near search looks: its own column over the whole area.
    /// </summary>
    private static void FollowFar(string key, Track tr, FindResult cur)
    {
        var col = Rectangle.Intersect(new Rectangle(tr.Screen.X - 6, (int)tr.View.Y, tr.W + 12, (int)tr.View.Height), Rectangle.Round(tr.View));
        col.Intersect(Native.FrameRect(tr.Root));
        if (col.Width < tr.W || col.Height < tr.H) { Lost(key, tr, cur); return; }
        using var shot = ScreenCapture.CaptureWindow(tr.Root, col, 30);
        if (shot == null || shot.Width != col.Width || shot.Height != col.Height) return;
        var img = Template.GrayFull(shot);
        int iw = shot.Width, ih = shot.Height;
        float Score(int x, int y, int step)
        {
            if (x < 0 || y < 0 || x + tr.W > iw || y + tr.H > ih) return 1;
            long sad = 0, n = 0;
            for (int i = 0; i < tr.Ink.Length; i += step)
            {
                int o = tr.Ink[i];
                sad += Math.Abs(img[(y + o / tr.W) * iw + x + o % tr.W] - tr.Px[o]);
                n++;
            }
            return n == 0 ? 1 : sad / (float)(n * 255);
        }
        float best = float.MaxValue; int bx = 0, by = 0;
        var rowBest = new float[ih];
        for (int y = 0; y + tr.H <= ih; y += 2)
        {
            rowBest[y] = float.MaxValue;
            for (int x = 0; x + tr.W <= iw; x += 2)
            {
                float v = Score(x, y, 3);
                if (v < rowBest[y]) rowBest[y] = v;
                if (v < best) { best = v; bx = x; by = y; }
            }
        }
        // the best fit on any other line: a list of look-alike rows ("Item 25", "Item 28") has one close to it
        float other = float.MaxValue;
        for (int y = 0; y + tr.H <= ih; y += 2)
            if (Math.Abs(y - by) >= tr.H && rowBest[y] < other) other = rowBest[y];
        // compared as measured: both from the coarse pass. The refined best (every pixel, ±2 px) came out lower than
        // any coarse fit can, and "Item 30" five rows down passed as the text — the frame sat there for half a second
        float coarse = best;
        int fx = bx, fy = by;
        best = float.MaxValue;
        for (int y = by - 2; y <= by + 2; y++)
            for (int x = bx - 2; x <= bx + 2; x++)
            {
                float v = Score(x, y, 1);
                if (v < best) { best = v; fx = x; fy = y; }
            }
        if (best > TrackMaxScore) { Lost(key, tr, cur); return; }
        // another line fits about as well: the pixels cannot tell which is the text — the frame jumped five rows
        // down for half a second. OCR, which reads the digits, decides
        if (FarAmbiguous(coarse, other))
        {
            if (Log.Verbose) Log.Debug($"follower far {key}: best {coarse:0.000}, another line {other:0.000} — a look-alike, left to OCR");
            Lost(key, tr, cur);
            return;
        }
        var moved = new Rectangle(col.X + fx, col.Y + fy, tr.W, tr.H);
        // the hand over the window, nothing scrolling: a look-alike row, not the text gone there (see Follow)
        if (PointerOver(tr)) { tr.RestUntil = DateTime.UtcNow.AddMilliseconds(RestMs); return; }
        tr.ContentAcc = 0;
        tr.PrevImg = null;
        tr.Screen = moved;
        tr.MovedBefore = tr.MovedAt;
        tr.MovedAt = DateTime.UtcNow;
        var frame = Native.FrameRect(tr.Root);
        var c = new PointF(moved.X + moved.Width / 2f, moved.Y + moved.Height / 2f);
        // the rest of what was found (the control's box, the window) moves along: only the place changes
        Results[key] = cur with { Rel = new PointF(c.X - frame.X, c.Y - frame.Y), LastRel = cur.Rel, At = DateTime.UtcNow, Why = "tracker: found the text's pixels further away" };
    }

    /// <summary>The far search's best fit is no better than the best on another line: a look-alike row, not a find.</summary>
    internal static bool FarAmbiguous(float best, float other) => other < float.MaxValue && other <= best * 1.5f + 0.01f;

    /// <summary>
    /// The tracker cannot see it any more: no mark at a stale place. Say it is not found (and whether it was
    /// moving, for which way it went) and have OCR look over the whole area right away.
    /// </summary>
    private static void Lost(string key, Track tr, FindResult cur)
    {
        // gone the way the content scrolled, or followed as it scrolled — or not gone anywhere: repainted (a new
        // theme, a hovered or pressed button) the words only look different, and "scroll down" sent the user looking
        // for a button that never moved. One step of the follower right before is no evidence: a repaint makes it
        // jump to a look-alike spot first
        string? went = tr.Went();
        bool moving = went != null || tr.Scrolling;
        Tracks.TryRemove(key, out _);
        LostTracks[key] = tr;
        // the same letters still where they stood, only in other colours (hovered, a list item turns white on blue):
        // the mark waits there — gone, it vanished from under the pointer and its click was not counted
        bool inkLeft = false;
        if (!moving)
            try
            {
                using var here = ScreenCapture.CaptureWindow(tr.Root, tr.Screen, 0);
                inkLeft = here != null && here.Width == tr.W && here.Height == tr.H && SameShape(here, Point.Empty, tr);
            }
            catch { }
        // the pointer rests on it: hovered, the item is repainted (a native menu's highlight, drawn by the app in
        // steps) and for a moment matches nothing — the mark went out for 400 ms under the hand about to click it.
        // It waits there until a read says otherwise
        bool underHand = !moving && !inkLeft && Hovered(tr);
        if (underHand) inkLeft = true;
        if (Log.Verbose) Log.Debug($"follower lost {key}: {(moving ? "it was moving" : underHand ? "the pointer is on it" : inkLeft ? "the same letters still there" : "other pixels there")}");
        Results[key] = new FindResult(false, default, 1, cur.Rel, DateTime.UtcNow, cur.LastRel, cur.At, moving, went, cur.Size) with { InkLeft = inkLeft, OtherPixels = !moving && !inkLeft, Root = cur.Root, In = cur.In, Box = cur.Box,
                                                                                                      Why = moving ? "tracker: lost the moving text" : inkLeft ? "tracker: lost it, ink left" : "tracker: lost it" };
        TextSearchedAt.TryRemove(key, out _);
        Wake.Set();
    }

    /// <summary>
    /// The text stays put: does the content next to it (rows below it, or above near the bottom) scroll? A text
    /// that stays while its neighbourhood scrolls is a pinned copy, and the real line moves with the content.
    /// Costs one comparison while nothing changes; ~10 a second while something does.
    /// </summary>
    private static void WatchContent(Track tr, byte[] img, int iw, int ih, Rectangle region, int ly, bool force)
    {
        var now = DateTime.UtcNow;
        if (tr.PrevImg == null || tr.PrevRegion != region || tr.PrevImg.Length != img.Length)
        {
            tr.PrevImg = img; tr.PrevRegion = region; tr.PrevAt = now;
            return;
        }
        if (!force && (now - tr.PrevAt).TotalMilliseconds < 90) return;
        int below = ih - (ly + tr.H + 2), above = ly - 2;
        int y0 = below >= above ? ly + tr.H + 2 : 0, y1 = below >= above ? ih : above;
        if (y1 - y0 >= 24)
        {
            int d = BandShift(tr.PrevImg, img, iw, y0, y1);
            // content scrolls because someone scrolls it (a wheel, a key, a dragged bar): a notice sliding in over
            // the text shifted the rows' pixels too, and the card said "scroll up" for a target that was only covered
            if (d != 0 && ScrollInputNow(now)) { tr.ContentAcc += d; tr.ContentAt = now; }
        }
        tr.PrevImg = img; tr.PrevAt = now;
    }

    /// <summary>
    /// Did what surrounds the text move by (dx, dy) too, between the earlier look <paramref name="prev"/> (taken over
    /// <paramref name="pr"/>) and this one over <paramref name="r"/>? Both in screen pixels, compared where they
    /// overlap: true when the shifted earlier look fits clearly better than the unshifted one (a scroll), false when
    /// it does not (a highlight in place), null when there is too little to tell. A few hundred sampled pixels.
    /// </summary>
    internal static bool? ContentMoved(byte[]? prev, Rectangle pr, byte[] img, Rectangle r, int dx, int dy)
    {
        if (prev == null || prev.Length != pr.Width * pr.Height || img.Length != r.Width * r.Height) return null;
        int x0 = Math.Max(Math.Max(r.X, pr.X + dx), pr.X), x1 = Math.Min(Math.Min(r.Right, pr.Right + dx), pr.Right);
        int y0 = Math.Max(Math.Max(r.Y, pr.Y + dy), pr.Y), y1 = Math.Min(Math.Min(r.Bottom, pr.Bottom + dy), pr.Bottom);
        if (x1 - x0 < 16 || y1 - y0 < 16) return null;
        long still = 0, shifted = 0, n = 0;
        for (int y = y0; y < y1; y += 2)
        {
            int rb = (y - r.Y) * r.Width - r.X, ra0 = (y - pr.Y) * pr.Width - pr.X, ra1 = (y - dy - pr.Y) * pr.Width - pr.X - dx;
            for (int x = x0; x < x1; x += 3)
            {
                int b = img[rb + x];
                still += Math.Abs(b - prev[ra0 + x]);
                shifted += Math.Abs(b - prev[ra1 + x]);
                n++;
            }
        }
        if (n < 40 || still < 2 * n) return null;   // the two looks are alike: nothing to weigh
        return shifted * 2 < still && shifted < 12 * n;
    }

    /// <summary>Vertical shift of rows y0..y1 between two looks (+ = moved down; 0 = still or not a scroll).</summary>
    private static int BandShift(byte[] a, byte[] b, int w, int y0, int y1)
    {
        int h = y1 - y0, max = h / 2;
        double Diff(int d)
        {
            long sum = 0, n = 0;
            for (int y = Math.Max(0, d); y < Math.Min(h, h + d); y += 2)
            {
                int ra = (y0 + y - d) * w, rb = (y0 + y) * w;
                for (int x = 0; x < w; x += 3) { sum += Math.Abs(a[ra + x] - b[rb + x]); n++; }
            }
            return n < 40 ? double.MaxValue : sum / (double)n;
        }
        double still = Diff(0);
        if (still < 2) return 0;
        int best = 0;
        double bestDiff = still;
        for (int d = -max; d <= max; d++)
        {
            if (d == 0) continue;
            double v = Diff(d);
            if (v < bestDiff) { bestDiff = v; best = d; }
        }
        return bestDiff < still * 0.5 && bestDiff < 12 ? best : 0;
    }
}
