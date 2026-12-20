using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Windows.Networking.Connectivity;
using Windows.Networking.NetworkOperators;

namespace PcRemote.Services;

/// <summary>
/// Windows Mobile Hotspot: this PC makes its own small Wi-Fi network while it stays on its normal one. Phones that
/// can't reach the PC on the normal network (work Wi-Fi blocks devices from talking to each other) join the hotspot
/// instead. While it's on, its address goes first in the QR codes and links.
/// </summary>
public static class Hotspot
{
    /// <summary>The hotspot's address on this PC (usually 192.168.137.1), or null while it's off.
    /// PCREMOTE_TEST_HOTSPOT=&lt;one of this PC's addresses&gt; pretends that address is the hotspot (tests).</summary>
    public static string? Address()
    {
        var test = RemoteHost.TestSwitch("PCREMOTE_TEST_HOTSPOT"); // test copies only
        if (!string.IsNullOrEmpty(test)) return test;
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                bool direct = ni.Description.Contains("Wi-Fi Direct", StringComparison.OrdinalIgnoreCase);
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var ip = ua.Address.ToString();
                    if (ip.StartsWith("169.254.")) continue;
                    if (ip.StartsWith("192.168.137.") || direct) return ip;
                }
            }
        }
        catch { /* no answer = off */ }
        return null;
    }

    /// <summary>True if this address is on the hotspot's network (a phone that joined the hotspot).</summary>
    public static bool IsOnHotspot(string address, string? hotspot)
    {
        if (hotspot == null || address.Length == 0) return false;
        int dot = hotspot.LastIndexOf('.');
        return dot > 0 && address.StartsWith(hotspot[..(dot + 1)]);
    }

    /// <summary>Turns the hotspot on or off. Returns null when done, else why not (blocked by IT, no connection to share…).</summary>
    public static async Task<string?> SetAsync(bool on)
    {
        try
        {
            var profile = NetworkInformation.GetInternetConnectionProfile();
            if (profile == null) return "This PC has no internet connection to share.";
            var cap = NetworkOperatorTetheringManager.GetTetheringCapabilityFromConnectionProfile(profile);
            if (cap != TetheringCapability.Enabled) return cap switch
            {
                TetheringCapability.DisabledByGroupPolicy => "The hotspot is turned off by your organization.",
                TetheringCapability.DisabledByHardwareLimitation => "This PC's Wi-Fi can't run a hotspot while it's connected to Wi-Fi.",
                TetheringCapability.DisabledBySystemCapability => "This PC can't run a hotspot.",
                _ => "Windows doesn't allow the hotspot here.",
            };
            var m = NetworkOperatorTetheringManager.CreateFromConnectionProfile(profile);
            var r = on ? await m.StartTetheringAsync() : await m.StopTetheringAsync();
            return r.Status == TetheringOperationStatus.Success ? null
                : string.IsNullOrEmpty(r.AdditionalErrorMessage) ? $"Windows said: {r.Status}." : r.AdditionalErrorMessage;
        }
        catch (Exception e) { return e.Message; }
    }

    /// <summary>Windows Settings › Network &amp; internet › Mobile hotspot (name, password, turning it on by hand).</summary>
    public static void OpenSettings()
    {
        try { Process.Start(new ProcessStartInfo("ms-settings:network-mobilehotspot") { UseShellExecute = true }); }
        catch { }
    }
}
