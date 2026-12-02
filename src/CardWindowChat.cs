using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;

namespace TutorialOverlay;

/// <summary>The step card's conversation: the thread of messages, the compose line, thumbnails and the chat row.</summary>
internal sealed partial class CardWindow
{
    // ------------------------------------------------------------------ the step's conversation

    private void Flash(string text, int ms = FlashMs)
    {
        _flash = text;
        _flashUntil = Environment.TickCount64 + ms;
        Invalidate();
    }

    /// <summary>Shows the conversation instead of the step; with <paramref name="compose"/>, the line to type in too.</summary>
    private void OpenChat(bool compose)
    {
        _helpOpen = false;
        _chatOpen = true;
        _seen[_model.Index] = _model.Chat.Count;
        Relayout();
        if (compose && _model.Agent != "off") OpenCompose();
    }

    /// <summary>Back to the step: the conversation folds into its row; what was typed stays for later.</summary>
    private void BackToStep()
    {
        _chatOpen = false;
        CloseCompose();
        Relayout();
    }

    private void CloseChat(bool discard)
    {
        _chatOpen = false;
        CloseCompose();
        if (!discard) return;
        _draft = "";
        _draftSketch?.Dispose();
        _draftSketch = null;
    }

    private void CloseCompose()
    {
        if (_compose == null) return;
        var c = _compose;
        _compose = null;
        c.Dismiss();
    }

    private Rectangle ComposeScreenRect() => new(
        Left + (int)Math.Round(_composeRect.X), Top + (int)Math.Round(_composeRect.Y),
        (int)Math.Round(_composeRect.Width), (int)Math.Round(_composeRect.Height));

    /// <summary>
    /// The card never takes the keyboard (the app keeps it), so typing happens in a small window laid exactly over
    /// the card's input line; it follows the card and hands what was typed back when the user clicks away.
    /// </summary>
    private void OpenCompose(bool mark = false)
    {
        if (_compose != null) { _compose.Grab(); if (mark) _compose.StartSketch(); return; }
        if (!_chatOpen) { _chatOpen = true; Relayout(); }
        if (_composeRect.IsEmpty) return;
        var loc = Settings.Current.Text;
        var sketch = _draftSketch;
        _draftSketch = null;                                   // the box owns it now
        _compose = new ComposeBox(ComposeScreenRect(), _s, _draft, sketch, _model.Chat.Count > 0 ? loc.ChatReply : loc.ChatAsk,
            (text, sk) =>
            {
                _draft = "";
                // the marked area is described via UI Automation: keep that off the UI thread
                if (sk == null) Engine.RequestHelp("other", "card", text);
                else System.Threading.Tasks.Task.Run(() => Engine.RequestHelp("other", "card", text, sk));
            },
            (box, text, sk, back) =>
            {
                if (_compose == box) _compose = null;
                _draft = text;
                _draftSketch?.Dispose();
                _draftSketch = sk;
                if (back) _chatOpen = false;
                if (!IsDisposed) Relayout();
            });
        // owned by the card: it stays above it however often the card puts itself on top again
        _compose.Show(this);
        _compose.Grab();
        if (mark) _compose.StartSketch();
    }

    private Bitmap? Thumb(string? path)
    {
        if (path == null) return null;
        if (_thumbs.TryGetValue(path, out var b)) return b;
        Bitmap? t = null;
        try
        {
            using var fs = System.IO.File.OpenRead(path);
            using var img = Image.FromStream(fs);
            float k = Math.Min(1f, Math.Min(264f / img.Width, 160f / img.Height));
            t = new Bitmap(img, Math.Max(1, (int)(img.Width * k)), Math.Max(1, (int)(img.Height * k)));
        }
        catch (Exception e) { Log.Debug("chat picture: " + e.Message); }
        _thumbs[path] = t;
        return t;
    }

