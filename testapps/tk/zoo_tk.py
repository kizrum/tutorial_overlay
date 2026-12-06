"""The zoo's program in Tk (testapps/README.md): Windows' own menu bar, a modal Toplevel for Settings, a tool
window; the notice and the welcome box are frames inside the window. Tk gives UI Automation little: no names."""
import os
import sys
import tkinter as tk
from tkinter import ttk

sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), ".."))
from truth import Truth, truth_path, native_menus  # noqa: E402

try:
    import ctypes
    ctypes.windll.shcore.SetProcessDpiAwareness(2)
except Exception:
    pass

args = sys.argv[1:]
root = tk.Tk()
root.title("Zoo Tk")
k = root.winfo_fpixels("1i") / 96.0
S = lambda v: int(v * k)
root.geometry(f"{S(960)}x{S(600)}+{S(200)}+{S(150)}")
font = ("Segoe UI", 11)
status = tk.StringVar(value="Status: ready")

menu = tk.Menu(root)
file = tk.Menu(menu, tearoff=0)
file.add_command(label="Exit", command=root.destroy)
view = tk.Menu(menu, tearoff=0)
view.add_command(label="Show panel", command=lambda: status.set("Status: Panel on"))
view.add_command(label="Hide panel", command=lambda: status.set("Status: Panel off"))
menu.add_cascade(label="File", menu=file)
menu.add_cascade(label="View", menu=view)
root.config(menu=menu)


def settings():
    d = tk.Toplevel(root)
    d.title("Settings")
    d.transient(root)
    d.resizable(False, False)
    x, y = root.winfo_rootx() + S(290), root.winfo_rooty() + S(150)
    d.geometry(f"{S(380)}x{S(220)}+{x}+{y}")
    tk.Label(d, text="Choose options", font=font).place(x=S(18), y=S(14))
    tk.Checkbutton(d, text="Dark mode", font=font).place(x=S(18), y=S(54))
    tk.Button(d, text="OK", font=font, command=d.destroy).place(x=S(170), y=S(150), width=S(90), height=S(34))
    tk.Button(d, text="Cancel", font=font, command=d.destroy).place(x=S(270), y=S(150), width=S(90), height=S(34))
    d.grab_set()          # modal: the main window takes no input while it is open


def tools():
    t = tk.Toplevel(root)
    t.title("Tools")
    t.transient(root)
    t.attributes("-toolwindow", True)
    x, y = apply.winfo_rootx() - S(20), apply.winfo_rooty() - S(40)
    t.geometry(f"{S(300)}x{S(170)}+{x}+{y}")
    tk.Label(t, text="Tool options", font=font).place(x=S(18), y=S(14))
    tk.Button(t, text="Close", font=font, command=t.destroy).place(x=S(18), y=S(100), width=S(90), height=S(32))


notice = None


def show_notice(at=None):
    global notice
    if notice:
        return
    notice = tk.Frame(root, bg="#faf6e1", highlightbackground="#888", highlightthickness=1)
    x, y = at if at else (S(380), S(30))
    notice.place(x=x, y=y, width=S(360), height=S(200))
    tk.Label(notice, text="Notice", font=("Segoe UI", 14, "bold"), bg="#faf6e1").place(x=S(18), y=S(10))
    tk.Label(notice, text="Something happened", font=font, bg="#faf6e1").place(x=S(18), y=S(50))

    def close():
        global notice
        notice.destroy()
        notice = None
    tk.Button(notice, text="Close", font=font, command=close).place(x=S(18), y=S(140), width=S(90), height=S(32))


def notice_at_cursor(_=None):
    """F8: the notice box over whatever is under the mouse (the robot's in-app window over a lesson's target)."""
    px, py = root.winfo_pointerxy()
    x = max(0, min(root.winfo_width() - S(360), px - root.winfo_rootx() - S(180)))
    y = max(0, min(root.winfo_height() - S(200), py - root.winfo_rooty() - S(100)))
    show_notice((x, y))


root.bind_all("<F8>", notice_at_cursor)


def button(text, x, cmd):
    b = tk.Button(root, text=text, font=font, command=cmd)
    b.place(x=S(x), y=S(20), width=S(110), height=S(36))
    return b


button("Settings", 20, settings)
button("Tools", 150, tools)
button("Notice", 280, show_notice)
apply = button("Apply", 410, lambda: status.set("Status: Applied"))
tk.Label(root, textvariable=status, font=font).place(x=S(20), y=S(80))


# ---- the standard elements (testapps/README.md), each saying in the status line what was changed
def say(s):
    status.set("Status: " + s)


