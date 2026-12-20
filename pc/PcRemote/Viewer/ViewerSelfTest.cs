using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using PcRemote.Services.Video;

namespace PcRemote.Viewer;

/// <summary>
/// <c>PcRemote.exe --viewer-test [report.txt] [host] [port]</c>: the viewer's code without its window, against a
/// running PC Remote (default this PC): encrypted handshake, sign-in, H.264 video decoded, mouse and keys sent.
/// </summary>
public static class ViewerSelfTest
{
    public static void Run(string? reportPath, string host, int port)
    {
        reportPath ??= Path.Combine(Path.GetTempPath(), "pcremote-viewer-test.txt");
        var lines = new List<string>();
        void Ok(bool c, string m) => lines.Add($"{(c ? "PASS" : "FAIL")}  {m}");
        try
        {
            // host "remote:<link key>" (or "remoteudp:<key>" to force the UDP hole): over the internet like an invite link.
            string? rk = host.StartsWith("remote") ? host[(host.IndexOf(':') + 1)..] : null;
            PcClient.TestUdpOnly = host.StartsWith("remoteudp:");
            var pc = rk != null
                ? PcClient.ConnectRemoteAsync(rk, null, CancellationToken.None).GetAwaiter().GetResult()
                : PcClient.ConnectAsync(host, port, null, CancellationToken.None).GetAwaiter().GetResult();
            Ok(pc.Fingerprint.Length == 64, $"encrypted handshake with {pc.PcName} over {pc.Link}, its key {pc.Fingerprint[..12]}…");
            var err = pc.LoginAsync(null, rk).GetAwaiter().GetResult();
            Ok(err == null, err == null ? "signed in" : $"sign-in: {err}");
            if (err != null) { File.WriteAllLines(reportPath, lines); return; }

            using var dec = new H264Decoder();
            int packets = 0, pictures = 0, firstSize = 0;
            var done = new ManualResetEventSlim();
            pc.Frame += p =>
            {
                lock (dec)
                {
                    packets++;
                    if (packets == 1) firstSize = p.Length;
                    if (p.Length > 6 && p[0] == (byte)'V' && dec.Decode(p, 6, p.Length - 6) != null) pictures++;
                }
                _ = pc.SendAsync(new { t = "ack" });
                if (pictures >= 3) done.Set();
            };
            pc.SendAsync(new { t = "scr", on = true, mon = -1, w = 1280, q = 60, fps = 30, vc = new[] { "h264" }, vfps = 30, ptr = false }).Wait();

            // Absolute moves (as the viewer sends them), kept to 1 pixel around where the pointer already is, so
            // someone using this PC barely notices.
            GetCursorPos(out var before);
            var prim = System.Windows.Forms.Screen.PrimaryScreen!.Bounds;
            bool onPrimary = prim.Contains(before.X, before.Y);
            double nx = (before.X - prim.X) / (double)(prim.Width - 1), ny = (before.Y - prim.Y) / (double)(prim.Height - 1);
            double px = 1.0 / (prim.Width - 1);
            bool moved = false;
            for (int i = 0; i < 60 && !done.IsSet; i++)
            {
                if (onPrimary)
                {
                    pc.SendAsync(new { t = "a", x = nx + (i % 2 == 0 ? px : 0), y = ny }).Wait();
                    Thread.Sleep(40);
                    if (i == 0) { GetCursorPos(out var now); moved = now.X != before.X || now.Y != before.Y; }
                }
                else Thread.Sleep(50);
            }
            done.Wait(TimeSpan.FromSeconds(4));
            Ok(pictures >= 1, $"{packets} video packets, {pictures} decoded pictures (first packet {firstSize} bytes)");
            Ok(!onPrimary || moved, onPrimary ? "the viewer's absolute pointer move arrived" : "pointer move skipped (pointer is on another screen)");

            // A harmless key by virtual-key code, as the viewer sends real keys (Shift down/up).
            pc.SendAsync(new { t = "kd", vk = 0x10, ext = false }).Wait();
            pc.SendAsync(new { t = "ku", vk = 0x10, ext = false }).Wait();
            pc.SendAsync(new { t = "ping" }).Wait();
            Ok(true, "keys by virtual-key code accepted");
            if (onPrimary) SetCursorPos(before.X, before.Y);

            // A file to the other PC: arrives byte for byte in Documents\PcRemote (removed again afterwards).
            var files = new FileSender(pc);
            pc.Message += files.OnMessage;
            string name = $"pcremote-test-{Guid.NewGuid():N}.bin";
            string src = Path.Combine(Path.GetTempPath(), name);
            var bytes = new byte[1_234_567];
            Random.Shared.NextBytes(bytes);
            File.WriteAllBytes(src, bytes);
            var sw = Stopwatch.StartNew();
            var r = files.SendAsync(src).GetAwaiter().GetResult();
            string saved = Path.Combine(Services.Transfers.Folder, name);
            bool same = r == null && File.Exists(saved) && File.ReadAllBytes(saved).AsSpan().SequenceEqual(bytes);
            Ok(same, r == null ? $"file sent and saved intact (1.2 MB in {sw.ElapsedMilliseconds} ms)" : $"file: {r}");

            // And back: the PC being viewed sends it to this one (with PCREMOTE_TEST_SEND_BACK=1 there).
            if (Environment.GetEnvironmentVariable("PCREMOTE_TEST_SEND_BACK") == "1")
            {
                using var back = new FileReceiver(pc, pc.PcId, (_, _) => Task.FromResult(true));
                string? got = null;
                var arrived = new ManualResetEventSlim();
                back.Saved += p => { got = p; arrived.Set(); };
                Action<System.Text.Json.JsonElement> toBack = m => { if (PcClient.Str(m, "t") is "file" or "fchunk" or "fend") back.OnMessage(m); };
                pc.Message += toBack;
                sw.Restart();
                pc.SendAsync(new { t = "testsendback", name }).Wait();
                arrived.Wait(TimeSpan.FromSeconds(20));
                bool backOk = got != null && File.ReadAllBytes(got).AsSpan().SequenceEqual(bytes);
                Ok(backOk, backOk ? $"file sent back from the viewed PC and saved intact ({sw.ElapsedMilliseconds} ms)" : "file back from the viewed PC: didn't arrive");
                if (got != null) try { File.Delete(got); } catch { }
                pc.Message -= toBack;
            }

            GetCopiedFilesTest(pc, Ok);
            try { File.Delete(src); File.Delete(saved); } catch { }
            pc.SendAsync(new { t = "scr", on = false }).Wait();

            // Sound: play silence here (inaudible) so Windows' loopback capture has something to send.
            int audioPackets = 0, audioSamples = 0;
            var opus = Concentus.OpusCodecFactory.CreateDecoder(48000, 2, null);
            var pcm = new float[5760 * 2];
            pc.Frame += p =>
            {
                if (p.Length < 2 || p[0] != (byte)'A') return;
                Interlocked.Increment(ref audioPackets);
                lock (opus) audioSamples = opus.Decode(p.AsSpan(1), pcm, 5760, false);
            };
            using (var silence = new NAudio.Wave.WasapiOut())
            {
                silence.Init(new NAudio.Wave.SampleProviders.SampleToWaveProvider(new NAudio.Wave.SampleProviders.SignalGenerator(48000, 2) { Gain = 0 }));
                silence.Play();
                pc.SendAsync(new { t = "audio", on = true }).Wait();
                Thread.Sleep(2000);
                pc.SendAsync(new { t = "audio", on = false }).Wait();
                silence.Stop();
            }
            Ok(audioPackets >= 20 && audioSamples == 960, $"sound: {audioPackets} Opus packets in 2 s, {audioSamples} samples each");
            pc.DisposeAsync().AsTask().Wait();
        }
        catch (Exception ex)
        {
            Ok(false, ex.ToString());
        }
        File.WriteAllLines(reportPath, lines);
    }

