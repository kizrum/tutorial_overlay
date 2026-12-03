using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Linq;
using System.Windows.Forms;

namespace TutorialOverlay;

/// <summary>What the mascot needs from the engine for one frame (built under the engine lock).</summary>
internal sealed class MascotInput
{
    public PointF? Target;                 // the spot to point at; null = stay where it is
    public RectangleF TargetBounds;        // never cover it
    public IntPtr Root;                    // the target's window: its own pixels tell busy UI from empty space
    public string? Say;                    // speech bubble
    public float Progress;                 // 0..1, the bar on its forehead
    public bool Thinking, Outro, Waiting;
    public bool Away;                      // the agent is not listening: it dozes
    public string? Keys;                   // the step waits for a shortcut: it holds up a plate with it
    public Chord? KeyChord;                // the same, as keys: one key cap each on the plate
    public string? Gesture;                // "drag" | "scroll": nothing to point at, the step is a motion — it shows it
    public string ScrollDir = "down";      // the way the scroll gesture runs: up, down, left, right
    public string StepKey = "";            // a new step re-shows the bubble and may move it
    public string TargetKey = "";          // which of the step's targets: the next one of a checklist is a new spot, not a ride-along
    public List<RectangleF> Avoid = new(); // marks, captions, popups
    public float Scale = 1;
    public string Autoplay = "off";        // off | on (dressed for it) | drive (it has the pointer now): its outfit

    /// <summary>The same frame aimed at another target (the one a joy or a nod began with).</summary>
    public MascotInput AimedAt(PointF? target, RectangleF bounds)
    {
        var c = (MascotInput)MemberwiseClone();
        c.Target = target;
        c.TargetBounds = bounds;
        return c;
    }
}
