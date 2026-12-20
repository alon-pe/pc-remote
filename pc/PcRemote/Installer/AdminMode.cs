using System.Diagnostics;
using System.Security.Principal;
using Microsoft.Win32;
using PcRemote.Services;

namespace PcRemote.Installer;

/// <summary>
/// "Always run as administrator": PC Remote starts at sign-in through a Task Scheduler task set to run with
/// highest privileges (no admin prompt each time; a Run-key entry can't do that), and Windows Firewall gets a
/// rule letting phones in on every network type (home, work/domain, public). Turning it on or off needs one
/// admin prompt (the "--admin-on" / "--admin-off" steps run elevated).
/// </summary>
public static class AdminMode
{
    public const string TaskName = "PC Remote";
    private const string FirewallRule = "PC Remote";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public static bool IsElevated
    {
        get { using var id = WindowsIdentity.GetCurrent(); return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator); }
    }

    /// <summary>The start-as-administrator task exists.</summary>
    public static bool Enabled => Run("schtasks.exe", $"/query /tn \"{TaskName}\"") == 0;

    /// <summary>Starts the elevated copy through the task (no prompt). False if there's no task.</summary>
    public static bool StartViaTask() => Enabled && Run("schtasks.exe", $"/run /tn \"{TaskName}\"") == 0;

    /// <summary>Turns it on/off for <paramref name="exe"/> (default: this exe); one admin prompt.</summary>
    public static Task SetAsync(bool on, string? exe = null) => RunStepAsync(on ? "--admin-on" : "--admin-off", exe);

    /// <summary>Uninstalling: removes the task and the firewall rule (one admin prompt).</summary>
    public static Task RemoveAsync() => RunStepAsync("--admin-remove");

    private static async Task RunStepAsync(string step, string? exe = null)
    {
        Process? p;
        try
        {
            p = Process.Start(new ProcessStartInfo(exe ?? Environment.ProcessPath!, step) { UseShellExecute = true, Verb = "runas" });
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            throw new OperationCanceledException("The Windows admin prompt was declined.");
        }
        if (p == null) throw new InvalidOperationException("Couldn't start the setup step.");
        await p.WaitForExitAsync();
        if (p.ExitCode != 0) throw new InvalidOperationException($"It didn't work (code {p.ExitCode}). Details are in {Log.FilePath}.");
    }

    /// <summary>Entry point of the elevated "--admin-on" / "--admin-off" step. Returns the exit code.</summary>
    public static int RunElevatedStep(string step)
    {
        try
        {
            string exe = Environment.ProcessPath!;
            string user = WindowsIdentity.GetCurrent().Name;
            if (step == "--admin-on")
            {
                // At sign-in, as this user, with highest privileges, only while signed in (it shows in the tray).
                int r = Run("schtasks.exe",
                    $"/create /f /tn \"{TaskName}\" /tr \"\\\"{exe}\\\" --tray --from-task\" /sc onlogon /ru \"{user}\" /it /rl highest");
                if (r != 0) throw new InvalidOperationException($"Task Scheduler refused (code {r}).");
                AddFirewallRule(exe);
                // The task starts it now; the old Run entry would start a second, non-admin copy.
                using (var run = Registry.CurrentUser.OpenSubKey(RunKey, writable: true)) run?.DeleteValue("PcRemote", throwOnMissingValue: false);
            }
            else if (step == "--admin-remove")
            {
                // Uninstalling: the task and the firewall rule go, and nothing takes their place.
                Run("schtasks.exe", $"/delete /f /tn \"{TaskName}\"");
                Run("netsh.exe", $"advfirewall firewall delete rule name=\"{FirewallRule}\"");
            }
            else
            {
                Run("schtasks.exe", $"/delete /f /tn \"{TaskName}\"");
                using var run = Registry.CurrentUser.CreateSubKey(RunKey);
                run.SetValue("PcRemote", $"\"{exe}\" --tray");
            }
            Log.Write($"Administrator mode {step} done");
            return 0;
        }
        catch (Exception ex)
        {
            Log.Write($"Administrator mode {step} failed: {ex.Message}");
            return 1;
        }
    }

    /// <summary>Lets phones reach PC Remote on any network type (needs admin).</summary>
    public static void AddFirewallRule(string exe)
    {
        Run("netsh.exe", $"advfirewall firewall delete rule name=\"{FirewallRule}\"");
        Run("netsh.exe", $"advfirewall firewall add rule name=\"{FirewallRule}\" dir=in action=allow program=\"{exe}\" enable=yes profile=any");
    }

    private static int Run(string file, string args)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(file, args) { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true })!;
            p.WaitForExit(15000);
            return p.ExitCode;
        }
        catch { return -1; }
    }
}
