// The zoo's program in plain Win32 (testapps/README.md): a real #32770 dialog, Windows' own menus, controls that
// are windows. The notice and the welcome box are child windows drawn inside the main window.
#define UNICODE
#define _UNICODE
#include <windows.h>
#include <commctrl.h>
#include <windowsx.h>
#include <string>
#pragma comment(lib, "comctl32.lib")
#pragma comment(lib, "shell32.lib")
#pragma comment(lib, "dwmapi.lib")
#include <dwmapi.h>
#include <shellapi.h>
#include <set>
#include <algorithm>
#pragma comment(linker, "\"/manifestdependency:type='win32' name='Microsoft.Windows.Common-Controls' version='6.0.0.0' processorArchitecture='*' publicKeyToken='6595b64144ccf1df' language='*'\"")
#include <vector>

static HINSTANCE g_inst;
static HWND g_main, g_status, g_apply, g_notice, g_welcome, g_sound, g_small, g_large, g_quality, g_volume, g_tabs, g_tabText, g_area, g_list, g_tree;
static HFONT g_font, g_big;
static UINT g_dpi = 96;

enum { ID_EXIT = 100, ID_SHOW, ID_HIDE, ID_SETTINGS, ID_TOOLS, ID_NOTICE, ID_APPLY, ID_NOTICE_CLOSE, ID_TOOLS_CLOSE, ID_DARK = 200,
       ID_NAME = 300, ID_SOUND, ID_SMALL, ID_LARGE, ID_QUALITY, ID_VOLUME, ID_TABS, ID_AREA, ID_LIST, ID_TREE, ID_COPY, ID_PASTE, ID_DELETE };

static int S(int v) { return MulDiv(v, g_dpi, 96); }

static void MakeFonts()
{
    if (g_font) DeleteObject(g_font);
    if (g_big) DeleteObject(g_big);
    g_font = CreateFontW(-S(15), 0, 0, 0, FW_NORMAL, 0, 0, 0, DEFAULT_CHARSET, 0, 0, CLEARTYPE_QUALITY, 0, L"Segoe UI");
    g_big = CreateFontW(-S(22), 0, 0, 0, FW_BOLD, 0, 0, 0, DEFAULT_CHARSET, 0, 0, CLEARTYPE_QUALITY, 0, L"Segoe UI");
}

static HWND Child(const wchar_t* cls, const wchar_t* text, DWORD style, int x, int y, int w, int h, HWND parent, int id, HFONT f = nullptr)
{
    HWND c = CreateWindowExW(0, cls, text, WS_CHILD | WS_VISIBLE | style, S(x), S(y), S(w), S(h), parent, (HMENU)(INT_PTR)id, g_inst, nullptr);
    SendMessageW(c, WM_SETFONT, (WPARAM)(f ? f : g_font), TRUE);
    return c;
}

// ---- the Settings dialog: a real dialog box from a template in memory

static void Align(std::vector<WORD>& v) { if (v.size() % 2) v.push_back(0); }
static void Str(std::vector<WORD>& v, const wchar_t* s) { while (*s) v.push_back(*s++); v.push_back(0); }

static void Item(std::vector<WORD>& v, DWORD style, short x, short y, short cx, short cy, WORD id, WORD cls, const wchar_t* text)
{
    while (v.size() % 2) v.push_back(0);
    DLGITEMTEMPLATE it{ style | WS_CHILD | WS_VISIBLE, 0, x, y, cx, cy, id };
    auto p = (WORD*)&it;
    v.insert(v.end(), p, p + sizeof(it) / 2);
    v.push_back(0xFFFF); v.push_back(cls);
    Str(v, text);
    v.push_back(0);
}

static INT_PTR CALLBACK SettingsProc(HWND d, UINT m, WPARAM w, LPARAM)
{
    if (m == WM_INITDIALOG) return TRUE;
    if (m == WM_COMMAND && (LOWORD(w) == IDOK || LOWORD(w) == IDCANCEL)) { EndDialog(d, LOWORD(w)); return TRUE; }
    return FALSE;
}

