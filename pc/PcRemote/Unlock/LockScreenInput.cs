using System.ComponentModel;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using PcRemote.Services;

namespace PcRemote.Unlock;

/// <summary>
/// Lets the phone's touchpad and keyboard work on the Windows lock screen (PIN / password prompt).
///
/// Windows ignores simulated input from normal apps on the lock screen's protected desktop. A process
/// running as SYSTEM *on that desktop* may inject input, so while the PC is locked the unlock service
/// starts "PcRemote.exe --lockscreen-input" there; it reads input from the service and replays it.
/// It exits as soon as the PC unlocks, so it never runs while the user is signed in and using the PC
/// (UAC prompts stay out of reach).
/// </summary>
public static class LockScreenInput
{
    public const string PipeName = "PcRemoteUnlock.Input";

    // ------------------------------------------------------------ helper process

    /// <summary>Entry point of the helper process. Returns when the service closes the pipe.</summary>
    public static void RunHelper()
    {
        // A thread that owns no windows, so it may switch desktops.
        var t = new Thread(() => { try { HelperLoop(); } catch (Exception ex) { Log.Write($"Lock-screen input helper: {ex.GetType().Name}: {ex.Message}"); } }) { IsBackground = false, Name = "LockScreenInput" };
        t.Start();
        t.Join();
    }

    private static void HelperLoop()
    {
        using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut);
        try { pipe.Connect(15000); }
        catch (Exception ex) { Log.Write($"Lock-screen input: can't reach the service: {ex.Message}"); return; }
        Log.Write("Lock-screen input helper running");

