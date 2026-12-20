using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace PcRemote.Services;

public sealed record WindowEntry(long Handle, string Title, string App, string MonitorDevice);

/// <summary>Lists app windows and moves them between monitors (keeping maximized windows maximized).</summary>
public static class WindowMover
{
    // Where a window was before we sent it to a phone, so "send back" returns it there.
    private static readonly ConcurrentDictionary<IntPtr, string> Origins = new();

    public static List<WindowEntry> ListWindows()
    {
        var result = new List<WindowEntry>();
        int ownPid = Environment.ProcessId;
        var monitors = Displays.GetMonitors();
        EnumWindows((h, _) =>
        {
            if (!IsAppWindow(h)) return true;
            GetWindowThreadProcessId(h, out uint pid);
            if (pid == ownPid) return true;
            string title = GetTitle(h);
            if (title.Length == 0) return true;
            string app = "";
            try { app = Process.GetProcessById((int)pid).ProcessName; } catch { }
            result.Add(new WindowEntry(h.ToInt64(), title, app, MonitorOf(h, monitors)?.DeviceName ?? ""));
            return true;
        }, IntPtr.Zero);
        return result;
    }

    public static IntPtr Foreground() => GetForegroundWindow();

    public static string? MonitorDeviceOf(IntPtr h) => MonitorOf(h, Displays.GetMonitors())?.DeviceName;

    /// <summary>Moves a window onto <paramref name="target"/>, scaled to fit, and focuses it.</summary>
    public static bool MoveTo(IntPtr h, MonitorInfo target, bool rememberOrigin = true)
    {
        if (h == IntPtr.Zero || !IsWindow(h)) return false;
        var monitors = Displays.GetMonitors();
        var source = MonitorOf(h, monitors);
        if (source != null && string.Equals(source.DeviceName, target.DeviceName, StringComparison.OrdinalIgnoreCase)) return true;
        if (rememberOrigin && source != null && !source.IsVirtual) Origins[h] = source.DeviceName;

        bool wasMaximized = IsZoomed(h);
        if (wasMaximized || IsIconic(h)) ShowWindow(h, SW_RESTORE);
        GetWindowRect(h, out var r);
        int w = r.Right - r.Left, ht = r.Bottom - r.Top;

        // Same relative position on the new monitor, shrunk if it doesn't fit.
        int nw = Math.Min(w, target.WorkWidth), nh = Math.Min(ht, target.WorkHeight);
        double rx = 0.1, ry = 0.1;
        if (source != null)
        {
            rx = source.WorkWidth > w ? (double)(r.Left - source.WorkX) / (source.WorkWidth - w) : 0;
            ry = source.WorkHeight > ht ? (double)(r.Top - source.WorkY) / (source.WorkHeight - ht) : 0;
        }
        int nx = target.WorkX + (int)(Math.Clamp(rx, 0, 1) * (target.WorkWidth - nw));
        int ny = target.WorkY + (int)(Math.Clamp(ry, 0, 1) * (target.WorkHeight - nh));

        bool ok = SetWindowPos(h, IntPtr.Zero, nx, ny, nw, nh, SWP_NOZORDER | SWP_NOACTIVATE);
        if (wasMaximized) ShowWindow(h, SW_MAXIMIZE);
        SetForegroundWindow(h);
        return ok;
    }

    /// <summary>Sends a window back to where it was before it went to a phone (or the main monitor).</summary>
    public static bool SendBack(IntPtr h)
    {
        var target = Origins.TryRemove(h, out var dev) ? Displays.Find(dev) : null;
        target ??= Displays.GetMonitors().FirstOrDefault(m => m.Primary && !m.IsVirtual) ?? Displays.Primary();
        return MoveTo(h, target, rememberOrigin: false);
    }

    private static MonitorInfo? MonitorOf(IntPtr h, List<MonitorInfo> monitors)
    {
        if (!GetWindowRect(h, out var r)) return null;
        return monitors.FirstOrDefault(m => m.Contains((r.Left + r.Right) / 2, (r.Top + r.Bottom) / 2))
               ?? monitors.FirstOrDefault(m => m.Contains(r.Left + 8, r.Top + 8));
    }

    private static bool IsAppWindow(IntPtr h)
    {
        if (!IsWindowVisible(h) || GetWindow(h, GW_OWNER) != IntPtr.Zero) return false;
        long ex = GetWindowLongPtr(h, GWL_EXSTYLE).ToInt64();
        if ((ex & WS_EX_TOOLWINDOW) != 0) return false;
        // Hidden UWP frames and windows on other virtual desktops are "cloaked".
        if (DwmGetWindowAttribute(h, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0) return false;
        return true;
    }

    private static string GetTitle(IntPtr h)
    {
        int len = GetWindowTextLength(h);
        if (len == 0) return "";
        var sb = new StringBuilder(len + 1);
        GetWindowText(h, sb, sb.Capacity);
        return sb.ToString();
    }

    // ---------------------------------------------------------------- Win32

    private const int SW_RESTORE = 9, SW_MAXIMIZE = 3, GW_OWNER = 4, GWL_EXSTYLE = -20, DWMWA_CLOAKED = 14;
    private const long WS_EX_TOOLWINDOW = 0x80;
    private const uint SWP_NOZORDER = 0x0004, SWP_NOACTIVATE = 0x0010;

    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    private delegate bool EnumWindowsProc(IntPtr h, IntPtr lParam);

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr h);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] private static extern IntPtr GetWindowLongPtr(IntPtr h, int index);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextLength(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr h, StringBuilder sb, int max);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int value, int size);
}