static void ShowSettings()
{
    std::vector<WORD> v;
    DLGTEMPLATE t{ DS_MODALFRAME | DS_CENTER | DS_SETFONT | WS_POPUP | WS_CAPTION | WS_SYSMENU, 0, 4, 0, 0, 210, 110 };
    auto p = (WORD*)&t;
    v.insert(v.end(), p, p + sizeof(t) / 2);
    v.push_back(0); v.push_back(0);            // no menu, the standard class
    Str(v, L"Settings");
    v.push_back(10); Str(v, L"Segoe UI");     // DS_SETFONT: 10 pt
    Item(v, SS_LEFT, 10, 10, 190, 14, 0xFFFF, 0x0082, L"Choose options");
    Item(v, BS_AUTOCHECKBOX | WS_TABSTOP, 10, 34, 120, 14, ID_DARK, 0x0080, L"Dark mode");
    Item(v, BS_DEFPUSHBUTTON | WS_TABSTOP, 90, 84, 52, 18, IDOK, 0x0080, L"OK");
    Item(v, BS_PUSHBUTTON | WS_TABSTOP, 148, 84, 52, 18, IDCANCEL, 0x0080, L"Cancel");
    DialogBoxIndirectW(g_inst, (DLGTEMPLATE*)v.data(), g_main, SettingsProc);
}

// ---- the tool window: non-modal, owned, over Apply

static LRESULT CALLBACK ToolsProc(HWND h, UINT m, WPARAM w, LPARAM l)
{
    if (m == WM_CREATE)
    {
        Child(L"STATIC", L"Tool options", SS_LEFT, 18, 14, 260, 24, h, 0);
        Child(L"BUTTON", L"Close", BS_PUSHBUTTON, 18, 100, 90, 32, h, ID_TOOLS_CLOSE);
        return 0;
    }
    if (m == WM_COMMAND && LOWORD(w) == ID_TOOLS_CLOSE) { DestroyWindow(h); return 0; }
    return DefWindowProcW(h, m, w, l);
}

static void ShowTools()
{
    RECT r; GetWindowRect(g_apply, &r);
    CreateWindowExW(WS_EX_TOOLWINDOW, L"ZooTools", L"Tools", WS_POPUP | WS_CAPTION | WS_SYSMENU | WS_VISIBLE,
                    r.left - S(20), r.top - S(40), S(300), S(200), g_main, nullptr, g_inst, nullptr);
}

// ---- the notice: a child window drawn inside the main one, over Apply

static LRESULT CALLBACK NoticeProc(HWND h, UINT m, WPARAM w, LPARAM l)
{
    if (m == WM_CREATE)
    {
        Child(L"STATIC", L"Notice", SS_LEFT, 18, 12, 300, 30, h, 0, g_big);
        Child(L"STATIC", L"Something happened", SS_LEFT, 18, 54, 300, 24, h, 0);
        Child(L"BUTTON", L"Close", BS_PUSHBUTTON, 18, 140, 90, 32, h, ID_NOTICE_CLOSE);
        return 0;
    }
    if (m == WM_COMMAND && LOWORD(w) == ID_NOTICE_CLOSE) { DestroyWindow(h); g_notice = nullptr; return 0; }
    if (m == WM_CTLCOLORSTATIC) { SetBkMode((HDC)w, TRANSPARENT); return (LRESULT)GetStockObject(NULL_BRUSH); }
    return DefWindowProcW(h, m, w, l);
}

// ---- the welcome box: covers the window's inside; the first click only closes it

static LRESULT CALLBACK WelcomeProc(HWND h, UINT m, WPARAM w, LPARAM l)
{

    if (m == WM_PAINT)
    {
        PAINTSTRUCT ps; HDC dc = BeginPaint(h, &ps);
        RECT box; GetClientRect(h, &box);
        HBRUSH b = CreateSolidBrush(RGB(40, 44, 52)); FillRect(dc, &box, b); DeleteObject(b);
        SetBkMode(dc, TRANSPARENT); SetTextColor(dc, RGB(255, 255, 255));
        SelectObject(dc, g_big);
        RECT t{ box.left + S(24), box.top + S(24), box.right, box.top + S(70) };
        DrawTextW(dc, L"Welcome", -1, &t, DT_LEFT | DT_SINGLELINE);
        SelectObject(dc, g_font); SetTextColor(dc, RGB(200, 200, 200));
        RECT t2{ box.left + S(24), box.top + S(80), box.right, box.top + S(110) };
        DrawTextW(dc, L"Click anywhere to begin", -1, &t2, DT_LEFT | DT_SINGLELINE);
        EndPaint(h, &ps);
        return 0;
    }
    return DefWindowProcW(h, m, w, l);
}