style = ttk.Style()
style.configure(".", font=font)
style.configure("Treeview", rowheight=S(24))
tk.Label(root, text="Name", font=font).place(x=S(20), y=S(163))
tk.Entry(root, font=font).place(x=S(90), y=S(160), width=S(220), height=S(28))
sound = tk.IntVar()
tk.Checkbutton(root, text="Enable sound", font=font, variable=sound,
               command=lambda: say("Sound on" if sound.get() else "Sound off")).place(x=S(20), y=S(200))
size = tk.StringVar(value="Small")
for i, name in enumerate(("Small", "Large")):
    tk.Radiobutton(root, text=name, value=name, variable=size, font=font,
                   command=lambda n=name: say("Size " + n)).place(x=S(20 + 100 * i), y=S(235))
tk.Label(root, text="Quality", font=font).place(x=S(20), y=S(273))
quality = ttk.Combobox(root, values=("Low", "Medium", "High"), state="readonly", font=font)
quality.current(0)
quality.bind("<<ComboboxSelected>>", lambda e: say("Quality " + quality.get()))
quality.place(x=S(90), y=S(270), width=S(160), height=S(30))
tk.Label(root, text="Volume", font=font).place(x=S(20), y=S(313))
volume = tk.Scale(root, from_=0, to=100, orient="horizontal", showvalue=False)
volume.set(20)
volume.config(command=lambda v: say("Volume " + v))
volume.place(x=S(90), y=S(312), width=S(220))
tabs = ttk.Notebook(root)
for name in ("General", "Advanced"):
    page = tk.Frame(tabs)
    tk.Label(page, text=name + " options", font=font).place(x=S(10), y=S(10))
    tabs.add(page, text=name)
tabs.bind("<<NotebookTabChanged>>", lambda e: say("Tab " + tabs.tab(tabs.select(), "text")) if started else None)
tabs.place(x=S(20), y=S(350), width=S(300), height=S(120))
area = tk.Label(root, text="Right-click here", font=font, bg="white", relief="solid", bd=1)
area.place(x=S(330), y=S(160), width=S(190), height=S(60))
ctx = tk.Menu(root, tearoff=0)
for name in ("Copy", "Paste", "Delete"):
    ctx.add_command(label=name, command=lambda n=name: say(n))
area.bind("<Button-3>", lambda e: ctx.tk_popup(e.x_root, e.y_root))
lf = tk.Frame(root)
lf.place(x=S(560), y=S(160), width=S(220), height=S(180))
items = tk.Listbox(lf, font=font, exportselection=False)
bar = tk.Scrollbar(lf, command=items.yview)
items.config(yscrollcommand=bar.set)
bar.pack(side="right", fill="y")
items.pack(side="left", fill="both", expand=True)
for i in range(1, 31):
    items.insert("end", f"Item {i}")
items.bind("<<ListboxSelect>>", lambda e: say(items.get(items.curselection()[0])) if items.curselection() else None)
tree = ttk.Treeview(root, show="tree", selectmode="browse")
docs = tree.insert("", "end", text="Documents")
tree.insert(docs, "end", text="Report.txt")
tree.insert(docs, "end", text="Notes.txt")
pics = tree.insert("", "end", text="Pictures")
tree.insert(pics, "end", text="Photo.png")
tree.bind("<<TreeviewSelect>>", lambda e: say(tree.item(tree.selection()[0], "text")) if tree.selection() else None)
tree.place(x=S(560), y=S(360), width=S(220), height=S(150))
started = False
root.after(500, lambda: globals().__setitem__("started", True))

if "--welcome" in args:
    box = tk.Frame(root, bg="#282c34")
    box.place(x=S(280), y=S(150), width=S(400), height=S(240))
    tk.Label(box, text="Welcome", font=("Segoe UI", 20), fg="white", bg="#282c34").place(x=S(24), y=S(20))
    tk.Label(box, text="Click anywhere to begin", font=font, fg="#ccc", bg="#282c34").place(x=S(24), y=S(80))

    # the first click anywhere in the window only closes it: a tag of its own goes first on every widget, its
    # handler stops the click before the widget sees it
    def all_widgets(w):
        yield w
        for c in w.winfo_children():
            yield from all_widgets(c)

    def swallow(e):
        box.destroy()
        for w in all_widgets(root):
            w.bindtags(tuple(t for t in w.bindtags() if t != "swallow"))
        return "break"
    for w in all_widgets(root):
        w.bindtags(("swallow",) + w.bindtags())
    root.bind_class("swallow", "<Button-1>", swallow)

if "--modal" in args:
    root.after(300, settings)


