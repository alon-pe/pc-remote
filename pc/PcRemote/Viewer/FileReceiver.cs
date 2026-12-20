using System.IO;
using System.Text.Json;
using PcRemote.Services;

namespace PcRemote.Viewer;

/// <summary>
/// Files the PC being viewed sends back to this PC (its Home › Connected › send icon): "file", "fchunk"s, "fend",
/// answered with "fack" / "fdone" (docs/PROTOCOL.md, "Files and clipboard"). The first time each PC sends one,
/// <paramref name="ask"/> asks the person here; allowed PCs are remembered. Saved in Documents\PcRemote.
/// Messages are handled one after another in arrival order.
/// </summary>
public sealed class FileReceiver(PcClient pc, string pcId, Func<string, long, Task<bool>> ask) : IDisposable
{
    private sealed class Incoming
    {
        public required FileStream Stream;
        public required string Path;
        public long Size, Received;
        public int Next;
    }

    private readonly Dictionary<int, Incoming> _in = new();
    private Task _queue = Task.CompletedTask;
    private readonly object _lock = new();

    /// <summary>A file was saved here (its path).</summary>
    public event Action<string>? Saved;

    public void OnMessage(JsonElement m)
    {
        lock (_lock) _queue = _queue.ContinueWith(_ => HandleAsync(m)).Unwrap();
    }

    private async Task HandleAsync(JsonElement m)
    {
        try
        {
            int id = m.TryGetProperty("id", out var i) && i.TryGetInt32(out var iv) ? iv : 0;
            switch (PcClient.Str(m, "t"))
            {
                case "file":
                {
                    long size = m.TryGetProperty("size", out var sz) && sz.TryGetInt64(out var s) ? s : -1;
                    string name = Transfers.SafeName(PcClient.Str(m, "name"));
                    if (size < 0 || size > Transfers.MaxFileSize)
                    {
                        await pc.SendAsync(new { t = "fdone", id, ok = false, reason = "That file is too big (4 GB at most)." });
                        return;
                    }
                    if (!TakeRequested() && !Allowed() && !await AskAndRememberAsync(name, size))
                    {
                        await pc.SendAsync(new { t = "fdone", id, ok = false, reason = "Not accepted on the other PC." });
                        return;
                    }
                    Directory.CreateDirectory(Transfers.Folder);
                    string path = Transfers.Unique(System.IO.Path.Combine(Transfers.Folder, name));
                    var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);
                    _in[id] = new Incoming { Stream = fs, Path = path, Size = size };
                    await pc.SendAsync(new { t = "fack", id, seq = -1 });
                    break;
                }
                case "fchunk":
                {
                    int seq = m.TryGetProperty("seq", out var q) && q.TryGetInt32(out var qv) ? qv : -1;
                    if (!_in.TryGetValue(id, out var f) || seq != f.Next) return;
                    var data = m.GetProperty("data").GetBytesFromBase64();
                    if (f.Received + data.Length > f.Size)
                    {
                        Drop(id);
                        await pc.SendAsync(new { t = "fdone", id, ok = false, reason = "The file grew while it was being sent." });
                        return;
                    }
                    await f.Stream.WriteAsync(data);
                    f.Received += data.Length;
                    f.Next++;
                    await pc.SendAsync(new { t = "fack", id, seq });
                    break;
                }
                case "fend":
                {
                    if (!_in.Remove(id, out var f)) return;
                    await f.Stream.DisposeAsync();
                    bool ok = f.Received == f.Size;
                    if (!ok) { try { File.Delete(f.Path); } catch { } }
                    await pc.SendAsync(new { t = "fdone", id, ok, reason = ok ? null : "The file arrived incomplete." });
                    if (ok) { Log.Write($"Saved {f.Path} (from the PC being viewed)"); Saved?.Invoke(f.Path); }
                    break;
                }
            }
        }
        catch (Exception ex) { Log.Write($"Viewer: receiving a file failed: {ex.Message}"); }
    }

    private int _requested;

    /// <summary>The next [n] files were asked for here (Get copied files): they're saved without asking.</summary>
    public void Expect(int n) { lock (_lock) _requested = Math.Max(0, n); }

    private bool TakeRequested()
    {
        lock (_lock)
        {
            if (_requested <= 0) return false;
            _requested--;
            return true;
        }
    }

    private bool Allowed()
    {
        var s = App.Current.Settings;
        lock (s) return s.KnownPcs.Any(k => k.Id == pcId && k.FilesAllowed);
    }

    private async Task<bool> AskAndRememberAsync(string name, long size)
    {
        bool ok = await ask(name, size);
        if (!ok) return false;
        var s = App.Current.Settings;
        lock (s)
        {
            var k = s.KnownPcs.FirstOrDefault(x => x.Id == pcId);
            if (k != null) { k.FilesAllowed = true; s.Save(); }
        }
        return true;
    }

    private void Drop(int id)
    {
        if (!_in.Remove(id, out var f)) return;
        try { f.Stream.Dispose(); File.Delete(f.Path); } catch { }
    }

    /// <summary>The viewer closed: remove partial files.</summary>
    public void Dispose()
    {
        foreach (var id in _in.Keys.ToList()) Drop(id);
    }
}
