using System.IO;
using System.Text.Json;

namespace PcRemote.Services;

/// <summary>
/// Files sent to this PC by a viewer (docs/PROTOCOL.md, "Files and clipboard"). They land in
/// Documents\PcRemote. Chunks are base64 in sealed JSON messages; every chunk is acked so the sender keeps
/// only a few in flight.
/// </summary>
public sealed class Transfers
{
    public const long MaxFileSize = 4L * 1024 * 1024 * 1024;

    private sealed class Incoming
    {
        public required FileStream Stream;
        public required string Path;
        public long Size, Received;
        public int NextSeq;
    }

    private readonly Dictionary<(int Session, int Id), Incoming> _incoming = new();

    public static string Folder => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "PcRemote");

    public event Action<string, string>? Saved; // (who, path)

    /// <summary>The first time a device sends files: asks the person at the PC (device, file name, size).
    /// True = allowed (remembered for that device). Set by the window.</summary>
    public Func<ClientSession, string, long, Task<bool>>? AskFirstTime { get; set; }

    private readonly AppSettings _settings;
    public Transfers(AppSettings settings) => _settings = settings;

    private async Task<bool> AllowedAsync(ClientSession s, string name, long size)
    {
        if (RemoteHost.TestSwitch("PCREMOTE_TEST_FILES_APPROVE") is { } answer) return answer == "yes"; // tests only
        lock (_settings)
            if (s.PhoneId.Length > 0 && _settings.KnownPhones.Any(p => p.PhoneId == s.PhoneId && p.FilesAllowed)) return true;
        if (AskFirstTime == null) return false;
        bool ok;
        try { ok = await AskFirstTime(s, name, size).WaitAsync(TimeSpan.FromSeconds(90)); }
        catch (TimeoutException) { ok = false; }
        if (ok && s.PhoneId.Length > 0)
        {
            lock (_settings)
            {
                var p = _settings.KnownPhones.FirstOrDefault(x => x.PhoneId == s.PhoneId);
                if (p == null) _settings.KnownPhones.Insert(0, p = new KnownPhone { PhoneId = s.PhoneId, Name = s.DeviceName, LastSeen = DateTime.Now });
                p.FilesAllowed = true;
                _settings.Save();
            }
        }
        return ok;
    }

    public async Task OnStartAsync(ClientSession s, JsonElement m)
    {
        int id = m.TryGetProperty("id", out var i) ? i.GetInt32() : 0;
        long size = m.TryGetProperty("size", out var sz) ? sz.GetInt64() : 0;
        string name = SafeName(m.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "");
        if (size < 0 || size > MaxFileSize)
        {
            await s.SendJsonAsync(new { t = "fdone", id, ok = false, reason = "That file is too big (4 GB at most)." });
            return;
        }
        if (!await AllowedAsync(s, name, size))
        {
            await s.SendJsonAsync(new { t = "fdone", id, ok = false, reason = "Not accepted on the PC." });
            return;
        }
        string path;
        FileStream fs;
        try
        {
            Directory.CreateDirectory(Folder);
            path = Unique(System.IO.Path.Combine(Folder, name));
            fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);
        }
        catch (Exception ex)
        {
            // 1.5.0: answered (before, the sender waited forever), e.g. two files of the same name at once.
            Log.Write($"Receiving \"{name}\" failed: {ex.Message}");
            await s.SendJsonAsync(new { t = "fdone", id, ok = false, reason = "Couldn't save it on the PC." });
            return;
        }
        lock (_incoming)
        {
            if (_incoming.TryGetValue((s.Id, id), out var old)) old.Stream.Dispose(); // the same file id again
            _incoming[(s.Id, id)] = new Incoming { Stream = fs, Path = path, Size = size };
        }
        Log.Write($"Receiving \"{name}\" ({size / 1024} KB) from {s.DeviceName}");
        await s.SendJsonAsync(new { t = "fack", id, seq = -1 });
    }

    public async Task OnChunkAsync(ClientSession s, JsonElement m)
    {
        int id = m.GetProperty("id").GetInt32(), seq = m.GetProperty("seq").GetInt32();
        Incoming? f;
        lock (_incoming) _incoming.TryGetValue((s.Id, id), out f);
        if (f == null || seq != f.NextSeq) return;
        var data = m.GetProperty("data").GetBytesFromBase64();
        if (f.Received + data.Length > f.Size) { await AbortAsync(s, id, "The file grew while it was being sent."); return; }
        await f.Stream.WriteAsync(data);
        f.Received += data.Length;
        f.NextSeq++;
        await s.SendJsonAsync(new { t = "fack", id, seq });
    }

    public async Task OnEndAsync(ClientSession s, JsonElement m)
    {
        int id = m.GetProperty("id").GetInt32();
        Incoming? f;
        lock (_incoming) { _incoming.Remove((s.Id, id), out f); }
        if (f == null) return;
        await f.Stream.DisposeAsync();
        bool ok = f.Received == f.Size;
        if (!ok) { try { File.Delete(f.Path); } catch { } }
        await s.SendJsonAsync(new { t = "fdone", id, ok, path = ok ? f.Path : null, reason = ok ? null : "The file arrived incomplete." });
        if (ok && s.ScreensMode) lock (s.ClipSaved) s.ClipSaved.Add(f.Path); // shared clipboard (1.5.1)
        if (ok) { Log.Write($"Saved {f.Path}"); Saved?.Invoke(s.DeviceName, f.Path); }
    }

    private async Task AbortAsync(ClientSession s, int id, string reason)
    {
        Incoming? f;
        lock (_incoming) _incoming.Remove((s.Id, id), out f);
        if (f != null) { await f.Stream.DisposeAsync(); try { File.Delete(f.Path); } catch { } }
        await s.SendJsonAsync(new { t = "fdone", id, ok = false, reason });
    }

    /// <summary>The viewer disconnected mid-transfer: remove the partial files.</summary>
    public void SessionGone(ClientSession s)
    {
        List<Incoming> gone;
        lock (_incoming)
        {
            gone = _incoming.Where(kv => kv.Key.Session == s.Id).Select(kv => kv.Value).ToList();
            foreach (var k in _incoming.Keys.Where(k => k.Session == s.Id).ToList()) _incoming.Remove(k);
        }
        foreach (var f in gone)
        {
            try { f.Stream.Dispose(); File.Delete(f.Path); } catch { }
        }
    }

    internal static string SafeName(string name)
    {
        name = System.IO.Path.GetFileName(name.Replace('\\', '/').Split('/').Last());
        foreach (var c in System.IO.Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        name = name.Trim().TrimEnd('.');
        return name.Length == 0 ? "file" : name.Length > 120 ? name[..120] : name;
    }

    internal static string Unique(string path)
    {
        if (!File.Exists(path)) return path;
        string dir = System.IO.Path.GetDirectoryName(path)!, stem = System.IO.Path.GetFileNameWithoutExtension(path), ext = System.IO.Path.GetExtension(path);
        for (int i = 2; ; i++)
        {
            var p = System.IO.Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(p)) return p;
        }
    }
}
