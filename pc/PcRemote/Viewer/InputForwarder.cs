using System.Runtime.InteropServices;
using System.Windows;

namespace PcRemote.Viewer;

/// <summary>
/// "Be its screens" with "Use this PC's mouse and keyboard" (1.4.0): this PC's mouse and keyboard work the other PC,
/// like ones plugged into it. Low-level hooks take every key and mouse event here (this PC sees none of them):
/// mouse movements go as pixel steps ("mp", this PC's pointer speed, nothing added there), so the pointer moves
/// across all the other PC's screens, its own included; buttons, wheel and keys (Win and Alt+Tab too) follow.
/// This PC's pointer stays parked (hidden over a screen window). Ctrl+Alt+Shift+M hands mouse and keyboard back to
/// this PC and takes them again ([Toggle] is told); it's never sent.
/// </summary>
public sealed class InputForwarder : IDisposable
{
    private readonly Func<object, Task> _send;
    private readonly Action _toggle;
    private readonly Action<double>? _edgeHit;
    private volatile string _edge = "";
    private bool _atEdge;
    private IntPtr _kbHook, _mouseHook;
    private HookProc? _kbProc, _mouseProc;
    private POINT _park;
    private bool _chordDown, _ctrl, _alt, _shift;
    private readonly HashSet<(int Vk, bool Ext)> _down = [];
    private readonly HashSet<string> _buttons = [];
    // 1.5.1: keys and buttons that went down on this PC (not sent): their release goes to this PC too, even after
    // sending started (Ctrl+Alt+Shift+M itself, or a key held when it started), or Windows here thinks they're held.
    private readonly HashSet<int> _localKeys = [];
    private readonly HashSet<int> _localButtons = [];

    private volatile bool _active;
    private uint _threadId;
    public bool Active => _active;

