using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using Microsoft.Win32;
using PcRemote.Services;

namespace PcRemote.Unlock;

/// <summary>
/// Installs / removes the two pieces fingerprint unlock needs (admin rights, one Windows prompt):
///   - %ProgramFiles%\PcRemote\PcRemote.exe registered as the "PcRemoteUnlock" service (runs as SYSTEM)
///   - %ProgramFiles%\PcRemote\PcRemoteCredProv.dll registered as a lock-screen credential provider
/// </summary>
public static class UnlockSetup
{
    /// <summary>Must match CLSID_PcRemoteProvider in pc/PcRemote.CredentialProvider.</summary>
    public const string ProviderClsid = "{8F2B5C1E-4A6D-4E1B-9C3F-7D2A6B1E5C40}";
    public const string DllResource = "PcRemoteCredProv.dll";

    public static string InstallDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PcRemote");
    private static string CpKey => $@"SOFTWARE\Microsoft\Windows\CurrentVersion\Authentication\Credential Providers\{ProviderClsid}";
    private static string ClsidKey => $@"SOFTWARE\Classes\CLSID\{ProviderClsid}";

    public static bool HasEmbeddedProvider => typeof(UnlockSetup).Assembly.GetManifestResourceInfo(DllResource) != null;

    private static bool? _installed;

    /// <summary>Is the unlock service installed. Cached: asking Windows' service list can take a second.</summary>
    public static bool IsInstalled => _installed ??= QueryInstalled();

    /// <summary>Re-check after setting up or removing.</summary>
    public static void RefreshInstalled() => _installed = QueryInstalled();

    private static bool QueryInstalled()
    {
        // Test switch (test copies only): talk to a service started with --unlock-console instead of an installed one.
        if (RemoteHost.TestSwitch("PCREMOTE_UNLOCK_TEST") == "1") return true;
        try { return ServiceController.GetServices().Any(s => s.ServiceName == UnlockWindowsService.Name); }
        catch { return false; }
    }

    /// <summary>Runs "--setup-unlock" / "--remove-unlock" in an elevated copy of this exe. Throws if declined or failed.</summary>
    public static async Task RunElevatedAsync(string step)
    {
        Process? p;
        try
        {
            p = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, step) { UseShellExecute = true, Verb = "runas" });
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            throw new OperationCanceledException("The Windows admin prompt was declined.");
        }
        if (p == null) throw new InvalidOperationException("Couldn't start the setup step.");
        await p.WaitForExitAsync();
        RefreshInstalled();
        if (p.ExitCode != 0)
            throw new InvalidOperationException($"Setup failed (code {p.ExitCode}). Details are in {Log.FilePath}.");
    }

    /// <summary>Entry point of the elevated copy. Returns the process exit code.</summary>
    public static int RunElevatedStep(string step)
    {
        try
        {
            if (step == "--setup-unlock") Install(); else Remove();
            Log.Write($"Unlock {step} done");
            return 0;
        }
        catch (Exception ex)
        {
            Log.Write($"Unlock {step} failed: {ex}");
            return 1;
        }
    }

    private static void Install()
    {
        if (!HasEmbeddedProvider) throw new InvalidOperationException("This build doesn't include the lock-screen component.");
        Directory.CreateDirectory(InstallDir);
        StopService();

        // The service runs from a copy in Program Files (stable path, protected from normal users).
        string exe = Path.Combine(InstallDir, "PcRemote.exe");
        if (!string.Equals(Environment.ProcessPath, exe, StringComparison.OrdinalIgnoreCase)) ReplaceFile(exe, File.ReadAllBytes(Environment.ProcessPath!));

        using (var s = typeof(UnlockSetup).Assembly.GetManifestResourceStream(DllResource)!)
        using (var ms = new MemoryStream())
        {
            s.CopyTo(ms);
            ReplaceFile(Path.Combine(InstallDir, DllResource), ms.ToArray());
        }
        string dll = Path.Combine(InstallDir, DllResource);

        using (var k = Registry.LocalMachine.CreateSubKey(ClsidKey))
        {
            k.SetValue("", "PC Remote phone unlock");
            using var inproc = k.CreateSubKey("InprocServer32");
            inproc.SetValue("", dll);
            inproc.SetValue("ThreadingModel", "Apartment");
        }
        using (var k = Registry.LocalMachine.CreateSubKey(CpKey)) k.SetValue("", "PC Remote phone unlock");

        if (!IsInstalled)
        {
            Sc($"create {UnlockWindowsService.Name} binPath= \"\\\"{exe}\\\" --unlock-service\" start= auto DisplayName= \"PC Remote phone unlock\"");
            Sc($"description {UnlockWindowsService.Name} \"Lets a trusted phone unlock this PC with its fingerprint (PC Remote).\"");
            Sc($"failure {UnlockWindowsService.Name} reset= 86400 actions= restart/5000/restart/5000/restart/30000");
        }
        Sc($"start {UnlockWindowsService.Name}", allowFail: true);
    }

    private static void Remove()
    {
        StopService();
        Sc($"delete {UnlockWindowsService.Name}", allowFail: true);
        Registry.LocalMachine.DeleteSubKeyTree(CpKey, throwOnMissingSubKey: false);
        Registry.LocalMachine.DeleteSubKeyTree(ClsidKey, throwOnMissingSubKey: false);
        UnlockStore.Delete(UnlockStore.DefaultPath);
        foreach (var f in new[] { DllResource, "PcRemote.exe" })
        {
            var path = Path.Combine(InstallDir, f);
            try { File.Delete(path); }
            catch { MoveFileEx(path, null, MOVEFILE_DELAY_UNTIL_REBOOT); } // still loaded by the lock screen: delete at next restart
        }
    }

    private static void StopService()
    {
        try
        {
            using var sc = new ServiceController(UnlockWindowsService.Name);
            if (sc.Status != ServiceControllerStatus.Stopped)
            {
                sc.Stop();
                sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(15));
            }
        }
        catch { /* not installed */ }
    }

    /// <summary>Writes a file even if the old one is in use (LogonUI keeps the provider DLL loaded).</summary>
    private static void ReplaceFile(string path, byte[] content)
    {
        try { File.WriteAllBytes(path, content); return; }
        catch (IOException) { }
        string old = path + $".old{DateTime.Now.Ticks}";
        File.Move(path, old);
        MoveFileEx(old, null, MOVEFILE_DELAY_UNTIL_REBOOT);
        File.WriteAllBytes(path, content);
    }

    private static void Sc(string args, bool allowFail = false)
    {
        var p = Process.Start(new ProcessStartInfo("sc.exe", args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        string output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0 && !allowFail) throw new InvalidOperationException($"sc {args} failed: {output.Trim()}");
    }

    private const int MOVEFILE_DELAY_UNTIL_REBOOT = 4;
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool MoveFileEx(string existing, string? replacement, int flags);
}
