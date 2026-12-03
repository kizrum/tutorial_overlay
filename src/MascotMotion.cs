using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Linq;
using System.Windows.Forms;

namespace TutorialOverlay;

/// <summary>How the mascot moves: tucking away, steering, walking, vanishing and appearing.</summary>
internal sealed partial class MascotWindow
{
    // =========================================================== moving

    private void Tuck()
    {
        _tucked = true;
        _move = Motion.None;
        _walkPhase = 0;
        _triedCard = Rectangle.Empty;
    }

    /// <summary>
    /// Out of the card's way: once the card has rested and the figure has faded, appear at a spot where nothing of
    /// it touches the card. No such spot: stay away until the card changes.
    /// </summary>
    private void Untuck(MascotInput inp)
    {
        if (_alpha > 0.05f || CardChanging || (_lastCard == _triedCard && !_lastCard.IsEmpty)) return;
        _triedCard = _lastCard;
        float s = inp.Scale;
        var size = FigureSize(s);
        PointF dest;
        if (inp.Target is PointF t) dest = ChooseSpot(inp, t, size, s);
        else
        {
            var c = _lastCard;
            dest = new PointF(c.Left - size.Width * 1.4f, c.Bottom - size.Height * 0.8f);
            if (TouchesCard(dest, null, s) || !Native.WorkAreaAt(dest).Contains(Point.Round(dest)))
                dest = new PointF(c.Right + size.Width * 1.4f, c.Bottom - size.Height * 0.8f);
        }
        if (TouchesCard(dest, inp.Target, s)) return;
        _tucked = false;
        StartAppear(dest);
        if (inp.Target is PointF tt) { _offset = new PointF(dest.X - tt.X, dest.Y - tt.Y); _spotTarget = tt; }
        _spotKey = inp.StepKey;
        _spotTargetKey = inp.TargetKey;
    }

