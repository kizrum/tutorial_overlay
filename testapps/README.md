# The zoo: one test window per UI technology

Each app here is the same small program written with a different UI technology. A lesson that works in one must
work in all of them; where it does not, the overlay has a gap for that technology. The autopilot cases that drive
them live with the other cases (`examples/autopilot/zoo-*.json`, local).

| App | Technology | Its own windows | UI Automation |
|---|---|---|---|
| `ZooWin32` | Win32 (C++), real `#32770` dialog | dialog, menus, tool window | full |
| `ZooWpf` | WPF (.NET) | dialog, menus, tool window | full |
| `ZooWinUI` | WinUI 3 (Windows App SDK) | menus, tool window; `ContentDialog` drawn inside | full |
| `ZooWeb` | WebView2 (Chromium) in a WinForms host | tool window only; everything else is the page | Chromium's |
| `ZooQt` | Qt Widgets (PySide6) | dialog, menus, tool window | Qt's |
| `ZooTk` | Tk (tkinter) | dialog, menus, tool window | weak (no names) |
| `ZooDrawn` | everything drawn by the app (GDI) — like Blender, games, ImGui | tool window only | none |

## The same program in each

- Window **"Zoo &lt;Tech&gt;"**, 960×640 logical px.
- Menu bar: **File** (Exit), **View** (Show panel, Hide panel). The status line says `Panel on` / `Panel off`.
- A row of buttons: **Settings**, **Tools**, **Notice**, **Apply** (Apply sets the status to `Applied`).
- **Settings** opens a modal dialog "Settings": "Choose options", a **Dark mode** checkbox, **OK** and **Cancel**.
  A separate modal window where the technology makes one; drawn inside the window where it does not (WinUI's
  ContentDialog, the page's `<dialog>`, ZooDrawn).
- **Tools** opens a non-modal window "Tools" over the Apply button, with **Close**.
- **Notice** shows a box drawn inside the window over the Apply button ("Notice", "Something happened", **Close**).
  It takes every click on it; under it Apply cannot be reached.

## The standard elements

Below the buttons, the same set in each app, at the same logical places (x, y from the window's inside, below the
menu bar). Whatever is changed is said in the status line, so a lesson can check each step.

| Element | Where | Contents | Status after it |
|---|---|---|---|
| text box, label **Name** | 20, 160; box at 90, 220 wide | empty | — (the text itself) |
| check box **Enable sound** | 20, 200 | off | `Sound on` / `Sound off` |
| radio buttons **Small**, **Large** | 20 and 120, 235 | Small | `Size Small` / `Size Large` |
| drop-down, label **Quality** | 20, 270; box at 90, 160 wide | Low, Medium, High (Low) | `Quality High` |
| slider, label **Volume** | 20, 310; slider at 90, 220 wide | 0–100 (20) | `Volume 70` |
| tabs **General**, **Advanced** | 20, 350, 300×120 | "General options" / "Advanced options" | `Tab Advanced` |
| area **Right-click here** | 330, 160, 190×60 | a context menu: Copy, Paste, Delete | `Copy` |
| list **Item 1** … **Item 30** | 560, 160, 220×180 | scrolls | `Item 25` |
| tree **Documents** (Report.txt, Notes.txt), **Pictures** (Photo.png) | 560, 360, 220×150 | folded | `Photo.png` |

The status line reads `Status: …`.

## Start options

- `--welcome`: a "Welcome" box inside the window at start (Blender's splash). The first click anywhere in the window
  only closes it — the app spends it, as Blender does.
- `--modal`: the Settings dialog is open at start.

- `--truth <file>`: the app reports what is on screen (below).
- **F8** (in the main window): the notice box opens over whatever is under the mouse — the robot's way to put an
  in-app window over a lesson's target, to check that the lesson asks to close it and carries on.

## Truth

With `--truth <file>` each app rewrites the file about ten times a second:

```json
{"t": 1765000000000, "known": ["Apply", "Item 25", "…"], "items": [{"name": "Apply", "rect": [926, 372, 165, 54]}]}
```

`rect` is in physical screen pixels; `items` is what a person sees now: hidden, scrolled out of its list, covered by
the app's own box or window, or in a menu that is closed — left out. A name in `known` and not in `items` is surely not
on screen; a name the app shows twice is no truth about either. The autopilot's observer (`tests/AutopilotTruth.cs`)
compares the overlay's frames with it; a case asks for it with `"launch": {"truth": true}`. The apps share the writer:
`Truth.cs` (.NET), `truth.py` (Python, with Windows' own menus read through `MN_GETHMENU`); the C++ one has its own.
Seen or not is each technology's own hit test (`widgetAt`, `winfo containing`, `VisualTreeHelper.HitTest`,
`FindElementsInHostCoordinates`, `elementsFromPoint`, `ChildWindowFromPointEx`, the drawn app's paint order), after
the app's own top window at that point. The web page cannot see into its native `<select>` list: Medium and High are
not vouched for there.

## Build

```powershell
testapps\build.ps1            # every app into testapps\bin\<App>\
testapps\build.ps1 wpf,web    # some of them
```

Win32 needs Visual Studio's C++ tools; Qt needs `pip install PySide6`; the Python apps get an exe of their own name
(a copy of `pythonw.exe` with `pyvenv.cfg`), so the robot can tell them from any other Python program.
