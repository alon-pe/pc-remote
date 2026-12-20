using System.Runtime.InteropServices;

namespace PcRemote.Services;

/// <summary>Injects mouse and keyboard input with Win32 SendInput.</summary>
public sealed class InputService
{
    private readonly object _lock = new();
    private double _remX, _remY; // sub-pixel remainders so slow finger movement isn't lost

    // ------------------------------------------------------------------ mouse

    public void MoveRelative(double dx, double dy)
    {
        lock (_lock)
        {
            _remX += dx; _remY += dy;
            int ix = (int)Math.Truncate(_remX), iy = (int)Math.Truncate(_remY);
            if (ix == 0 && iy == 0) return;
            _remX -= ix; _remY -= iy;
            Send(Mouse(ix, iy, 0, MOUSEEVENTF_MOVE));
        }
    }

    /// <summary>Moves the cursor by whole pixels, with no pointer speed added here (another PC's mouse, 1.4.0).</summary>
    public void MovePixels(int dx, int dy)
    {
        lock (_lock)
        {
            if (!GetCursorPos(out var p)) return;
            int x = p.X + dx, y = p.Y + dy;
            // Like a real mouse: past the edge of the screens (or into a gap between them) it stops at the edge of
            // the screen it's on, instead of the move going nowhere.
            var monitors = Displays.GetMonitors();
            if (!monitors.Any(m => m.Contains(x, y)) && (monitors.FirstOrDefault(m => m.Contains(p.X, p.Y)) ?? monitors.FirstOrDefault()) is { } on)
            {
                x = Math.Clamp(x, on.X, on.X + on.Width - 1);
                y = Math.Clamp(y, on.Y, on.Y + on.Height - 1);
            }
            if (x == p.X && y == p.Y) return;
            MoveAbsolute(x, y);
            // Windows can still land a pixel off: put it exactly there, or 1-pixel steps would stall (1.4.1).
            if (GetCursorPos(out var now) && (now.X != x || now.Y != y)) SetCursorPos(x, y);
        }
    }

    /// <summary>
    /// 1.5.1 mouse across the edge: does this move go past this PC's outer [side] ("left"/"right") edge, where no
    /// monitor is further that way at the pointer's height? [fy]: how far down the screens it is (0-1).
    /// </summary>
    public bool PastOuterEdge(int dx, string side, out double fy)
    {
        fy = 0.5;
        if (dx == 0 || !GetCursorPos(out var p)) return false;
        var mons = Displays.GetMonitors();
        var on = mons.FirstOrDefault(m => m.Contains(p.X, p.Y));
        if (on == null) return false;
        int tx = p.X + dx;
        bool past = side == "left"
            ? dx < 0 && tx < on.X && !mons.Any(m => m != on && m.X + m.Width <= on.X && p.Y >= m.Y && p.Y < m.Y + m.Height)
            : side == "right" && dx > 0 && tx >= on.X + on.Width && !mons.Any(m => m != on && m.X >= on.X + on.Width && p.Y >= m.Y && p.Y < m.Y + m.Height);
        if (!past) return false;
        int top = mons.Min(m => m.Y), bottom = mons.Max(m => m.Y + m.Height);
        fy = bottom - top > 1 ? (p.Y - top) / (double)(bottom - top - 1) : 0.5;
        return true;
    }

    /// <summary>1.5.1: the other PC's mouse comes in: the pointer at this PC's [side] edge, [fy] of the way down.</summary>
    public void EnterAtEdge(string side, double fy)
    {
        var (x, y) = Viewer.ScreensSession.EdgePoint(side, fy, inset: 1);
        lock (_lock)
        {
            MoveAbsolute(x, y);
            if (GetCursorPos(out var now) && (now.X != x || now.Y != y)) SetCursorPos(x, y);
        }
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct CURSORPOINT { public int X, Y; }
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool GetCursorPos(out CURSORPOINT p);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);