static std::wstring TextOf(HWND c, int index, UINT lenMsg, UINT getMsg);

static void ShowNotice(int x, int y)
{
    if (g_notice) return;
    g_notice = CreateWindowExW(0, L"ZooNotice", L"", WS_CHILD | WS_VISIBLE | WS_BORDER | WS_CLIPSIBLINGS,
                               x, y, S(360), S(200), g_main, nullptr, g_inst, nullptr);
    SetWindowPos(g_notice, HWND_TOP, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE);
    // the controls under it must not paint over it
    for (HWND c = GetWindow(g_main, GW_CHILD); c; c = GetWindow(c, GW_HWNDNEXT))
        if (c != g_notice) SetWindowLongPtrW(c, GWL_STYLE, GetWindowLongPtrW(c, GWL_STYLE) | WS_CLIPSIBLINGS);
}

// F8: the notice box over whatever is under the mouse (the robot's in-app window over a lesson's target)
static void NoticeAtCursor()
{
    POINT p; GetCursorPos(&p); ScreenToClient(g_main, &p);
    RECT c; GetClientRect(g_main, &c);
    int x = max(0, min((int)c.right - S(360), (int)p.x - S(180))), y = max(0, min((int)c.bottom - S(200), (int)p.y - S(100)));
    ShowNotice(x, y);
}

// ---- the truth file (testapps/README.md "Truth"): {"t", "known", "items": [{"name", "rect"}]}, physical screen px,
// what a person sees of each named thing, rewritten ten times a second (a thread timer: it fires in menus and dialogs too)

static std::wstring g_truthPath;
static std::set<std::wstring> g_known;
struct Seen { std::wstring name; RECT r; };

static bool OwnTop(HWND h)
{
    DWORD pid = 0; GetWindowThreadProcessId(h, &pid);
    return pid == GetCurrentProcessId() && IsWindowVisible(h) && !IsIconic(h);
}

static HWND TopOwnWindowAt(POINT p)
{
    struct Find { POINT p; HWND found; } f{ p, nullptr };
    EnumWindows([](HWND h, LPARAM l) -> BOOL {
        auto f = (Find*)l;
        if (!OwnTop(h)) return TRUE;
        RECT r;
        if (FAILED(DwmGetWindowAttribute(h, DWMWA_EXTENDED_FRAME_BOUNDS, &r, sizeof r))) GetWindowRect(h, &r);
        if (PtInRect(&r, f->p)) { f->found = h; return FALSE; }
        return TRUE;
    }, (LPARAM)&f);
    return f.found;
}

/// Does a person see the middle of r (screen px) as a part of window w: its window on top there, and no sibling (the
/// notice, the welcome box) over it.
static bool SeenAt(HWND w, const RECT& r)
{
    POINT p{ (r.left + r.right) / 2, (r.top + r.bottom) / 2 };
    HWND root = GetAncestor(w, GA_ROOT);
    if (TopOwnWindowAt(p) != root) return false;
    HWND c = root;
    for (;;)
    {
        POINT q = p; ScreenToClient(c, &q);
        HWND child = ChildWindowFromPointEx(c, q, CWP_SKIPINVISIBLE | CWP_SKIPTRANSPARENT);
        if (!child || child == c) break;
        c = child;
    }
    return c == w || IsChild(w, c);
}

static RECT ToScreen(HWND w, RECT r) { MapWindowPoints(w, nullptr, (POINT*)&r, 2); return r; }

static void Add(std::vector<Seen>& out, HWND w, std::wstring name, RECT screen)
{
    while (!name.empty() && name.front() == L' ') name.erase(name.begin());
    name.erase(std::remove(name.begin(), name.end(), L'&'), name.end());
    if (name.empty() || screen.right <= screen.left || screen.bottom <= screen.top) return;
    if (SeenAt(w, screen)) out.push_back({ name, screen });
}

