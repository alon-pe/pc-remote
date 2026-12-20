using System.IO;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace PcRemote.Unlock;

public sealed class TrustedPhone
{
    public string PhoneId { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>Base64 X.509 SubjectPublicKeyInfo of the phone's P-256 key (private half never leaves the phone).</summary>
    public string PublicKey { get; set; } = "";
    public DateTime Added { get; set; } = DateTime.Now;
}

/// <summary>
/// What the unlock service remembers, in %ProgramData%\PcRemote\unlock.json (readable by SYSTEM and
/// Administrators only). The Windows password is additionally encrypted with DPAPI under the account the
/// service runs as (SYSTEM), so only SYSTEM can ever decrypt it.
/// </summary>
public sealed class UnlockStore
{
    public string UserSid { get; set; } = "";
    public string UserName { get; set; } = "";
    public string Domain { get; set; } = "";
    public string ProtectedPassword { get; set; } = "";
    public List<TrustedPhone> Phones { get; set; } = [];

    /// <summary>"Allow controlling the lock screen from the phone" (off by default).</summary>
    public bool LockInputEnabled { get; set; }

    /// <summary>The Windows account has no password (the saved password is empty).</summary>
    public bool NoPassword { get; set; }

    public bool HasPassword => ProtectedPassword.Length > 0;

    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("PcRemote.Unlock.v1");

    public void SetPassword(string password) =>
        ProtectedPassword = Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(password), Entropy, DataProtectionScope.CurrentUser));

    public string GetPassword() =>
        Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(ProtectedPassword), Entropy, DataProtectionScope.CurrentUser));

    // ------------------------------------------------------------ persistence

    public static string DefaultPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "PcRemote", "unlock.json");

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static UnlockStore Load(string path)
    {
        try
        {
            if (File.Exists(path)) return JsonSerializer.Deserialize<UnlockStore>(File.ReadAllText(path)) ?? new();
        }
        catch { /* corrupt: start over (phones re-enroll, password re-entered) */ }
        return new();
    }

    public void Save(string path, bool restrictAcl)
    {
        var dir = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(dir);
        File.WriteAllText(path, JsonSerializer.Serialize(this, Json));
        if (restrictAcl) RestrictToSystemAndAdmins(path);
    }

    private static void RestrictToSystemAndAdmins(string path)
    {
        var sec = new FileSecurity();
        sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, AccessControlType.Allow));
        sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl, AccessControlType.Allow));
        new FileInfo(path).SetAccessControl(sec);
    }

    public static void Delete(string path)
    {
        try
        {
            if (!File.Exists(path)) return;
            File.WriteAllBytes(path, new byte[new FileInfo(path).Length]); // overwrite before deleting
            File.Delete(path);
        }
        catch { }
    }
}
