using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;

namespace PcRemote.Services;

/// <summary>
/// Finds which parts of the screen changed since the last picture, so a slow link (Bluetooth) only has to
/// carry those. The picture is split into square tiles; changed tiles that touch are merged into rectangles.
/// </summary>
public sealed class TileDiff(int tile = 64)
{
    private ulong[]? _hashes;
    private int _w, _h;

    /// <summary>
    /// Rectangles that changed (in picture pixels), an empty list if nothing changed, or null when a whole
    /// new picture should be sent instead (first picture, size changed, or most of it changed).
    /// </summary>
    public List<Rectangle>? Changed(Bitmap bmp)
    {
        int cols = (bmp.Width + tile - 1) / tile, rows = (bmp.Height + tile - 1) / tile;
        var hashes = HashTiles(bmp, cols, rows);
        bool first = _hashes == null || _w != bmp.Width || _h != bmp.Height;
        var old = _hashes;
        _hashes = hashes; _w = bmp.Width; _h = bmp.Height;
        if (first) return null;

        var changed = new bool[cols * rows];
        int count = 0;
        for (int i = 0; i < changed.Length; i++)
            if (hashes[i] != old![i]) { changed[i] = true; count++; }
        if (count == 0) return [];
        if (count > changed.Length / 2) return null;

        // Merge touching changed tiles (flood fill) into bounding rectangles.
        var rects = new List<Rectangle>();
        var seen = new bool[changed.Length];
        var stack = new Stack<int>();
        for (int start = 0; start < changed.Length; start++)
        {
            if (!changed[start] || seen[start]) continue;
            int minC = int.MaxValue, minR = int.MaxValue, maxC = -1, maxR = -1;
            stack.Push(start); seen[start] = true;
            while (stack.Count > 0)
            {
                int i = stack.Pop(), c = i % cols, r = i / cols;
                minC = Math.Min(minC, c); maxC = Math.Max(maxC, c); minR = Math.Min(minR, r); maxR = Math.Max(maxR, r);
                foreach (var (dc, dr) in new[] { (1, 0), (-1, 0), (0, 1), (0, -1) })
                {
                    int nc = c + dc, nr = r + dr;
                    if (nc < 0 || nr < 0 || nc >= cols || nr >= rows) continue;
                    int n = nr * cols + nc;
                    if (changed[n] && !seen[n]) { seen[n] = true; stack.Push(n); }
                }
            }
            int x = minC * tile, y = minR * tile;
            rects.Add(new Rectangle(x, y, Math.Min(bmp.Width, (maxC + 1) * tile) - x, Math.Min(bmp.Height, (maxR + 1) * tile) - y));
        }
        // Too many separate bits: one full picture is simpler and about as small.
        return rects.Count > 8 ? null : rects;
    }

    /// <summary>Forget the last picture: the next call returns null (send it whole).</summary>
    public void Reset() => _hashes = null;

    private ulong[] HashTiles(Bitmap bmp, int cols, int rows)
    {
        var hashes = new ulong[cols * rows];
        var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        try
        {
            var line = new byte[bmp.Width * 3];
            for (int y = 0; y < bmp.Height; y++)
            {
                Marshal.Copy(data.Scan0 + y * data.Stride, line, 0, line.Length);
                int row = y / tile;
                for (int c = 0; c < cols; c++)
                {
                    int from = c * tile * 3, to = Math.Min(line.Length, (c + 1) * tile * 3);
                    ref ulong h = ref hashes[row * cols + c];
                    if (h == 0) h = 1469598103934665603UL;
                    for (int i = from; i < to; i++) h = (h ^ line[i]) * 1099511628211UL; // FNV-1a
                }
            }
        }
        finally { bmp.UnlockBits(data); }
        return hashes;
    }

    /// <summary>
    /// Packs changed areas as one message: 'T' (0x54) ‖ count (u16 BE) ‖ for each:
    /// x, y, w, h (u16 BE, picture pixels) ‖ JPEG length (u32 BE) ‖ JPEG.
    /// A whole picture is a plain JPEG (starts with FF D8), so the phone can tell them apart.
    /// </summary>
    public static byte[] PackTiles(Bitmap bmp, List<Rectangle> rects, int quality)
    {
        using var ms = new MemoryStream();
        ms.WriteByte(0x54);
        WriteU16(ms, rects.Count);
        foreach (var r in rects)
        {
            using var crop = bmp.Clone(r, PixelFormat.Format24bppRgb);
            byte[] jpeg = ScreenCapture.EncodeJpeg(crop, quality);
            WriteU16(ms, r.X); WriteU16(ms, r.Y); WriteU16(ms, r.Width); WriteU16(ms, r.Height);
            ms.WriteByte((byte)(jpeg.Length >> 24)); ms.WriteByte((byte)(jpeg.Length >> 16));
            ms.WriteByte((byte)(jpeg.Length >> 8)); ms.WriteByte((byte)jpeg.Length);
            ms.Write(jpeg);
        }
        return ms.ToArray();
    }

    private static void WriteU16(Stream s, int v) { s.WriteByte((byte)(v >> 8)); s.WriteByte((byte)v); }
}
