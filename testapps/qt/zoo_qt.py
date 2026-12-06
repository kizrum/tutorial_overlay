"""The zoo's program in Qt Widgets (testapps/README.md): Qt's menus (popup windows), a modal QDialog, a tool window;
the notice and the welcome box are widgets drawn inside the window."""
import os
import sys
from PySide6.QtCore import Qt, QObject, QEvent, QTimer, QRect
from PySide6.QtGui import QCursor, QKeySequence, QShortcut
from PySide6.QtWidgets import (QApplication, QMainWindow, QWidget, QPushButton, QLabel, QDialog, QCheckBox, QFrame,
                               QLineEdit, QRadioButton, QComboBox, QSlider, QTabWidget, QListWidget, QTreeWidget,
                               QTreeWidgetItem, QMenu, QMenuBar, QAbstractButton, QTabBar, QAbstractItemView, QTreeView)

sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), ".."))
from truth import Truth, truth_path, client_origin  # noqa: E402

args = sys.argv[1:]
app = QApplication(sys.argv)
font = app.font()
font.setPointSize(11)
app.setFont(font)


class Main(QMainWindow):
    def __init__(self):
        super().__init__()
        self.setWindowTitle("Zoo Qt")
        self.setGeometry(200, 150, 960, 600)
        bar = self.menuBar()
        file = bar.addMenu("File")
        file.addAction("Exit", self.close)
        view = bar.addMenu("View")
        view.addAction("Show panel", lambda: self.status.setText("Status: Panel on"))
        view.addAction("Hide panel", lambda: self.status.setText("Status: Panel off"))

        body = QWidget()
        self.setCentralWidget(body)
        self.body = body

        def button(text, x, cmd):
            b = QPushButton(text, body)
            b.setGeometry(x, 20, 110, 36)
            b.clicked.connect(cmd)
            return b
        button("Settings", 20, self.settings)
        button("Tools", 150, self.tools)
        button("Notice", 280, self.show_notice)
        self.apply = button("Apply", 410, lambda: self.status.setText("Status: Applied"))
        self.status = QLabel("Status: ready", body)
        self.status.setGeometry(20, 80, 500, 26)
        self.notice = None
        self.welcome = None
        self.add_elements(body)
        # F8: the notice box over whatever is under the mouse (the robot's in-app window over a lesson's target)
        QShortcut(QKeySequence("F8"), self, self.notice_at_cursor, context=Qt.ApplicationShortcut)

    def say(self, s):
        self.status.setText("Status: " + s)

    def add_elements(self, b):
        """The standard elements (testapps/README.md), each saying in the status line what was changed."""
        def at(w, x, y, width=None, height=None):
            w.move(x, y)
            if width:
                w.resize(width, height or w.sizeHint().height())
            return w
        at(QLabel("Name", b), 20, 163)
        at(QLineEdit(b), 90, 160, 220, 28)
        sound = at(QCheckBox("Enable sound", b), 20, 200)
        sound.toggled.connect(lambda on: self.say("Sound on" if on else "Sound off"))
        small = at(QRadioButton("Small", b), 20, 235)
        small.setChecked(True)
        large = at(QRadioButton("Large", b), 120, 235)
        small.clicked.connect(lambda: self.say("Size Small"))
        large.clicked.connect(lambda: self.say("Size Large"))
        at(QLabel("Quality", b), 20, 273)
        q = at(QComboBox(b), 90, 270, 160, 30)
        q.addItems(["Low", "Medium", "High"])
        q.currentTextChanged.connect(lambda t: self.say("Quality " + t))
        at(QLabel("Volume", b), 20, 313)
        vol = at(QSlider(Qt.Horizontal, b), 90, 312, 220, 24)
        vol.setRange(0, 100)
        vol.setValue(20)
        vol.valueChanged.connect(lambda v: self.say(f"Volume {v}"))
        tabs = at(QTabWidget(b), 20, 350, 300, 120)
        for name in ("General", "Advanced"):
            page = QWidget()
            QLabel(name + " options", page).move(10, 10)
            tabs.addTab(page, name)
        tabs.currentChanged.connect(lambda i: self.say("Tab " + tabs.tabText(i)))
        area = at(QLabel("Right-click here", b), 330, 160, 190, 60)
        area.setAlignment(Qt.AlignCenter)
        area.setStyleSheet("background: white; color: black; border: 1px solid #888;")
        area.setContextMenuPolicy(Qt.CustomContextMenu)

        def menu(p):
            m = QMenu(self)
            for name in ("Copy", "Paste", "Delete"):
                m.addAction(name, lambda n=name: self.say(n))
            m.exec(area.mapToGlobal(p))
        area.customContextMenuRequested.connect(menu)
        items = at(QListWidget(b), 560, 160, 220, 180)
        items.addItems([f"Item {i}" for i in range(1, 31)])
        items.currentTextChanged.connect(self.say)
        tree = at(QTreeWidget(b), 560, 360, 220, 150)
        tree.setHeaderHidden(True)
        for name, kids in (("Documents", ("Report.txt", "Notes.txt")), ("Pictures", ("Photo.png",))):
            n = QTreeWidgetItem(tree, [name])
            for k in kids:
                QTreeWidgetItem(n, [k])
        tree.currentItemChanged.connect(lambda cur, prev: cur and self.say(cur.text(0)))

    def settings(self):
        d = QDialog(self)
        d.setWindowTitle("Settings")
        d.setFixedSize(380, 200)
        QLabel("Choose options", d).move(18, 16)
        QCheckBox("Dark mode", d).move(18, 56)
        ok = QPushButton("OK", d); ok.setGeometry(170, 140, 90, 34); ok.clicked.connect(d.accept)
        cancel = QPushButton("Cancel", d); cancel.setGeometry(270, 140, 90, 34); cancel.clicked.connect(d.reject)
        d.exec()

    def tools(self):
        t = QWidget(self, Qt.Tool)
        t.setWindowTitle("Tools")
        at = self.apply.mapToGlobal(self.apply.rect().topLeft())
        t.setGeometry(at.x() - 20, at.y() - 40, 300, 170)
        QLabel("Tool options", t).move(18, 14)
        close = QPushButton("Close", t); close.setGeometry(18, 100, 90, 32); close.clicked.connect(t.close)
        t.show()

    def notice_at_cursor(self):
        p = self.body.mapFromGlobal(QCursor.pos())
        x = max(0, min(self.body.width() - 360, p.x() - 180))
        y = max(0, min(self.body.height() - 200, p.y() - 100))
        self.show_notice((x, y))

    def show_notice(self, at=None):
        if self.notice:
            return
        n = QFrame(self.body)
        n.setStyleSheet("QFrame#n { background: #faf6e1; border: 1px solid #888; } QLabel { background: transparent; color: black; } "
                        "QPushButton { background: #ebe6cc; color: black; border: 1px solid #888; }")
        n.setObjectName("n")
        n.setGeometry(at[0] if at else 380, at[1] if at else 30, 360, 200)
        title = QLabel("Notice", n); title.setStyleSheet("font-size: 18px; font-weight: bold;"); title.move(18, 12)
        QLabel("Something happened", n).move(18, 54)
        close = QPushButton("Close", n); close.setGeometry(18, 140, 90, 32)

        def gone():
            n.deleteLater()
            self.notice = None
        close.clicked.connect(gone)
        n.show()
        n.raise_()
        self.notice = n

    def show_welcome(self):
        box = QFrame(self.body)
        box.setStyleSheet("background: #282c34;")
        box.setGeometry(280, 150, 400, 240)
        w = QLabel("Welcome", box); w.setStyleSheet("color: white; font-size: 26px;"); w.move(24, 20)
        s = QLabel("Click anywhere to begin", box); s.setStyleSheet("color: #ccc;"); s.move(24, 80)
        box.show()
        self.welcome = box
        app.installEventFilter(self)

    def eventFilter(self, obj, e):
        # the welcome box takes the first click anywhere in the window, the menu bar too, and only closes
        if self.welcome and e.type() == QEvent.MouseButtonPress and isinstance(obj, QWidget) and obj.window() is self:
            self.welcome.deleteLater()
            self.welcome = None
            app.removeEventFilter(self)
            return True
        return False