# ---- the truth file (testapps/truth.py): what a person sees of each named thing, where (physical px: the app is
# DPI aware, Tk's screen coordinates are the screen's own pixels)
def seen(path, x, y, w, h):
    hit = str(root.tk.call("winfo", "containing", x + w // 2, y + h // 2) or "")
    return hit == path or hit.startswith(path + ".")


def list_rows(path):
    """The rows of a listbox (by its Tk path) that show now, each the width of the list."""
    out = []
    if not int(root.tk.call("winfo", "viewable", path)):
        return out
    lx, ly = int(root.tk.call("winfo", "rootx", path)), int(root.tk.call("winfo", "rooty", path))
    lw, lh = int(root.tk.call("winfo", "width", path)), int(root.tk.call("winfo", "height", path))
    for i in range(int(root.tk.call(path, "size"))):
        b = root.tk.call(path, "bbox", i)
        if not b:
            continue
        _, by, _, bh = (int(v) for v in b)
        top, bottom = max(by, 2), min(by + bh, lh - 2)
        if bottom > top:
            out.append((str(root.tk.call(path, "get", i)), path, (lx + 2, ly + top, lw - 4, bottom - top)))
    return out


def tree_rows(t):
    out = []

    def walk(parent):
        for it in t.get_children(parent):
            b = t.bbox(it)
            if b:
                out.append((t.item(it, "text"), str(t), (t.winfo_rootx() + b[0], t.winfo_rooty() + b[1], b[2], b[3])))
            if t.item(it, "open"):
                walk(it)
    walk("")
    return out


def tabs_of(nb):
    """A notebook's tabs: Tk tells which tab is at a point only, so walk the tab row."""
    out, y = [], S(12)
    spans = {}
    for x in range(0, nb.winfo_width(), 2):
        try:
            i = nb.index(f"@{x},{y}")
        except tk.TclError:
            continue
        if i == "" or i is None:
            continue
        a, b = spans.get(i, (x, x))
        spans[i] = (min(a, x), max(b, x))
    for i, (a, b) in spans.items():
        out.append((nb.tab(i, "text"), str(nb), (nb.winfo_rootx() + a, nb.winfo_rooty() + 2, b - a + 2, S(22))))
    return out


def menu_labels():
    """Tk draws its menus' items itself: Windows has no text for them. Each menu here has its own number of items,
    so an open menu is told by its count."""
    by = {}
    for m in (file, view, ctx):
        end = m.index("end")
        if end is None:
            continue
        names = [m.entrycget(i, "label") if m.type(i) != "separator" else "" for i in range(end + 1)]
        by[len(names)] = None if len(names) in by else names     # two menus of one size: no way to tell
    return {k: v for k, v in by.items() if v}


def all_of(w):
    yield w
    for c in w.winfo_children():
        yield from all_of(c)


def report():
    out = []
    try:
        if root.state() != "iconic":
            found = []
            for w in all_of(root):
                if not w.winfo_viewable():
                    continue
                r = (w.winfo_rootx(), w.winfo_rooty(), w.winfo_width(), w.winfo_height())
                if isinstance(w, (tk.Button, tk.Checkbutton, tk.Radiobutton, tk.Label)) and not str(w.cget("textvariable")):
                    found.append((w.cget("text"), str(w), r))
                # a ttk.Combobox is an Entry too: asked first
                elif isinstance(w, ttk.Combobox):
                    found.append((w.get(), str(w), r))
                    pop = str(w.tk.call("ttk::combobox::PopdownWindow", w)) + ".f.l"
                    if int(root.tk.call("winfo", "exists", pop)):
                        found += list_rows(pop)
                elif isinstance(w, tk.Entry):
                    found.append(("Name box", str(w), r))
                elif isinstance(w, tk.Listbox):
                    found += list_rows(str(w))
                elif isinstance(w, ttk.Treeview):
                    found += tree_rows(w)
                elif isinstance(w, ttk.Notebook):
                    found += tabs_of(w)
            out = [(n, r) for n, path, r in found if seen(path, *r)]
            out += native_menus(int(root.wm_frame(), 16), menu_labels())
    except tk.TclError:
        pass
    truth.write(out)
    root.after(100, report)


if truth_path(args):
    truth = Truth(truth_path(args), ["File", "Exit", "View", "Show panel", "Hide panel", "Settings", "Tools", "Notice",
                                     "Apply", "Name box", "Enable sound", "Small", "Large", "Low", "Medium", "High",
                                     "General", "Advanced", "Right-click here", "Copy", "Paste", "Delete", "Documents",
                                     "Report.txt", "Notes.txt", "Pictures", "Photo.png", "Dark mode", "OK", "Cancel",
                                     "Close"] + [f"Item {i}" for i in range(1, 31)])
    root.after(300, report)

root.mainloop()
