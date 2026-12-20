using System.Diagnostics;
using System.IO;
using Microsoft.Win32;
using PcRemote.Services;

namespace PcRemote.Installer;

/// <summary>
/// Per-user install (no admin needed): copies the exe to %LOCALAPPDATA%\Programs\PcRemote, adds Start menu /
/// desktop shortcuts, optionally starts with Windows, and registers an "Uninstall" entry in Settings → Apps.
/// </summary>
public static class Installation
{
    public const string AppName = "PC Remote";
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\PcRemote";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public static string InstallDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "PcRemote");
    public static string InstalledExe => Path.Combine(InstallDir, "PcRemote.exe");
    private static string StartMenuLink =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), $"{AppName}.lnk");
    private static string DesktopLink =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), $"{AppName}.lnk");

    public static bool IsInstalled => File.Exists(InstalledExe);

    public static bool IsRunningInstalledCopy =>
        string.Equals(Path.GetFullPath(Environment.ProcessPath!), Path.GetFullPath(InstalledExe), StringComparison.OrdinalIgnoreCase);

    /// <summary>Other running PC Remote copies (they lock the installed file).</summary>
    public static List<Process> RunningCopies() =>
        Process.GetProcessesByName("PcRemote").Where(p => p.Id != Environment.ProcessId).ToList();

    public static void Install(bool desktopShortcut, bool startWithWindows, IProgress<string>? progress = null)
    {
        progress?.Report("Copying files…");
        Directory.CreateDirectory(InstallDir);
        if (!IsRunningInstalledCopy) File.Copy(Environment.ProcessPath!, InstalledExe, overwrite: true);

        progress?.Report("Adding shortcuts…");
        CreateShortcut(StartMenuLink, InstalledExe, "--show");
        if (desktopShortcut) CreateShortcut(DesktopLink, InstalledExe, "--show");
        else TryDelete(DesktopLink);

        using (var run = Registry.CurrentUser.CreateSubKey(RunKey))
        {
            // Starts quietly in the tray at sign-in.
            if (startWithWindows) run.SetValue("PcRemote", $"\"{InstalledExe}\" --tray");
            else run.DeleteValue("PcRemote", throwOnMissingValue: false);
        }

        progress?.Report("Registering…");
        using (var k = Registry.CurrentUser.CreateSubKey(UninstallKey))
        {
            var version = typeof(Installation).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
            k.SetValue("DisplayName", AppName);
            k.SetValue("DisplayVersion", version);
            k.SetValue("Publisher", "PC Remote");
            k.SetValue("DisplayIcon", InstalledExe);
            k.SetValue("InstallLocation", InstallDir);
            k.SetValue("UninstallString", $"\"{InstalledExe}\" --uninstall");
            k.SetValue("QuietUninstallString", $"\"{InstalledExe}\" --uninstall --quiet");
            k.SetValue("EstimatedSize", (int)(new FileInfo(InstalledExe).Length / 1024), RegistryValueKind.DWord);
            k.SetValue("NoModify", 1, RegistryValueKind.DWord);
            k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        }
        Log.Write($"Installed to {InstallDir}");
    }

    /// <summary>Removes shortcuts, autostart and the Apps entry; deletes the files once this process exits.</summary>
    public static void Uninstall(bool deleteSettings)
    {
        TryDelete(StartMenuLink);
        TryDelete(DesktopLink);
        using (var run = Registry.CurrentUser.OpenSubKey(RunKey, writable: true)) run?.DeleteValue("PcRemote", throwOnMissingValue: false);
        Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, throwOnMissingSubKey: false);

        var folders = new List<string> { InstallDir };
        if (deleteSettings)
        {
            folders.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PcRemote"));
            folders.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PcRemote"));
        }
        // The running exe can't delete itself: a short-lived cmd does it after we exit.
        string cmd = "ping 127.0.0.1 -n 3 > nul & " + string.Join(" & ", folders.Select(f => $"rmdir /s /q \"{f}\""));
        Process.Start(new ProcessStartInfo("cmd.exe", $"/c {cmd}") { CreateNoWindow = true, UseShellExecute = false, WorkingDirectory = Path.GetTempPath() });
        Log.Write("Uninstalled");
    }
    /// <summary>Update in place: the same steps as Install, keeping the current choices (desktop shortcut,
    /// start with Windows; with administrator mode on, its sign-in task starts PC Remote instead of the Run entry).</summary>
    public static void Update(IProgress<string>? progress = null)
    {
        bool desktop = File.Exists(DesktopLink);
        bool autostart;
        using (var run = Registry.CurrentUser.OpenSubKey(RunKey)) autostart = run?.GetValue("PcRemote") != null;
        Install(desktop, autostart, progress);
    }

    private static void CreateShortcut(string link, string target, string args)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        var shellType = Type.GetTypeFromProgID("WScript.Shell")!;
        dynamic shell = Activator.CreateInstance(shellType)!;
        try
        {
            dynamic sc = shell.CreateShortcut(link);
            sc.TargetPath = target;
            sc.Arguments = args;
            sc.WorkingDirectory = Path.GetDirectoryName(target);
            sc.IconLocation = $"{target},0";
            sc.Description = "Control this PC from your phone";
            sc.Save();
        }
        finally { System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell); }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