    /// <summary>Moves the cursor to an absolute position in virtual-desktop pixels.</summary>
    public void MoveAbsolute(int x, int y)
    {
        int vx = GetSystemMetrics(SM_XVIRTUALSCREEN), vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int vw = Math.Max(1, GetSystemMetrics(SM_CXVIRTUALSCREEN));
        int vh = Math.Max(1, GetSystemMetrics(SM_CYVIRTUALSCREEN));
        // Windows turns 0-65535 back into pixels rounding down (n × size / 65536): the smallest n that gives this
        // pixel, so it lands on it (rounding to nearest put some pixels out of reach: 1.4.1).
        int nx = Math.Clamp((int)Math.Ceiling((x - vx) * 65536.0 / vw), 0, 65535);
        int ny = Math.Clamp((int)Math.Ceiling((y - vy) * 65536.0 / vh), 0, 65535);
        Send(Mouse(nx, ny, 0, MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK));
    }

    public void Button(string button, string action)
    {
        (uint down, uint up) = button switch
        {
            "r" => (MOUSEEVENTF_RIGHTDOWN, MOUSEEVENTF_RIGHTUP),
            "m" => (MOUSEEVENTF_MIDDLEDOWN, MOUSEEVENTF_MIDDLEUP),
            _ => (MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_LEFTUP),
        };
        switch (action)
        {
            case "down": Send(Mouse(0, 0, 0, down)); break;
            case "up": Send(Mouse(0, 0, 0, up)); break;
            case "dbl": Send(Mouse(0, 0, 0, down), Mouse(0, 0, 0, up), Mouse(0, 0, 0, down), Mouse(0, 0, 0, up)); break;
            default: Send(Mouse(0, 0, 0, down), Mouse(0, 0, 0, up)); break;
        }
    }

    /// <summary>Scrolls by wheel units (120 = one notch). Positive dy scrolls up, positive dx scrolls right.</summary>
    public void Scroll(int dx, int dy)
    {
        if (dy != 0) Send(Mouse(0, 0, unchecked((uint)dy), MOUSEEVENTF_WHEEL));
        if (dx != 0) Send(Mouse(0, 0, unchecked((uint)dx), MOUSEEVENTF_HWHEEL));
    }

    // --------------------------------------------------------------- keyboard

    /// <summary>Types arbitrary Unicode text (any language / emoji) regardless of the PC keyboard layout.</summary>
    public void TypeText(string text)
    {
        var inputs = new List<INPUT>(text.Length * 2);
        foreach (char c in text)
        {
            if (c == '\r') continue;
            if (c == '\n') { inputs.Add(Key(VK_RETURN, false)); inputs.Add(Key(VK_RETURN, true)); continue; }
            if (c == '\t') { inputs.Add(Key(VK_TAB, false)); inputs.Add(Key(VK_TAB, true)); continue; }
            inputs.Add(Unicode(c, false));
            inputs.Add(Unicode(c, true));
        }
        if (inputs.Count > 0) Send(inputs.ToArray());
    }

    /// <summary>Presses a named key (see <see cref="KeyMap"/>) with optional modifiers, e.g. ("c", ["ctrl"]).</summary>
    public bool PressKey(string name, IEnumerable<string>? modifiers)
    {
        if (NumpadScan.ContainsKey(name.Trim().ToLowerInvariant()) && (modifiers == null || !modifiers.Any()))
        {
            Send(Numpad(name, false), Numpad(name, true));
            return true;
        }
        if (!TryGetVk(name, out ushort vk)) return false;
        var mods = (modifiers ?? []).Select(m => TryGetVk(m, out var v) ? v : (ushort)0).Where(v => v != 0).Distinct().ToList();

        var inputs = new List<INPUT>();
        foreach (var m in mods) inputs.Add(Key(m, false));
        inputs.Add(Key(vk, false));
        inputs.Add(Key(vk, true));
        for (int i = mods.Count - 1; i >= 0; i--) inputs.Add(Key(mods[i], true));
        Send(inputs.ToArray());
        return true;
    }

