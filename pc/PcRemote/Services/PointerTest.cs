using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;

namespace PcRemote.Services;

/// <summary>
/// <c>PcRemote.exe --pointer-test &lt;folder&gt;</c>: the text I-beam and the arrow painted into white and black
/// pictures the old way (before 1.4.2) and the new way; counts what can be seen of them. Saves PNGs and report.txt.
/// </summary>
public static class PointerTest
{
    public static void Run(string folder)
    {
        Directory.CreateDirectory(folder);
        var lines = new List<string>();
        void Ok(bool c, string m) => lines.Add($"{(c ? "PASS" : "FAIL")}  {m}");
        IntPtr ibeam = LoadCursor(IntPtr.Zero, 32513), arrow = LoadCursor(IntPtr.Zero, 32512);
        int Seen(IntPtr cursor, Color bg, PixelFormat fmt, bool newWay, string name)
        {
            using var bmp = new Bitmap(64, 64, fmt);
            using (var g = Graphics.FromImage(bmp)) g.Clear(bg);
            if (newWay) CursorPainter.Paint(bmp, cursor, 32, 32); else CursorPainter.PaintOldWay(bmp, cursor, 32, 32);
            bmp.Save(Path.Combine(folder, name + ".png"), ImageFormat.Png);
            int n = 0;
            for (int y = 0; y < 64; y++)
                for (int x = 0; x < 64; x++)
                {
                    var c = bmp.GetPixel(x, y);
                    if (Math.Abs(c.R - bg.R) + Math.Abs(c.G - bg.G) + Math.Abs(c.B - bg.B) > 300) n++; // clearly not the background
                }
            return n;
        }
        int oldWhite = Seen(ibeam, Color.White, PixelFormat.Format32bppRgb, false, "ibeam-old-white");
        int oldBlack = Seen(ibeam, Color.Black, PixelFormat.Format32bppRgb, false, "ibeam-old-black");
        lines.Add($"INFO  before 1.4.2 the I-beam showed {oldWhite} pixels on white, {oldBlack} on black");
        int newWhite = Seen(ibeam, Color.White, PixelFormat.Format32bppRgb, true, "ibeam-new-white");
        int newBlack = Seen(ibeam, Color.Black, PixelFormat.Format32bppRgb, true, "ibeam-new-black");
        int newWhite24 = Seen(ibeam, Color.White, PixelFormat.Format24bppRgb, true, "ibeam-new-white-24");
        Ok(newWhite >= 10, $"I-beam on a white page (video): {newWhite} dark pixels");
        Ok(newBlack >= 10, $"I-beam on a dark page (video): {newBlack} light pixels");
        Ok(newWhite24 >= 10, $"I-beam on a white page (pictures): {newWhite24} dark pixels");
        int arrowOld = Seen(arrow, Color.White, PixelFormat.Format32bppRgb, false, "arrow-old-white");
        int arrowNew = Seen(arrow, Color.White, PixelFormat.Format32bppRgb, true, "arrow-new-white");
        Ok(arrowNew >= 10 && Math.Abs(arrowNew - arrowOld) <= 2, $"the arrow looks as before ({arrowNew} vs {arrowOld} pixels)");
        File.WriteAllLines(Path.Combine(folder, "report.txt"), lines);
    }

    [DllImport("user32.dll")] private static extern IntPtr LoadCursor(IntPtr hInstance, int name);
}