# ---- the truth file (testapps/truth.py): what a person sees of each named thing, where
def physical(w, r):
    """A rectangle in widget w's own coordinates, in physical screen px."""
    win = w.window()
    k = win.devicePixelRatioF()
    p = w.mapTo(win, r.topLeft()) if w is not win else r.topLeft()
    ox, oy = client_origin(int(win.winId()))
    return (ox + p.x() * k, oy + p.y() * k, r.width() * k, r.height() * k)


def seen(w, r):
    """Is the middle of r (in w) w itself, not a box or a window over it?"""
    hit = QApplication.widgetAt(w.mapToGlobal(r.center()))
    return hit is not None and (hit is w or w.isAncestorOf(hit))


def rows(view):
    vp = view.viewport()
    m = view.model()

    def walk(parent):
        for i in range(m.rowCount(parent)):
            ix = m.index(i, 0, parent)
            yield ix
            if isinstance(view, QTreeView) and view.isExpanded(ix):
                yield from walk(ix)
    for ix in walk(view.rootIndex()):
        r = view.visualRect(ix).intersected(vp.rect())
        if not r.isEmpty():
            yield str(ix.data() or ""), vp, r


def report():
    out = []
    for w in QApplication.allWidgets():
        if not w.isVisible() or w.window().isMinimized():
            continue
        found = []
        if isinstance(w, (QMenuBar, QMenu)):
            found = [(a.text(), w, w.actionGeometry(a)) for a in w.actions() if a.text() and not a.isSeparator()]
        elif isinstance(w, QAbstractButton):
            found = [(w.text(), w, w.rect())]
        elif isinstance(w, QLabel):
            found = [(w.text(), w, w.rect())]
        elif isinstance(w, QLineEdit):
            found = [("Name box", w, w.rect())]
        elif isinstance(w, QComboBox):
            found = [(w.currentText(), w, w.rect())]
        elif isinstance(w, QTabBar):
            found = [(w.tabText(i), w, w.tabRect(i)) for i in range(w.count())]
        elif isinstance(w, QAbstractItemView):
            found = list(rows(w))
        for name, on, r in found:
            if seen(on, r):
                out.append((name, physical(on, r)))
    truth.write(out)


w = Main()
truth = None
if truth_path(args):
    truth = Truth(truth_path(args), ["File", "Exit", "View", "Show panel", "Hide panel", "Settings", "Tools", "Notice",
                                     "Apply", "Name box", "Enable sound", "Small", "Large", "Low", "Medium", "High",
                                     "General", "Advanced", "Right-click here", "Copy", "Paste", "Delete", "Documents",
                                     "Report.txt", "Notes.txt", "Pictures", "Photo.png", "Dark mode", "OK", "Cancel",
                                     "Close"] + [f"Item {i}" for i in range(1, 31)])
    timer = QTimer()
    timer.timeout.connect(report)
    timer.start(100)
w.show()
if "--welcome" in args:
    w.show_welcome()
if "--modal" in args:
    QTimer.singleShot(300, w.settings)
sys.exit(app.exec())
