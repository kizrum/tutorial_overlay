"""The zoo's program in Tk (testapps/README.md): Windows' own menu bar, a modal Toplevel for Settings, a tool
window; the notice and the welcome box are frames inside the window. Tk gives UI Automation little: no names."""
import sys
import tkinter as tk
from tkinter import ttk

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


def show_notice():
    global notice
    if notice:
        return
    notice = tk.Frame(root, bg="#faf6e1", highlightbackground="#888", highlightthickness=1)
    notice.place(x=S(380), y=S(30), width=S(360), height=S(200))
    tk.Label(notice, text="Notice", font=("Segoe UI", 14, "bold"), bg="#faf6e1").place(x=S(18), y=S(10))
    tk.Label(notice, text="Something happened", font=font, bg="#faf6e1").place(x=S(18), y=S(50))

    def close():
        global notice
        notice.destroy()
        notice = None
    tk.Button(notice, text="Close", font=font, command=close).place(x=S(18), y=S(140), width=S(90), height=S(32))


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

root.mainloop()
