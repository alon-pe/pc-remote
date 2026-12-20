using System.Collections.Specialized;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using PcRemote.Services;

namespace PcRemote.Viewer;

/// <summary>
/// 1.5.1 shared clipboard while being another PC's screens: copy on one PC, paste on the other.
/// Text goes as "clip" (both ways, as the viewer does). Pictures and files go the way Send files does (in pieces):
/// from here they're sent, then "xsclipdone" puts them on the clipboard there; from there "clipfiles" (files copied)
/// or "clipimgready" (a picture) and this side fetches them ("getfiles" / "getclipimg") and puts them on its
/// clipboard. A change made because of the other PC isn't sent back.
/// </summary>
public sealed class ScreensClipboard : IDisposable
{
    /// <summary>Copies bigger than this aren't shared by themselves (Send files is for those).</summary>
    public const long MaxAuto = 200L * 1024 * 1024;

    private readonly PcClient _pc;
    private readonly string _name;
    private readonly Action<string> _flash;
    private readonly HwndSource _window;
    private readonly FileSender _sender;
    private readonly FileReceiver _receiver;
    private readonly List<string> _got = [];
    private DateTime _ignoreUntil;
    private string? _lastText;
    private bool _gettingImage, _gettingFiles, _disposed;
    private int _expect;

    public ScreensClipboard(PcClient pc, Action<string> flash)
    {
        _pc = pc;
        _name = pc.PcName;
        _flash = flash;
        _sender = new FileSender(pc);
        _receiver = new FileReceiver(pc, pc.PcId, (name, size) => Task.FromResult(false)); // only what's asked for here
        _receiver.Saved += path => Application.Current.Dispatcher.BeginInvoke(() => OnSaved(path));
        _window = new HwndSource(new HwndSourceParameters("PcRemote screens clipboard") { ParentWindow = new IntPtr(-3) }); // message-only
        _window.AddHook(Hook);
        AddClipboardFormatListener(_window.Handle);
        _ = _pc.SendAsync(new { t = "clipsub", on = true });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        RemoveClipboardFormatListener(_window.Handle);
        _window.Dispose();
        _receiver.Dispose();
        try { _ = _pc.SendAsync(new { t = "clipsub", on = false }); } catch { }
    }

    // ------------------------------------------------------------------ copied here → there

    private IntPtr Hook(IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled)
    {
        if (msg == 0x031D && !_disposed && DateTime.UtcNow > _ignoreUntil) // WM_CLIPBOARDUPDATE
            _ = OnCopiedHereAsync();
        return IntPtr.Zero;
    }

    private async Task OnCopiedHereAsync()
    {
        try
        {
            if (Clipboard.ContainsFileDropList())
            {
                var paths = Clipboard.GetFileDropList().Cast<string>().Where(File.Exists).Take(RemoteHost.MaxCopiedFiles).ToArray();
                if (paths.Length == 0) return;
                long total = paths.Sum(p => new FileInfo(p).Length);
                if (total > MaxAuto) { _flash($"Copied files too big to share by themselves ({total / (1024 * 1024)} MB). Use Send files."); return; }
                await SendAsync(paths, image: false);
            }
            else if (Clipboard.ContainsImage() && Clipboard.GetImage() is { } img)
            {
                string path = Path.Combine(Path.GetTempPath(), $"PcRemote clipboard {Environment.TickCount64}.png");
                await using (var fs = File.Create(path))
                {
                    var enc = new PngBitmapEncoder();
                    enc.Frames.Add(BitmapFrame.Create(img));
                    enc.Save(fs);
                }
                try { await SendAsync([path], image: true); } finally { try { File.Delete(path); } catch { } }
            }
            else if (Clipboard.ContainsText())
            {
                string text = Clipboard.GetText();
                if (text != _lastText && text.Length <= 500_000) { _lastText = text; await _pc.SendAsync(new { t = "clip", text }); }
            }
        }
        catch (Exception ex) { Log.Write($"Screens clipboard: {ex.Message}"); }
    }

