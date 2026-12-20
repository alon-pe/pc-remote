using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;

namespace PcRemote.Services;

/// <summary>
/// Windows doesn't let a normal app send mouse/keyboard input to windows that run as administrator
/// (Task Manager, installers, admin terminals). While one of those is in front, the phone's input is
/// silently ignored — so we detect it and tell the phone why.
/// </summary>
public static class AdminCheck
{
    public static bool IsElevated { get; } = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

    /// <summary>Title of the foreground window if it runs as administrator (and we don't); otherwise null.</summary>
    public static string? BlockedForegroundWindow()
    {
        if (IsElevated) return null;
        IntPtr h = GetForegroundWindow();
        if (h == IntPtr.Zero) return null;
        GetWindowThreadProcessId(h, out uint pid);
        if (pid == 0 || !IsProcessElevated(pid)) return null;
        var sb = new StringBuilder(256);
        GetWindowText(h, sb, sb.Capacity);
        return sb.Length > 0 ? sb.ToString() : "An administrator window";
    }

    private static bool IsProcessElevated(uint pid)
    {
        IntPtr proc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (proc == IntPtr.Zero) return false;
        try
        {
            // A normal app isn't allowed to read an elevated process's token: that refusal is the tell.
            if (!OpenProcessToken(proc, TOKEN_QUERY, out IntPtr token)) return Marshal.GetLastWin32Error() == ERROR_ACCESS_DENIED;
            try
            {
                return GetTokenInformation(token, TokenElevation, out int elevated, sizeof(int), out _) && elevated != 0;
            }
            finally { CloseHandle(token); }
        }
        finally { CloseHandle(proc); }
    }

    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000, TOKEN_QUERY = 0x0008;
    private const int TokenElevation = 20, ERROR_ACCESS_DENIED = 5;

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr h, StringBuilder sb, int max);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(IntPtr proc, uint access, out IntPtr token);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr token, int cls, out int info, int len, out int returned);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
}
