using System.Runtime.InteropServices;

namespace PcRemote.Services;

public sealed record MonitorInfo(
    int Index, int X, int Y, int Width, int Height, bool Primary,
    string DeviceName, bool IsVirtual,
    int WorkX, int WorkY, int WorkWidth, int WorkHeight)
{
    public bool Contains(int x, int y) => x >= X && y >= Y && x < X + Width && y < Y + Height;
}

/// <summary>Live monitor list and display-mode changes (no caching, unlike WinForms' Screen).</summary>
public static class Displays
{
    /// <summary>Monitor id prefix of the Parsec virtual display we create for "extra screen" mode.</summary>
    private const string VirtualMonitorId = "PSCCDD0";

    public static List<MonitorInfo> GetMonitors()
    {
        var list = new List<MonitorInfo>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr _, ref RECT __, IntPtr ___) =>
        {
            var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            if (GetMonitorInfo(hMon, ref mi))
            {
                var r = mi.rcMonitor; var w = mi.rcWork;
                list.Add(new MonitorInfo(list.Count, r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top,
                    (mi.dwFlags & MONITORINFOF_PRIMARY) != 0, mi.szDevice, IsVirtualDevice(mi.szDevice),
                    w.Left, w.Top, w.Right - w.Left, w.Bottom - w.Top));
            }
            return true;
        }, IntPtr.Zero);
        return list;
    }

    public static MonitorInfo Primary() => GetMonitors().FirstOrDefault(m => m.Primary) ?? GetMonitors()[0];

    public static MonitorInfo? Find(string? deviceName) =>
        deviceName == null ? null : GetMonitors().FirstOrDefault(m => string.Equals(m.DeviceName, deviceName, StringComparison.OrdinalIgnoreCase));


    private static bool IsVirtualDevice(string adapterDevice)
    {
        var dd = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
        for (uint i = 0; EnumDisplayDevices(adapterDevice, i, ref dd, 0); i++)
        {
            if (dd.DeviceID?.Contains(VirtualMonitorId, StringComparison.OrdinalIgnoreCase) == true) return true;
            dd.cb = Marshal.SizeOf<DISPLAY_DEVICE>();
        }
        return false;
    }

    /// <summary>
    /// Gives the display the supported mode whose shape best matches a <paramref name="wantW"/>×<paramref name="wantH"/>
    /// screen. Portrait requests use a landscape mode rotated 90°, since the virtual display only offers landscape modes.
    /// </summary>
    public static bool FitTo(string deviceName, int wantW, int wantH)
    {
        if (wantW <= 0 || wantH <= 0) return false;
        bool portrait = wantH > wantW;
        double targetAspect = portrait ? (double)wantH / wantW : (double)wantW / wantH;
        int targetLong = Math.Max(wantW, wantH);

        // Modes are listed in the display's current orientation; normalise them all to landscape.
        var modes = new List<DEVMODE>();
        var dm = NewDevMode();
        for (int i = 0; EnumDisplaySettings(deviceName, i, ref dm); i++)
        {
            if (dm.dmBitsPerPel >= 24)
            {
                (dm.dmPelsWidth, dm.dmPelsHeight) = (Math.Max(dm.dmPelsWidth, dm.dmPelsHeight), Math.Min(dm.dmPelsWidth, dm.dmPelsHeight));
                modes.Add(dm);
            }
            dm = NewDevMode();
        }
        if (modes.Count == 0) return false;

        // Closest shape first; then a size near the phone's own resolution (sharp, but not wastefully large); prefer 60 Hz.
        var best = modes
            .OrderBy(m => Math.Abs((double)m.dmPelsWidth / m.dmPelsHeight - targetAspect) > 0.12 ? 1 : 0)
            .ThenBy(m => Math.Abs((double)m.dmPelsWidth / m.dmPelsHeight - targetAspect))
            .ThenBy(m => Math.Abs(m.dmPelsWidth - Math.Min(targetLong, 2560)))
            .ThenBy(m => Math.Abs(m.dmDisplayFrequency - 60))
            .First();

        var set = NewDevMode();
        set.dmPelsWidth = portrait ? best.dmPelsHeight : best.dmPelsWidth;
        set.dmPelsHeight = portrait ? best.dmPelsWidth : best.dmPelsHeight;
        set.dmDisplayFrequency = best.dmDisplayFrequency;
        set.dmDisplayOrientation = portrait ? DMDO_90 : DMDO_DEFAULT;
        set.dmFields = DM_PELSWIDTH | DM_PELSHEIGHT | DM_DISPLAYFREQUENCY | DM_DISPLAYORIENTATION;
        return ChangeDisplaySettingsEx(deviceName, ref set, IntPtr.Zero, CDS_UPDATEREGISTRY, IntPtr.Zero) == DISP_CHANGE_SUCCESSFUL;
    }

    private static DEVMODE NewDevMode() => new() { dmSize = (short)Marshal.SizeOf<DEVMODE>() };

    // ---------------------------------------------------------------- Win32

    private const int MONITORINFOF_PRIMARY = 1;
    private const int DM_PELSWIDTH = 0x80000, DM_PELSHEIGHT = 0x100000, DM_DISPLAYFREQUENCY = 0x400000, DM_DISPLAYORIENTATION = 0x80;
    private const int DMDO_DEFAULT = 0, DMDO_90 = 1;
    private const uint CDS_UPDATEREGISTRY = 0x01;
    private const int DISP_CHANGE_SUCCESSFUL = 0;

    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEX
    {
        public int cbSize; public RECT rcMonitor; public RECT rcWork; public int dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DISPLAY_DEVICE
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public int StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public short dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
        public int dmFields;
        public int dmPositionX, dmPositionY, dmDisplayOrientation, dmDisplayFixedOutput;
        public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public short dmLogPixels;
        public int dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
        public int dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
    }

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, ref RECT rect, IntPtr data);

    [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc proc, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFOEX mi);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool EnumDisplayDevices(string? device, uint devNum, ref DISPLAY_DEVICE dd, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool EnumDisplaySettings(string deviceName, int modeNum, ref DEVMODE dm);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ChangeDisplaySettingsEx(string deviceName, ref DEVMODE dm, IntPtr hwnd, uint flags, IntPtr lParam);

    /// <summary>
    /// Switches Windows to "Extend" (Win+P). In "PC screen only" or "Duplicate", Windows leaves a newly added
    /// screen (the phone's extra screen) switched off.
    /// </summary>
    public static bool ExtendDesktop()
    {
        int r = SetDisplayConfig(0, IntPtr.Zero, 0, IntPtr.Zero, SDC_APPLY | SDC_TOPOLOGY_EXTEND);
        Log.Write($"Display mode set to Extend (result {r})");
        return r == 0;
    }

    private const uint SDC_TOPOLOGY_EXTEND = 0x4, SDC_APPLY = 0x80;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int SetDisplayConfig(uint numPaths, IntPtr paths, uint numModes, IntPtr modes, uint flags);
}