static void Rows(std::vector<Seen>& out, HWND lb)
{
    RECT client; GetClientRect(lb, &client);
    int n = (int)SendMessageW(lb, LB_GETCOUNT, 0, 0);
    for (int i = max(0, (int)SendMessageW(lb, LB_GETTOPINDEX, 0, 0)); i < n; i++)
    {
        RECT r; SendMessageW(lb, LB_GETITEMRECT, i, (LPARAM)&r);
        if (r.top >= client.bottom) break;
        RECT cut; if (!IntersectRect(&cut, &r, &client)) continue;
        Add(out, lb, TextOf(lb, i, LB_GETTEXTLEN, LB_GETTEXT), ToScreen(lb, cut));
    }
}

static void MenuItems(std::vector<Seen>& out, HWND owner, HMENU m, HWND seenAs)
{
    int n = GetMenuItemCount(m);
    for (int i = 0; i < n; i++)
    {
        wchar_t buf[128]{};
        if (GetMenuStringW(m, i, buf, 128, MF_BYPOSITION) <= 0) continue;
        RECT r; if (!GetMenuItemRect(owner, m, i, &r)) continue;
        std::wstring name = buf; name = name.substr(0, name.find(L'\t'));
        name.erase(std::remove(name.begin(), name.end(), L'&'), name.end());
        POINT p{ (r.left + r.right) / 2, (r.top + r.bottom) / 2 };
        if (TopOwnWindowAt(p) == seenAs) out.push_back({ name, r });
    }
}

static void Controls(std::vector<Seen>& out, HWND top)
{
    EnumChildWindows(top, [](HWND c, LPARAM l) -> BOOL {
        auto& out = *(std::vector<Seen>*)l;
        if (!IsWindowVisible(c)) return TRUE;
        wchar_t cls[64]{}; GetClassNameW(c, cls, 64);
        std::wstring k = cls;
        RECT r; GetWindowRect(c, &r);
        wchar_t text[256]{}; GetWindowTextW(c, text, 256);
        if (k == L"Button" || k == L"Static") Add(out, c, text, r);
        else if (k == L"Edit") Add(out, c, L"Name box", r);
        else if (k == L"ComboBox") Add(out, c, TextOf(c, (int)SendMessageW(c, CB_GETCURSEL, 0, 0), CB_GETLBTEXTLEN, CB_GETLBTEXT), r);
        else if (k == L"ListBox") Rows(out, c);
        else if (k == WC_TABCONTROLW)
            for (int i = 0, n = (int)SendMessageW(c, TCM_GETITEMCOUNT, 0, 0); i < n; i++)
            {
                wchar_t buf[64]{}; TCITEMW it{ TCIF_TEXT }; it.pszText = buf; it.cchTextMax = 64;
                SendMessageW(c, TCM_GETITEMW, i, (LPARAM)&it);
                RECT ir; SendMessageW(c, TCM_GETITEMRECT, i, (LPARAM)&ir);
                Add(out, c, buf, ToScreen(c, ir));
            }
        else if (k == WC_TREEVIEWW)
        {
            RECT client; GetClientRect(c, &client);
            for (auto it = (HTREEITEM)SendMessageW(c, TVM_GETNEXTITEM, TVGN_FIRSTVISIBLE, 0); it; it = (HTREEITEM)SendMessageW(c, TVM_GETNEXTITEM, TVGN_NEXTVISIBLE, (LPARAM)it))
            {
                RECT ir{}; *(HTREEITEM*)&ir = it;
                if (!SendMessageW(c, TVM_GETITEMRECT, TRUE, (LPARAM)&ir)) continue;
                RECT cut; if (!IntersectRect(&cut, &ir, &client)) break;
                wchar_t buf[64]{}; TVITEMW tv{ TVIF_TEXT, it }; tv.pszText = buf; tv.cchTextMax = 64;
                SendMessageW(c, TVM_GETITEMW, 0, (LPARAM)&tv);
                Add(out, c, buf, ToScreen(c, cut));
            }
        }
        return TRUE;
    }, (LPARAM)&out);
}

static std::string Utf8(const std::wstring& w)
{
    int n = WideCharToMultiByte(CP_UTF8, 0, w.c_str(), (int)w.size(), nullptr, 0, nullptr, nullptr);
    std::string s(n, '\0'); WideCharToMultiByte(CP_UTF8, 0, w.c_str(), (int)w.size(), &s[0], n, nullptr, nullptr);
    return s;
}

static std::string Quote(const std::wstring& w)
{
    std::string s = "\"";
    for (char ch : Utf8(w)) { if (ch == '"' || ch == '\\') s += '\\'; s += ch; }
    return s + "\"";
}

