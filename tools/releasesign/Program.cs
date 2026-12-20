// Release signing helper, run by publish.cmd. Uses the same private key that signs the Android app
// (mobile/android/key.properties points to it; that file and the key stay on your PC, never in git).
//
//   releasesign pubkey   <key.properties> <out.cer>
//       Writes the key's public certificate. The PC app embeds it to check update files.
//   releasesign manifest <key.properties> <out latest.json> <PcRemote-Setup.exe> <PcRemote.apk> <pubspec.yaml>
//       Writes latest.json: versions (from the exe and pubspec.yaml), SHA-256 of each file and a signature over them.
//       Attach it to the GitHub release next to the other files.
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

static Dictionary<string, string> ReadProps(string path)
{
    var d = new Dictionary<string, string>();
    foreach (var raw in File.ReadAllLines(path))
    {
        var line = raw.Trim();
        if (line.Length == 0 || line.StartsWith('#')) continue;
        int i = line.IndexOf('=');
        if (i > 0) d[line[..i].Trim()] = line[(i + 1)..].Trim();
    }
    return d;
}

static X509Certificate2 Load(string propsPath)
{
    var p = ReadProps(propsPath);
    string store = p["storeFile"];
    if (!Path.IsPathRooted(store)) store = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(propsPath))!, "app", store);
    var all = new X509Certificate2Collection();
    all.Import(store, p["storePassword"], X509KeyStorageFlags.EphemeralKeySet);
    var cert = all.Cast<X509Certificate2>().FirstOrDefault(c => c.HasPrivateKey)
               ?? throw new InvalidOperationException("No private key in " + store);
    return cert;
}

static string Sha(string file)
{
    using var s = File.OpenRead(file);
    return Convert.ToHexString(SHA256.HashData(s)).ToLowerInvariant();
}

try
{
    switch (args.ElementAtOrDefault(0))
    {
        case "pubkey" when args.Length == 3:
        {
            using var cert = Load(args[1]);
            File.WriteAllBytes(args[2], cert.Export(X509ContentType.Cert));
            Console.WriteLine("Update check key: " + cert.Subject);
            return 0;
        }
        case "manifest" when args.Length == 6:
        {
            using var cert = Load(args[1]);
            string pcVer = Environment.GetEnvironmentVariable("RELEASESIGN_TEST_PC_VERSION") // tests only
                           ?? (System.Diagnostics.FileVersionInfo.GetVersionInfo(args[3]).ProductVersion ?? "").Split('+')[0];
            string phVer = File.ReadAllLines(args[5]).First(l => l.StartsWith("version:"))[8..].Trim().Split('+')[0];
            if (pcVer.Length == 0 || phVer.Length == 0) throw new InvalidOperationException("Couldn't read the versions.");
            string pcSha = Sha(args[3]), phSha = Sha(args[4]);
            // Must match UpdateCheck.Signed() in the PC app and update_check.dart in the phone app.
            string signed = $"pcremote-update-1\npc {pcVer} {pcSha}\nphone {phVer} {phSha}";
            using var rsa = cert.GetRSAPrivateKey() ?? throw new InvalidOperationException("The key isn't RSA.");
            var sig = rsa.SignData(Encoding.UTF8.GetBytes(signed), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var json = new
            {
                pc = new { version = pcVer, file = "PcRemote-Setup.exe", sha256 = pcSha },
                phone = new { version = phVer, file = "PcRemote.apk", sha256 = phSha },
                sig = Convert.ToBase64String(sig),
            };
            File.WriteAllText(args[2], JsonSerializer.Serialize(json, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"latest.json: PC {pcVer}, phone {phVer}, signed");
            return 0;
        }
    }
    Console.Error.WriteLine("usage: releasesign pubkey <key.properties> <out.cer> | manifest <key.properties> <out.json> <setup.exe> <apk> <pubspec.yaml>");
    return 2;
}
catch (Exception ex)
{
    Console.Error.WriteLine("releasesign: " + ex.Message);
    return 1;
}