    /// <summary>
    /// Lays the conversation out as bubbles (the user's on the right, the agent's on the left) and keeps the newest
    /// that fit; returns the height. An empty one starts with the card's own question.
    /// </summary>
    private float LayoutThread(float w)
    {
        var m = _model;
        var loc = Settings.Current.Text;
        float s = _s, maxW = w * 0.86f, padX = 11 * s, padY = 8 * s, gap = 8 * s, inner = maxW - 2 * padX;
        var all = new List<Bubble>();
        if (m.Chat.Count == 0) all.Add(new Bubble { Line = new ChatLine("agent", loc.ChatHello) });
        all.AddRange(m.Chat.Select(l => new Bubble { Line = l }));
        if (m.HelpPending && (m.Chat.Count == 0 || m.Chat[^1].Who != "agent")) all.Add(new Bubble { Typing = true });
        var tf = Theme.Font(13.5f * s, true);
        foreach (var b in all)
        {
            if (b.Typing) { b.LabelH = 18 * s; b.R = new RectangleF(0, 0, 96 * s, 2 * padY + b.LabelH + 14 * s); continue; }
            var l = b.Line!;
            float cw = 0;
            if (l.Who == "agent")
            {
                b.LabelH = 18 * s;
                cw = Math.Max(cw, 20 * s + Theme.Measure(loc.ChatAgent, Theme.Font(11.5f * s, true), inner).Width);
            }
            if (l.Title != null)
            {
                var sz = Theme.Measure(l.Title, tf, inner);
                b.TitleH = sz.Height + 2 * s;
                cw = Math.Max(cw, sz.Width);
            }
            if (l.Text.Length > 0)
            {
                var sz = Theme.Measure(l.Text, SmallFont, inner);
                b.TextH = sz.Height;
                cw = Math.Max(cw, sz.Width);
            }
            if (Thumb(l.Image) is Bitmap img)
            {
                float k = Math.Min(inner / img.Width, 80 * s / img.Height);
                b.ImgH = img.Height * k + (b.TextH > 0 ? 6 * s : 0);
                cw = Math.Max(cw, img.Width * k);
            }
            b.R = new RectangleF(0, 0, Math.Min(maxW, cw + 2 * padX + 2 * s), 2 * padY + b.LabelH + b.TitleH + b.TextH + b.ImgH);
        }
        // the newest that fit; older ones scroll away (the agent has them all)
        float limit = 330 * s, total = 0;
        int first = all.Count;
        while (first > 0)
        {
            float h = all[first - 1].R.Height + (first < all.Count ? gap : 0);
            if (total + h > limit && first < all.Count) break;
            total += h;
            first--;
        }
        _bubbles.Clear();
        float y = 0;
        for (int i = first; i < all.Count; i++)
        {
            var b = all[i];
            bool right = b.Line?.FromUser == true;
            b.R = new RectangleF(right ? w - b.R.Width : 0, y, b.R.Width, b.R.Height);
            y += b.R.Height + gap;
            _bubbles.Add(b);
        }
        return Math.Max(0, y - gap);
    }

