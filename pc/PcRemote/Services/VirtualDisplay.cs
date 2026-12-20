using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Win32.SafeHandles;

namespace PcRemote.Services;

/// <summary>
/// Talks to the Parsec Virtual Display Driver (a signed Windows Indirect Display driver) to plug in and
/// unplug virtual monitors on demand. Used for "phone as an extra screen".
///
/// The driver has a watchdog: displays vanish unless we send an UPDATE at least every ~100 ms. That's a
/// feature here — if PC Remote crashes or is killed, the phone's screen disappears and Windows moves its
/// windows back to the real monitors.
///
/// Interface details follow https://github.com/nomi-san/parsec-vdd (core/parsec-vdd.h).
/// </summary>
public sealed class VirtualDisplay : IDisposable
{
    public const string DriverVersion = "0.41.0.0";
    public static string InstallerUrl => $"https://builds.parsec.app/vdd/parsec-vdd-{DriverVersion}.exe";
    private const string ExpectedSigner = "Parsec Cloud, Inc.";

    private static readonly Guid AdapterInterface = new("00b41627-04c4-429e-a26e-0265cf50c8fa");
    private const uint IOCTL_ADD = 0x0022e004, IOCTL_REMOVE = 0x0022a008, IOCTL_UPDATE = 0x0022a00c;

    private readonly BlockingCollection<Action<SafeFileHandle>> _queue = new();
    private Thread? _thread;
    private SafeFileHandle? _handle;
    private volatile bool _stop;

    public static bool IsDriverInstalled() => GetDevicePath() != null;

    // ------------------------------------------------------------ add / remove

    /// <summary>Plugs in a new virtual monitor and returns its driver index.</summary>
    public Task<int> AddAsync() => Run(h =>
    {
        int index = IoControl(h, IOCTL_ADD, ReadOnlySpan<byte>.Empty);
        IoControl(h, IOCTL_UPDATE, ReadOnlySpan<byte>.Empty);
        if (index < 0) throw new InvalidOperationException("The virtual display driver refused to add a screen.");
        return index;
    });

    public Task RemoveAsync(int index) => Run(h =>
    {
        // 16-bit big-endian index.
        Span<byte> data = [(byte)((index >> 8) & 0xFF), (byte)(index & 0xFF)];
        IoControl(h, IOCTL_REMOVE, data);
        IoControl(h, IOCTL_UPDATE, ReadOnlySpan<byte>.Empty);
        return 0;
    });

    private Task<int> Run(Func<SafeFileHandle, int> work)
    {
        EnsureStarted();
        var tcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        _queue.Add(h =>
        {
            try { tcs.SetResult(work(h)); }
            catch (Exception ex) { tcs.SetException(ex); }
        });
        return tcs.Task;
    }

    private void EnsureStarted()
    {
        if (_thread != null) return;
        var path = GetDevicePath() ?? throw new InvalidOperationException("The virtual display driver isn't installed.");
        _handle = CreateFile(path, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, IntPtr.Zero);
        if (_handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error(), "Couldn't open the virtual display driver.");

        // One thread owns the handle: it runs queued commands and keeps the watchdog fed.
        _thread = new Thread(() =>
        {
            while (!_stop)
            {
                if (_queue.TryTake(out var cmd, 50)) cmd(_handle);
                IoControl(_handle, IOCTL_UPDATE, ReadOnlySpan<byte>.Empty);
            }
        }) { IsBackground = true, Name = "VirtualDisplay keep-alive" };
        _thread.Start();
    }

    public void Dispose()
    {
        _stop = true;
        _thread?.Join(500);
        _handle?.Dispose();
    }

    private static int IoControl(SafeFileHandle h, uint code, ReadOnlySpan<byte> input)
    {
        var inBuf = new byte[32];
        input.CopyTo(inBuf);
        var outBuf = new byte[4];
        return DeviceIoControl(h, code, inBuf, inBuf.Length, outBuf, outBuf.Length, out _, IntPtr.Zero)
            ? BitConverter.ToInt32(outBuf)
            : -1;
    }

    // ------------------------------------------------------------- install

    /// <summary>
    /// Downloads the official, signed driver installer (or uses one placed next to PcRemote.exe), checks
    /// Parsec's signature, and runs it silently with admin rights. Windows shows its UAC prompt.
    /// </summary>
    public static async Task InstallAsync(IProgress<string>? progress = null)
    {
        string file = Path.Combine(AppContext.BaseDirectory, $"parsec-vdd-{DriverVersion}.exe");
        if (!File.Exists(file))
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PcRemote");
            Directory.CreateDirectory(dir);
            file = Path.Combine(dir, $"parsec-vdd-{DriverVersion}.exe");
            if (!File.Exists(file) || !IsTrusted(file))
            {
                progress?.Report("Downloading the display driver…");
                using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
                await using var src = await http.GetStreamAsync(InstallerUrl);
                await using (var dst = File.Create(file)) await src.CopyToAsync(dst);
            }
        }

        if (!IsTrusted(file))
        {
            File.Delete(file);
            throw new InvalidOperationException("The downloaded driver isn't signed by Parsec, so it wasn't installed.");
        }

