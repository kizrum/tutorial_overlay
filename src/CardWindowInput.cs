using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;

namespace TutorialOverlay;

/// <summary>The step card's mouse input: hover, press, release and dragging the card.</summary>
internal sealed partial class CardWindow
{
    // ------------------------------------------------------------------ input

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_dragFrom is Point from && e.Button == MouseButtons.Left)
        {
            var cur = Cursor.Position;
            // the screen's edge and the taskbar stop the card itself: it slides along them, whole and still
            var at = DragTo(new Point(_dragOrigin.X + cur.X - from.X, _dragOrigin.Y + cur.Y - from.Y), Size, Native.WorkAreaAt(new PointF(cur.X, cur.Y)));
            MoveTo(new Rectangle(at, Size));
            _pinned = true;
            _pinnedStepVersion = _model.StepVersion;
            return;
        }
        var hover = _buttons.FirstOrDefault(b => b.Rect.Contains(e.Location));
        bool hc = _closeRect.Contains(e.Location), hw = _whyRect.Contains(e.Location), ha = _agentRect.Contains(e.Location);
        bool hx = _backRect.Contains(e.Location) || _chatRowRect.Contains(e.Location) || (_composeRect.Contains(e.Location) && _model.Agent != "off");
        if (hover != _hover || hc != _hoverClose || hw != _hoverWhy || ha != _hoverAgent || hx != _hoverChat)
        {
            _hover = hover; _hoverClose = hc; _hoverWhy = hw; _hoverAgent = ha; _hoverChat = hx;
            Cursor = hover is { Enabled: true, Offline: false } || hc || hw || hx ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hover != null || _hoverClose || _hoverWhy || _hoverAgent) { _hover = null; _hoverClose = false; _hoverWhy = false; _hoverAgent = false; Invalidate(); }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        _pressed = _buttons.FirstOrDefault(b => b.Rect.Contains(e.Location) && b.Enabled);
        if (_pressed == null && !_closeRect.Contains(e.Location) && !_whyRect.Contains(e.Location)
            && !_backRect.Contains(e.Location) && !_chatRowRect.Contains(e.Location) && !_composeRect.Contains(e.Location))
        {
            _dragFrom = Cursor.Position;
            _dragOrigin = Location;
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        bool dragged = _dragFrom != null && Location != _dragOrigin;
        _dragFrom = null;
        if (e.Button != MouseButtons.Left || dragged) return;
        if (_closeRect.Contains(e.Location)) { Engine.UserAction("stop", "card"); return; }
        if (_backRect.Contains(e.Location)) { BackToStep(); return; }
        if (_chatRowRect.Contains(e.Location)) { OpenChat(false); return; }
        if (_composeRect.Contains(e.Location))
        {
            // the pencil drawn in the line goes straight to marking the screen
            bool pencil = e.X >= _composeRect.Right - 6 * _s - 28 * _s - 4 * _s - 28 * _s && e.X < _composeRect.Right - 6 * _s - 28 * _s;
            if (_model.Agent == "off") Flash(Settings.Current.Text.AgentOff);
            else OpenCompose(pencil);
            return;
        }
        if (_whyRect.Contains(e.Location))
        {
            _whyOpen = !_whyOpen;
            _whyTick = Environment.TickCount64;
            Relayout();
            return;
        }
        var b = _buttons.FirstOrDefault(x => x.Rect.Contains(e.Location) && x.Enabled);
        if (b == null || b != _pressed) return;
        _pressed = null;
        if (b.Offline)
        {
            // nobody would answer: say where the answer comes from instead of sending the press into the void
            var loc = Settings.Current.Text;
            Flash(b.Id == "outro_continue" ? loc.AgentOffContinue : loc.AgentOff);
            return;
        }
        if (b.Custom) Engine.ButtonPressed("card", b.Id, b.Action, "card");
        else if (b.Action == "help_open") { _helpOpen = true; _helpStepVersion = _model.StepVersion; Relayout(); }
        else if (b.Action == "help_cancel") { _helpOpen = false; Relayout(); }
        else if (b.Action == "help_other") OpenChat(true);
        else
        {
            if (b.Action is "cant_find" or "dont_understand") _helpOpen = false;
            Engine.UserAction(b.Action!, "card");
        }
    }
}