    /// <summary>Holds or releases a single key (used for drag-with-modifier, push-to-talk, etc.).</summary>
    public bool KeyState(string name, bool down)
    {
        if (NumpadScan.ContainsKey(name.Trim().ToLowerInvariant())) { Send(Numpad(name, !down)); return true; }
        if (!TryGetVk(name, out ushort vk)) return false;
        Send(Key(vk, !down));
        return true;
    }

    /// <summary>Holds or releases a key by its Windows virtual-key code (from another PC's real keyboard).</summary>
    public void KeyStateVk(ushort vk, bool down, bool extended)
    {
        if (vk == 0) return;
        var k = Key(vk, !down);
        if (extended) k.U.ki.dwFlags |= KEYEVENTF_EXTENDEDKEY;
        Send(k);
    }

    private static bool TryGetVk(string name, out ushort vk)
    {
        name = name.Trim().ToLowerInvariant();
        if (KeyMap.TryGetValue(name, out vk)) return true;
        if (name.Length == 1)
        {
            char c = name[0];
            if (c is >= 'a' and <= 'z') { vk = (ushort)char.ToUpperInvariant(c); return true; }
            if (c is >= '0' and <= '9') { vk = c; return true; }
            // Punctuation: ask Windows which key produces it on the current layout.
            short scan = VkKeyScan(c);
            if (scan != -1) { vk = (ushort)(scan & 0xFF); return true; }
        }
        if (name.Length is 2 or 3 && name[0] == 'f' && int.TryParse(name[1..], out int f) && f is >= 1 and <= 24)
        {
            vk = (ushort)(0x70 + f - 1); return true;
        }
        vk = 0;
        return false;
    }

    private static readonly Dictionary<string, ushort> KeyMap = new()
    {
        ["enter"] = VK_RETURN, ["return"] = VK_RETURN, ["tab"] = VK_TAB, ["esc"] = 0x1B, ["escape"] = 0x1B,
        ["backspace"] = 0x08, ["delete"] = 0x2E, ["del"] = 0x2E, ["insert"] = 0x2D, ["space"] = 0x20,
        ["home"] = 0x24, ["end"] = 0x23, ["pageup"] = 0x21, ["pagedown"] = 0x22,
        ["left"] = 0x25, ["up"] = 0x26, ["right"] = 0x27, ["down"] = 0x28,
        ["shift"] = 0x10, ["ctrl"] = 0x11, ["control"] = 0x11, ["alt"] = 0x12, ["win"] = 0x5B, ["meta"] = 0x5B,
        ["capslock"] = 0x14, ["printscreen"] = 0x2C, ["menu"] = 0x5D, ["pause"] = 0x13,
        ["volumeup"] = 0xAF, ["volumedown"] = 0xAE, ["mute"] = 0xAD,
        ["playpause"] = 0xB3, ["nexttrack"] = 0xB0, ["prevtrack"] = 0xB1, ["stop"] = 0xB2,
        ["browserback"] = 0xA6, ["browserforward"] = 0xA7, ["numlock"] = 0x90,
    };

    /// <summary>
    /// Number-pad keys ("num0"…"num9", "numdot", "numadd", "numsub", "nummul", "numdiv", "numenter"), sent by
    /// scan code like a real number pad, so Windows applies Num Lock itself: on = digits, off = Home / ↑ / PgUp…
    /// "numlock" toggles Num Lock.
    /// </summary>
    private static readonly Dictionary<string, (ushort Scan, bool Ext)> NumpadScan = new()
    {
        ["num7"] = (0x47, false), ["num8"] = (0x48, false), ["num9"] = (0x49, false),
        ["num4"] = (0x4B, false), ["num5"] = (0x4C, false), ["num6"] = (0x4D, false),
        ["num1"] = (0x4F, false), ["num2"] = (0x50, false), ["num3"] = (0x51, false),
        ["num0"] = (0x52, false), ["numdot"] = (0x53, false),
        ["numadd"] = (0x4E, false), ["numsub"] = (0x4A, false), ["nummul"] = (0x37, false),
        ["numdiv"] = (0x35, true), ["numenter"] = (0x1C, true),
    };

