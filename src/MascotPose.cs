using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Linq;
using System.Windows.Forms;

namespace TutorialOverlay;

/// <summary>The mascot's poses: the pose model and how it looks appearing, walking, on a hit, a miss and idle.</summary>
internal sealed partial class MascotWindow
{
    internal enum Eyes { Open, Wide, Happy }
    internal enum Mouth { Smile, Grin, O, Flat, Sleep }

    /// <summary>
    /// One frame of the figure, in design units — the same pose model as the design sheet: where the body is and how it
    /// is squashed, what the face and each arm do, which props and effects are out.
    /// </summary>
    internal sealed class Pose
    {
        public float Bob, Hop, Rot, Sx = 1, Sy = 1, FaceX, FaceY, Lid, TapK = 1, Reach, Breath = 2.6f, Prog, KeyPhase;
        public Eyes Eyes;
        public Mouth Mouth;
        public PointF? Look, ArmR;
        public bool Point = true, Happy, Wink, Brow, Sparkle, Dots, Zz, BarOk, ArmsUp, ArmsHold, KeyDown, Lean, Loupe;
        public string ScrollDir = "down";
        public float? Glint, Confetti, DanceArm, Stretch, Thumb, Drag, Scroll, Walk, Dust;
    }

    /// <summary>
    /// What it does now, one thing at a time: moving (appear, walk) first, then the end, a hit, a miss, the agent
    /// looking into a question, the step's shortcut or gesture, the agent away, a long quiet spell, and pointing.
    /// </summary>
    private Pose PoseFor(MascotInput inp, float dropMax)
    {
        var P = new Pose { Prog = inp.Progress, Point = inp.Target != null };
        float t = _time;
        if (_move == Motion.Appear) Appear(P, _moveT, dropMax);
        else if (_move == Motion.Walk) WalkPose(P, _moveT, _walkPhase);
        else if (_move == Motion.Vanish) P.Point = false;
        else if (inp.Outro)
        {
            float b = t * MathF.PI * 2 / 1.1f;
            P.Happy = true; P.Point = false; P.BarOk = true; P.Prog = 1;
            P.Rot = 9 * MathF.Sin(b); P.Hop = -14 * MathF.Abs(MathF.Sin(b)); P.Sy = 1 - 0.05f * MathF.Abs(MathF.Cos(b));
            P.DanceArm = MathF.Sin(b); P.Confetti = t;
        }
        else if (_handback > 0) Handback(P, 1 - _handback / HandbackTime);
        else if (_mood == Mood.Happy) Hit(P, 1 - _moodLeft / HitTime, _hitN);
        else if (_mood == Mood.Nod)
        {
            // a checklist's cell done, the step goes on: a quick nod with a grin, still pointing
            float p = 1 - _moodLeft / NodTime;
            P.Bob = 5 * MathF.Sin(p * MathF.PI); P.Mouth = Mouth.Grin; P.Glint = p;
        }
        else if (_mood == Mood.Miss) Miss(P, 1 - _moodLeft / MissTime);
        else if (inp.Thinking)
        {
            // the agent is looking into the user's question: it looks at the target through a loupe
            P.Point = false; P.Loupe = true; P.Dots = true; P.Rot = 2 * MathF.Sin(t * 1.4f); P.Mouth = Mouth.Flat;
        }
        else if (inp.KeyChord != null)
        {
            P.Point = false; P.ArmsHold = true; P.Look = new PointF(0, -4);
            P.KeyPhase = t % KeyCycle;
            P.KeyDown = P.KeyPhase >= CapDownAt(CapLabels(inp.KeyChord.Value).Length) && P.KeyPhase < AllUpAt(CapLabels(inp.KeyChord.Value).Length);
        }
        else if (inp.Gesture == "drag") { P.Point = false; P.Drag = t % 1.8f / 1.8f; }
        else if (inp.Gesture == "scroll") { P.Point = false; P.Scroll = t; P.ScrollDir = inp.ScrollDir; }
        else if (inp.Away)
        {
            P.Point = false; P.Lid = 0.82f + 0.08f * MathF.Sin(t * 1.2f); P.Sy = 0.97f + 0.015f * MathF.Sin(t * 1.6f);
            P.Mouth = Mouth.Sleep; P.Zz = true; P.Rot = -4;
        }
        else if (inp.Target != null && (DateTime.UtcNow - _idleSince).TotalSeconds > IdleAfter)
            Idle(P, (float)((DateTime.UtcNow - _idleSince).TotalSeconds - IdleAfter));
        // The hand points at the target only from the spot chosen for it: while a walk, a vanish or a new spot is
        // still to come (a new step, the next cell, a spot that went bad) the arm rests — pointing across the
        // screen at something it is about to walk to says nothing. A joy or a nod keeps the pose it began with.
        if (P.Point && !AimFrozen && !AtSpotFor(inp)) P.Point = false;
        return P;
    }

    // not "a respot is pending": it may well decide to stay, and the arm dropping and rising again is a twitch itself
    private bool AtSpotFor(MascotInput inp) =>
        _move == Motion.None && _spotKey == inp.StepKey && _spotTargetKey == inp.TargetKey;

    /// <summary>
    /// Handing the controls back: a start (wide eyes, a small hop) and both hands up — "it's all yours" — then it
    /// points again. Meanwhile the cap lifts off (the outfit fades on its own).
    /// </summary>
    internal static void Handback(Pose P, float p)
    {
        P.Point = false;
        P.ArmsUp = p > 0.12f && p < 0.85f;
        P.Eyes = p < 0.45f ? Eyes.Wide : Eyes.Open;
        P.Mouth = p < 0.45f ? Mouth.O : Mouth.Smile;
        if (p < 0.3f) { float q = p / 0.3f; P.Hop = -16 * MathF.Sin(q * MathF.PI); P.Sy = 1.05f; P.Sx = 0.96f; }
    }

