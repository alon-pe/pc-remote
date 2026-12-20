using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

// Draws the PC Remote icons (chosen 2026-11-15): phone "S1 soft touchpad", PC "P1 dot on screen".
// Designed on a 100-unit grid. Usage: IconGen <repo root> <preview folder>
static class Program
{
    static readonly Color Bg = Color.FromRgb(0xE8, 0xF0, 0xFE);
    static readonly Color Ink = Color.FromRgb(0x3B, 0x6F, 0xD8);

    [STAThread]
    static void Main(string[] args)
    {
        string repo = args[0], preview = args[1];
        Directory.CreateDirectory(preview);

        // ---- PC: multi-size .ico (window, taskbar, tray, installer, favicon) and a 256 px PNG
        int[] icoSizes = [16, 20, 24, 32, 40, 48, 64, 128, 256];
        var frames = icoSizes.Select(s => (s, Png(Render(s, dc => Pc(dc, s, rounded: true))))).ToList();
        WriteIco(Path.Combine(repo, @"pc\PcRemote\Assets\PcRemote.ico"), frames);
        File.WriteAllBytes(Path.Combine(repo, @"pc\PcRemote\Assets\PcRemote-256.png"), frames.Last().Item2);
        foreach (var (s, png) in frames) File.WriteAllBytes(Path.Combine(preview, $"pc-{s}.png"), png);

        // ---- Phone: legacy launcher icons (before Android 8) and adaptive icon layers (Android 8+)
        string res = Path.Combine(repo, @"mobile\android\app\src\main\res");
        var dens = new (string dir, double k)[] { ("mdpi", 1), ("hdpi", 1.5), ("xhdpi", 2), ("xxhdpi", 3), ("xxxhdpi", 4) };
        foreach (var (dir, k) in dens)
        {
            int legacy = (int)(48 * k), adaptive = (int)(108 * k);
            string d = Path.Combine(res, "mipmap-" + dir);
            Directory.CreateDirectory(d);
            File.WriteAllBytes(Path.Combine(d, "ic_launcher.png"), Png(Render(legacy, dc => Phone(dc, legacy, full: false))));
            File.WriteAllBytes(Path.Combine(d, "ic_launcher_foreground.png"), Png(Render(adaptive, dc => PhoneForeground(dc, adaptive, Ink))));
            File.WriteAllBytes(Path.Combine(d, "ic_launcher_monochrome.png"), Png(Render(adaptive, dc => PhoneForeground(dc, adaptive, Colors.White))));
        }
        File.WriteAllBytes(Path.Combine(preview, "phone-192.png"), Png(Render(192, dc => Phone(dc, 192, full: false))));
        // What a round launcher shows: background + foreground, cut to a circle (72 of 108 dp visible).
        File.WriteAllBytes(Path.Combine(preview, "phone-round-preview.png"), Png(Render(432, dc =>
        {
            dc.PushClip(new EllipseGeometry(new Point(216, 216), 144, 144));
            dc.DrawRectangle(new SolidColorBrush(Bg), null, new Rect(0, 0, 432, 432));
            PhoneForeground(dc, 432, Ink);
            dc.Pop();
        })));
        Console.WriteLine("icons written");
    }

    // Thicker lines and a bigger dot at small sizes, so 16-32 px stay readable.
    static double Stroke(int px) => px <= 16 ? 9 : px <= 20 ? 8 : px <= 24 ? 7.5 : px <= 32 ? 6.5 : px <= 48 ? 5.5 : 5;
    static double DotR(int px) => px <= 24 ? 9 : px <= 32 ? 8 : 7;

    static Pen P(Color c, double w) => new(new SolidColorBrush(c), w) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };

    /// <summary>P1: a monitor with a stand and the touchpad's dot on its screen.</summary>
    static void Pc(DrawingContext dc, int px, bool rounded)
    {
        double k = px / 100.0, sw = Stroke(px);
        dc.PushTransform(new ScaleTransform(k, k));
        dc.DrawRoundedRectangle(new SolidColorBrush(Bg), null, new Rect(0, 0, 100, 100), rounded ? 26 : 0, rounded ? 26 : 0);
        dc.DrawRoundedRectangle(null, P(Ink, sw), new Rect(14, 20, 72, 50), 12, 12);
        dc.DrawLine(P(Ink, sw), new Point(50, 70), new Point(50, 79));
        dc.DrawLine(P(Ink, sw), new Point(38, 81), new Point(62, 81));
        dc.DrawEllipse(new SolidColorBrush(Ink), null, new Point(56, 44), DotR(px), DotR(px));
        dc.Pop();
    }

    /// <summary>S1: a soft touchpad (rounded pad, one dot, a faint button line).</summary>
    static void Phone(DrawingContext dc, int px, bool full)
    {
        double k = px / 100.0, sw = Stroke(px);
        dc.PushTransform(new ScaleTransform(k, k));
        dc.DrawRoundedRectangle(new SolidColorBrush(Bg), null, new Rect(0, 0, 100, 100), full ? 0 : 26, full ? 0 : 26);
        Motif(dc, Ink, sw, DotR(px));
        dc.Pop();
    }

    static void Motif(DrawingContext dc, Color ink, double sw, double dot)
    {
        dc.DrawRoundedRectangle(null, P(ink, sw), new Rect(20, 20, 60, 48), 14, 14);
        dc.DrawLine(P(Color.FromArgb(115, ink.R, ink.G, ink.B), sw), new Point(30, 78), new Point(70, 78)); // 45 %
        dc.DrawEllipse(new SolidColorBrush(ink), null, new Point(56, 40), dot, dot);
    }

    /// <summary>Adaptive icon foreground (108 dp, transparent): the motif scaled into the 66 dp safe zone, so round,
    /// squircle and square launcher masks never cut it.</summary>
    static void PhoneForeground(DrawingContext dc, int px, Color ink)
    {
        double dp = px / 108.0, unit = 46.0 / 60.0 * dp; // the 60-unit motif becomes 46 dp wide
        dc.PushTransform(new TranslateTransform(54 * dp - 50 * unit, 54 * dp - 50 * unit));
        dc.PushTransform(new ScaleTransform(unit, unit));
        Motif(dc, ink, 5.5, 7);
        dc.Pop();
        dc.Pop();
    }

    static RenderTargetBitmap Render(int px, Action<DrawingContext> draw)
    {
        var dv = new DrawingVisual();
        RenderOptions.SetEdgeMode(dv, EdgeMode.Unspecified);
        using (var dc = dv.RenderOpen()) draw(dc);
        var bmp = new RenderTargetBitmap(px, px, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(dv);
        return bmp;
    }

    static byte[] Png(BitmapSource b)
    {
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(b));
        using var ms = new MemoryStream();
        enc.Save(ms);
        return ms.ToArray();
    }

    /// <summary>A Windows .ico holding PNG frames (Windows Vista and later read these at every size).</summary>
    static void WriteIco(string path, List<(int size, byte[] png)> frames)
    {
        using var w = new BinaryWriter(File.Create(path));
        w.Write((ushort)0); w.Write((ushort)1); w.Write((ushort)frames.Count);
        int offset = 6 + 16 * frames.Count;
        foreach (var (s, png) in frames)
        {
            w.Write((byte)(s >= 256 ? 0 : s)); w.Write((byte)(s >= 256 ? 0 : s));
            w.Write((byte)0); w.Write((byte)0);
            w.Write((ushort)1); w.Write((ushort)32);
            w.Write(png.Length); w.Write(offset);
            offset += png.Length;
        }
        foreach (var (_, png) in frames) w.Write(png);
    }
}
