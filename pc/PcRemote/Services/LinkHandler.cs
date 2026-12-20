using System.IO;
using Microsoft.Win32;

namespace PcRemote.Services;

/// <summary>
/// PC Remote links on Windows: <c>pcremote://join?…</c> (an invite) opens PC Remote and connects. Windows starts
/// <c>PcRemote.exe "pcremote://…"</c>; that copy leaves the link in a file and wakes the running one (or becomes
/// it), which picks it up.
/// </summary>
public static class LinkHandler
{
    private static string PendingFile => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PcRemote", "open-link.txt");

    /// <summary>Makes pcremote:// links open this PC Remote (per user, no admin needed).</summary>
    public static void Register()
    {
        try
        {
            string exe = Environment.ProcessPath ?? "";
            if (exe.Length == 0) return;
            using var k = Registry.CurrentUser.CreateSubKey(@"Software\Classes\pcremote");
            k.SetValue("", "URL:PC Remote");
            k.SetValue("URL Protocol", "");
            using (var icon = k.CreateSubKey("DefaultIcon")) icon.SetValue("", $"\"{exe}\",0");
            using var cmd = k.CreateSubKey(@"shell\open\command");
            cmd.SetValue("", $"\"{exe}\" \"%1\"");
        }
        catch (Exception ex) { Log.Write($"Couldn't register pcremote:// links: {ex.Message}"); }
    }

    /// <summary>Leaves a link for the running PC Remote (or this one, once it's up).</summary>
    public static void Leave(string link)
    {
        if (link.Length > 4096) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(PendingFile)!);
            File.WriteAllText(PendingFile, link);
        }
        catch { }
    }

    /// <summary>The link left in the last 2 minutes, once (null if none).</summary>
    public static string? Take()
    {
        try
        {
            if (!File.Exists(PendingFile)) return null;
            bool fresh = DateTime.Now - File.GetLastWriteTime(PendingFile) < TimeSpan.FromMinutes(2);
            string link = File.ReadAllText(PendingFile).Trim();
            File.Delete(PendingFile);
            return fresh ? link : null;
        }
        catch { return null; }
    }

    /// <summary>An IPv4 address as 8 hex digits (172.28.0.209 → ac1c00d1), for links sent through chat apps, which
    /// would otherwise make the dotted address inside the link a web link of its own. Other addresses unchanged.</summary>
    public static string PackAddress(string ip) =>
        System.Net.IPAddress.TryParse(ip, out var a) && a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
            ? Convert.ToHexString(a.GetAddressBytes()).ToLowerInvariant()
            : ip;

    /// <summary>A scanned, pasted or clicked link as pcremote://…, or null. A pasted chat message
    /// ("Control LAPTOP with PC Remote: copy this whole message… pcremote://join?…") works too: the link is found
    /// inside it.</summary>
    public static string? Normalize(string raw)
    {
        string s = raw.Trim();
        var inside = System.Text.RegularExpressions.Regex.Match(s, @"pcremote://\S+", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return inside.Success ? inside.Value.TrimEnd('.', ',', ')', '"', '\'') : null;
    }

}