    private static INPUT Numpad(string name, bool up)
    {
        var (scan, ext) = NumpadScan[name.Trim().ToLowerInvariant()];
        return new INPUT
        {
            type = INPUT_KEYBOARD,
            U = new InputUnion
            {
                ki = new KEYBDINPUT
                {
                    wScan = scan,
                    dwFlags = KEYEVENTF_SCANCODE | (up ? KEYEVENTF_KEYUP : 0) | (ext ? KEYEVENTF_EXTENDEDKEY : 0),
                },
            },
        };
    }

    private const uint KEYEVENTF_SCANCODE = 0x0008;

    private static readonly HashSet<ushort> ExtendedKeys =
        [0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28, 0x2D, 0x2E, 0x5B, 0x5C, 0x5D, 0x2C, 0x6F, 0x90, 0xA3, 0xA5];

    // ---------------------------------------------------------------- Win32

    private static INPUT Mouse(int dx, int dy, uint data, uint flags) => new()
    {
        type = INPUT_MOUSE,
        U = new InputUnion { mi = new MOUSEINPUT { dx = dx, dy = dy, mouseData = data, dwFlags = flags } },
    };

    private static INPUT Key(ushort vk, bool up) => new()
    {
        type = INPUT_KEYBOARD,
        U = new InputUnion
        {
            ki = new KEYBDINPUT
            {
                wVk = vk,
                wScan = (ushort)MapVirtualKey(vk, 0),
                dwFlags = (up ? KEYEVENTF_KEYUP : 0) | (ExtendedKeys.Contains(vk) ? KEYEVENTF_EXTENDEDKEY : 0),
            },
        },
    };

    private static INPUT Unicode(char c, bool up) => new()
    {
        type = INPUT_KEYBOARD,
        U = new InputUnion { ki = new KEYBDINPUT { wVk = 0, wScan = c, dwFlags = KEYEVENTF_UNICODE | (up ? KEYEVENTF_KEYUP : 0) } },
    };

    private static void Send(params INPUT[] inputs) =>
        SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());

    private const uint INPUT_MOUSE = 0, INPUT_KEYBOARD = 1;
    private const uint MOUSEEVENTF_MOVE = 0x0001, MOUSEEVENTF_LEFTDOWN = 0x0002, MOUSEEVENTF_LEFTUP = 0x0004,
        MOUSEEVENTF_RIGHTDOWN = 0x0008, MOUSEEVENTF_RIGHTUP = 0x0010, MOUSEEVENTF_MIDDLEDOWN = 0x0020,
        MOUSEEVENTF_MIDDLEUP = 0x0040, MOUSEEVENTF_WHEEL = 0x0800, MOUSEEVENTF_HWHEEL = 0x1000,
        MOUSEEVENTF_VIRTUALDESK = 0x4000, MOUSEEVENTF_ABSOLUTE = 0x8000;
    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001, KEYEVENTF_KEYUP = 0x0002, KEYEVENTF_UNICODE = 0x0004;
    private const ushort VK_RETURN = 0x0D, VK_TAB = 0x09;
    private const int SM_XVIRTUALSCREEN = 76, SM_YVIRTUALSCREEN = 77, SM_CXVIRTUALSCREEN = 78, SM_CYVIRTUALSCREEN = 79;

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT { public uint type; public InputUnion U; }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    private struct HARDWAREINPUT { public uint uMsg; public ushort wParamL, wParamH; }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int nIndex);
    [DllImport("user32.dll")] private static extern uint MapVirtualKey(uint uCode, uint uMapType);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern short VkKeyScan(char ch);
}