        var input = new InputService();
        using var reader = new StreamReader(pipe, Encoding.UTF8, false, 4096, leaveOpen: true);
        using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 65536, leaveOpen: true) { AutoFlush = true };
        string? current = null;
        string? line;
        while ((line = ReadLineOrNull(reader)) != null)
        {
            try
            {
                current = FollowInputDesktop(current);
                // 1.5.2: a picture of the lock screen for a PC viewer (asked for by the service, answered on the same pipe).
                if (line.StartsWith("{\"t\":\"shot\""))
                {
                    string reply;
                    try { reply = Shot(line); }
                    catch (Exception ex) { reply = JsonSerializer.Serialize(new { t = "shot", ok = false, reason = ex.Message }); }
                    writer.WriteLine(reply);
                    continue;
                }
                Apply(input, line);
            }
            catch (Exception ex) { Log.Write($"Lock-screen input: {ex.Message}"); }
        }
        Log.Write("Lock-screen input helper exiting");
    }

    /// <summary>The next line, or null when the service closed the pipe (a closed two-way pipe can throw).</summary>
    private static string? ReadLineOrNull(StreamReader reader)
    {
        try { return reader.ReadLine(); }
        catch (IOException) { return null; }
        catch (ObjectDisposedException) { return null; }
    }

    /// <summary>A JPEG of part of the screen this thread's desktop shows (the lock screen), as one JSON line.</summary>
    private static string Shot(string line)
    {
        using var doc = JsonDocument.Parse(line);
        var m = doc.RootElement;
        int I(string n, int d) => m.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : d;
        int x = I("x", 0), y = I("y", 0), w = Math.Clamp(I("w", 1920), 16, 8192), h = Math.Clamp(I("h", 1080), 16, 8192);
        int maxW = Math.Clamp(I("maxW", 1920), 320, 3840), q = Math.Clamp(I("q", 70), 20, 95);
        using var full = new System.Drawing.Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
        using (var g = System.Drawing.Graphics.FromImage(full))
            g.CopyFromScreen(x, y, 0, 0, new System.Drawing.Size(w, h), System.Drawing.CopyPixelOperation.SourceCopy);
        byte[] jpg;
        if (w > maxW)
        {
            int sh = Math.Max(1, h * maxW / w);
            using var small = new System.Drawing.Bitmap(maxW, sh, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
            using (var g = System.Drawing.Graphics.FromImage(small))
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;
                g.DrawImage(full, 0, 0, maxW, sh);
            }
            jpg = ScreenCapture.EncodeJpeg(small, q);
        }
        else jpg = ScreenCapture.EncodeJpeg(full, q);
        return JsonSerializer.Serialize(new { t = "shot", ok = true, jpg = Convert.ToBase64String(jpg) });
    }

    /// <summary>Same input commands as the phone protocol (m, b, w, txt, k, kd, ku), plus "abs" (a PC viewer's
    /// pointer, in this PC's screen pixels; 1.5.2).</summary>
    public static void Apply(InputService input, string line)
    {
        using var doc = JsonDocument.Parse(line);
        var m = doc.RootElement;
        string t = m.TryGetProperty("t", out var tv) ? tv.GetString() ?? "" : "";
        double N(string n) => m.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;
        string S(string n, string d = "") => m.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? d : d;
        switch (t)
        {
            case "m": input.MoveRelative(N("dx"), N("dy")); break;
            case "abs": input.MoveAbsolute((int)N("x"), (int)N("y")); break;
            case "b": input.Button(S("b", "l"), S("a", "click")); break;
            case "w": input.Scroll((int)N("dx"), (int)N("dy")); break;
            case "txt": input.TypeText(S("v")); break;
            case "k":
                var mods = m.TryGetProperty("mods", out var mv) && mv.ValueKind == JsonValueKind.Array
                    ? mv.EnumerateArray().Select(x => x.GetString() ?? "").ToList() : [];
                input.PressKey(S("k"), mods);
                break;
            case "kd" or "ku" when m.TryGetProperty("vk", out var vkv) && vkv.ValueKind == JsonValueKind.Number:
                input.KeyStateVk((ushort)vkv.GetInt32(), t == "kd", m.TryGetProperty("ext", out var e) && e.ValueKind == JsonValueKind.True);
                break;
            case "kd": input.KeyState(S("k"), true); break;
            case "ku": input.KeyState(S("k"), false); break;
        }
    }

    /// <summary>Keeps this thread on whatever desktop currently receives input (lock screen or the curtain).</summary>
    private static string? FollowInputDesktop(string? current)
    {
        IntPtr desk = OpenInputDesktop(0, false, DESKTOP_ALL);
        if (desk == IntPtr.Zero) return current;
        string name = DesktopName(desk);
        if (name == current) { CloseDesktop(desk); return current; }
        if (!SetThreadDesktop(desk))
        {
            Log.Write($"Lock-screen input: can't switch to desktop {name} ({Marshal.GetLastWin32Error()})");
            CloseDesktop(desk);
            return current;
        }
        return name; // keep the handle open while the thread uses it
    }

    private static string DesktopName(IntPtr desk)
    {
        var buf = new byte[256];
        return GetUserObjectInformation(desk, UOI_NAME, buf, buf.Length, out int needed)
            ? Encoding.Unicode.GetString(buf, 0, Math.Max(0, needed - 2))
            : "";
    }

    // ------------------------------------------------------------ service side: launching it

    /// <summary>
    /// From the SYSTEM service: start the helper in the given user session, as SYSTEM, on the lock-screen
    /// desktop. Returns the process handle (caller closes it), or IntPtr.Zero on failure.
    /// </summary>
    public static IntPtr Launch(int sessionId)
    {
        IntPtr token = IntPtr.Zero, primary = IntPtr.Zero;
        try
        {
            if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ALL, out token)) throw new Win32Exception();
            if (!DuplicateTokenEx(token, TOKEN_ALL, IntPtr.Zero, SecurityImpersonation, TokenPrimary, out primary)) throw new Win32Exception();
            int sid = sessionId;
            if (!SetTokenInformation(primary, TokenSessionId, ref sid, sizeof(int))) throw new Win32Exception();

            var si = new STARTUPINFO { cb = Marshal.SizeOf<STARTUPINFO>(), lpDesktop = @"winsta0\winlogon" };
            string exe = Environment.ProcessPath!;
            var cmd = new StringBuilder($"\"{exe}\" --lockscreen-input");
            if (!CreateProcessAsUser(primary, exe, cmd, IntPtr.Zero, IntPtr.Zero, false, CREATE_NO_WINDOW, IntPtr.Zero,
                    Path.GetDirectoryName(exe), ref si, out var pi))
                throw new Win32Exception();
            CloseHandle(pi.hThread);
            Log.Write($"Lock-screen input helper started in session {sessionId} (pid {pi.dwProcessId})");
            return pi.hProcess;
        }
        catch (Exception ex)
        {
            Log.Write($"Lock-screen input: couldn't start the helper: {ex.Message}");
            return IntPtr.Zero;
        }
        finally
        {
            if (token != IntPtr.Zero) CloseHandle(token);
            if (primary != IntPtr.Zero) CloseHandle(primary);
        }
    }

    public static void Kill(IntPtr process)
    {
        if (process == IntPtr.Zero) return;
        if (WaitForSingleObject(process, 3000) != 0) TerminateProcess(process, 0);
        CloseHandle(process);
    }

    // ------------------------------------------------------------ Win32

    private const uint DESKTOP_ALL = 0x01FF, UOI_NAME = 2, TOKEN_ALL = 0xF01FF, CREATE_NO_WINDOW = 0x08000000;
    private const int SecurityImpersonation = 2, TokenPrimary = 1, TokenSessionId = 12;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb; public string? lpReserved; public string? lpDesktop; public string? lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2; public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }

    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetThreadDesktop(IntPtr desk);
    [DllImport("user32.dll")] private static extern bool CloseDesktop(IntPtr desk);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetUserObjectInformation(IntPtr obj, uint index, byte[] info, int length, out int needed);
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool DuplicateTokenEx(IntPtr token, uint access, IntPtr attrs, int level, int type, out IntPtr newToken);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool SetTokenInformation(IntPtr token, int cls, ref int info, int length);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessAsUser(IntPtr token, string app, StringBuilder cmd, IntPtr pAttr, IntPtr tAttr, bool inherit,
        uint flags, IntPtr env, string? dir, ref STARTUPINFO si, out PROCESS_INFORMATION pi);
    [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(IntPtr h, uint ms);
    [DllImport("kernel32.dll")] private static extern bool TerminateProcess(IntPtr h, uint code);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
}
