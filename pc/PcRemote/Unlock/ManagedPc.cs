using System.Runtime.InteropServices;

namespace PcRemote.Unlock;

/// <summary>
/// Tells a company PC from a personal one: joined to a company domain, or joined to the company's
/// Azure AD / Entra ID. Fingerprint unlock is blocked on those unless the user explicitly overrides it.
/// A device-management (MDM) enrollment alone doesn't count: signing in to a work or school account in
/// Outlook, Teams or Office on a home PC registers it that way, and that doesn't make it the company's PC.
/// </summary>
public static class ManagedPc
{
    /// <summary>Why this PC looks company-managed, or null if it looks personal.</summary>
    public static string? Reason()
    {
        var reasons = new List<string>();
        try { if (DomainName() is { } d) reasons.Add($"joined to the company domain \"{d}\""); } catch { }
        try { if (AzureAdTenant() is { } t) reasons.Add($"joined to the organization's Azure AD ({t})"); } catch { }
        return reasons.Count == 0 ? null : string.Join(", ", reasons);
    }

    private static string? DomainName()
    {
        if (NetGetJoinInformation(null, out IntPtr name, out int status) != 0) return null;
        try { return status == NetSetupDomainName ? Marshal.PtrToStringUni(name) : null; }
        finally { NetApiBufferFree(name); }
    }

    private static string? AzureAdTenant()
    {
        if (NetGetAadJoinInformation(null, out IntPtr info) != 0 || info == IntPtr.Zero) return null;
        try
        {
            var ji = Marshal.PtrToStructure<DSREG_JOIN_INFO>(info);
            // 1 = device joined to the organization; 2 = just a work account added to a personal PC (not managed).
            return ji.joinType == 1 ? (ji.pszTenantDisplayName ?? ji.pszIdpDomain ?? "organization") : null;
        }
        finally { NetFreeAadJoinInformation(info); }
    }

    private const int NetSetupDomainName = 3;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DSREG_JOIN_INFO
    {
        public int joinType;
        public IntPtr pJoinCertificate;
        public string? pszDeviceId, pszIdpDomain, pszTenantId, pszJoinUserEmail, pszTenantDisplayName;
    }

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)] private static extern int NetGetJoinInformation(string? server, out IntPtr name, out int status);
    [DllImport("netapi32.dll")] private static extern int NetApiBufferFree(IntPtr buffer);
    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)] private static extern int NetGetAadJoinInformation(string? tenantId, out IntPtr joinInfo);
    [DllImport("netapi32.dll")] private static extern void NetFreeAadJoinInformation(IntPtr joinInfo);
}