    /// <summary>Drops in: falls stretched, wide-eyed; squashes on landing with dust; bounces back to its shape.</summary>
    internal static void Appear(Pose P, float p, float dropMax)
    {
        if (p < 0.35f)
        {
            float q = p / 0.35f;
            P.Hop = -dropMax * (1 - q * q); P.Sx = 0.9f; P.Sy = 1.14f; P.Eyes = Eyes.Wide; P.Point = false;
            P.ArmR = new PointF(212, 100);
        }
        else if (p < 0.5f)
        {
            float q = (p - 0.35f) / 0.15f, w = MathF.Sin(q * MathF.PI);
            P.Sx = 1 + 0.2f * w; P.Sy = 1 - 0.2f * w; P.Dust = q;
        }
        else if (p < 0.75f)
        {
            float q = (p - 0.5f) / 0.25f, w = MathF.Sin(q * MathF.PI);
            P.Sx = 1 - 0.05f * w; P.Sy = 1 + 0.07f * w; P.Hop = -6 * w; P.Dust = 1 + q;
        }
    }

    /// <summary>A walk: it leans in before the first step, steps with a push and a squash, stops with a sway.</summary>
    private static void WalkPose(Pose P, float p, float phase)
    {
        P.Point = false;
        if (p < WalkStart)
        {
            float q = p / WalkStart;
            P.Rot = -6 * MathF.Sin(q * MathF.PI / 2); P.Sy = 1 - 0.04f * q;
        }
        else if (p < WalkStop)
        {
            float c = MathF.Abs(MathF.Cos(phase));
            P.Walk = phase; P.Bob = -MathF.Abs(MathF.Sin(phase)) * 8;
            P.Sy = 0.95f + 0.05f * (1 - c); P.Sx = 1.04f - 0.04f * (1 - c); P.Rot = 6; P.Lean = true;
        }
        else
        {
            float q = (p - WalkStop) / (1 - WalkStop), w = MathF.Sin(q * MathF.PI);
            P.Rot = -5 * w * (1 - q); P.Sx = 1 + 0.04f * w; P.Sy = 1 - 0.04f * w;
        }
    }

    /// <summary>A hit: three reactions in turn — a wind-up and a jump, a thumbs-up with a wink, a nod.</summary>
    internal static void Hit(Pose P, float p, int n)
    {
        P.Glint = p; P.BarOk = true;
        switch (n % 3)
        {
            case 1:
                P.Happy = true; P.Point = false; P.ArmsUp = p > 0.15f;
                if (p < 0.15f) { float q = p / 0.15f; P.Sy = 1 - 0.12f * q; P.Sx = 1 + 0.1f * q; }
                else if (p < 0.5f) { float q = (p - 0.15f) / 0.35f; P.Hop = -34 * MathF.Sin(q * MathF.PI); P.Sy = 1.08f; P.Sx = 0.94f; }
                else if (p < 0.65f) { float q = (p - 0.5f) / 0.15f, w = MathF.Sin(q * MathF.PI); P.Sy = 1 - 0.14f * w; P.Sx = 1 + 0.14f * w; }
                P.Sparkle = p > 0.2f && p < 0.85f;
                break;
            case 2:
                P.Point = false;
                P.Thumb = Math.Min(1, p / 0.25f) * (p > 0.85f ? (1 - p) / 0.15f : 1);
                P.Wink = p > 0.15f && p < 0.8f; P.Mouth = Mouth.Grin; P.Bob = -3 * MathF.Sin(p * MathF.PI * 2);
                break;
            default:
                P.Mouth = Mouth.Grin; P.FaceY = 5 * Math.Max(0, MathF.Sin(p * MathF.PI * 4));
                P.Eyes = p < 0.8f ? Eyes.Happy : Eyes.Open;
                break;
        }
    }

    /// <summary>A miss: the face shakes "no" (the body stays), then it points again, insisting — the target flashes.</summary>
    internal static void Miss(Pose P, float p)
    {
        if (p < 0.55f)
        {
            float q = p / 0.55f;
            P.FaceX = 8 * MathF.Sin(q * MathF.PI * 5) * (1 - q * 0.6f); P.Mouth = Mouth.Flat; P.Lid = 0.3f;
            P.Point = false; P.ArmR = new PointF(214, 176);
        }
        else
        {
            float q = (p - 0.55f) / 0.45f;
            P.TapK = 3.2f * (1 - q * 0.5f); P.Reach = 6 * MathF.Sin(q * MathF.PI * 3) * (1 - q); P.Brow = true;
        }
    }

    /// <summary>Nothing for a while: it looks one way, the other, stretches, and points again (a 7 s round).</summary>
    private static void Idle(Pose P, float t)
    {
        float c = t % 7;
        if (c < 1.4f) { P.Look = new PointF(-5, 0); P.Point = false; }
        else if (c < 2.8f) { P.Look = new PointF(5, 1); P.Point = false; }
        else if (c < 4.2f)
        {
            float st = MathF.Sin((c - 2.8f) / 1.4f * MathF.PI);
            P.Point = false; P.Stretch = st; P.Sy = 1 + 0.06f * st; P.Sx = 1 - 0.04f * st;
            P.Eyes = st > 0.5f ? Eyes.Happy : Eyes.Open;
        }
    }
}
