using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace TutorialOverlay.Tests;

/// <summary>
/// The person's own hands on the mouse or the keyboard during a run (not the robot's: Windows marks its input as
/// injected) pause the robot before its next move — it does not fight a person for the pointer — and it goes on
/// once they have left both alone for <see cref="ResumeAfterMs"/>. The plate says so meanwhile.
/// </summary>
internal sealed class PersonsHands : IDisposable
{
    public const int ResumeAfterMs = 5000;
    private readonly AutopilotBanner _banner;
    private readonly Thread _thread;
    private uint _threadId;
    private IntPtr _mouse, _keys;
    private long _lastTouch;          // Environment.TickCount64 of the person's last input
    private bool _pausedByUs;
    private readonly System.Threading.Timer _resume;
    // the hooks must stay referenced while installed
    private readonly HookProc _onMouse, _onKeys;

    public PersonsHands(AutopilotBanner banner)
    {
        _banner = banner;
        _onMouse = OnMouse;
        _onKeys = OnKeys;
        _thread = new Thread(Run) { IsBackground = true, Name = "person's hands" };
        _thread.Start();
        _resume = new System.Threading.Timer(_ => Resume(), null, 500, 500);
    }

    private void Run()
    {
        _threadId = GetCurrentThreadId();
        var mod = GetModuleHandle(null);
        _mouse = SetWindowsHookEx(14 /* WH_MOUSE_LL */, _onMouse, mod, 0);
        _keys = SetWindowsHookEx(13 /* WH_KEYBOARD_LL */, _onKeys, mod, 0);
        Application.Run();     // the hooks are called through this thread's message loop
        if (_mouse != IntPtr.Zero) UnhookWindowsHookEx(_mouse);
        if (_keys != IntPtr.Zero) UnhookWindowsHookEx(_keys);
    }

    private IntPtr OnMouse(int code, IntPtr w, IntPtr l)
    {
        // flags at offset 12 of MSLLHOOKSTRUCT: LLMHF_INJECTED (1)
        if (code >= 0 && (Marshal.ReadInt32(l, 12) & 1) == 0)
        {
            // the plate's own Pause and Stop are pressed by a person too: those are theirs to act on
            var at = new System.Drawing.Point(Marshal.ReadInt32(l, 0), Marshal.ReadInt32(l, 4));
            var (pause, stop) = _banner.ButtonRects;
            if (!pause.Contains(at) && !stop.Contains(at)) Touched();
        }
        return CallNextHookEx(IntPtr.Zero, code, w, l);
    }

    private IntPtr OnKeys(int code, IntPtr w, IntPtr l)
    {
        // flags at offset 8 of KBDLLHOOKSTRUCT: LLKHF_INJECTED (0x10)
        if (code >= 0 && (Marshal.ReadInt32(l, 8) & 0x10) == 0) Touched();
        return CallNextHookEx(IntPtr.Zero, code, w, l);
    }

    private void Touched()
    {
        Interlocked.Exchange(ref _lastTouch, Environment.TickCount64);
        if (_banner.Paused) return;
        _pausedByUs = true;
        _banner.PausedByPerson = true;
        _banner.Paused = true;
        _banner.Doing("PAUSED: your hands are on the mouse or the keyboard — the robot goes on 5 s after you leave them");
    }

    private void Resume()
    {
        if (!_pausedByUs || Environment.TickCount64 - Interlocked.Read(ref _lastTouch) < ResumeAfterMs) return;
        _pausedByUs = false;
        _banner.Paused = false;
        _banner.Doing("going on");
    }

    public void Dispose()
    {
        _resume.Dispose();
        if (_threadId != 0) PostThreadMessage(_threadId, 0x0012 /* WM_QUIT */, IntPtr.Zero, IntPtr.Zero);
        _thread.Join(1000);
    }

    private delegate IntPtr HookProc(int code, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] private static extern IntPtr SetWindowsHookEx(int id, HookProc proc, IntPtr mod, uint thread);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint thread, uint msg, IntPtr w, IntPtr l);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? name);
}
