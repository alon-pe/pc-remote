using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace PcRemote.Services;

/// <summary>
/// The PC's long-term identity key (P-256). It signs every handshake so a phone can tell it's talking to the
/// PC it paired with. Stored DPAPI-encrypted for this Windows user in %APPDATA%\PcRemote\identity.key.
/// </summary>
public static class IdentityKey
{
    private static readonly string FilePath = Path.Combine(AppSettings.Dir, "identity.key");

    private static readonly Lazy<ECDsa> Key = new(LoadOrCreate);

    public static ECDsa Instance => Key.Value;

    /// <summary>X.509 SubjectPublicKeyInfo DER of the public key.</summary>
    public static byte[] PublicSpki => Instance.ExportSubjectPublicKeyInfo();

    /// <summary>Lowercase hex SHA-256 of the public key: goes in the connect QR code as fp=.</summary>
    public static string Fingerprint => Convert.ToHexString(SHA256.HashData(PublicSpki)).ToLowerInvariant();

    private static ECDsa LoadOrCreate()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var pkcs8 = ProtectedData.Unprotect(File.ReadAllBytes(FilePath), null, DataProtectionScope.CurrentUser);
                var k = ECDsa.Create();
                k.ImportPkcs8PrivateKey(pkcs8, out _);
                CryptographicOperations.ZeroMemory(pkcs8);
                return k;
            }
        }
        catch (Exception ex) { Log.Write($"Identity key unreadable, making a new one: {ex.Message}"); }

        var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllBytes(FilePath, ProtectedData.Protect(key.ExportPkcs8PrivateKey(), null, DataProtectionScope.CurrentUser));
        return key;
    }
}

/// <summary>
/// Encrypted channel for one phone connection (docs/PROTOCOL.md "Encryption (protocol v2)"):
/// P-256 ECDH → HKDF-SHA256 → AES-256-GCM, per direction × stream counters.
/// Stream 0 = JSON messages, stream 1 = screen frames.
/// </summary>
public sealed class SecureChannel
{
    public const byte JsonStream = 0, FrameStream = 1;
    private const byte DirUp = 1, DirDown = 2; // phone→PC, PC→phone

    private readonly AesGcm _send, _recv;
    private readonly byte _sendDir, _recvDir;
    private readonly ulong[] _sendCounter = new ulong[2];
    private readonly long[] _lastRecv = [-1, -1];
    private readonly object _gate = new();

    /// <summary>Messages in a row that failed to decrypt (reset by a good one). 1.5.7: a repeated message (the
    /// phone resent a Bluetooth write that had gone through) is dropped but not counted: three of them over a
    /// whole session used to close the connection while the mouse was moving.</summary>
    public int BadBlobs { get; private set; }
    public int Repeats { get; private set; }
    public bool TooManyBad => BadBlobs >= 3;

    private SecureChannel(byte[] sendKey, byte[] recvKey, byte sendDir, byte recvDir)
    {
        _send = new AesGcm(sendKey, 16);
        _recv = new AesGcm(recvKey, 16);
        _sendDir = sendDir;
        _recvDir = recvDir;
    }

    /// <summary>Raw 65-byte uncompressed point (04‖X‖Y) of a P-256 key.</summary>
    public static byte[] RawPublic(ECDiffieHellman key)
    {
        var q = key.ExportParameters(false).Q;
        return [0x04, .. q.X!, .. q.Y!];
    }

