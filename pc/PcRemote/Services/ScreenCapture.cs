using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;

namespace PcRemote.Services;

/// <summary>Captures a monitor (with the mouse cursor) to a scaled JPEG.</summary>
public static class ScreenCapture
{
    /// <summary>The monitor with this device name, else the one at this index, else the main one.</summary>
    public static MonitorInfo GetMonitor(string? deviceName, int index = -1)
    {
        var all = Displays.GetMonitors();
        return all.FirstOrDefault(m => deviceName != null && string.Equals(m.DeviceName, deviceName, StringComparison.OrdinalIgnoreCase))
               ?? (index >= 0 && index < all.Count ? all[index] : all.FirstOrDefault(m => m.Primary) ?? all[0]);
    }

    private static readonly ImageCodecInfo JpegCodec =
        ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);

    public static byte[] CaptureJpeg(MonitorInfo mon, int maxWidth, int quality)
    {
        using var bmp = Capture(mon, maxWidth);
        return EncodeJpeg(bmp, quality);
    }

    /// <summary>The monitor (with cursor), scaled down to at most <paramref name="maxWidth"/>. Caller disposes.</summary>
    public static Bitmap Capture(MonitorInfo mon, int maxWidth)
    {
        var full = new Bitmap(mon.Width, mon.Height, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(full))
        {
            g.CopyFromScreen(mon.X, mon.Y, 0, 0, new Size(mon.Width, mon.Height), CopyPixelOperation.SourceCopy);
        }
        CursorPainter.PaintCurrent(full, mon);
        if (maxWidth <= 0 || mon.Width <= maxWidth) return full;

        int h = (int)Math.Round(mon.Height * (maxWidth / (double)mon.Width));
        var output = new Bitmap(maxWidth, h, PixelFormat.Format24bppRgb);
        using (var g2 = Graphics.FromImage(output))
        {
            g2.InterpolationMode = InterpolationMode.Bilinear;
            g2.PixelOffsetMode = PixelOffsetMode.HighSpeed;
            g2.CompositingQuality = CompositingQuality.HighSpeed;
            g2.DrawImage(full, 0, 0, maxWidth, h);
        }
        full.Dispose();
        return output;
    }

    public static byte[] EncodeJpeg(Bitmap bmp, int quality)
    {
        using var ms = new MemoryStream();
        using var ep = new EncoderParameters(1);
        ep.Param[0] = new EncoderParameter(Encoder.Quality, (long)Math.Clamp(quality, 10, 95));
        bmp.Save(ms, JpegCodec, ep);
        return ms.ToArray();
    }

}