static void CALLBACK WriteTruth(HWND, UINT, UINT_PTR, DWORD)
{
    std::vector<Seen> out;
    if (g_main && !IsIconic(g_main))
    {
        if (HMENU bar = GetMenu(g_main)) MenuItems(out, g_main, bar, g_main);
        struct Tops { std::vector<HWND> all; } tops;
        EnumWindows([](HWND h, LPARAM l) -> BOOL { if (OwnTop(h)) ((Tops*)l)->all.push_back(h); return TRUE; }, (LPARAM)&tops);
        for (HWND h : tops.all)
        {
            wchar_t cls[64]{}; GetClassNameW(h, cls, 64);
            if (!wcscmp(cls, L"#32768")) { if (auto m = (HMENU)SendMessageW(h, 0x01E1 /* MN_GETHMENU */, 0, 0)) MenuItems(out, nullptr, m, h); }
            else if (!wcscmp(cls, L"ComboLBox")) Rows(out, h);
            else Controls(out, h);
        }
    }
    std::string items;
    for (auto& s : out)
    {
        g_known.insert(s.name);
        if (!items.empty()) items += ",";
        items += "{\"name\":" + Quote(s.name) + ",\"rect\":[" + std::to_string(s.r.left) + "," + std::to_string(s.r.top) + "," +
                 std::to_string(s.r.right - s.r.left) + "," + std::to_string(s.r.bottom - s.r.top) + "]}";
    }
    std::string known;
    for (auto& k : g_known) known += (known.empty() ? "" : ",") + Quote(k);
    FILETIME ft; GetSystemTimeAsFileTime(&ft);
    long long ms = ((((long long)ft.dwHighDateTime) << 32) | ft.dwLowDateTime) / 10000 - 11644473600000LL;
    std::string json = "{\"t\":" + std::to_string(ms) + ",\"known\":[" + known + "],\"items\":[" + items + "]}";
    std::wstring tmp = g_truthPath + L".tmp";
    HANDLE f = CreateFileW(tmp.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, 0, nullptr);
    if (f == INVALID_HANDLE_VALUE) return;
    DWORD wrote; WriteFile(f, json.data(), (DWORD)json.size(), &wrote, nullptr); CloseHandle(f);
    MoveFileExW(tmp.c_str(), g_truthPath.c_str(), MOVEFILE_REPLACE_EXISTING);   // the reader has it open: the next write gets through
}

static void StartTruth()
{
    int n = 0;
    LPWSTR* argv = CommandLineToArgvW(GetCommandLineW(), &n);
    for (int i = 0; i + 1 < n; i++) if (!wcscmp(argv[i], L"--truth")) g_truthPath = argv[i + 1];
    LocalFree(argv);
    if (g_truthPath.empty()) return;
    for (auto k : { L"File", L"Exit", L"View", L"Show panel", L"Hide panel", L"Settings", L"Tools", L"Notice", L"Apply", L"Name box",
                    L"Enable sound", L"Small", L"Large", L"Low", L"Medium", L"High", L"General", L"Advanced", L"Right-click here", L"Copy",
                    L"Paste", L"Delete", L"Documents", L"Report.txt", L"Notes.txt", L"Pictures", L"Photo.png", L"Dark mode", L"OK", L"Cancel", L"Close" })
        g_known.insert(k);
    for (int i = 1; i <= 30; i++) g_known.insert(L"Item " + std::to_wstring(i));
    SetTimer(nullptr, 0, 100, WriteTruth);
}

static void Say(const std::wstring& s) { SetWindowTextW(g_status, (L"Status: " + s).c_str()); }

static HTREEITEM TreeAdd(HTREEITEM parent, const wchar_t* text)
{
    TVINSERTSTRUCTW t{};
    t.hParent = parent; t.hInsertAfter = TVI_LAST;
    t.item.mask = TVIF_TEXT; t.item.pszText = (LPWSTR)text;
    return (HTREEITEM)SendMessageW(g_tree, TVM_INSERTITEMW, 0, (LPARAM)&t);
}