    /// <param name="send">Sends one message on the main connection.</param>
    /// <param name="toggle">Ctrl+Alt+Shift+M was pressed (on the UI thread).</param>
    public InputForwarder(Func<object, Task> send, Action toggle, Action<double>? edgeHit = null)
    {
        _send = send;
        _toggle = toggle;
        _edgeHit = edgeHit;
        _kbProc = KeyboardProc;
        _mouseProc = MouseProc;
        // Both hooks on a thread of their own that does nothing else: Windows drops a low-level hook that answers
        // slowly, and the UI thread is busy drawing pictures. They pass everything through while not active.
        var ready = new ManualResetEventSlim();
        var t = new Thread(() =>
        {
            _threadId = GetCurrentThreadId();
            _kbHook = SetWindowsHookEx(13 /* WH_KEYBOARD_LL */, _kbProc, GetModuleHandle(null), 0);
            _mouseHook = SetWindowsHookEx(14 /* WH_MOUSE_LL */, _mouseProc, GetModuleHandle(null), 0);
            ready.Set();
            while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0) { TranslateMessage(ref msg); DispatchMessage(ref msg); }
            UnhookWindowsHookEx(_kbHook);
            UnhookWindowsHookEx(_mouseHook);
        }) { IsBackground = true, Name = "screens-input-hooks" };
        t.Start();
        ready.Wait(2000);
    }

    /// <summary>Starts sending; this PC's pointer is parked at [park] (physical pixels). While sending: parks it there
    /// instead (a screen given back or taken, so it stays hidden).</summary>
    public void Start(Point park)
    {
        var p = new POINT { X = (int)park.X, Y = (int)park.Y };
        if (_active && p.X == _park.X && p.Y == _park.Y) return;
        _park = p; // the move there is injected: not sent
        SetCursorPos(_park.X, _park.Y);
        _active = true;
    }

    /// <summary>Stops sending and lets go there of every key and button still held.</summary>
    public void Stop()
    {
        if (!_active) return;
        _active = false;
        List<(int Vk, bool Ext)> held;
        lock (_down) { held = [.. _down]; _down.Clear(); }
        foreach (var (vk, ext) in held) _ = _send(new { t = "ku", vk, ext });
        lock (_buttons)
        {
            foreach (var b in _buttons) _ = _send(new { t = "b", b, a = "up" });
            _buttons.Clear();
        }
    }

    /// <summary>1.5.1: while not sending, watch this PC's pointer reach the [side] edge ("left"/"right"; "" = don't):
    /// then the edge callback is told how far down it was (0-1), on the UI thread.</summary>
    public void WatchEdge(string side)
    {
        _edge = side;
        _atEdge = true; // it has to leave the edge first (it may be put right next to it)
    }

    private void CheckEdge(POINT pt)
    {
        string side = _edge;
        if (side.Length == 0 || _edgeHit == null) return;
        int vx = GetSystemMetrics(76), vy = GetSystemMetrics(77), vw = GetSystemMetrics(78), vh = GetSystemMetrics(79);
        bool at = side == "left" ? pt.X <= vx : pt.X >= vx + vw - 1;
        if (at && !_atEdge)
        {
            _edge = "";
            double fy = vh > 1 ? (pt.Y - vy) / (double)(vh - 1) : 0.5;
            Application.Current.Dispatcher.BeginInvoke(() => _edgeHit(fy));
        }
        _atEdge = at;
    }

    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);

    public void Dispose()
    {
        Stop();
        if (_threadId != 0) PostThreadMessage(_threadId, 0x0012 /* WM_QUIT */, IntPtr.Zero, IntPtr.Zero);
        _threadId = 0;
    }

    private int[] HeldModifiers()
    {
        lock (_down) return _down.Select(k => k.Vk).Where(vk => vk is 0x10 or 0x11 or 0x12 or (>= 0xA0 and <= 0xA5) or 0x5B or 0x5C).ToArray();
    }

    private IntPtr KeyboardProc(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0)
        {
            var k = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            bool down = wParam == 0x100 || wParam == 0x104; // WM_KEYDOWN / WM_SYSKEYDOWN
            bool ext = (k.flags & 1) != 0;
            bool injected = (k.flags & 0x10) != 0;
            int vk = (int)k.vkCode;
            if (!injected)
            {
                // Our own view of the modifiers: swallowed keys don't reach Windows' key state.
                if (vk is 0x11 or 0xA2 or 0xA3) _ctrl = down;
                if (vk is 0x12 or 0xA4 or 0xA5) _alt = down;
                if (vk is 0x10 or 0xA0 or 0xA1) _shift = down;
                if (vk == 0x4D && _ctrl && _alt && _shift)
                {
                    if (down && !_chordDown) Application.Current.Dispatcher.BeginInvoke(_toggle);
                    _chordDown = down;
                    return 1;
                }
            }
            if (!injected && (down ? _localKeys.Contains(vk) : _localKeys.Remove(vk)))
                return CallNextHookEx(_kbHook, code, wParam, lParam); // went down here (and its repeats): let go here
            if (!injected && Active)
            {
                lock (_down)
                {
                    if (down) _down.Add((vk, ext));
                    else if (!_down.Remove((vk, ext))) return 1; // went down there before a Stop let go of it: nothing to send
                }
                _ = _send(new { t = down ? "kd" : "ku", vk, ext });
                return 1; // swallowed: this PC doesn't see it
            }
            if (!injected && down) _localKeys.Add(vk);
        }
        return CallNextHookEx(_kbHook, code, wParam, lParam);
    }

    private IntPtr MouseProc(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0)
        {
            var m0 = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
            int w = (int)wParam;
            if ((m0.flags & 1) == 0 && w is 0x202 or 0x205 or 0x208 && _localButtons.Remove(w - 1))
                return CallNextHookEx(_mouseHook, code, wParam, lParam); // pressed here before sending started: released here
            if (!Active && (m0.flags & 1) == 0 && w is 0x201 or 0x204 or 0x207) _localButtons.Add(w);
            if (!Active && (m0.flags & 1) == 0 && w == 0x200) CheckEdge(m0.pt);
        }
        if (code >= 0 && Active)
        {
            var m = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
            if ((m.flags & 1) != 0) return CallNextHookEx(_mouseHook, code, wParam, lParam); // injected (our SetCursorPos)
            switch ((int)wParam)
            {
                case 0x200: // WM_MOUSEMOVE: where the pointer would go, minus where it's parked
                    int dx = m.pt.X - _park.X, dy = m.pt.Y - _park.Y;
                    if (dx != 0 || dy != 0) _ = _send(new { t = "mp", dx, dy });
                    break;
                case 0x201: Button("l", true); break;
                case 0x202: Button("l", false); break;
                case 0x204: Button("r", true); break;
                case 0x205: Button("r", false); break;
                case 0x207: Button("m", true); break;
                case 0x208: Button("m", false); break;
                case 0x20A: _ = _send(new { t = "w", dx = 0, dy = (short)(m.mouseData >> 16) }); break;
                case 0x20E: _ = _send(new { t = "w", dx = (short)(m.mouseData >> 16), dy = 0 }); break;
                default: return CallNextHookEx(_mouseHook, code, wParam, lParam); // side buttons etc.: stay here
            }
            return 1; // swallowed: this PC's pointer stays where it's parked
        }
        return CallNextHookEx(_mouseHook, code, wParam, lParam);
    }

    private void Button(string b, bool down)
    {
        lock (_buttons) { if (down) _buttons.Add(b); else _buttons.Remove(b); }
        _ = down ? _send(new { t = "b", b, a = "down", mods = HeldModifiers() }) : _send(new { t = "b", b, a = "up" });
    }

    private delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct KBDLLHOOKSTRUCT { public uint vkCode, scanCode, flags, time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] private struct MSLLHOOKSTRUCT { public POINT pt; public uint mouseData, flags, time; public IntPtr dwExtraInfo; }

    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hhk);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? name);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint thread, uint msg, IntPtr w, IntPtr l);
    [StructLayout(LayoutKind.Sequential)] private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public POINT pt; }
    [DllImport("user32.dll")] private static extern int GetMessage(out MSG msg, IntPtr hwnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref MSG msg);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessage(ref MSG msg);
}
