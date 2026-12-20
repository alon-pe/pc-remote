using System.IO;
using System.Text.Json;

namespace PcRemote.Viewer;

/// <summary>
/// Sends files (docs/PROTOCOL.md, "Files and clipboard"): "file" (name, size), base64 "fchunk"s with at most 8
/// waiting for "fack", then "fend"; the other side answers "fdone". One file at a time. Used for the PC being
/// viewed, and for a phone connected to this PC. Feed it the other side's messages with <see cref="OnMessage"/>.
/// </summary>
public sealed class FileSender(Func<object, Task> send)
{
    public FileSender(PcClient pc) : this(pc.SendAsync) { }

    private const int ChunkSize = 48 * 1024, Window = 8;
    private int _id;
    private TaskCompletionSource<bool>? _started;
    private TaskCompletionSource<JsonElement>? _done;
    private readonly SemaphoreSlim _window = new(0, Window);
    private readonly SemaphoreSlim _oneAtATime = new(1, 1);

    public void OnMessage(JsonElement m)
    {
        switch (PcClient.Str(m, "t"))
        {
            case "fack":
                if (m.TryGetProperty("seq", out var s) && s.GetInt32() < 0) _started?.TrySetResult(true);
                else try { _window.Release(); } catch (SemaphoreFullException) { }
                break;
            case "fdone":
                _done?.TrySetResult(m);
                break;
        }
    }

    /// <summary>Sends one file; returns null when it was saved on the other PC, else why not.</summary>
    public async Task<string?> SendAsync(string path, IProgress<int>? percent = null)
    {
        await _oneAtATime.WaitAsync();
        try
        {
            string name = Path.GetFileName(path);
            int id = ++_id;
            await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, ChunkSize, useAsync: true);
            long size = fs.Length;
            _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
            while (_window.CurrentCount > 0) _window.Wait(0);
            _window.Release(Window);

            await send(new { t = "file", id, name, size });
            // Up to 100 s: the first time, the other side asks its person whether to accept files.
            var first = await Task.WhenAny(_started.Task, _done.Task).WaitAsync(TimeSpan.FromSeconds(100));
            if (first == _done.Task) return PcClient.Str(_done.Task.Result, "reason");

            var buf = new byte[ChunkSize];
            long sent = 0;
            for (int seq = 0; ; seq++)
            {
                int n = await fs.ReadAsync(buf);
                if (n == 0) break;
                if (!await _window.WaitAsync(TimeSpan.FromSeconds(30))) return "the other side stopped answering";
                await send(new { t = "fchunk", id, seq, data = Convert.ToBase64String(buf, 0, n) });
                sent += n;
                percent?.Report(size == 0 ? 100 : (int)(sent * 100 / size));
            }
            await send(new { t = "fend", id });
            var done = await _done.Task.WaitAsync(TimeSpan.FromSeconds(30));
            return done.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True ? null : PcClient.Str(done, "reason");
        }
        finally { _oneAtATime.Release(); }
    }
}