// the standard elements (testapps/README.md), each saying in the status line what was changed
static void AddElements(HWND h)
{
    Child(L"STATIC", L"Name", SS_LEFT, 20, 163, 60, 24, h, 0);
    Child(L"EDIT", L"", WS_BORDER | ES_AUTOHSCROLL | WS_TABSTOP, 90, 160, 220, 28, h, ID_NAME);
    g_sound = Child(L"BUTTON", L"Enable sound", BS_AUTOCHECKBOX | WS_TABSTOP, 20, 200, 200, 26, h, ID_SOUND);
    g_small = Child(L"BUTTON", L"Small", BS_AUTORADIOBUTTON | WS_GROUP, 20, 235, 90, 26, h, ID_SMALL);
    g_large = Child(L"BUTTON", L"Large", BS_AUTORADIOBUTTON, 120, 235, 90, 26, h, ID_LARGE);
    SendMessageW(g_small, BM_SETCHECK, BST_CHECKED, 0);
    Child(L"STATIC", L"Quality", SS_LEFT, 20, 273, 60, 24, h, 0);
    g_quality = Child(L"COMBOBOX", L"", CBS_DROPDOWNLIST | WS_VSCROLL | WS_TABSTOP, 90, 270, 160, 200, h, ID_QUALITY);
    for (auto q : { L"Low", L"Medium", L"High" }) SendMessageW(g_quality, CB_ADDSTRING, 0, (LPARAM)q);
    SendMessageW(g_quality, CB_SETCURSEL, 0, 0);
    Child(L"STATIC", L"Volume", SS_LEFT, 20, 313, 60, 24, h, 0);
    g_volume = Child(TRACKBAR_CLASSW, L"", TBS_HORZ | TBS_NOTICKS | WS_TABSTOP, 90, 308, 220, 32, h, ID_VOLUME);
    SendMessageW(g_volume, TBM_SETRANGE, TRUE, MAKELPARAM(0, 100));
    SendMessageW(g_volume, TBM_SETPOS, TRUE, 20);
    g_tabs = Child(WC_TABCONTROLW, L"", WS_CLIPSIBLINGS, 20, 350, 300, 120, h, ID_TABS);
    TCITEMW ti{ TCIF_TEXT };
    ti.pszText = (LPWSTR)L"General"; SendMessageW(g_tabs, TCM_INSERTITEMW, 0, (LPARAM)&ti);
    ti.pszText = (LPWSTR)L"Advanced"; SendMessageW(g_tabs, TCM_INSERTITEMW, 1, (LPARAM)&ti);
    g_tabText = Child(L"STATIC", L"General options", SS_LEFT, 32, 395, 260, 24, h, 0);
    SetWindowPos(g_tabText, HWND_TOP, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE);
    g_area = Child(L"STATIC", L"  Right-click here", SS_LEFT | SS_CENTERIMAGE | WS_BORDER | SS_NOTIFY, 330, 160, 190, 60, h, ID_AREA);
    g_list = Child(L"LISTBOX", L"", WS_BORDER | WS_VSCROLL | LBS_NOTIFY | LBS_NOINTEGRALHEIGHT, 560, 160, 220, 180, h, ID_LIST);
    for (int i = 1; i <= 30; i++) SendMessageW(g_list, LB_ADDSTRING, 0, (LPARAM)(L"Item " + std::to_wstring(i)).c_str());
    g_tree = Child(WC_TREEVIEWW, L"", WS_BORDER | TVS_HASBUTTONS | TVS_HASLINES | TVS_LINESATROOT | TVS_SHOWSELALWAYS, 560, 360, 220, 150, h, ID_TREE);
    auto docs = TreeAdd(TVI_ROOT, L"Documents");
    TreeAdd(docs, L"Report.txt"); TreeAdd(docs, L"Notes.txt");
    auto pics = TreeAdd(TVI_ROOT, L"Pictures");
    TreeAdd(pics, L"Photo.png");
}

static std::wstring TextOf(HWND c, int index, UINT lenMsg, UINT getMsg)
{
    int n = (int)SendMessageW(c, lenMsg, index, 0);
    std::wstring s(n > 0 ? n : 0, L'\0');
    if (n > 0) SendMessageW(c, getMsg, index, (LPARAM)s.data());
    return s;
}