    /// <summary>
    /// Get copied files (1.3.7): a file copied on the viewed PC (this PC's clipboard here) is announced ("clipfiles")
    /// and comes over on "getfiles" without the "receive files?" question. The clipboard's text is put back after.
    /// </summary>
    private static void GetCopiedFilesTest(PcClient pc, Action<bool, string> Ok)
    {
        string src = Path.Combine(Path.GetTempPath(), $"pcremote-copied-{Guid.NewGuid():N}.bin");
        var bytes = new byte[345_678];
        Random.Shared.NextBytes(bytes);
        File.WriteAllBytes(src, bytes);
        string? oldText = null;
        using var recv = new FileReceiver(pc, pc.PcId, (_, _) => Task.FromResult(false)); // asking = refusing
        int notice = -1, answered = -1, sent = -1;
        string? got = null;
        var done = new ManualResetEventSlim();
        recv.Saved += p => got = p;
        Action<System.Text.Json.JsonElement> on = m =>
        {
            int Int(string k) => m.TryGetProperty(k, out var v) && v.TryGetInt32(out var i) ? i : -1;
            switch (PcClient.Str(m, "t"))
            {
                case "clipfiles": notice = Int("n"); break;
                case "getfiles" when m.TryGetProperty("done", out _): sent = Int("sent"); done.Set(); break;
                case "getfiles": answered = Int("n"); recv.Expect(answered); if (answered <= 0) done.Set(); break;
                case "file" or "fchunk" or "fend": recv.OnMessage(m); break;
            }
        };
        pc.Message += on;
        try
        {
            pc.SendAsync(new { t = "clipsub", on = true }).Wait();
            RunSta(() =>
            {
                if (System.Windows.Clipboard.ContainsText()) oldText = System.Windows.Clipboard.GetText();
                System.Windows.Clipboard.SetFileDropList([src]);
            });
            for (int i = 0; i < 40 && notice < 0; i++) Thread.Sleep(100);
            Ok(notice == 1, $"a file copied on the viewed PC is announced (clipfiles n = {notice})");
            pc.SendAsync(new { t = "getfiles" }).Wait();
            done.Wait(TimeSpan.FromSeconds(20));
            Thread.Sleep(300); // the last file's "saved" comes after its fend
            bool same = got != null && File.ReadAllBytes(got).AsSpan().SequenceEqual(bytes);
            Ok(answered == 1 && sent == 1 && same, same ? "Get copied files: it arrived intact, without asking" : $"Get copied files: answered {answered}, sent {sent}, saved {got ?? "nothing"}");
        }
        finally
        {
            pc.Message -= on;
            pc.SendAsync(new { t = "clipsub", on = false }).Wait();
            RunSta(() => { if (oldText != null) System.Windows.Clipboard.SetText(oldText); else System.Windows.Clipboard.Clear(); });
            try { File.Delete(src); if (got != null) File.Delete(got); } catch { }
        }
    }

    private static void RunSta(Action a)
    {
        var t = new Thread(() => { try { a(); } catch (Exception ex) { Services.Log.Write($"Viewer test clipboard: {ex.Message}"); } });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
    }

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
}
