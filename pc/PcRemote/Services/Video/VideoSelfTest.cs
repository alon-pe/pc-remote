using System.Diagnostics;
using System.IO;

namespace PcRemote.Services.Video;

/// <summary>
/// <c>PcRemote.exe --video-test [report.txt] [maxWidth]</c>: grabs the main screen for ~5 s, encodes it like a
/// phone stream would and writes timings to the report (default %TEMP%\pcremote-video-test.txt).
/// </summary>
public static class VideoSelfTest
{
    public static void Run(string? reportPath, int maxWidth)
    {
        reportPath ??= Path.Combine(Path.GetTempPath(), "pcremote-video-test.txt");
        var lines = new List<string>();
        try
        {
            var mon = ScreenCapture.GetMonitor(null);
            using var grab = new FrameGrabber(mon);
            var (w, h) = Nv12.FitSize(grab.Width, grab.Height, maxWidth);
            const int fps = 30;
            int bitrate = VideoStreamer.BitrateFor(w, h, fps, 60);
            using var enc = H264Encoder.Create(w, h, fps, bitrate);
            lines.Add($"screen {mon.DeviceName} {grab.Width}x{grab.Height}, capture: {(grab.UsingDuplication ? "desktop duplication" : "GDI")}");
            lines.Add($"encoder: {enc.Name} ({(enc.Hardware ? "hardware" : "software")}), {w}x{h} @ {fps} fps, {bitrate / 1000} kbit/s");

            var nv12 = new byte[w * h * 3 / 2];
            using var dec = new H264Decoder();
            int decoded = 0; Nv12Frame? lastPic = null; var decMs = new List<double>();
            var grabMs = new List<double>(); var convMs = new List<double>(); var encMs = new List<double>();
            long bytes = 0; int packets = 0, keys = 0, grabbed = 0;
            bool firstHasSps = false;
            var total = Stopwatch.StartNew();
            var sw = new Stopwatch();
            while (total.Elapsed < TimeSpan.FromSeconds(5))
            {
                sw.Restart();
                bool got = grab.Grab(1000 / fps, force: grabbed == 0 || total.ElapsedMilliseconds % 500 < 40);
                grabMs.Add(sw.Elapsed.TotalMilliseconds);
                if (!got) continue;
                grabbed++;
                sw.Restart();
                Nv12.Convert(grab.Pixels, grab.Width, grab.Height, grab.Stride, nv12, w, h);
                convMs.Add(sw.Elapsed.TotalMilliseconds);
                sw.Restart();
                foreach (var (data, key) in enc.Encode(nv12))
                {
                    if (packets == 0) firstHasSps = HasNal(data, 7);
                    packets++; bytes += data.Length; if (key) keys++;
                    var t0 = Stopwatch.StartNew();
                    if (dec.Decode(data, 0, data.Length) is { } pic) { decoded++; lastPic = pic; }
                    decMs.Add(t0.Elapsed.TotalMilliseconds);
                }
                encMs.Add(sw.Elapsed.TotalMilliseconds);
            }
            double secs = total.Elapsed.TotalSeconds;
            lines.Add($"frames grabbed {grabbed}, packets {packets}, keyframes {keys}, first packet has SPS: {firstHasSps}");
            lines.Add($"grab avg {Avg(grabMs):F1} ms (includes waiting for a change), convert avg {Avg(convMs):F1} ms, encode avg {Avg(encMs):F1} ms");
            lines.Add($"data {bytes * 8 / secs / 1e6:F2} Mbit/s");
            lines.Add($"decoded {decoded} of {packets} packets right away, decode avg {Avg(decMs):F1} ms");
            if (lastPic != null)
            {
                using var bmp = new System.Drawing.Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
                var bd = bmp.LockBits(new System.Drawing.Rectangle(0, 0, w, h), System.Drawing.Imaging.ImageLockMode.WriteOnly, bmp.PixelFormat);
                H264Decoder.ToBgra(lastPic, w, h, bd.Scan0, bd.Stride);
                bmp.UnlockBits(bd);
                var png = Path.ChangeExtension(reportPath, ".png");
                bmp.Save(png, System.Drawing.Imaging.ImageFormat.Png);
                lines.Add($"last decoded picture: {png}");
            }
            lines.Add(packets > 0 && firstHasSps && decoded >= packets - 2 ? "RESULT: OK" : "RESULT: FAIL");
        }
        catch (Exception ex)
        {
            lines.Add($"RESULT: FAIL {ex}");
        }
        File.WriteAllLines(reportPath, lines);
    }

    private static double Avg(List<double> v) => v.Count == 0 ? 0 : v.Average();

    private static bool HasNal(byte[] au, int type)
    {
        for (int i = 0; i + 3 < au.Length; i++)
            if (au[i] == 0 && au[i + 1] == 0 && au[i + 2] == 1 && (au[i + 3] & 0x1F) == type) return true;
        return false;
    }
}