static LRESULT CALLBACK MainProc(HWND h, UINT m, WPARAM w, LPARAM l)
{
    switch (m)
    {
    case WM_CREATE:
        g_main = h;
        Child(L"BUTTON", L"Settings", BS_PUSHBUTTON, 20, 20, 110, 36, h, ID_SETTINGS);
        Child(L"BUTTON", L"Tools", BS_PUSHBUTTON, 150, 20, 110, 36, h, ID_TOOLS);
        Child(L"BUTTON", L"Notice", BS_PUSHBUTTON, 280, 20, 110, 36, h, ID_NOTICE);
        g_apply = Child(L"BUTTON", L"Apply", BS_PUSHBUTTON, 410, 20, 110, 36, h, ID_APPLY);
        g_status = Child(L"STATIC", L"Status: ready", SS_LEFT, 20, 80, 500, 26, h, 0);
        AddElements(h);
        return 0;
    case WM_HSCROLL:
        if ((HWND)l == g_volume) Say(L"Volume " + std::to_wstring(SendMessageW(g_volume, TBM_GETPOS, 0, 0)));
        return 0;
    case WM_NOTIFY:
    {
        auto n = (NMHDR*)l;
        if (n->hwndFrom == g_tabs && n->code == TCN_SELCHANGE)
        {
            bool adv = SendMessageW(g_tabs, TCM_GETCURSEL, 0, 0) == 1;
            SetWindowTextW(g_tabText, adv ? L"Advanced options" : L"General options");
            Say(adv ? L"Tab Advanced" : L"Tab General");
        }
        if (n->hwndFrom == g_tree && n->code == TVN_SELCHANGEDW)
        {
            auto t = (NMTREEVIEWW*)l;
            wchar_t buf[64]{};
            TVITEMW it{ TVIF_TEXT, t->itemNew.hItem };
            it.pszText = buf; it.cchTextMax = 64;
            SendMessageW(g_tree, TVM_GETITEMW, 0, (LPARAM)&it);
            Say(buf);
        }
        return 0;
    }
    case WM_CONTEXTMENU:
        if ((HWND)w == g_area)
        {
            HMENU pm = CreatePopupMenu();
            AppendMenuW(pm, MF_STRING, ID_COPY, L"Copy");
            AppendMenuW(pm, MF_STRING, ID_PASTE, L"Paste");
            AppendMenuW(pm, MF_STRING, ID_DELETE, L"Delete");
            TrackPopupMenu(pm, TPM_RIGHTBUTTON, GET_X_LPARAM(l), GET_Y_LPARAM(l), 0, h, nullptr);
            DestroyMenu(pm);
        }
        return 0;
    case WM_COMMAND:
        switch (LOWORD(w))
        {
        case ID_EXIT: DestroyWindow(h); break;
        case ID_SHOW: SetWindowTextW(g_status, L"Status: Panel on"); break;
        case ID_HIDE: SetWindowTextW(g_status, L"Status: Panel off"); break;
        case ID_APPLY: SetWindowTextW(g_status, L"Status: Applied"); break;
        case ID_SETTINGS: ShowSettings(); break;
        case ID_TOOLS: ShowTools(); break;
        case ID_COPY: Say(L"Copy"); break;
        case ID_PASTE: Say(L"Paste"); break;
        case ID_DELETE: Say(L"Delete"); break;
        case ID_SOUND: Say(SendMessageW(g_sound, BM_GETCHECK, 0, 0) == BST_CHECKED ? L"Sound on" : L"Sound off"); break;
        case ID_SMALL: Say(L"Size Small"); break;
        case ID_LARGE: Say(L"Size Large"); break;
        case ID_QUALITY:
            if (HIWORD(w) == CBN_SELCHANGE)
            {
                int i = (int)SendMessageW(g_quality, CB_GETCURSEL, 0, 0);
                Say(L"Quality " + TextOf(g_quality, i, CB_GETLBTEXTLEN, CB_GETLBTEXT));
            }
            break;
        case ID_LIST:
            if (HIWORD(w) == LBN_SELCHANGE)
            {
                int i = (int)SendMessageW(g_list, LB_GETCURSEL, 0, 0);
                Say(TextOf(g_list, i, LB_GETTEXTLEN, LB_GETTEXT));
            }
            break;
        case ID_NOTICE:
            ShowNotice(S(380), S(30));
            break;
        }
        return 0;
    case WM_DPICHANGED:
    {
        g_dpi = HIWORD(w);
        MakeFonts();
        auto r = (RECT*)l;
        SetWindowPos(h, nullptr, r->left, r->top, r->right - r->left, r->bottom - r->top, SWP_NOZORDER);
        return 0;
    }
    case WM_DESTROY: PostQuitMessage(0); return 0;
    }
    return DefWindowProcW(h, m, w, l);
}

