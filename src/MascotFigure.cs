using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Linq;
using System.Windows.Forms;

namespace TutorialOverlay;

/// <summary>Drawing the mascot's figure and its outfit.</summary>
internal sealed partial class MascotWindow
{
    /// <summary>
    /// The figure in design units ("Шажок+"): body 62..198 with a light rim and a soft top light, arms from the
    /// shoulders with mitten hands, capsule feet at x 108 / 152. Limbs carry a thin dark outline so they read on light
    /// apps as well as dark ones. Everything it draws stays inside <see cref="Reach"/> (the caller clips to it).
    /// </summary>
    private void DrawFigure(Graphics g, MascotInput inp, float k, float spin, Pose P)
    {
        var state = g.Save();
        float t = _time;
        bool walking = _move == Motion.Walk;

        // facing: while walking, the way it goes; standing, the hand faces the target (mirrored when right of it).
        // Not during a joy or a nod: the next step starts while they play, and a target on the other side mirrored
        // the figure mid-hop (the bar on its head jumped from one side to the other). It turns once they are over.
        if (inp.Target is PointF tp0 && !walking && _mood is not (Mood.Happy or Mood.Nod)) _flip = tp0.X < _pos.X;
        bool flip = walking ? _faceLeft : _flip;
        float fx = flip ? -1 : 1;

        float bob = P.Bob + MathF.Sin(t * MathF.PI * 2 / P.Breath) * (P.Point ? 3 : 2);
        float rot = P.Rot + spin;

        // shadow and dust on the ground, outside the body's squash
        g.TranslateTransform(_pos.X, _pos.Y);
        g.ScaleTransform(fx * k, k);
        g.TranslateTransform(-130, -140);
        int A(int v) => (int)(v * _alpha);
        Color C(Color c) => Color.FromArgb(A(c.A), c);
        using (var sh = new SolidBrush(Color.FromArgb(A(70), 0, 0, 0)))
        {
            float sw0 = 52 * (1 - Math.Min(0.4f, -P.Hop / 200));
            g.FillEllipse(sh, 130 - sw0, 228, 2 * sw0, 12);
        }
        if (P.Dust is float dust && dust < 2)
        {
            float q = dust / 2;
            using var db = new SolidBrush(Color.FromArgb(A(130), Rim));
            for (int i = 0; i < 5; i++)
            {
                int side = i < 3 ? -1 : 1;
                float r = 5 * (1 - q) + 1, x = 130 + side * (40 + q * 50 + i * 6), y = 230 - q * 14 - (i % 3) * 4;
                g.FillEllipse(db, x - r, y - r, 2 * r, 2 * r);
            }
        }
        // squash and turn around the feet
        g.TranslateTransform(130, 214);
        g.RotateTransform(rot);
        g.ScaleTransform(P.Sx, P.Sy);
        g.TranslateTransform(-130, -214 + bob + P.Hop);

        using var limb = new Pen(C(Limb), 8) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        using var under = new Pen(Color.FromArgb(A(150), Pupil), 11.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        using var whiteB = new SolidBrush(C(White));
        using var rimP = new Pen(Color.FromArgb(A(150), Pupil), 2.5f);

        void Line(float x1, float y1, float x2, float y2) { g.DrawLine(under, x1, y1, x2, y2); g.DrawLine(limb, x1, y1, x2, y2); }
        void Hand(float x, float y, float r = 9.5f) { g.FillEllipse(whiteB, x - r, y - r, 2 * r, 2 * r); g.DrawEllipse(rimP, x - r, y - r, 2 * r, 2 * r); }
        // an arm from the shoulder S to the hand H, bowed sideways by "bend"; returns its direction at the hand
        PointF Arm(PointF S, PointF H, float bend, bool hand = true)
        {
            float dx = H.X - S.X, dy = H.Y - S.Y, L = MathF.Max(1, MathF.Sqrt(dx * dx + dy * dy)), ux = dx / L, uy = dy / L;
            var c = new PointF(S.X + dx * 0.5f - uy * bend, S.Y + dy * 0.5f + ux * bend);
            var c1 = new PointF(S.X + (c.X - S.X) * 2 / 3, S.Y + (c.Y - S.Y) * 2 / 3);
            var c2 = new PointF(H.X + (c.X - H.X) * 2 / 3, H.Y + (c.Y - H.Y) * 2 / 3);
            g.DrawBezier(under, S, c1, c2, H);
            g.DrawBezier(limb, S, c1, c2, H);
            if (hand) Hand(H.X, H.Y);
            return new PointF(ux, uy);
        }
        void Finger(PointF H, PointF d, float from, float to, float w = 6)
        {
            using (var fu = new Pen(Color.FromArgb(A(150), Pupil), w + 2.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                g.DrawLine(fu, H.X + d.X * from, H.Y + d.Y * from, H.X + d.X * to, H.Y + d.Y * to);
            using var fp = new Pen(C(White), w) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawLine(fp, H.X + d.X * from, H.Y + d.Y * from, H.X + d.X * to, H.Y + d.Y * to);
        }

        // legs: walking swings them in turn and lifts the foot that steps
        float swing = P.Walk is float wph ? MathF.Sin(wph) : 0;
        float lx = 108 + swing * 9, rx = 152 - swing * 9;
        float ly = 214 - Math.Max(0, swing) * 12, ry = 214 - Math.Max(0, -swing) * 12;
        Line(108, 198, lx, ly);
        Line(152, 198, rx, ry);
        using (var lb = new SolidBrush(C(Limb)))
        {
            foreach (var f in new[] { new RectangleF(lx - 13, ly - 2, 24, 11), new RectangleF(rx - 9, ry - 2, 24, 11) })
            {
                using var p = Theme.Rounded(f, 5.5f);
                g.FillPath(lb, p);
                g.DrawPath(rimP, p);
            }
        }
        // body: a soft light from above and a light rim, so it stands out from a dark app
        var bodyR = new RectangleF(62, 62, 136, 136);
        using (var path = Theme.Rounded(bodyR, 34))
        {
            using (var bb = new SolidBrush(C(Body))) g.FillPath(bb, path);
            // over the whole body height, fading out by its middle (a shorter brush would tile and band the body)
            using (var lg = new LinearGradientBrush(new PointF(0, 60), new PointF(0, 200), Color.White, Color.White))
            {
                lg.InterpolationColors = new ColorBlend
                {
                    Colors = new[] { Color.FromArgb(A(16), 255, 255, 255), Color.FromArgb(0, 255, 255, 255), Color.FromArgb(0, 255, 255, 255) },
                    Positions = new[] { 0f, 0.4f, 1f },
                };
                g.FillPath(lg, path);
            }
            using var ep = new Pen(C(Rim), 3.5f);
            g.DrawPath(ep, path);
        }
        using (var glow = Theme.Rounded(RectangleF.Inflate(bodyR, 4.5f, 4.5f), 38.5f))
        using (var gp = new Pen(Color.FromArgb(A(80), Palette.Accent), 1.5f))
            g.DrawPath(gp, glow);

        // progress bar on the forehead; a glint runs along it on a hit. It fills from left to right on screen whichever
        // way the figure faces: mirrored with it, the bar ran the other way whenever the figure turned (the track is
        // centred on the mirror axis x 130, so the fill starts at its right end when the figure is mirrored)
        using (var tb = new SolidBrush(C(Track))) using (var p = Theme.Rounded(new RectangleF(84, 82, 92, 9), 4.5f)) g.FillPath(tb, p);
        float prog = Math.Clamp(P.Prog, 0.06f, 1);
        var barColor = P.BarOk ? Palette.Success : _dress > 0.5f ? Palette.Machine : Palette.Accent;
        float fillX = flip ? 176 - 92 * prog : 84;
        using (var fb = new SolidBrush(C(barColor))) using (var p = Theme.Rounded(new RectangleF(fillX, 82, 92 * prog, 9), 4.5f)) g.FillPath(fb, p);
        if (P.Glint is float gl && gl < 1)
        {
            float gx = flip ? 176 - 92 * prog * gl : 84 + 92 * prog * gl;
            using var gb = new SolidBrush(Color.FromArgb(A(215), 255, 255, 255));
            using var gpth = Theme.Rounded(new RectangleF(gx - 5, 82, 10, 9), 4.5f);
            g.FillPath(gb, gpth);
        }

        // where the eyes look: the pose's own look; the cursor when it comes close while it points; the target; ahead
        PointF ToTarget(float m)
        {
            if (inp.Target is not PointF tp) return PointF.Empty;
            float dx = (tp.X - _pos.X) * fx, dy = tp.Y - _pos.Y, len = MathF.Max(1, MathF.Sqrt(dx * dx + dy * dy));
            return new PointF(dx / len * m, dy / len * m);
        }
        var look = PointF.Empty;
        if (P.Look is PointF pl) look = pl;
        else if (P.Point && Native.GetCursorPos(out var cp) && Dist(new PointF(cp.X, cp.Y), _pos) < 240 * inp.Scale
                 && Dist(new PointF(cp.X, cp.Y), _pos) > 10)
        {
            float dx = (cp.X - _pos.X) * fx, dy = cp.Y - _pos.Y, len = MathF.Max(1, MathF.Sqrt(dx * dx + dy * dy));
            look = new PointF(dx / len * 5, dy / len * 4);
        }
        else if (P.Point) look = ToTarget(4);
        else if (P.Lean) look = new PointF(4, 0);
        if (P.Loupe) look = ToTarget(5);

        // the face (it moves on its own: a head shake, a nod)
        g.TranslateTransform(P.FaceX, P.FaceY);
        var eyes = P.Happy ? Eyes.Happy : P.Eyes;
        float lid = _blink > 0 && eyes == Eyes.Open ? 0.9f : P.Lid;
        using (var pb = new SolidBrush(C(Pupil)))
        using (var arcP = new Pen(C(White), 5) { StartCap = LineCap.Round, EndCap = LineCap.Round })
        using (var lidP = new Pen(C(Rim), 2.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
        using (var browP = new Pen(C(White), 3.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
        {
            foreach (var (ex, left) in new[] { (110f, true), (150f, false) })
            {
                if (eyes == Eyes.Happy || (P.Wink && left))
                {
                    g.DrawBezier(arcP, ex - 10, 130, ex - 5, 118, ex + 5, 118, ex + 10, 130);
                    continue;
                }
                bool wide = eyes == Eyes.Wide;
                float rw = wide ? 13 : 11, rh = wide ? 13 : 14, cy = 126;
                var st = g.Save();
                if (lid > 0) g.SetClip(new RectangleF(ex - 20, cy - rh + 2 * rh * lid, 40, 40), CombineMode.Intersect);
                g.FillEllipse(whiteB, ex - rw, cy - rh, 2 * rw, 2 * rh);
                float pr = wide ? 4 : 5.5f;
                g.FillEllipse(pb, ex + look.X - pr, cy - 0.5f + look.Y - pr, 2 * pr, 2 * pr);
                g.FillEllipse(whiteB, ex + look.X + 1.6f - 1.8f, cy - 3 + look.Y - 1.8f, 3.6f, 3.6f);
                g.Restore(st);
                if (lid > 0.05f) { float ly2 = cy - rh + 2 * rh * lid; g.DrawLine(lidP, ex - rw + 1, ly2, ex + rw - 1, ly2); }
                if (P.Brow) g.DrawLine(browP, ex - 9, 106 + (left ? 4 : 0), ex + 9, 106 + (left ? 0 : 4));
            }
        }
        // cheeks
        using (var cb = new SolidBrush(Color.FromArgb(A(115), Palette.Accent)))
        {
            g.FillEllipse(cb, 88, 145.5f, 16, 9);
            g.FillEllipse(cb, 156, 145.5f, 16, 9);
        }
        // mouth
        using (var mp = new Pen(C(White), 4) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
        {
            switch (P.Happy ? Mouth.Grin : P.Mouth)
            {
                case Mouth.Grin:
                    using (var path = new GraphicsPath())
                    {
                        path.AddBezier(116, 148, 122, 166, 138, 166, 144, 148);
                        path.CloseFigure();
                        using (var mb = new SolidBrush(C(Pupil))) g.FillPath(mb, path);
                        g.DrawPath(mp, path);
                    }
                    break;
                case Mouth.O: g.DrawEllipse(mp, 124, 150, 12, 12); break;
                case Mouth.Flat: g.DrawLine(mp, 122, 156, 140, 154); break;
                case Mouth.Sleep: { float ry2 = 3 + MathF.Sin(t * 1.2f); g.DrawEllipse(mp, 127, 157 - ry2, 8, 2 * ry2); break; }
                default: g.DrawBezier(mp, 120, 152, 125, 159, 135, 159, 140, 152); break;
            }
        }
        g.TranslateTransform(-P.FaceX, -P.FaceY);
        if (_dress > 0.01f) DrawOutfit(g, _dress, _goggles, t);

        // arms
        var SL = new PointF(64, 150); var SR = new PointF(196, 134);
        if (P.ArmsUp) { Arm(new(64, 130), new(40, 86), -8); Arm(new(196, 130), new(220, 86), 8); }
        else if (P.DanceArm is float da) { Arm(new(64, 130), new(44, 96 - da * 16), -8); Arm(new(196, 130), new(216, 96 + da * 16), 8); }
        else if (P.ArmsHold)
        {
            // both hands up, holding the plate with the step's keys over its head; it presses them one after another
            // (as the chord is pressed), the keys the user holds down light up
            float press = P.KeyDown ? 3 : 0;
            Arm(new(64, 140), new(96, 62 + press), -10, hand: false);
            Arm(new(196, 140), new(164, 62 + press), 10, hand: false);
            DrawKeyPlate(g, inp.KeyChord!.Value, 4 + press, flip, P.KeyPhase, A);
            Hand(96, 62 + press);
            Hand(164, 62 + press);
        }
        else
        {
            // left arm: relaxed, swinging while it walks, or stretched up
            if (P.Stretch is float str) Arm(new(64, 140), new(60 - 20 * str, 150 - 90 * str), -8);
            else Arm(SL, P.Lean ? new PointF(40 + 12 * swing, 178) : new PointF(42, 178), -6);
            // right arm
            if (P.Thumb is float th)
            {
                var H = new PointF(214 - 4 * th, 150 - 56 * th);
                Arm(SR, H, 8);
                Finger(H, new PointF(0, -1), 4, 17);
            }
            else if (P.Loupe)
            {
                var H = new PointF(236, 112);
                Arm(SR, H, 6, hand: false);
                var blue = Palette.Named["blue"];
                using (var hp = new Pen(C(blue), 5) { StartCap = LineCap.Round, EndCap = LineCap.Round }) g.DrawLine(hp, H.X + 4, H.Y - 4, H.X + 16, H.Y - 18);
                using (var lf = new SolidBrush(Color.FromArgb(A(46), blue))) g.FillEllipse(lf, H.X + 11, H.Y - 49, 34, 34);
                using (var lp = new Pen(C(blue), 4.5f)) g.DrawEllipse(lp, H.X + 11, H.Y - 49, 34, 34);
                Hand(H.X, H.Y);
            }
            else if (P.Drag is float dq)
            {
                // it carries a glowing dot along the dashed path: the gesture, not only the place
                var A2 = new PointF(206, 186); var B2 = new PointF(262, 112);
                using (var dp = new Pen(Color.FromArgb(A(170), Rim), 2) { DashPattern = new[] { 2.5f, 3f } })
                    g.DrawBezier(dp, A2, new PointF(A2.X + 10, A2.Y - 50), new PointF(B2.X - 30, B2.Y - 10), B2);
                using (var ep2 = new Pen(C(Palette.Accent), 2)) g.DrawEllipse(ep2, B2.X - 10, B2.Y - 10, 20, 20);
                float e = EaseInOut(Math.Min(1, dq / 0.75f)), mt = 1 - e;
                // on the same curve as the path
                float x = mt * mt * mt * A2.X + 3 * mt * mt * e * (A2.X + 10) + 3 * mt * e * e * (B2.X - 30) + e * e * e * B2.X;
                float y = mt * mt * mt * A2.Y + 3 * mt * mt * e * (A2.Y - 50) + 3 * mt * e * e * (B2.Y - 10) + e * e * e * B2.Y;
                var H = new PointF(Math.Min(236, x - 16), Math.Max(120, y + 10));
                Arm(SR, H, 8);
                float fade = dq > 0.85f ? (1 - dq) / 0.15f : 1;
                using (var halo = new SolidBrush(Color.FromArgb((int)(A(90) * fade), Palette.Accent))) g.FillEllipse(halo, x - 13, y - 13, 26, 26);
                using (var dotB = new SolidBrush(Color.FromArgb((int)(A(255) * fade), Palette.Accent))) g.FillEllipse(dotB, x - 8, y - 8, 16, 16);
            }
            else if (P.Scroll is float sc)
            {
                // a finger turning an unseen wheel, arrows running the way to scroll
                float ph = sc * 2.2f % 1;
                var H = new PointF(228, 150 + 10 * MathF.Sin(ph * MathF.PI * 2));
                Arm(SR, H, 8);
                Finger(H, new PointF(1, -0.16f), 3, 15, 5.5f);
                for (int i = 0; i < 3; i++)
                {
                    float q = (sc * 1.4f + i / 3f) % 1;
                    using var ap = new Pen(Color.FromArgb((int)(A(255) * MathF.Sin(q * MathF.PI)), Palette.Accent), 3.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
                    if (P.ScrollDir is "left" or "right")
                    {
                        // sideways (a timeline, a wide table): chevrons run along above the hand
                        float d = P.ScrollDir == "right" ? 1 : -1, cy = 112, cx = d > 0 ? 205 + q * 70 : 275 - q * 70;
                        g.DrawLines(ap, new[] { new PointF(cx - 4 * d, cy - 8), new PointF(cx + 4 * d, cy), new PointF(cx - 4 * d, cy + 8) });
                    }
                    else
                    {
                        bool up = P.ScrollDir == "up";
                        float cx = 262, cy = up ? 190 - q * 60 : 130 + q * 60, d = up ? -1 : 1;
                        g.DrawLines(ap, new[] { new PointF(cx - 8, cy - 4 * d), new PointF(cx, cy + 4 * d), new PointF(cx + 8, cy - 4 * d) });
                    }
                }
            }
            else if (P.Point && inp.Target is PointF tp2)
            {
                float dx = (tp2.X - _pos.X) * fx, dy = tp2.Y - (_pos.Y - 6 * k);
                float tap = 0.14f * MathF.Sin(t * MathF.PI * 2 / 1.1f) * P.TapK;
                float ang = MathF.Atan2(dy, dx) + tap - rot * MathF.PI / 180;
                float len = ArmLength + P.Reach;
                var H = new PointF(SR.X + MathF.Cos(ang) * len, SR.Y + MathF.Sin(ang) * len);
                var d = Arm(SR, H, 8, hand: false);
                Finger(H, d, 5, FingerTip);
                Hand(H.X, H.Y);
            }
            else if (P.ArmR is PointF ar) Arm(SR, ar, 8);
            else if (P.Lean) Arm(SR, new PointF(220 - 12 * swing, 178), 6);
            else Arm(SR, new PointF(218, 178), 6);
        }

        // effects around it
        if (P.Sparkle) DrawSparkles(g, t, A);
        if (P.Dots) DrawThinkDots(g, t, A);
        if (P.Zz)
        {
            for (int i = 0; i < 3; i++)
            {
                float q = (t * 0.45f + i / 3f) % 1;
                var font = Theme.Font(14 + q * 12, bold: true);
                using var zb = new SolidBrush(Color.FromArgb((int)(A(230) * MathF.Sin(q * MathF.PI)), Rim));
                var st = g.Save();
                g.TranslateTransform(196 + q * 34 + i * 2, 70 - q * 60);
                if (flip) g.ScaleTransform(-1, 1);     // letters read the right way round when the figure is mirrored
                g.DrawString("z", font, zb, 0, -font.GetHeight());
                g.Restore(st);
            }
        }
        if (P.Confetti is float cf)
        {
            var cols = new[] { Palette.Accent, Palette.Success, Palette.Warn, Palette.Named["blue"], Palette.Named["purple"] };
            for (int i = 0; i < 22; i++)
            {
                float q = (cf * 0.35f + i * 0.137f) % 1;
                float x = 10 + (i * 53 % 260) + MathF.Sin(q * 6 + i) * 10, y = -40 + q * 240;
                using var b = new SolidBrush(Color.FromArgb((int)(A(255) * (q < 0.85f ? 1 : (1 - q) / 0.15f)), cols[i % 5]));
                var st = g.Save();
                g.TranslateTransform(x, y);
                g.RotateTransform((q * 8 + i) * 180 / MathF.PI);
                g.FillRectangle(b, -4, -2, 8, 4);
                g.Restore(st);
            }
        }
        g.Restore(state);
    }

    /// <summary>
    /// The autoplay's outfit, in design units: a blue pilot's cap over the top of the head (it drops on as
    /// <paramref name="dress"/> goes to 1) with ear flaps, and goggles that sit on the cap and come down over the eyes
    /// as <paramref name="goggles"/> goes to 1 (it moves the pointer now). Blue: not the user acting.
    /// </summary>
    private void DrawOutfit(Graphics g, float dress, float goggles, float t)
    {
        float e = 1 - (1 - dress) * (1 - dress) * (1 - dress);
        int a = (int)(255 * _alpha * Math.Clamp(dress * 1.6f, 0, 1));
        var st = g.Save();
        g.TranslateTransform(0, -70 * (1 - e));
        var blue = Palette.Machine;
        var dark = Color.FromArgb(a, 22, 74, 128);
        using (var cap = new GraphicsPath())
        {
            cap.AddBezier(62, 80, 60, 42, 94, 26, 130, 26);
            cap.AddBezier(130, 26, 166, 26, 200, 42, 198, 80);
            cap.AddBezier(198, 80, 170, 84, 90, 84, 62, 80);
            cap.CloseFigure();
            using (var fb = new SolidBrush(dark)) g.FillPath(fb, cap);
            using (var hl = new LinearGradientBrush(new PointF(0, 26), new PointF(0, 84), Color.FromArgb(a * 90 / 255, 255, 255, 255), Color.FromArgb(0, 255, 255, 255)))
                g.FillPath(hl, cap);
            using var ep = new Pen(Color.FromArgb(a, blue), 3);
            g.DrawPath(ep, cap);
        }
        // the seam over the top, the ear flaps
        using (var seam = new Pen(Color.FromArgb(a * 160 / 255, blue), 2)) g.DrawBezier(seam, 130, 28, 128, 46, 128, 64, 130, 82);
        foreach (var fx in new[] { 50f, 190f })
            using (var flap = Theme.Rounded(new RectangleF(fx, 70, 20, 44), 10))
            {
                using (var fb = new SolidBrush(dark)) g.FillPath(fb, flap);
                using var ep = new Pen(Color.FromArgb(a, blue), 2.5f);
                g.DrawPath(ep, flap);
            }
        g.Restore(st);

        // goggles: up on the cap, down over the eyes while it drives
        float ge = goggles < 0.5f ? 2 * goggles * goggles : 1 - (-2 * goggles + 2) * (-2 * goggles + 2) / 2;
        float gy = 58 + (126 - 58) * ge - 70 * (1 - e);
        using (var strap = new Pen(Color.FromArgb(a, 40, 44, 56), 6) { StartCap = LineCap.Round, EndCap = LineCap.Round })
        {
            g.DrawLine(strap, 58, gy, 92, gy);
            g.DrawLine(strap, 168, gy, 202, gy);
        }
        foreach (var gx in new[] { 110f, 150f })
        {
            float r = 17;
            // lenses: clear enough to see the eyes behind them when down; a glint runs across while it drives
            using (var lens = new SolidBrush(Color.FromArgb((int)(a * (0.55f - 0.25f * ge)), blue))) g.FillEllipse(lens, gx - r, gy - r, 2 * r, 2 * r);
            using (var rim = new Pen(Color.FromArgb(a, 210, 216, 228), 5)) g.DrawEllipse(rim, gx - r, gy - r, 2 * r, 2 * r);
            if (ge > 0.9f)
            {
                float q = t * 0.8f % 1;
                using var gl = new Pen(Color.FromArgb((int)(a * 0.7f * MathF.Sin(q * MathF.PI)), 255, 255, 255), 3) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                g.DrawLine(gl, gx - 9 + 10 * q, gy - 8, gx - 13 + 10 * q, gy + 2);
            }
        }
        using (var bridge = new Pen(Color.FromArgb(a, 210, 216, 228), 4)) g.DrawLine(bridge, 127, gy, 133, gy);
    }
}