    private void DrawThread(Graphics g, RectangleF r)
    {
        var loc = Settings.Current.Text;
        float s = _s, padX = 11 * s, padY = 8 * s;
        var blue = Palette.Named["blue"];
        foreach (var b in _bubbles)
        {
            var rr = new RectangleF(r.X + b.R.X, r.Y + b.R.Y, b.R.Width, b.R.Height);
            bool user = b.Line?.FromUser == true, note = b.Line?.Who == "note";
            using (var path = Theme.Rounded(rr, 9 * s))
            {
                if (user) using (var f = new SolidBrush(Palette.InkRaised)) g.FillPath(f, path);
                using var pen = new Pen(user || note ? Palette.Line : Palette.WithAlpha(blue, 0.55f), 1 * s);
                if (note) pen.DashStyle = DashStyle.Dash;
                g.DrawPath(pen, path);
            }
            float x = rr.X + padX, y = rr.Y + padY, iw = rr.Width - 2 * padX;
            if (b.LabelH > 0)
            {
                Theme.IconAgent(g, new PointF(x + 7 * s, y + 9 * s), 13 * s, blue, 1.4f * s, false);
                using var lb = new SolidBrush(blue);
                g.DrawString(loc.ChatAgent, Theme.Font(11.5f * s, true), lb, x + 18 * s, y + 1 * s);
                y += b.LabelH;
            }
            if (b.Typing)
            {
                // three dots that take turns, while the agent works on the answer
                int phase = (int)(Environment.TickCount64 / 300 % 3);
                for (int i = 0; i < 3; i++)
                    using (var db = new SolidBrush(Palette.WithAlpha(blue, i == phase ? 1f : 0.35f)))
                        g.FillEllipse(db, x + 2 * s + i * 11 * s, y + 4 * s, 6 * s, 6 * s);
                continue;
            }
            var l = b.Line!;
            if (l.Title != null)
            {
                using var tb = new SolidBrush(Palette.Text);
                g.DrawString(l.Title, Theme.Font(13.5f * s, true), tb, new RectangleF(x, y, iw + 2 * s, b.TitleH + 2), Theme.Wrap);
                y += b.TitleH;
            }
            if (l.Text.Length > 0)
            {
                using var tb = new SolidBrush(note ? Palette.TextDim : Palette.Text);
                g.DrawString(l.Text, SmallFont, tb, new RectangleF(x, y, iw + 2 * s, b.TextH + 2), Theme.Wrap);
                y += b.TextH;
            }
            if (b.ImgH > 0 && Thumb(l.Image) is Bitmap img)
            {
                if (b.TextH > 0) y += 6 * s;
                float k = Math.Min(iw / img.Width, 80 * s / img.Height);
                var ir = new RectangleF(x, y, img.Width * k, img.Height * k);
                var state = g.Save();
                using (var clip = Theme.Rounded(ir, 5 * s)) g.SetClip(clip);
                g.DrawImage(img, ir);
                g.Restore(state);
                using var path = Theme.Rounded(ir, 5 * s);
                using var pen = new Pen(Palette.Line, 1 * s);
                g.DrawPath(pen, path);
            }
        }
    }