    private static ECDiffieHellmanPublicKey ImportRaw(byte[] raw)
    {
        if (raw.Length != 65 || raw[0] != 0x04) throw new CryptographicException("Bad public key.");
        using var k = ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = raw[1..33], Y = raw[33..65] },
        });
        return k.PublicKey;
    }

    /// <summary>Both sides' keys from the two ephemeral public keys (phone's first).</summary>
    public static (byte[] Up, byte[] Down) DeriveKeys(ECDiffieHellman mine, byte[] otherRaw, byte[] phoneEpk, byte[] pcEpk)
    {
        using var otherPub = ImportRaw(otherRaw);
        byte[] shared = mine.DeriveRawSecretAgreement(otherPub);
        byte[] salt = SHA256.HashData([.. phoneEpk, .. pcEpk]);
        byte[] okm = HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 64, salt, Encoding.UTF8.GetBytes("pcremote-v2 keys"));
        CryptographicOperations.ZeroMemory(shared);
        return (okm[..32], okm[32..]);
    }

    /// <summary>
    /// PC side of the handshake. Returns the channel plus the fields to add to the plaintext challenge.
    /// </summary>
    public static (SecureChannel Channel, string Epk, string Idk, string Hsig) AcceptPhone(string phoneEpkB64)
    {
        byte[] phoneEpk = Convert.FromBase64String(phoneEpkB64);
        using var eph = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        byte[] pcEpk = RawPublic(eph);
        var (up, down) = DeriveKeys(eph, phoneEpk, phoneEpk, pcEpk);

        string pcEpkB64 = Convert.ToBase64String(pcEpk);
        byte[] hsig = IdentityKey.Instance.SignData(Encoding.UTF8.GetBytes($"pcremote-hs|{phoneEpkB64}|{pcEpkB64}"),
            HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);

        var ch = new SecureChannel(sendKey: down, recvKey: up, sendDir: DirDown, recvDir: DirUp);
        CryptographicOperations.ZeroMemory(up);
        CryptographicOperations.ZeroMemory(down);
        return (ch, pcEpkB64, Convert.ToBase64String(IdentityKey.PublicSpki), Convert.ToBase64String(hsig));
    }

    /// <summary>
    /// Client side of the handshake (this PC controlling another one; same as a phone). Checks the other PC's
    /// signature over both ephemeral keys and returns the channel plus the other PC's key fingerprint
    /// (compare it with the pinned one).
    /// </summary>
    public static (SecureChannel Channel, string Fingerprint) CompleteAsClient(ECDiffieHellman mine, string myEpkB64,
        string pcEpkB64, string idkB64, string hsigB64)
    {
        byte[] idk = Convert.FromBase64String(idkB64);
        using var verifier = ECDsa.Create();
        verifier.ImportSubjectPublicKeyInfo(idk, out _);
        if (!verifier.VerifyData(Encoding.UTF8.GetBytes($"pcremote-hs|{myEpkB64}|{pcEpkB64}"), Convert.FromBase64String(hsigB64),
                HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence))
            throw new CryptographicException("The PC's signature didn't check out.");
        byte[] myEpk = Convert.FromBase64String(myEpkB64), pcEpk = Convert.FromBase64String(pcEpkB64);
        var (up, down) = DeriveKeys(mine, pcEpk, myEpk, pcEpk);
        var ch = new SecureChannel(sendKey: up, recvKey: down, sendDir: DirUp, recvDir: DirDown);
        CryptographicOperations.ZeroMemory(up);
        CryptographicOperations.ZeroMemory(down);
        return (ch, Convert.ToHexString(SHA256.HashData(idk)).ToLowerInvariant());
    }

    /// <summary>Sealed blob = counter(8, BE) ‖ ciphertext ‖ tag(16).</summary>
    public byte[] Seal(byte stream, ReadOnlySpan<byte> plaintext)
    {
        lock (_gate)
        {
            ulong counter = _sendCounter[stream]++;
            var blob = new byte[8 + plaintext.Length + 16];
            BinaryPrimitives.WriteUInt64BigEndian(blob, counter);
            _send.Encrypt(Nonce(stream, counter), plaintext, blob.AsSpan(8, plaintext.Length), blob.AsSpan(8 + plaintext.Length), [_sendDir, stream]);
            return blob;
        }
    }

    /// <summary>Returns the plaintext, or null for a tampered, replayed or malformed blob.</summary>
    public byte[]? Open(byte stream, ReadOnlySpan<byte> blob)
    {
        lock (_gate)
        {
            if (stream > 1 || blob.Length < 24) { BadBlobs++; return null; }
            ulong counter = BinaryPrimitives.ReadUInt64BigEndian(blob);
            if ((long)counter <= _lastRecv[stream]) { Repeats++; return null; } // replay / repeat / out of order: dropped
            var pt = new byte[blob.Length - 24];
            try { _recv.Decrypt(Nonce(stream, counter), blob[8..^16], blob[^16..], pt, [_recvDir, stream]); }
            catch (CryptographicException) { BadBlobs++; return null; }
            _lastRecv[stream] = (long)counter;
            BadBlobs = 0;
            return pt;
        }
    }

    private static byte[] Nonce(byte stream, ulong counter)
    {
        var n = new byte[12];
        n[0] = stream;
        BinaryPrimitives.WriteUInt64BigEndian(n.AsSpan(4), counter);
        return n;
    }
}
