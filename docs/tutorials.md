# Tutorials: the spec format

[← README](../README.md) · [Server](server.md) · [MCP tools](tools.md) · [Tutorials](tutorials.md) · [Development](development.md)

## The spec

What `start_tutorial` takes. Only `steps` is required.

| Field | What it does |
|---|---|
| `title` | the lesson's name: the card, the end card, the library |
| `app`, `window` | the default process (and window) for every anchor that names none |
| `steps` | the steps — see [Steps and conditions](#steps-and-conditions) |
| `lang` | the language code of the steps (`en`, `ru`, `es`, `de`, `zh-Hans`, …): the card's own words follow it, English where the overlay has none; default: told from the steps' text |
| `keepOpen` | after the last step, wait for `append_steps` instead of finishing (the lesson goes on: "Keep learning", a part decided later) |
| `advanceDelayMs` | the pause on a completed step before the next one shows (default 450; a step may set its own) |
| `startAt` | the index of the step to start from |
| `outro` | `false` turns the end card off |
| `mascot` | `false` turns the mascot off for this lesson |
| `dim`, `toggle` | the defaults for every step (see the step fields) |
| `hideWhenInactive` | hide the marks while the app is not in front (default `true`) |
| `accent`, `autoColor`, `animate`, `hotkeys`, `hideFromCapture` | the [settings](server.md#settings), for this lesson only |
| `replace` | take over a lesson another agent runs (after asking the user); that agent gets `tutorial_stopped`, reason `replaced` |
| `autoplay` | `false`: a lesson for practice — no "Do this step" / "Do them all", the steps are the user's to do (see [Autoplay](#autoplay-do-this-step)) |
| `name` | instead of a spec: replay a saved lesson from the library (with `startAt`) |

A saved lesson also carries `scale` (see [Display scale](#end-of-a-tutorial-and-the-library)) and `templates` (the
pictures its template anchors use), written by the server.

## Shapes

On the canvas (clicks go straight through to the app):

- `circle` — a ring; `rect` — a frame (without `w/h` it frames the anchor's element); `arrow` — an arrow (aims at
  the target by itself, the tail faces the centre of the screen). An arrow can bow: `curve: 0.2` (a share of its
  length, `true` = 0.2; 12–60 px) — the side is chosen by the overlay: the one that stays on screen and crosses fewer
  of the other marks, else away from the screen's centre. `end` says what is at the tip: `arrow` (a direction, the
  default), `dot` (an element), `chevron` (soft, for text), `bar` (an edge), `ring` (a spot to click), `none`.
  `taper: tail` thins the shaft toward the tail, `taper: both` at both ends (a hand-drawn look). `route: "elbow"`
  goes only across and down with a rounded corner — for dense grids (a piano roll), where a slanted or bowed arrow
  would cross cells: the longer way first, into the middle of the target's side (straight in when level with it);
- `brackets` — four corners round the target (a field, a panel, an icon): they show its bounds without covering it
  or its neighbours; `pill` — a capsule tight on a segment or a button in a row of alike ones, with a dot under it;
  `marker` — a highlighter band over a phrase in text (the words stay readable). Like `auto`, they take the target at
  its own size, measured live; `pad` widens them (6 / 3 / 3 px by default), `style: "thin"` drops the glow;
- `band` — a whole row across the visible part of its pane (`dir: "column"` — a column down it): a light fill and a
  line along each long edge; a target, like a frame;
- `forbid` — a place not to click (a dangerous button next to the target): stripes in the warning colour, a dashed
  outline and a tag "don't click" (`text` to say it otherwise). It is never a target and a step does not wait for it;
- `badge` — a number; `label` — a caption; `info` — an info box with a title and an icon;
- `check` — a check mark; `checkbox` — a checkbox that ticks itself when the target is done (handy for FL's cells);
- `dim` — darkens the screen, with "windows" over the targets.

Every shape takes `color` (a name — `pink`, `red`, `orange`, `yellow`, `green`, `teal`, `blue`, `purple`, `white` — or
`#RRGGBB`; without it the accent or the colour `autoColor` picks), `thickness` (the line width), `opacity` (0–1) and
`size` (a caption's or a badge's text).

Clickable (separate windows that do not take the focus from the app):

- `button` — a button anywhere on screen: `{text, id, action: done|next|back|skip|stop|undo|dismiss, style}`;
  sends the `button` event;
- **the step card** — "Step n of N" with a short progress strip beside it, title, text, a folded "Why" (click to
  open; it stays open for the rest of the lesson), a checklist of targets, quiet "Back", "↶" (undo the last hit,
  shown only after one) and "Skip" icons, "Help", "Done", "✕" (stop) and the step's own buttons (`buttons`). A
  problem that blocks the step is shown at the top of the card. Next to "✕", the assistant's icon: green while the
  agent follows the lesson, grey and struck through while it is away (its turn is over); then what needs the agent
  is dimmed (see [Helping the user](#helping-the-user) and server.md, "Is the agent listening?").

The default shape (a target without `shapes`): an anchor's element gets a frame round it; a found text or
template (`find`) gets a frame the size of the found piece; a point inside an element (`offset`) gets a ring. A
frame of the right size round a point is given explicitly: `{"type": "rect", "x": -60, "y": -18, "w": 120, "h": 36}`
(`x, y` from the anchor point).

Targets of one step with the same `"group": "name"` get one dashed outline round all of them, the name on its top
edge, instead of a frame on each (two or more of them on screen; when one is done its tick still shows). A target
whose spot is off every monitor (a window dragged half off the screen) gets a tab on the nearest screen edge, on the
line toward it, saying "off screen"; the card says what to do.

### Which mark for what

Pick a mark by what it has to say about the thing, not by how it looks. One system for everything the overlay
marks: the steps' targets, the close button of a window in the way (step 0, or a window the app opened by itself
mid-step) and the highlight after "I can't find it" — the same kind of thing always gets the same mark, whichever
part of the overlay put it there.

| The thing | Mark |
|---|---|
| a button, icon, close cross, menu item, tab, checkbox | no `shapes` (`auto`) — framed at its own size |
| a field, panel or big area whose inside must stay readable | `brackets` |
| one segment or button in a row of alike ones | `pill` |
| a phrase in text (a document line, help, a dialog's message), anchored with `find.text` | `marker` — never on a control |
| a whole row or column of a list or table | `band` |
| several targets of one step ticked as one | the same `group` |
| a dangerous control next to the target | a mark of its own with `forbid` |
| where to drag, which way to move, scroll or pan | `drag` condition, `path` shape (+ `trace`), an arrow |
| a spot with no edges of its own (a place in a 3D view, counted from a caption) | a ring (`circle`) — never round a control |
| a window in the way (step 0, or one the app opened by itself) | the overlay's own: a rectangle round the window, its close button framed like any button |

Each colour means one thing, so the user can tell what a mark wants without reading:

| Colour | Means | Where |
|---|---|---|
| accent (pink by default, `accent` changes it) | **do this now** | the current step's targets; a window in the way, framed whole, and its close button |
| green | **done** | a ticked target, a checkbox's tick, a drop that landed, scrolling that counted |
| yellow | **careful, not that** | `forbid`, a missed or taken-back click, a path the drag left, the card's warning about a problem |
| red | **cannot be undone — only you press it** | a target that pays, orders, deletes for good or sends in the user's name (`danger`), with a padlock tag "Press it yourself" |
| blue | **not you acting** | the autoplay at work: the card's note, the mascot's cap and forehead bar |

Yellow is never what to press. A colour a spec gives a shape (`color`) overrides the accent only for that shape.

An arrow is a direction or a path, not a pointer at a control: on its own, near several controls, it leaves the
user guessing which one is meant. Next to a target it goes together with that target's outline. `validate` notes a
marker on a control, a ring round a control and an arrow that is a target's only mark (`shapeNote`).

Layout without overlaps: rings of neighbouring targets shrink, labels, info boxes and buttons without explicit
`x,y` find free room around the target (a label goes to the arrow's tail), and the card keeps clear of everything
drawn. When only its height changes (the "Why" opens, a hint arrives) it keeps the edge nearest the screen edge: in a
bottom corner it grows upward, so its buttons stay under the cursor. The card can be dragged with the mouse; it then
stays where it was put.

## Anchors

```json
{ "process": "FL64", "window": "part of the title", "title": "a window OR a Pane/Window in UIA",
  "element": [{ "name": "Channel rack", "role": "Pane" }, { "name": "…" }],
  "origin": "topleft|center|…", "offset": [dx, dy], "relativeTo": "frame|client" }
```

- `window` is part of the window's title as text, or `{ "title": "Save as", "class": "#32770" }` (`validate` warns
  about anything else: it names no window, and the anchor would look in the app's main one). A dialog a target is
  anchored in this way, or one that opened as the previous step was done (Ctrl+S → "Save as"), is the lesson's own
  window: never "a dialog to close first", and the autoplay never closes it.
- Names match as a case-insensitive substring. Of several elements with the same name, the one meant is chosen by
  what the user sees, the same for every toolkit: a control (the size of one, or its role names one — Button,
  MenuItem, Slider…) before a title bar, a panel or a bar across the window ("Open" is both the dialog's title and its
  button); a control before a label; of a pane and a same-named strip along its top (FL Studio shows each sub-window
  so), the pane. Two controls alike: the first, and `validate` says `repeated` — pin one with `index` (inspect gives
  it) or `pick: largest | smallest | first | last`. A `role` that finds nothing is a wish, not a filter: the one
  control of that name is taken whatever role its toolkit reports (a dialog's Open button is a Button in one, a Pane in
  another), and `validate` says `role`. Roles listed with `|` are kept to.
- The resolver looks through **all** the process's windows, menus and dialogs included. UIA is queried on a
  background thread, and every frame a mark takes the window's current position, so it follows the window without lag.
- A mark hides when its window is minimised, closed, covered by another window or when the app is not in front
  (`hideWhenInactive`, on by default). While the user is in another window the step's conditions are frozen. On the
  way back everything shows again on the same step; if the window was recreated, the anchor is found again.
- Clicks are matched by the **process** of the window under the cursor, not by its title.

**Text anchor** — for programs that draw their own interface and expose nothing to UIA (FL Studio):

```json
{ "process": "FL64", "element": { "name": "Channel rack" }, "find": { "text": "Kick", "match": "contains", "index": 0 }, "offset": [-40, 0] }
```

The caption is found by the text recognition built into Windows (`Windows.Media.Ocr`, called directly through
WinRT, no extra libraries) in the window's own pixels, so it works under other windows too. The anchor point is the
centre of the found text; `offset` counts from it. The mark follows the caption while it scrolls (a search every
0.7 s). `match`: `contains` (default), `exact` (the whole line), `regex`. Recognition slips of the "a letter for a
look-alike" kind (l/I/1, 0/O, 5/S, 8/B, 2/Z, a Latin letter for the same-looking Cyrillic one — up to one in 6
letters) are forgiven, but only within whole words: "Kicks" will not match "Kick". Other characters must match:
"Fill each 8 steps" does not pass for "Fill each 2 steps", nor "Pattern 12" for "Pattern 1". Letter case never
matters (in text, element names, window titles); `automationId` alone is compared exactly. In a menu, anchor an
item to the menu window (`windowClass` + `offset`) rather than to its text: the hovered item is repainted and may
not be read. `index` is the occurrence's number top to bottom and left to right; `within: [x,y,w,h]` is a part of
the element.

A text named only by its app (`{process, find: {text}}`) is looked for in the app's menus and dialogs too: first a
window opened during the step, then the main window, then windows that were already open. `in` says which window it
lives in: `"main"`, or `{title, class}` — the start of the window's title (the part before " - ": "Settings" of
"Settings - Look and feel", which stays when the tab changes) and/or its class (a menu without a title by its class
alone). Such a text is looked for there only; with the window closed it is not shown, and the card says to open that
window. When the user clicks a text that has no `in`, the overlay adds it from the window it was found in (event
`target_pinned`), so going back or replaying the saved lesson never takes the same words in another window: the
"Theme settings" item of a menu for the Theme tab of the settings, a dialog's "Options" heading for the menu bar's
OPTIONS.

A step whose targets live in a menu or popup the previous step opens can say so with `inMenu: true` (useful where
the menu is drawn inside the app's window, as in Blender, so no window comes and goes). When such a menu is closed —
a wrong item picked, Esc, a click beside it — the step cannot be done, and the lesson goes back to the step that
opens it, with "It closed — open it again". The same holds for a target in a window of its own (`find.in`) and one
learned to live in the popup the previous step's click opened. Going back on its own is kept narrow so it can never
trap the user: only such targets; only after the target was on screen during the step and is gone for good (its
window closed, or its words are not at its place any more — a word only repainted or under a tooltip is not gone);
at most two steps back; and once a minute per step — gone again soon after, the card says what to reopen instead.

Many menus open a submenu on hover: the user points at "Mesh", and nobody clicks. A step that waits only for its click,
followed by an `inMenu` step, is therefore also done when that step's items show up (`step_completed` with
`how: "opened"`) — provided they were all away for a moment during the step first, so words already on screen or one
lost read of OCR never complete it. Moving off closes such a submenu again, and the lesson comes back to "Mesh" as
above.
A plain target that OCR misses for a moment, and steps that are actions (keys, drags, scrolling), never go back.
Done and Skip always move on.

Several occurrences in one window, no `index`: a whole caption comes before the same words inside a longer one ("Dark"
before "Dark orange", the "Ports" tab before "Ports.cs"), then the one in the author's letter case ("BassDrum" before
"Bassdrum 22"), then reading order. `index` counts in reading order alone. A text only matches from the start of a
word: "Reset" is not in "Presets".

`text` may list several wordings the app may use — versions and translations name the same item differently:
`find: {text: ["General settings", "General preferences"]}`. The first one found wins, in the given order, so a path
written ahead does not wait on the agent when the app says it differently. Letter case never matters. A wording that
is a cut-down form of another one listed (`"Snare"` beside `"808 Snare"`) counts only where it is most of its line:
otherwise, with the item missing, it would catch "AP - Future Bass Snare Reverse". Wordings of their own
(`"Preferences"`, `"Options"`) match like any text, also inside a menu bar or a tab strip, which OCR reads as one
line. Write full names; leave out generic words shared by many items ("808" in a list of 808 samples).

The recogniser follows the query's alphabet: Cyrillic gets the Russian recogniser, Latin the English one (the
English one turns Russian text into garbage, the Russian one reads "You" as "Уои"). `find_text` without `text`
reads with both and keeps the fitting variant for each line. `lang` sets the recogniser explicitly. Recognitions run
one at a time: the Windows engine cannot take two at once. `find_text` without `text` shows how OCR read an area.

**Shapes default to `auto`.** A target with no `shapes` is framed at its own size: an element by its rectangle, a
found text by its words, a template or a spot by the visible thing there (measured from the window's pixels, and
re-measured while the lesson runs, so the frame follows a caption that grows). Hand-made shapes are for arrows,
labels and notes; `validate` adds a `shapeNote` when a ring or frame given by hand does not fit the target.

Templates (`find: {template}`) work the same way, `index` included (the n-th of identical look-alikes in reading order,
such as one of FL's mixer strips): the anchor point is the centre of the found piece, and `offset`
counts from it. They are searched in two passes: a quick one on a half-size picture picks 8 candidates, an exact one
at full resolution chooses among them, so similar buttons on neighbouring rows ("808 Kick" and "808 Snare") are not
confused.

Captured templates are stored on disk (`%LOCALAPPDATA%\TutorialOverlay\templates\`) and survive a restart, and a
saved tutorial carries the templates it uses inside its file (`"templates": {id: PNG in base64}`), so it runs from
the tray menu and on another computer too.

**Checking before the start** — `validate(spec)` resolves all the tutorial's anchors right now. Errors (the process
is not running, a template was never captured, a step could not be parsed) must be fixed. Warnings on later steps
often mean something an earlier step will open; `occluded` and `inactive` only mean another window is in front now.
A target named with a number that changes as the user works (`Ln 36, Col 1`, `3 problems`) gets `volatile` with the
steady part of the name: anchor by that part (`find.text`) or by the element's position, or the mark is lost the
moment the number changes.

Some windows answer UI Automation slowly: Steam and other apps drawn by Chromium hand over their whole tree, and one
search takes seconds. `validate` marks such a target `slow` and gives the anchor by its caption to use instead. A lesson
written with the element still works: while UIA has not answered for a second, the mark stands on the element's
caption, found by OCR in a tenth of a second (`status` shows `via: "caption"`), and moves to the element's own frame
once UIA answers. This is done only where the caption surely is the element: an exactly named button, menu item, tab,
link, list item or text, without an offset, whose caption is on screen exactly once.

## Steps and conditions

```json
{ "id": "kick", "title": "…", "text": "…", "anchor": { … }, "toggle": true, "dim": 0.4, "numbered": true,
  "targets": [{ "name": "Step 1", "shapes": [ … ], "check": { "at": [335, 93], "expr": "lum>120" },
                "button": "left|right|any", "optional": false, "doneStyle": "hide|check" }],
  "until": [ "all_clicked", { "type": "appear", "title": "Piano roll" }, { "type": "disappear", "title": "Piano roll" },
             { "type": "pixel", "anchor": { … }, "at": [x, y], "expr": "r>140 && g<100" }, { "type": "count", "count": 3 } ],
  "untilMode": "any|all", "buttons": [{ "id": "yes", "text": "Yes" }], "controls": ["back", "undo", "skip", "done", "stop"] }
```

- Without `until`: a step with targets completes when all of them are clicked. A step without targets waits for
  "Done", a hotkey or `complete_step`.
- `disappear` fires only if the target was seen on screen first.
- `toggle`: a second click on a dimmed target lights it again. If the target has a `check`, its state comes from
  the pixel, and toggling happens by itself.
- Pixel check expressions: channels `r g b lum max min sat`, differences like `r-g`, operators `> >= < <= == !=`,
  joined with `&&` and `||`, closeness to a colour `~#1AD28F:40`. Check the real colours first: in FL, steps 1–4 of
  a bar light up grey, not green, so a brightness test (`lum>120`) is safer than a colour one.

More conditions:

- `{ "type": "key", "keys": ["F6", "Ctrl+S"] }` — a key combination pressed while the app is in front. Keys are read
  only while such a condition is active, and only a match is reported (`key_matched`): other presses are recorded
  nowhere.
- `{ "type": "drag", "from": { "element": { "name": "Browser" } }, "to": { "element": { "name": "Channel rack" } } }` —
  a drag from one area to another. Areas: the anchor's bounds, `rect:[x,y,w,h]` from the anchor point, or `radius`.
  Drawn as source → arrow → drop zone.
- `{ "type": "uia", "element": { "name": "Bold" }, "property": "toggle", "equals": "on" }` — an element's state:
  `exists`, `name`, `value`, `toggle`, `selected`, `expanded`, `enabled`, `focused`, `text`. Compared with `equals`,
  `contains` or `matches` (regex), plus `not`. When the value changes, the `uia_changed` event is sent.
- `"manual"` — never met by itself: the step waits for Done (or `complete_step`) even when it has targets — for a
  step whose marks only show where to look.

**Follow a path** — the `path` shape and the `trace` condition:

```json
{ "type": "trace", "anchor": { "element": { "name": "Playlist" } }, "path": [[40, 60], [180, 20], [320, 80]],
  "hold": ["Shift"], "tolerance": 24, "coverage": 0.85 }
```

The points are offsets from the anchor point; a smooth curve runs through them (`smooth: false` — straight
segments). It is drawn dashed, with direction arrows, a start dot, an arrowhead at the end and a light running
along it; the part done so far fills in. It counts if the mouse, with a button held, covered at least `coverage` of
the path from its start (`ordered: false` — in either direction) without ever going further than `tolerance` px
from it. `hold` lists keys to keep down the whole time (`drag` has the same field); next to the start a "Hold Shift"
chip shows, green while the keys are down. Events: `trace_done`, and `trace_off` with the reason `off_path`,
`too_short`, `released_key`, `key_not_held` or `start_at_the_beginning` and the share of the path covered. The
mascot points at the start of the path.

**Scroll** — the `scroll` condition:

```json
{ "type": "scroll", "in": { "element": { "name": "Browser" } }, "direction": "down", "notches": 5 }
{ "type": "scroll", "in": { "element": { "name": "Browser" } }, "direction": "down", "until": "visible" }
```

Counts wheel notches over the area in the given direction (`up/down/left/right`); `until: "visible"` — until the
step's targets come into view. The area gets a thin frame, a mouse icon with running arrows and a counter sits at
its edge, and the mascot stands next to it. If the user scrolls the app but over another pane, the mascot says where
to scroll ("Scroll over “Browser” — inside the frame"). Event: `scroll_done`.
The wheel, the touchpad and the scroll bar all count. Wheel messages add up (a notch is 120 units; a touchpad sends
many small portions). But browsers and many programs take touchpad scrolling directly, without wheel messages, so
the overlay also watches the area itself: ~8 times a second it compares the area's own pixels (without our
drawings) and sees which way the content moved — moved up means scrolled down (~60 px a notch at 100%). The larger
of the two counts. A shift counts only with the cursor over the area and input from the user just now, so a chat, a
log or a video that scrolls by itself does not complete the step. `until: "visible"` also works without wheel
messages: the step completes when the hidden targets come into view.

Mouse movement (only with a button held) and the wheel are read only while the current step needs them; only the
result goes out, never the mouse's path.

**A target past the edge of its pane** — no separate scroll step is needed. If a step's target has gone past the
edge of its pane (a UIA element's rectangle outside the visible part; a text or template no longer found), a wheel
icon with running arrows appears at that edge, and the mascot stands next to it and says "Scroll down". The
direction: for UIA elements, from their rectangle, and then the distance shows too ("≈ 6" notches); for texts and
templates, from the way they were moving before they vanished, or the edge where they were last seen (no distance
here). A text not seen yet inside a list or a panel gets a wheel with no direction, at the pane — but not when words
that nearly spell it are read there ("Settinqs" for "Settings", the digits the same): it is on screen and only
misread, so scrolling would take it away. Scrolled past it, the hint turns round. Once the target shows, the mascot goes to it and the mark is back on
it. While a text is out of view it is read twice as often. All this stays inside the overlay: the agent gets no
pictures and no events; `anchor_found/lost` come at most once in 3 s per anchor, so scrolling a long list back and
forth does not flood the agent with events.

**A click that opens a window** — the target's `opens` field:

```json
{ "anchor": { … }, "opens": { "title": "Piano roll" } }                         // a sub-window inside the program
{ "anchor": { … }, "opens": { "process": "chrome", "timeoutMs": 15000 } }        // a window of another program
```

The target counts only when a **new** window or pane appeared after the click: a window that was already open does
not count. If nothing appears within `timeoutMs` (6 s by default), the target stays lit and the agent gets
`no_effect`; success is the `opened` event. While the user works in the opened window of another program, the step
is not frozen, and its card stays visible.

**A click that opens the next step's menu or window, without `opens`.** When the next step is `inMenu` or its target
has `find.in` (a window other than main), the click on this step's target counts only once something opened. While
the step waits, the overlay keeps a picture of the app's own pixels around the target (PrintWindow, no overlay
drawings in it, refreshed every 0.6 s). After the click it looks every 120 ms for up to 1.2 s:

- a new window of the app (Win32 menus, WinUI popups, dialogs), or the window gone or minimised — opened;
- otherwise the pixels: for a menu (`inMenu`) only a change joined to the target counts (a menu hangs against what
  opens it; a popup the click shut elsewhere is no menu); for a window, a change anywhere in the area. At least
  16 000 logical pixels: a three-item menu; a tooltip or the button's hover light is less.

Nothing within 1.2 s: the click is not counted, the agent gets `no_effect` (`changedPx`), and the card says "Nothing
opened — click it again". The case it is for: Blender's splash takes the click on Add and closes; the Add menu never
opens, and the lesson used to go on to "pick Mesh". Without a picture from before the click (the step had just begun,
the window prints nothing) the click counts as it did before. A menu that opened all the same (a false "nothing")
still completes the step once its items show up, as a menu opened on hover does.

**A chain within a step** — `"sequence": true`: the targets show one at a time, in order. The typical case is a
right click on a channel, then an item in the menu that opens:

```json
{ "sequence": true, "targets": [
  { "name": "Right-click FLEX Bass", "button": "right", "anchor": { "element": { "name": "Channel rack" }, "offset": [224, 272] },
    "shapes": [{ "type": "rect", "x": -62, "y": -18, "w": 124, "h": 36 }] },
  { "name": "The “Piano roll” item", "anchor": { "windowClass": "TQuickPopupMenuWindow", "offset": [40, 120] },
    "opens": { "title": "Piano roll" } } ] }
```

The menu is a window of its own, so the menu window itself is the anchor. Without `offset` the whole menu is framed;
the exact spot of an item is taken with `pick(anchor: { windowClass: … }, passThrough: true)`. If the menu closed
without the right item chosen, the previous target lights up again and the `sequence_reset` event is sent.

**A grid** — one entry instead of many targets:

```json
{ "name": "Step {col}", "grid": { "from": [335, 93], "step": [24, 45], "cells": [1, 5, 9, 13] }, "check": { "expr": "lum>120" } }
```

`from` is the centre of the first cell relative to the anchor point, `step` the distance between centres. Give
`rows` and `cols` or a list of `cells` (`[[row, column], …]`, or just column numbers of the first row; all counted
from one). The default shape is a checkbox of `w × h`. `from` and `step` are easiest to get with
`pick(anchor, count: 2)` on two neighbouring cells: the answer has a `gridHint`.

### Step 0: getting ready, and windows the app opens by itself

A window of the app can be in the way of a step: a dialog the app waits on (modal — the app ignores clicks until it
is answered, for example "Cloud path warning"), or a window the app opened by itself — an offer, a friends list, a
reminder — that lies over the step's target, or, before the tutorial starts, over the app (Steam's "Special Offers").
Such a window is not the user's mistake and the lesson is not broken: it is the step's action for now. Before the
tutorial starts the card shows **"STEP 0 / N" — "Let's get ready to start"**, later, on the same step, "First, close
this window". Meanwhile the step's own marks wait (clicks on them count neither as hits nor as misses), and step 1
begins — its timers, the mascot's walk — only once the window is gone.

The overlay finds the window's close button itself — the button UI Automation names Close, the close box Windows
reports, or the "X" drawn at the right of its title strip — and marks it as any button is marked (its own size, the
accent: "do this now"); the window itself is framed whole, a rectangle that says which window. The mascot stands by
the close button and says "close this window here"; without a close button found it stands by the window. A dialog drawn
inside the app's own window (WinUI's ContentDialog — Notepad's "Cannot find the file" at start, "Save changes?") is
no window of its own; UI Automation still reports it as modal, and it is treated the same way: its box is framed and
its dismiss button (the dialog's close button, never the window's close box) is marked. So is a web page's modal
dialog in a browser or an Electron app (`<dialog>`, `role="dialog" aria-modal="true"`), found when it takes the focus;
its button is marked only when it says Close or Cancel. A dialog an app draws all by itself (Blender, games) shows
nothing to UI Automation and is not recognised. There are no "Done" and "Skip" buttons; as soon as the
window is closed (or, if it is not a dialog, brought behind the app) the card goes back to the step by itself. A
window the app opens by itself that covers nothing the step needs is left alone. The agent gets `prepare_started`
and `prepare_done`; `status` gives the window as `step.dialog` (`close` is the close button). While a screenshot tool (Snipping Tool, ShareX and the like) is open,
the tutorial still treats the program's window that was in front before it as active.

### The whole plan up front: steps written later

A lesson starts with its whole path to the goal. Every step that can be known is written as a step; one that cannot be
known yet — the user's own files, presets or games, a dialog never seen — goes in as a step **written later**:

```json
{ "id": "pick", "title": "Pick the photo to edit", "later": "the user's own files" }
```

It has an `id`, a `title` (what the user sees on the card) and `later` (why it cannot be written yet), nothing else.
The card counts it in ("Step 3 of 7") from the start, so the lesson is never a stub that grows one step at a time.
`plan_ahead` tells the agent two steps before the user reaches it (`index`, `id`, `title`, `later`, `stepsAway`):
the agent looks at what it needs and calls `append_steps` with a step of the same `id`, which takes its place —
the plan stays as it was announced. If the user gets there first, `step_needed` comes; the card shows the step's
title with "The assistant is preparing this step", Done and Skip stay (skipping it is the user's call), and the
autoplay waits. A step filled while the user stands on it shows at once, and the `append_steps` answer says how
long the user waited (`userWaitedMs`). `status` and `start_tutorial` list what is left to fill (`later`).

`append_steps` with the `id` of any step still ahead replaces it in the same way — the agent or the user changing the
plan; steps with new ids are added (at the end, or at `insertAt`). `validate` warns about a later step without an
`id`, one with targets of its own, one right after a key that opens "Save as" (Ctrl+S, Ctrl+Shift+S, F12 — the name to
type and the Save button are known: write those steps; which file to open is the user's, so after Ctrl+O it is fine), and a `keepOpen` lesson of one or two steps with nothing
written later (a lesson made one step at a time). A short lesson for a simple task, without `keepOpen`, is fine.

## Autoplay ("Do this step")

The card has **"Do this step"** and **"Do them all"** (the rest of the lesson; hotkey **Ctrl+Alt+P** for one step):
the overlay does the steps itself while the user watches — it moves the real pointer along the way a person would, presses what the marks frame,
types, scrolls and drags. The agent can start it with the `autoplay` tool, only when the user asks. The first time,
the card says the mouse will move by itself and waits for "Got it, start".

- **The same rules as the user.** It acts on the targets and conditions the user sees, through the app's own input:
  a step it does completes exactly as if the user did it. Before each action it checks the window under the point is
  the app's, the target stands still and is on screen; a click the overlay never heard is sent once more, a heard one
  never.
- **The user always wins.** It starts once the mouse has been still for 2 s. Any input of the user's — the mouse
  moved beyond a jitter, a button, the wheel, a key — gives the controls back at once: held buttons and keys are
  released, and the card says why under "You have control" ("you moved the mouse", …). A window in the way (a welcome screen, a reminder, an
  offer) it closes by the cross the card marks, as the user is asked to — at most three in a row; one without a cross
  found gives the controls back. So do the app gone to the background, a click that missed, a step that did not
  react, going round the same step.
- **A target it cannot find** is looked for as long as the test robot does: 8 s quietly ("Looking for …" on the card),
  then it asks the agent (a `help` event, `source: "autoplay"`) and waits for the answer — 20 s, again after each of
  the agent's calls, up to a minute; the target turning up (a `retarget`) carries on by itself. With no agent there it
  hands the controls back after 20 s.
- **What cannot be undone is never pressed by it.** A target that pays, orders, deletes for good or sends in the
  user's name is red with a padlock tag "Press it yourself" — in every lesson, autoplay or not. The overlay recognises
  such words itself (buy, pay, checkout, place order, subscribe, delete permanently, empty trash, send, publish, …;
  "add to cart", "wishlist", "remove filter" are not dangerous) and the user can add words of their own in the
  settings (`dangerWords`); a spec marks a target `"danger": true` with an optional `"dangerNote"` for the card. Neither
  the agent nor the spec can take danger off. Autoplay stops in front of it; once the user has pressed it, "Continue
  automatically" goes on.
- **Steps it leaves to the user:** a choice (`buttons`), the step's `"autoplay": false` (with `"autoplayNote"`, what
  to say), a password field, a lesson with `"autoplay": false`.
- **Who did it** is in the log and on the events: `step_completed`, `hit`, `miss` and others carry `by` — `user`,
  `autoplay`, `agent` (complete_step) or `app`/`other` (input from another program) — and `tutorial.completedBy` in
  `status` lists it per step.
- **It is plain to see that it works:** the card's header starts with a blue "AUTO" pill with a breathing dot (the
  progress strip turns blue too), a small blue "auto" pill can ride beside the pointer (off by default: `cursorBadge`
  in the settings, the "Look" tab), and the
  card says what it does ("Showing step 2 of 4 · move the mouse and I stop") with a Stop button. Blue always means
  "not you acting".
- **The mascot** puts on a blue pilot's cap while autoplay has the controls and pulls its goggles down while it moves
  the pointer; handing the controls back it throws its hands up and the cap comes off.

| Field | Where | What it does |
|---|---|---|
| `autoplay` | spec | `false`: no autoplay in this lesson |
| `autoplay`, `autoplayNote` | step | `false`: this step is the user's to do; the note says why |
| `later` | step | a step written later: the autoplay waits until the agent fills it (`preparing`) |
| `danger`, `dangerNote` | target | cannot be undone: red, "Press it yourself", never pressed by autoplay; the note says what happens |

## The mascot "Shazhok"

The step card come alive: it flies up to the target, points at it and says the step's line in a speech bubble. On
its "forehead" is the tutorial's progress bar.

- It picks a spot out of 16 around the target: on screen; not on the target, the marks, captions or the card; not on
  the line from the cursor to the target (the user's hand travels there); over plain background rather than dense
  interface (judged from the app window's own pixels); other things equal, close to where it stands. The bubble also
  picks a free side. When the app's window is dragged, it rides along with the target.
- To the next target: if its hand reaches from where it stands, it just moves the hand; if the new spot is a couple
  of steps away, it walks; further than that, it vanishes and appears at the new spot instead of a long trip across
  the screen. Between steps and without a target it stays put.
- The target's highlight appears together with it: when it has finished appearing or stopped (but no later than
  1.5 s).
- It drops in from above and lands with a squash, and leans into a walk. A hit — a jump, a thumbs-up or a nod, in
  turn; a miss — its face shakes "no", then it points again, harder, and the target flashes; "?" — it looks at the
  target through a loupe while the agent prepares a hint; the agent away — it dozes; a step that waits for a shortcut
  (`until: key`) — it holds up a plate with the keys and presses it; a drag or stroke — it carries a dot along a
  dashed path; a scroll — it turns a wheel; 20 s with nothing happening — it looks round and stretches; the end of
  the tutorial — it dances under confetti. It hides together with the marks when the app
  is not in front.
- Its line is the step's `say` field (short, up to ~60 characters), otherwise the step's title.
- The overlay works out all the motion itself from the target's coordinates and events: the agent does not drive the
  mascot and spends no tokens on it. A separate small window, ~2% of one core.
- It is on by default. It is switched off in the settings ("Look" tab, the "Mascot" toggle; this takes effect at
  once, even in the middle of a tutorial) or for one tutorial in its spec: `"mascot": false`.

## End of a tutorial and the library

After the last step the card does not disappear; it shows "Tutorial complete!" and offers:

- **Save tutorial** — to the library `%LOCALAPPDATA%\TutorialOverlay\tutorials\` (the `tutorial_saved` event);
- **Keep learning** — the card starts waiting, the agent gets `continue_requested` and writes the next lesson with
  `append_steps`, and the user carries on in the same card. The button shows only if the agent made a request in the
  last 30 minutes;
- **Go through again** — the same tutorial from the first step;
- **Close**.

The choice arrives as the `outro` event. `"outro": false` in the spec turns it off.

A saved tutorial is plain JSON with the spec (including steps added with `append_steps`). What to do with it:

- go through it again without the agent — the tray icon's menu → "Tutorials" (the five run last), or "All
  tutorials…" there: the settings' Tutorials tab, with a search over all of them;
- run it from the agent — `start_tutorial({ "name": "fl-instrument-setup" })`, optionally with `startAt`;
- `list_tutorials`, `save_tutorial(name?, spec?)`, `delete_tutorial(name)`;
- share it — the file from the library folder moves to another computer as it is, templates included.

Saving under an existing name overwrites the file; `save_tutorial` then answers `replaced`. Windows device names
(`con`, `nul`, `com1`…) get a `-1` suffix.

**Repairing a tutorial on the way.** `retarget` and `append_steps` change the running tutorial itself, whether
the agent wrote it just now or it came from the library. A step that needs rewriting is fixed in the spec (for a
saved tutorial, its file), then the tutorial goes on from it with
`start_tutorial({ spec, "startAt": <index>, "replace": true })`; a saved tutorial's fixed version keeps its library
name in the spec (`name` next to `steps`). `save_tutorial()` then keeps the repaired version. For a tutorial from the
library, `status` shows its library name as `savedAs`, and saving under it replaces the old version: when it was
repaired on the way, the end card says so and offers Save, and Save first asks whether to overwrite the old version
(**Overwrite** / **Cancel**).

**Display scale.** Offsets in a spec are physical pixels, right only for the scale they were measured at. A saved
tutorial remembers it (`"scale": 1.65`; it can also be given by hand). If the tutorial runs at another scale, the
pixel fields (`offset`, `x`, `y`, `w`, `h`, `r`, numeric `from`/`to`/`step`, `at`, `path`, `points`, `within`,
`rect`) are multiplied by the ratio of the scales, and the `start_tutorial` answer says so in its `scale` field. Line
widths, `pad` and `tolerance` already follow the scale when drawn and are left alone.

## Checking a spec for typos

Spec parsing is lenient: an unknown field is simply ignored, so a typo (`"untill"`, `"tagrets"`) silently changes
how a step behaves. `start_tutorial`, `append_steps` and `draw` return `warnings`, and `validate` returns
`unknownFields`: every field the parser does not read, with a "did you mean" hint, plus unknown condition, shape and
card button types:

```
steps[2].untill: unknown field (did you mean 'until'?) — ignored
steps[0].targets[1].shapes[0].type: unknown shape 'circel' (did you mean 'circle'?) — nothing is drawn for it
```

## Helping the user

The card has a **"Help"** button (hotkey **Ctrl+Alt+H**). It opens the choices **"I can't find where to click"**,
**"I don't get what to do"** and **"Something else"** (the user describes it in their own words). While the agent
is away, "Something else" is dimmed: a press says to write to the assistant in the chat.

"Something else" turns the card into **a conversation about the step**: the user's messages on the right, the
assistant's answers on the left, three dots while it is looking. The input line is at the bottom (Enter — send,
Esc — back to the step). "‹ Step 3 · title" in the header goes back to the step; the conversation folds into an
"About this step" row under the step's text, with the newest message and a dot for an answer not seen yet. A click
on the row opens it again. What was typed and not sent stays when the user clicks elsewhere. The conversation
belongs to its step: on the next step the card starts without one.

- The agent gets the `help` event: the reason; for each target whether it is visible and why not (`visible`,
  `occluded`, `minimized`, `inactive`, `element not found`…) and where it is on screen; the step's latest misses; the
  active window and the cursor.
- On "I can't find…" the overlay itself darkens the screen around the targets for 6 seconds and sends ripples from
  them.
- Sketch pictures are kept in `%LOCALAPPDATA%\TutorialOverlay\help\`: on start the last 50 stay, none older than
  14 days.
- The input line has a **pencil**. It freezes the picture of the screen and puts a toolbar above the card:
  **pencil**, **circle** and **frame** (keys 1, 2, 3; Shift makes a round circle or a square frame), **undo shape**
  (Ctrl+Z or Backspace), **Cancel** (Esc — no picture) and **Done** with the number of shapes (Enter or a right
  click). Delete erases all; the toolbar can be dragged by its grip. Every shape gets a number, on the screen and in
  the picture the agent gets, so both can say "№2". The line then shows a small picture with a cross to drop it;
  pressing the pencil again adds to what was drawn. The circling
  stays on screen until the agent answers. The `help` event then has a `sketch` field: `bounds` and `center` in
  screen pixels, `strokes` (each stroke has a `shape`: `loop` | `line` | `dot`, `from`, `to` and up to 48 points),
  `atCenter` (the window, colour and UIA element at the centre of the circling, `rel` from the anchor of the step's
  first target, `suggestedAnchor`) and `image`, the path to a PNG of the place with the circling in
  `%LOCALAPPDATA%\TutorialOverlay\help\`.
- The agent answers with the `hint(text, title?, highlight?)` tool: the text appears right in the current step's
  card (in a conversation, as the assistant's next message). Until the answer, the card says "Told the assistant — a hint is coming."
- Pass the help event's `step` as `expectIndex`. If the user has moved on meanwhile, the answer is not dropped: it
  waits in that step's conversation and the card's bottom line says so ("‹ Back" leads there). A hint nobody asked
  for on that step, or for a question older than 15 minutes, is refused.
- If a target is not visible, the card explains why by itself: the window is minimised, the spot is covered by
  another window, the element was not found.