    /// <summary>The input line as the card draws it; while typing, the compose window covers it exactly.</summary>
    private void DrawCompose(Graphics g, RectangleF r)
    {
        var m = _model;
        var loc = Settings.Current.Text;
        float s = _s;
        bool off = m.Agent == "off";
        using (var path = Theme.Rounded(r, 7 * s))
        using (var pen = new Pen(_hoverChat && !off ? Palette.TextDim : Palette.Line, 1 * s))
            g.DrawPath(pen, path);
        float bx = r.Right - 6 * s - 28 * s, by = r.Y + (r.Height - 28 * s) / 2;
        var send = new RectangleF(bx, by, 28 * s, 28 * s);
        Theme.OutlineButton(g, send, "primary", false, !off, s);
        DrawSendArrow(g, new PointF(send.X + 14 * s, send.Y + 14 * s), Palette.WithAlpha(Palette.Accent, off ? 0.45f : 1f), s);
        Theme.IconPencil(g, new PointF(bx - 4 * s - 14 * s, r.Y + r.Height / 2), 16 * s, Palette.WithAlpha(Palette.TextDim, off ? 0.45f : 1f), 1.6f * s);
        float tx = r.X + 12 * s;
        if (_draftSketch is { Empty: false } d)
        {
            // what was marked and not sent yet: the pencil and the number of shapes
            Theme.IconPencil(g, new PointF(tx + 7 * s, r.Y + r.Height / 2), 14 * s, Palette.Accent, 1.6f * s);
            using var nb = new SolidBrush(Palette.Accent);
            g.DrawString(d.Strokes.Count.ToString(), Theme.Font(12 * s, true), nb, tx + 16 * s, r.Y + r.Height / 2 - 8 * s);
            tx += 34 * s;
        }
        string text = off ? loc.AgentOff : _draft.Length > 0 ? _draft : m.Chat.Count > 0 ? loc.ChatReply : loc.ChatAsk;
        var color = off ? Palette.WithAlpha(Palette.TextDim, 0.7f) : _draft.Length > 0 ? Palette.Text : Palette.WithAlpha(Palette.TextDim, 0.8f);
        using var tb = new SolidBrush(color);
        using var fmt = new StringFormat(Theme.Center) { Alignment = StringAlignment.Near, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
        g.DrawString(text, Theme.Font(13.5f * s), tb, new RectangleF(tx, r.Y, bx - 30 * s - tx, r.Height), fmt);
    }

    internal static void DrawSendArrow(Graphics g, PointF c, Color color, float s)
    {
        using var pen = new Pen(color, 1.9f * s) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        g.DrawLine(pen, c.X, c.Y + 6 * s, c.X, c.Y - 6 * s);
        g.DrawLines(pen, new[] { new PointF(c.X - 5 * s, c.Y - 1 * s), new PointF(c.X, c.Y - 6 * s), new PointF(c.X + 5 * s, c.Y - 1 * s) });
    }

    /// <summary>The folded conversation under the step's text: its name, the newest message, a dot for one unseen.</summary>
    private void DrawChatRow(Graphics g, RectangleF r)
    {
        var m = _model;
        var loc = Settings.Current.Text;
        float s = _s, cy = r.Y + r.Height / 2;
        var blue = Palette.Named["blue"];
        using (var path = Theme.Rounded(r, 6 * s))
        using (var pen = new Pen(_hoverChat ? Palette.TextDim : Palette.Line, 1 * s))
            g.DrawPath(pen, path);
        Theme.IconMessage(g, new PointF(r.X + 15 * s, cy + 1 * s), 15 * s, blue, 1.6f * s);
        var lf = Theme.Font(13 * s, true);
        float lw = Theme.Measure(loc.ChatRow, lf, 300 * s).Width;
        using (var lb = new SolidBrush(blue)) g.DrawString(loc.ChatRow, lf, lb, r.X + 28 * s, cy - lf.Height / 2f);
        bool unseen = m.Chat.Count > ChatSeen;
        float right = r.Right - 22 * s - (unseen ? 14 * s : 0);
        var last = m.Chat[^1];
        string preview = m.HelpPending && last.FromUser ? loc.ChatLooking : last.Title ?? last.Text;
        float px = r.X + 28 * s + lw + 8 * s;
        if (right - px > 30 * s)
        {
            using var fmt = new StringFormat(StringFormat.GenericTypographic) { FormatFlags = StringFormatFlags.NoWrap, Trimming = StringTrimming.EllipsisCharacter, LineAlignment = StringAlignment.Center };
            using var pb = new SolidBrush(Palette.WithAlpha(Palette.TextDim, 0.85f));
            g.DrawString(preview.Replace('\n', ' '), SmallFont, pb, new RectangleF(px, r.Y, right - px, r.Height), fmt);
        }
        if (unseen) using (var db = new SolidBrush(Palette.Accent)) g.FillEllipse(db, r.Right - 32 * s, cy - 4 * s, 8 * s, 8 * s);
        Theme.IconChevron(g, new PointF(r.Right - 11 * s, cy), 10 * s, false, _hoverChat ? Palette.Text : Palette.TextDim, 1.8f * s);
    }

    /// <summary>In the conversation the header's left side leads back to the step: "‹ Step 3 · its title".</summary>
    private void DrawBack(Graphics g, RectangleF r, float edge)
    {
        var m = _model;
        var loc = Settings.Current.Text;
        float s = _s, cy = r.Y + r.Height / 2;
        var c = _hoverChat && _backRect.Contains(PointToClient(Cursor.Position)) ? Palette.Text : Palette.TextDim;
        Theme.IconChevron(g, new PointF(r.X + 5 * s, cy), 11 * s, true, c, 2 * s);
        var step = string.Format(loc.ChatBack, m.Index + 1);
        var fa = HeadFont(true);
        float x = r.X + 16 * s, aw = Theme.Measure(step, fa, 300 * s).Width;
        using (var b = new SolidBrush(Palette.Text)) g.DrawString(step, fa, b, x, cy - fa.Height / 2f);
        float tx = x + aw + 2 * s, tw = edge - 8 * s - tx;
        if (tw > 20 * s && m.Title.Length > 0)
        {
            using var fmt = new StringFormat(StringFormat.GenericTypographic) { FormatFlags = StringFormatFlags.NoWrap, Trimming = StringTrimming.EllipsisCharacter, LineAlignment = StringAlignment.Center };
            using var b = new SolidBrush(Palette.TextDim);
            g.DrawString("· " + m.Title, HeadFont(false), b, new RectangleF(tx, r.Y, tw, r.Height), fmt);
            tx += Math.Min(tw, Theme.Measure("· " + m.Title, HeadFont(false), 600 * s).Width);
        }
        _backRect = new RectangleF(r.X, r.Y, tx - r.X, r.Height);
    }
}
