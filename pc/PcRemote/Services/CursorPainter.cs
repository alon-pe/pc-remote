using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace PcRemote.Services;

/// <summary>
/// Paints the mouse pointer into a captured picture (1.4.2). Black-and-white pointers, the text I-beam among them,
/// "invert" what's under them: Windows draws them by flipping the screen's colours, which GDI didn't do on our
/// pictures (they came out white: invisible on white pages). Here each of their pixels is black, white, see-through,
/// or "invert": dark over light, light over dark. Colour pointers (arrow, hand…) are drawn by Windows as before.
/// </summary>
public static class CursorPainter
{
    /// <summary>Paints the current pointer onto a 24- or 32-bit picture of [mon] (top-left = the monitor's corner).</summary>
    public static void PaintCurrent(Bitmap bmp, MonitorInfo mon)
    {
        var ci = new CURSORINFO { cbSize = Marshal.SizeOf<CURSORINFO>() };
        if (!GetCursorInfo(ref ci) || ci.flags != CURSOR_SHOWING || ci.hCursor == IntPtr.Zero) return;
        Paint(bmp, ci.hCursor, ci.ptScreenPos.X - mon.X, ci.ptScreenPos.Y - mon.Y);
    }

    /// <summary>Paints [cursor] with its hotspot at (x, y) of [bmp].</summary>
    public static void Paint(Bitmap bmp, IntPtr cursor, int x, int y)
    {
        if (!GetIconInfo(cursor, out var ii)) return;
        try
        {
            x -= ii.xHotspot;
            y -= ii.yHotspot;
            if (x < -256 || y < -256 || x > bmp.Width || y > bmp.Height) return;
            if (ii.hbmColor == IntPtr.Zero && ii.hbmMask != IntPtr.Zero && PaintMonochrome(bmp, ii.hbmMask, x, y)) return;
            using var g = Graphics.FromImage(bmp);
            IntPtr hdc = g.GetHdc();
            try { DrawIconEx(hdc, x, y, cursor, 0, 0, 0, IntPtr.Zero, DI_NORMAL); }
            finally { g.ReleaseHdc(hdc); }
        }
        finally
        {
            if (ii.hbmMask != IntPtr.Zero) DeleteObject(ii.hbmMask);
            if (ii.hbmColor != IntPtr.Zero) DeleteObject(ii.hbmColor);
        }
    }

    /// <summary>A black-and-white pointer: its mask is two 1-bit pictures on top of each other, AND then XOR.</summary>
    private static bool PaintMonochrome(Bitmap bmp, IntPtr mask, int x0, int y0)
    {
        if (GetObject(mask, Marshal.SizeOf<BITMAP>(), out var bm) == 0 || bm.bmBitsPixel != 1 || bm.bmHeight < 2) return false;
        int w = bm.bmWidth, h = bm.bmHeight / 2, rowBytes = bm.bmWidthBytes;
        var bits = new byte[rowBytes * bm.bmHeight];
        if (GetBitmapBits(mask, bits.Length, bits) == 0) return false;
        int bpp = bmp.PixelFormat switch { PixelFormat.Format24bppRgb => 3, PixelFormat.Format32bppRgb or PixelFormat.Format32bppArgb or PixelFormat.Format32bppPArgb => 4, _ => 0 };
        if (bpp == 0) return false;

        // Only the part of the picture under the pointer.
        int left = Math.Max(0, x0), top = Math.Max(0, y0), right = Math.Min(bmp.Width, x0 + w), bottom = Math.Min(bmp.Height, y0 + h);
        if (right <= left || bottom <= top) return true;
        var data = bmp.LockBits(new Rectangle(left, top, right - left, bottom - top), ImageLockMode.ReadWrite, bmp.PixelFormat);
        try
        {
            for (int py = top; py < bottom; py++)
            {
                int my = py - y0;
                for (int px = left; px < right; px++)
                {
                    int mx = px - x0;
                    bool and = Bit(bits, rowBytes, mx, my), xor = Bit(bits, rowBytes, mx, my + h);
                    if (and && !xor) continue; // see-through
                    IntPtr p = data.Scan0 + (py - top) * data.Stride + (px - left) * bpp;
                    byte value;
                    if (!and) value = xor ? (byte)255 : (byte)0; // white / black
                    else
                    {
                        // "Invert": dark over light, light over dark (a plain inversion of mid-grey stays grey).
                        int b = Marshal.ReadByte(p), g = Marshal.ReadByte(p, 1), r = Marshal.ReadByte(p, 2);
                        value = r * 299 + g * 587 + b * 114 >= 128_000 ? (byte)0 : (byte)255;
                    }
                    Marshal.WriteByte(p, value);
                    Marshal.WriteByte(p, 1, value);
                    Marshal.WriteByte(p, 2, value);
                }
            }
        }
        finally { bmp.UnlockBits(data); }
        return true;
    }

    private static bool Bit(byte[] bits, int rowBytes, int x, int y) => (bits[y * rowBytes + (x >> 3)] & (0x80 >> (x & 7))) != 0;

    /// <summary>The way pointers were painted before 1.4.2 (Windows' DrawIconEx through GDI+), for --pointer-test.</summary>
    public static void PaintOldWay(Bitmap bmp, IntPtr cursor, int x, int y)
    {
        if (!GetIconInfo(cursor, out var ii)) return;
        if (ii.hbmMask != IntPtr.Zero) DeleteObject(ii.hbmMask);
        if (ii.hbmColor != IntPtr.Zero) DeleteObject(ii.hbmColor);
        using var g = Graphics.FromImage(bmp);
        IntPtr hdc = g.GetHdc();
        try { DrawIconEx(hdc, x - ii.xHotspot, y - ii.yHotspot, cursor, 0, 0, 0, IntPtr.Zero, DI_NORMAL); }
        finally { g.ReleaseHdc(hdc); }
    }

    private const int CURSOR_SHOWING = 0x0001, DI_NORMAL = 0x0003;

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct CURSORINFO { public int cbSize, flags; public IntPtr hCursor; public POINT ptScreenPos; }
    [StructLayout(LayoutKind.Sequential)] private struct ICONINFO { public bool fIcon; public int xHotspot, yHotspot; public IntPtr hbmMask, hbmColor; }
    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAP { public int bmType, bmWidth, bmHeight, bmWidthBytes; public ushort bmPlanes, bmBitsPixel; public IntPtr bmBits; }

    [DllImport("user32.dll")] private static extern bool GetCursorInfo(ref CURSORINFO pci);
    [DllImport("user32.dll")] private static extern bool GetIconInfo(IntPtr hIcon, out ICONINFO piconinfo);
    [DllImport("user32.dll")] private static extern bool DrawIconEx(IntPtr hdc, int x, int y, IntPtr hIcon, int cx, int cy, int step, IntPtr brush, int flags);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr hObject);
    [DllImport("gdi32.dll")] private static extern int GetObject(IntPtr h, int size, out BITMAP bm);
    [DllImport("gdi32.dll")] private static extern int GetBitmapBits(IntPtr h, int size, byte[] bits);
}
