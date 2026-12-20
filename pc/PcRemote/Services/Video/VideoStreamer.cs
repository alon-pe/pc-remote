using System.Buffers.Binary;
using System.Diagnostics;

namespace PcRemote.Services.Video;

/// <summary>
/// Streams one monitor to a phone as H.264 (Wi-Fi only; Bluetooth keeps JPEG pictures).
/// Packet (binary, frame stream): 'V' ‖ flags (bit 0 = keyframe) ‖ width u16 BE ‖ height u16 BE ‖ Annex-B access unit.
/// The phone acks each packet; at most <see cref="MaxInFlight"/> are unacked, so a slow link drops frames
/// (they're simply never encoded) instead of building up delay.
/// </summary>
public static class VideoStreamer
{
    public const int MaxInFlight = 3;

    /// <summary>Bits per second for a stream: roughly 0.05–0.12 bits per pixel per frame by quality.</summary>
    public static int BitrateFor(int w, int h, int fps, int quality)
    {
        double bpp = quality >= 75 ? 0.12 : quality >= 50 ? 0.08 : 0.05;
        return (int)Math.Clamp(w * (double)h * fps * bpp, 800_000, 20_000_000);
    }

    /// <summary>Runs until cancelled. Returns false if video couldn't start at all (caller falls back to JPEG).</summary>
    public static bool Run(ClientSession s, string device, bool extra, int maxW, int quality, int fps, CancellationToken ct)
    {
        bool started = false;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var mon = Displays.Find(device);
                if (mon == null)
                {
                    s.SendJsonAsync(new { t = "scr", on = false, reason = "That screen was disconnected" }).Wait();
                    return true;
                }
                using var grab = new FrameGrabber(mon) { DrawPointer = s.StreamDrawsPointer };
                var (w, h) = Nv12.FitSize(mon.Width, mon.Height, maxW);
                using var enc = H264Encoder.Create(w, h, fps, BitrateFor(w, h, fps, quality));
                if (!started) Log.Write($"Video to {s.DeviceName}: {enc.Name}, {w}x{h} @ {fps} fps, capture {(grab.UsingDuplication ? "duplication" : "GDI")}");
                started = true;
                if (!Stream(s, mon, grab, enc, w, h, fps, ct)) continue; // screen size changed: start over
                return true;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log.Write($"Video stream stopped: {ex.Message}");
            return started;
        }
        return true;
    }

    /// <summary>Returns false when the monitor changed size (restart with a new encoder).</summary>
    private static bool Stream(ClientSession s, MonitorInfo mon, FrameGrabber grab, H264Encoder enc, int w, int h, int fps, CancellationToken ct)
    {
        var nv12 = new byte[w * h * 3 / 2];
        var interval = TimeSpan.FromMilliseconds(1000.0 / fps);
        var sinceCheck = Stopwatch.StartNew();
        var lastSent = Stopwatch.StartNew();
        bool first = true;
        s.KeyframeRequested = true;
        while (!ct.IsCancellationRequested)
        {
            if (sinceCheck.Elapsed > TimeSpan.FromSeconds(1))
            {
                sinceCheck.Restart();
                var now = Displays.Find(mon.DeviceName);
                if (now == null || now.Width != mon.Width || now.Height != mon.Height)
                {
                    if (now != null)
                        s.SendJsonAsync(new { t = "scr", on = true, mon = now.Index, dev = now.DeviceName, xs = s.StreamIsExtra, w = now.Width, h = now.Height, codec = "h264" }).Wait(ct);
                    return false;
                }
            }

            bool wantKey = s.KeyframeRequested;
            // Wait for a change on screen (or the pointer); refresh at least every 2 s so a lost packet heals.
            if (!grab.Grab((int)interval.TotalMilliseconds, force: first || wantKey || lastSent.Elapsed > TimeSpan.FromSeconds(2)))
                continue;
            var frameStart = Stopwatch.StartNew();

            if (!s.VideoCredits.Wait(TimeSpan.FromSeconds(2), ct))
            {
                // The phone stopped confirming: it may have lost a packet. Start it over from a full picture.
                s.KeyframeRequested = true;
                while (s.VideoCredits.CurrentCount < s.VideoWindow) s.VideoCredits.Release();
                continue;
            }

            if (wantKey) { s.KeyframeRequested = false; enc.RequestKeyframe(); }
            Nv12.Convert(grab.Pixels, grab.Width, grab.Height, grab.Stride, nv12, w, h);
            var outs = enc.Encode(nv12);
            if (outs.Count == 0) { s.VideoCredits.Release(); continue; }
            for (int i = 0; i < outs.Count; i++)
            {
                if (i > 0 && !s.VideoCredits.Wait(TimeSpan.FromSeconds(2), ct)) break;
                var (data, key) = outs[i];
                var packet = new byte[6 + data.Length];
                packet[0] = (byte)'V';
                packet[1] = (byte)(key ? 1 : 0);
                BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), (ushort)w);
                BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(4), (ushort)h);
                data.CopyTo(packet, 6);
                s.SendBinaryAsync(packet).Wait(ct);
            }
            first = false;
            lastSent.Restart();

            // Keep to the frame rate, but a tap on the picture gets an update right away.
            var left = interval - frameStart.Elapsed;
            if (left > TimeSpan.Zero) s.PictureNudge.Wait(left, ct);
        }
        return true;
    }
}