        progress?.Report("Installing the display driver (approve the Windows prompt)…");
        Process? p;
        try
        {
            p = Process.Start(new ProcessStartInfo(file, "/S") { UseShellExecute = true, Verb = "runas" });
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            throw new OperationCanceledException("The Windows admin prompt was declined.");
        }
        if (p != null) await p.WaitForExitAsync();

        // The device can take a moment to appear after install.
        for (int i = 0; i < 20 && !IsDriverInstalled(); i++) await Task.Delay(500);
        if (!IsDriverInstalled())
            throw new InvalidOperationException("The driver was installed but isn't active yet. Restart the PC and try again.");
    }

    private static bool IsTrusted(string file)
    {
        try
        {
            if (WinVerifyTrustFile(file) != 0) return false;
#pragma warning disable SYSLIB0057
            using var cert = new X509Certificate2(X509Certificate.CreateFromSignedFile(file));
#pragma warning restore SYSLIB0057
            return cert.GetNameInfo(X509NameType.SimpleName, false) == ExpectedSigner;
        }
        catch { return false; }
    }

    // ------------------------------------------------------------- Win32

    private static string? GetDevicePath()
    {
        var guid = AdapterInterface;
        IntPtr set = SetupDiGetClassDevs(ref guid, IntPtr.Zero, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
        if (set == new IntPtr(-1)) return null;
        try
        {
            var data = new SP_DEVICE_INTERFACE_DATA { cbSize = Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>() };
            if (!SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref guid, 0, ref data)) return null;
            SetupDiGetDeviceInterfaceDetail(set, ref data, IntPtr.Zero, 0, out int size, IntPtr.Zero);
            if (size <= 0) return null;
            IntPtr buf = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.WriteInt32(buf, IntPtr.Size == 8 ? 8 : 6); // cbSize of SP_DEVICE_INTERFACE_DETAIL_DATA_W
                return SetupDiGetDeviceInterfaceDetail(set, ref data, buf, size, out _, IntPtr.Zero)
                    ? Marshal.PtrToStringUni(buf + 4)
                    : null;
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
    }

    private static uint WinVerifyTrustFile(string path)
    {
        var fileInfo = new WINTRUST_FILE_INFO { cbStruct = Marshal.SizeOf<WINTRUST_FILE_INFO>(), pcwszFilePath = path };
        IntPtr pFile = Marshal.AllocHGlobal(Marshal.SizeOf<WINTRUST_FILE_INFO>());
        try
        {
            Marshal.StructureToPtr(fileInfo, pFile, false);
            var data = new WINTRUST_DATA
            {
                cbStruct = Marshal.SizeOf<WINTRUST_DATA>(),
                dwUIChoice = 2,           // WTD_UI_NONE
                fdwRevocationChecks = 0,  // WTD_REVOKE_NONE
                dwUnionChoice = 1,        // WTD_CHOICE_FILE
                pFile = pFile,
                dwStateAction = 0,
            };
            var action = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE"); // WINTRUST_ACTION_GENERIC_VERIFY_V2
            return WinVerifyTrust(new IntPtr(-1), ref action, ref data);
        }
        finally
        {
            Marshal.DestroyStructure<WINTRUST_FILE_INFO>(pFile);
            Marshal.FreeHGlobal(pFile);
        }
    }

    private const uint GENERIC_READ = 0x80000000, GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2, OPEN_EXISTING = 3, FILE_ATTRIBUTE_NORMAL = 0x80;
    private const int DIGCF_PRESENT = 0x02, DIGCF_DEVICEINTERFACE = 0x10;

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVICE_INTERFACE_DATA { public int cbSize; public Guid InterfaceClassGuid; public int Flags; public IntPtr Reserved; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WINTRUST_FILE_INFO { public int cbStruct; public string pcwszFilePath; public IntPtr hFile; public IntPtr pgKnownSubject; }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINTRUST_DATA
    {
        public int cbStruct; public IntPtr pPolicyCallbackData; public IntPtr pSIPClientData;
        public int dwUIChoice; public int fdwRevocationChecks; public int dwUnionChoice; public IntPtr pFile;
        public int dwStateAction; public IntPtr hWVTStateData; public IntPtr pwszURLReference;
        public int dwProvFlags; public int dwUIContext; public IntPtr pSignatureSettings;
    }

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, IntPtr enumerator, IntPtr hwnd, int flags);
    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr devInfo, ref Guid guid, int index, ref SP_DEVICE_INTERFACE_DATA data);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr set, ref SP_DEVICE_INTERFACE_DATA data, IntPtr detail, int detailSize, out int requiredSize, IntPtr devInfo);
    [DllImport("setupapi.dll")] private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle h, uint code, byte[] inBuf, int inSize, byte[] outBuf, int outSize, out int returned, IntPtr overlapped);
    [DllImport("wintrust.dll", CharSet = CharSet.Unicode)]
    private static extern uint WinVerifyTrust(IntPtr hwnd, ref Guid action, ref WINTRUST_DATA data);
}
