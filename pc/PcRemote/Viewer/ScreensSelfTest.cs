using System.IO;
using System.Text.Json;
using PcRemote.Services;
using PcRemote.Services.Video;

namespace PcRemote.Viewer;

/// <summary>
/// <c>PcRemote.exe --screens-test [report.txt]</c>: "Be its screens" without windows, against PC Remote running on
/// this PC (a test copy). Adds two virtual screens here for a few seconds: the main connection and a further one
/// that joins with its secret (not counted against the device limit), both streamed and decoded; Pause takes them
/// away again; the further one goes when the main one does.
/// </summary>
public static class ScreensSelfTest
{
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT p);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);

    public static void Run(string? reportPath)
    {
        reportPath ??= Path.Combine(Path.GetTempPath(), "pcremote-screens-test.txt");
        var lines = new List<string>();
        void Ok(bool c, string m) => lines.Add($"{(c ? "PASS" : "FAIL")}  {m}");
        try
        {
            int port = AppSettings.DefaultPort;
            var main = PcClient.ConnectAsync("127.0.0.1", port, null, CancellationToken.None).GetAwaiter().GetResult();
            var err = main.LoginAsync(null).GetAwaiter().GetResult();
            Ok(err == null, err == null ? "main connection signed in" : $"main: {err}");
            if (err != null) { File.WriteAllLines(reportPath, lines); return; }

            var join = ScreensSession.Request(main, new { t = "xsjoin" }, m => PcClient.Str(m, "t") == "xsjoin", TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            string secret = PcClient.Str(join, "ct");
            Ok(secret.Length == 32, "main connection got a secret for further screens");

            var wrong = PcClient.ConnectAsync("127.0.0.1", port, null, CancellationToken.None).GetAwaiter().GetResult();
            var wrongErr = wrong.LoginAsync(null, null, (2, new string('0', 32))).GetAwaiter().GetResult();
            Ok(wrongErr != null, $"a further screen with a wrong secret is refused ({wrongErr})");
            wrong.DisposeAsync().AsTask().Wait();

            var further = PcClient.ConnectAsync("127.0.0.1", port, null, CancellationToken.None).GetAwaiter().GetResult();
            var furtherErr = further.LoginAsync(null, null, (2, secret)).GetAwaiter().GetResult();
            Ok(furtherErr == null, furtherErr == null ? "a further screen joins with the secret, though the device limit is 1"
                : $"further screen: {furtherErr}");
            if (furtherErr != null) { File.WriteAllLines(reportPath, lines); return; }
            var furtherClosed = new ManualResetEventSlim();
            further.Closed += _ => furtherClosed.Set();

            int before = Displays.GetMonitors().Count;
            foreach (var (pc, n) in new[] { (main, 1), (further, 2) })
            {
                var r = ScreensSession.Request(pc, new { t = "xs", on = true, w = 1280, h = 720 },
                    m => PcClient.Str(m, "t") == "xs" && m.TryGetProperty("on", out _), TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
                bool on = r.GetProperty("on").ValueKind == JsonValueKind.True;
                Ok(on, on ? $"screen {n}: virtual screen {PcClient.Str(r, "dev")} added" : $"screen {n}: {PcClient.Str(r, "error")}");
            }
            int during = Displays.GetMonitors().Count;
            Ok(during == before + 2, $"this PC has {during} screens (was {before})");

            int[] pictures = new int[2];
            var decoders = new[] { new H264Decoder(), new H264Decoder() };
            for (int i = 0; i < 2; i++)
            {
                int k = i;
                var pc = k == 0 ? main : further;
                pc.Frame += p =>
                {
                    lock (decoders[k])
                        if (p.Length > 6 && p[0] == (byte)'V' && decoders[k].Decode(p, 6, p.Length - 6) != null) Interlocked.Increment(ref pictures[k]);
                    _ = pc.SendAsync(new { t = "ack" });
                };
                pc.SendAsync(new { t = "scr", on = true, xs = true, w = 1280, q = 60, fps = 30, vc = new[] { "h264" }, vfps = 30, ptr = true }).Wait();
            }
            main.SendAsync(new { t = "xsstate", on = true, paused = false, input = true, screens = new[] { new { n = 1, on = true }, new { n = 2, on = true } } }).Wait();

            // The other PC's mouse (1.4.0): pixel steps, exactly as sent (3 right, 2 down, then back).
            GetCursorPos(out var p0);
            main.SendAsync(new { t = "mp", dx = 3, dy = 2 }).Wait();
            main.SendAsync(new { t = "ping" }).Wait();
            Thread.Sleep(300);
            GetCursorPos(out var p1);
            main.SendAsync(new { t = "mp", dx = -3, dy = -2 }).Wait();
            main.SendAsync(new { t = "ping" }).Wait();
            Thread.Sleep(400);
            GetCursorPos(out var p2);
            Ok(p1.X - p0.X == 3 && p1.Y - p0.Y == 2 && p2.X == p0.X && p2.Y == p0.Y,
                $"mouse moves from that PC arrive pixel for pixel ({p1.X - p0.X},{p1.Y - p0.Y}) and back");

            // At the left edge of the leftmost screen (1.4.1): a step past it stops at the edge, and single-pixel
            // steps back move one pixel each (they used to stall there).
            var all = Displays.GetMonitors();
            var left = all.OrderBy(m => m.X).First();
            int edgeY = left.Y + left.Height / 2;
            SetCursorPos(left.X + 4, edgeY);
            Thread.Sleep(100);
            var path = new List<int>();
            foreach (var dx in new[] { -10, -10, 1, 1, 1, 1, 1 })
            {
                main.SendAsync(new { t = "mp", dx, dy = 0 }).Wait();
                main.SendAsync(new { t = "ping" }).Wait();
                Thread.Sleep(120);
                GetCursorPos(out var q);
                path.Add(q.X - left.X);
            }
            Ok(path.SequenceEqual(new[] { 0, 0, 1, 2, 3, 4, 5 }), $"at the left edge: stops there, then 1 pixel per step ({string.Join(",", path)})");
            // And anywhere: 40 single-pixel steps right from the middle of each screen move 40 pixels.
            var short_ = new List<string>();
            foreach (var m in all)
            {
                SetCursorPos(m.X + m.Width / 2, m.Y + m.Height / 2);
                Thread.Sleep(50);
                GetCursorPos(out var start);
                for (int i = 0; i < 40; i++) main.SendAsync(new { t = "mp", dx = 1, dy = 0 }).Wait();
                main.SendAsync(new { t = "ping" }).Wait();
                Thread.Sleep(300);
                GetCursorPos(out var end);
                if (end.X - start.X != 40 || end.Y != start.Y) short_.Add($"{m.DeviceName}: {end.X - start.X}");
            }
            Ok(short_.Count == 0, short_.Count == 0 ? $"single-pixel steps never stall, on all {all.Count} screens" : "single-pixel steps stall: " + string.Join("; ", short_));
            SetCursorPos(p0.X, p0.Y);
            for (int i = 0; i < 50 && (pictures[0] < 2 || pictures[1] < 2); i++) Thread.Sleep(100);
            Ok(pictures[0] >= 1 && pictures[1] >= 1, $"both screens stream: {pictures[0]} and {pictures[1]} pictures decoded");

            // Pause: the screens go away there (its windows go back to its own screens).
            foreach (var pc in new[] { main, further })
            {
                pc.SendAsync(new { t = "scr", on = false }).Wait();
                ScreensSession.Request(pc, new { t = "xs", on = false }, m => PcClient.Str(m, "t") == "xs", TimeSpan.FromSeconds(10)).Wait();
            }
            main.SendAsync(new { t = "xsstate", on = true, paused = true, input = false, screens = new[] { new { n = 1, on = true }, new { n = 2, on = true } } }).Wait();
            int paused = Displays.GetMonitors().Count;
            Ok(paused == before, $"Pause removes both virtual screens ({paused} screens)");

            main.DisposeAsync().AsTask().Wait();
            Ok(furtherClosed.Wait(TimeSpan.FromSeconds(5)), "the further screen's connection ends with the main one");
            further.DisposeAsync().AsTask().Wait();
            foreach (var d in decoders) d.Dispose();
        }
        catch (Exception ex) { Ok(false, ex.ToString()); }
        File.WriteAllLines(reportPath, lines);
    }
}