    /// <summary>Decide where to be for this frame's target, and how to get there.</summary>
    private void Steer(MascotInput inp)
    {
        float s = inp.Scale;
        var size = FigureSize(s);
        if (_tucked) { Untuck(inp); return; }
        if (inp.Target is not PointF t)
        {
            // nothing to point at: stay; the very first time, stand by the card
            if (!_placed)
            {
                var c = Engine.CardRect is Rectangle cr && cr.Width > 0 ? cr : Screen.PrimaryScreen!.WorkingArea;
                var at = new PointF(c.Left - size.Width * 1.4f, c.Bottom - size.Height * 0.8f);
                StartAppear(at);
                if (TouchesCard(at, null, s)) { Tuck(); _alpha = 0; }
                _spotKey = inp.StepKey;
            }
            else if (_spotKey != inp.StepKey && _move == Motion.None) _spotKey = inp.StepKey;
            return;
        }

        // a hit first plays its hop; a move already under way finishes first
        if (_mood is Mood.Happy or Mood.Nod || _move != Motion.None) return;

        // A target on the card itself (the end card, waiting for steps) moves whenever the card does: the end card
        // grows upward from the step card the moment the lesson ends. Choosing then aims at where the card is not
        // going to be, and riding along afterwards jumped the figure 150 px in one frame. Wait until the card has
        // rested, then walk to a spot chosen once.
        bool onCard = !_lastCard.IsEmpty && _lastCard.Contains(Point.Round(t));
        if (onCard && CardChanging) return;

        if (!_placed)
        {
            var spot = ChooseSpot(inp, t, size, s);
            StartAppear(spot);
            if (TouchesCard(spot, t, s)) { Tuck(); _alpha = 0; }
            _offset = new PointF(spot.X - t.X, spot.Y - t.Y);
            _spotKey = inp.StepKey;
            _spotTargetKey = inp.TargetKey;
            _spotTarget = t;
            return;
        }

        // the next target of the same step (a checklist's next cell) is somewhere else to go to: walk there or turn
        // the arm, never ride along with the jump as if the window had moved
        if (_spotKey == inp.StepKey && _spotTargetKey != inp.TargetKey) _spotKey = "";
        if (_spotKey == inp.StepKey)
        {
            // same step: ride along with the target (window dragged, content scrolled)
            // no walking while it moves: ride along where that is fine, otherwise stand still and only choose a
            // new spot once the content has rested a moment
            var glued = new PointF(t.X + _offset.X, t.Y + _offset.Y);
            var cardNow = Engine.CardRect is Rectangle crNow ? crNow : Rectangle.Empty;
            if (_acceptBad && cardNow != _cardAtChoice) _acceptBad = false;   // the card moved: maybe there is room now
            // the card moved (resized, dragged) and the target on it with it: that is a new spot to walk to, not a ride
            if (onCard && Dist(t, _spotTarget) > 0.5f) { _respot = true; _targetMovedAt = DateTime.MinValue; }
            else if (Dist(t, _spotTarget) > 0.5f)
            {
                _spotTarget = t;
                _targetMovedAt = DateTime.UtcNow;
                _acceptBad = false;
                if (SpotOk(inp, glued, size, s)) { _pos = glued; _respot = false; }
                else _respot = true;
            }
            else if (!_respot && !_acceptBad && !SpotOk(inp, _pos, size, s))
            {
                // the target did not move but grew over us (or something else now covers the spot): step aside
                _respot = true;
                _targetMovedAt = DateTime.UtcNow;
            }
            if (!_respot || (DateTime.UtcNow - _targetMovedAt).TotalSeconds < 0.7) return;
            _respot = false;
            _spotKey = "";
        }

        // a new step (or a spot that went bad)
        _respot = false;
        _spotKey = inp.StepKey;
        _spotTargetKey = inp.TargetKey;
        _spotTarget = t;
        if (Reaches(inp, t, size, s) && SpotOk(inp, _pos, size, s))
        {
            // the hand reaches from here: just point the other way
            _offset = new PointF(_pos.X - t.X, _pos.Y - t.Y);
            return;
        }
        var dest = ChooseSpot(inp, t, size, s);
        if (TouchesCard(dest, t, s)) { Tuck(); return; }   // nowhere free of the card: rather not be seen
        _acceptBad = !SpotOk(inp, dest, size, s);
        _cardAtChoice = Engine.CardRect is Rectangle crc ? crc : Rectangle.Empty;
        _offset = new PointF(dest.X - t.X, dest.Y - t.Y);
        if (Dist(_pos, dest) < size.Width * 0.3f) return;     // the best there is is about here: no shuffling on the spot
        if (Dist(_pos, dest) <= size.Width * WalkFigures) StartWalk(dest, s);
        else StartVanish(dest);
    }

    private void StartWalk(PointF to, float s)
    {
        _from = _pos;
        _to = to;
        _move = Motion.Walk;
        _moveT = 0;
        // the steps take the middle of the walk; before them it leans in, after them it stops with a sway
        _moveDur = Math.Max(0.4f, Dist(_from, _to) / (WalkSpeed * s)) / (WalkStop - WalkStart);
        _faceLeft = _to.X < _from.X;
    }

    private void StartVanish(PointF to)
    {
        _to = to;
        _move = Motion.Vanish;
        _moveT = 0;
        _moveDur = VanishTime;
    }

    private void StartAppear(PointF at)
    {
        _pos = at;
        _move = Motion.Appear;
        _moveT = 0;
        _moveDur = AppearTime;
        _placed = true;
    }

    private void Advance(float dt, float s)
    {
        if (_move == Motion.None) return;
        _moveT = Math.Min(1, _moveT + dt / _moveDur);
        switch (_move)
        {
            case Motion.Walk:
                float q = Math.Clamp((_moveT - WalkStart) / (WalkStop - WalkStart), 0, 1);
                float e = EaseInOut(q);
                _pos = new PointF(_from.X + (_to.X - _from.X) * e, _from.Y + (_to.Y - _from.Y) * e);
                // two steps per stride, about 2.6 strides per second
                if (q > 0 && q < 1) _walkPhase += dt * 2.6f * MathF.PI * 2;
                if (_moveT >= 1) { _move = Motion.None; _walkPhase = 0; }
                break;
            case Motion.Vanish:
                if (_moveT >= 1) StartAppear(_to);
                break;
            case Motion.Appear:
                if (_moveT >= 1) _move = Motion.None;
                break;
        }
    }
}