static void Register(const wchar_t* name, WNDPROC p, HBRUSH back)
{
    WNDCLASSW c{};
    c.lpfnWndProc = p; c.hInstance = g_inst; c.lpszClassName = name;
    c.hCursor = LoadCursor(nullptr, IDC_ARROW); c.hbrBackground = back;
    RegisterClassW(&c);
}

int WINAPI wWinMain(HINSTANCE inst, HINSTANCE, PWSTR cmd, int)
{
    g_inst = inst;
    SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
    INITCOMMONCONTROLSEX icc{ sizeof(icc), ICC_BAR_CLASSES | ICC_TREEVIEW_CLASSES | ICC_TAB_CLASSES | ICC_STANDARD_CLASSES };
    InitCommonControlsEx(&icc);
    POINT at{ 200, 150 };
    g_dpi = GetDpiForSystem();
    MakeFonts();
    Register(L"ZooMain", MainProc, (HBRUSH)(COLOR_BTNFACE + 1));
    Register(L"ZooTools", ToolsProc, (HBRUSH)(COLOR_BTNFACE + 1));
    Register(L"ZooNotice", NoticeProc, CreateSolidBrush(RGB(250, 246, 225)));
    Register(L"ZooWelcome", WelcomeProc, nullptr);

    HMENU bar = CreateMenu(), file = CreatePopupMenu(), view = CreatePopupMenu();
    AppendMenuW(file, MF_STRING, ID_EXIT, L"Exit");
    AppendMenuW(view, MF_STRING, ID_SHOW, L"Show panel");
    AppendMenuW(view, MF_STRING, ID_HIDE, L"Hide panel");
    AppendMenuW(bar, MF_POPUP, (UINT_PTR)file, L"File");
    AppendMenuW(bar, MF_POPUP, (UINT_PTR)view, L"View");

    HWND h = CreateWindowExW(0, L"ZooMain", L"Zoo Win32", WS_OVERLAPPEDWINDOW | WS_CLIPCHILDREN,
                             S(at.x), S(at.y), S(960), S(640), nullptr, bar, inst, nullptr);
    g_dpi = GetDpiForWindow(h);
    ShowWindow(h, SW_SHOW);
    std::wstring args = cmd ? cmd : L"";
    if (args.find(L"--welcome") != std::wstring::npos)
    {
        g_welcome = CreateWindowExW(0, L"ZooWelcome", L"", WS_CHILD | WS_VISIBLE | WS_CLIPSIBLINGS, S(280), S(150), S(400), S(240), h, nullptr, inst, nullptr);
        SetWindowPos(g_welcome, HWND_TOP, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE);
        // the box lies over the controls: they must not paint over it (each clips its siblings above it)
        for (HWND c = GetWindow(h, GW_CHILD); c; c = GetWindow(c, GW_HWNDNEXT))
            if (c != g_welcome) SetWindowLongPtrW(c, GWL_STYLE, GetWindowLongPtrW(c, GWL_STYLE) | WS_CLIPSIBLINGS);
        RedrawWindow(h, nullptr, nullptr, RDW_INVALIDATE | RDW_ALLCHILDREN | RDW_ERASE);
    }
    if (args.find(L"--modal") != std::wstring::npos) PostMessageW(h, WM_COMMAND, ID_SETTINGS, 0);
    StartTruth();

    MSG msg;
    while (GetMessageW(&msg, nullptr, 0, 0))
    {
        // the welcome box takes the first click anywhere in the window, the menu bar too, and only closes
        if (g_welcome && (msg.message == WM_LBUTTONDOWN || msg.message == WM_NCLBUTTONDOWN || msg.message == WM_RBUTTONDOWN)
            && (msg.hwnd == g_main || IsChild(g_main, msg.hwnd)))
        {
            DestroyWindow(g_welcome);
            g_welcome = nullptr;
            continue;
        }
        if (msg.message == WM_KEYDOWN && msg.wParam == VK_F8 && (msg.hwnd == g_main || IsChild(g_main, msg.hwnd))) { NoticeAtCursor(); continue; }
        TranslateMessage(&msg);
        DispatchMessageW(&msg);
    }
    return 0;
}