    private async Task SendAsync(string[] paths, bool image)
    {
        int sent = 0;
        foreach (var p in paths)
        {
            var r = await _sender.SendAsync(p);
            if (r != null) { _flash($"Couldn't put it on {_name}'s clipboard: {r}"); return; }
            sent++;
        }
        await _pc.SendAsync(new { t = "xsclipdone", n = sent, image });
    }

    // ------------------------------------------------------------------ copied there → here

    /// <summary>Messages from the other PC on the main connection.</summary>
    public void OnMessage(JsonElement m)
    {
        switch (PcClient.Str(m, "t"))
        {
            case "clip":
                string text = PcClient.Str(m, "text");
                _lastText = text;
                Set(() => Clipboard.SetText(text));
                break;
            case "fack" or "fdone":
                _sender.OnMessage(m);
                break;
            case "file" or "fchunk" or "fend":
                _receiver.OnMessage(m);
                break;
            case "clipimgready" when !_gettingImage && !_gettingFiles:
                _gettingImage = true;
                Ask(1);
                _ = _pc.SendAsync(new { t = "getclipimg" });
                break;
            case "clipfiles" when !_gettingImage && !_gettingFiles:
                int n = m.TryGetProperty("n", out var nv) && nv.TryGetInt32(out var ni) ? ni : 0;
                long bytes = m.TryGetProperty("bytes", out var bv) && bv.TryGetInt64(out var bi) ? bi : -1;
                if (n <= 0) break;
                if (bytes > MaxAuto) { _flash($"Files copied on {_name} are too big to share by themselves. Use Get copied files."); break; }
                _gettingFiles = true;
                _ = _pc.SendAsync(new { t = "getfiles" });
                break;
            case "getfiles" when _gettingFiles:
                if (m.TryGetProperty("done", out var d) && d.ValueKind == JsonValueKind.True) { FilesArrived(); break; }
                if (PcClient.Str(m, "reason").Length > 0) { _gettingFiles = false; break; }
                Ask(m.TryGetProperty("n", out var c) && c.TryGetInt32(out var ci) ? ci : 0);
                break;
            case "getclipimg" when _gettingImage && PcClient.Str(m, "reason").Length > 0:
                _gettingImage = false;
                break;
        }
    }

    private void Ask(int n)
    {
        _got.Clear();
        _expect = n;
        _receiver.Expect(n); // asked for here: saved without the "receive files?" question
    }

    private void OnSaved(string path)
    {
        _got.Add(path);
        if (_gettingImage && _got.Count >= _expect)
        {
            _gettingImage = false;
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.UriSource = new Uri(path);
                bmp.EndInit();
                Set(() => Clipboard.SetImage(bmp));
            }
            catch (Exception ex) { Log.Write($"Screens clipboard: picture: {ex.Message}"); }
            try { File.Delete(path); } catch { }
        }
    }

    private void FilesArrived()
    {
        _gettingFiles = false;
        if (_got.Count == 0) return;
        var list = new StringCollection();
        list.AddRange([.. _got]);
        Set(() => Clipboard.SetFileDropList(list));
        _flash(_got.Count == 1 ? $"Copied from {_name}: Ctrl+V pastes it (saved in Documents\\PcRemote)."
            : $"{_got.Count} files copied from {_name}: Ctrl+V pastes them (saved in Documents\\PcRemote).");
    }

    /// <summary>Changes this PC's clipboard without sending the change back.</summary>
    private void Set(Action set)
    {
        _ignoreUntil = DateTime.UtcNow.AddSeconds(1);
        for (int i = 0; i < 3; i++)
        {
            try { set(); return; }
            catch (COMException) { Thread.Sleep(50); } // clipboard busy
        }
    }

    [DllImport("user32.dll")] private static extern bool AddClipboardFormatListener(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);
}
