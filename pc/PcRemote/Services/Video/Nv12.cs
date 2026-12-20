using System.Runtime.InteropServices;

namespace PcRemote.Services.Video;

/// <summary>BGRA → NV12 (what H.264 encoders take), scaling down on the way. BT.601 limited range.</summary>
public static class Nv12
{
    /// <summary>Output size for a screen shrunk to at most <paramref name="maxWidth"/> wide; both sides even.</summary>
    public static (int W, int H) FitSize(int srcW, int srcH, int maxWidth)
    {
        double s = maxWidth > 0 && srcW > maxWidth ? maxWidth / (double)srcW : 1;
        int w = (int)Math.Round(srcW * s) & ~1, h = (int)Math.Round(srcH * s) & ~1;
        return (Math.Max(w, 2), Math.Max(h, 2));
    }

    public static unsafe void Convert(byte[] bgra, int srcW, int srcH, int srcStride, byte[] nv12, int dstW, int dstH)
    {
        var hs = GCHandle.Alloc(bgra, GCHandleType.Pinned);
        var hd = GCHandle.Alloc(nv12, GCHandleType.Pinned);
        try
        {
            byte* src = (byte*)hs.AddrOfPinnedObject();
            byte* dst = (byte*)hd.AddrOfPinnedObject();
            // Source position (16.16 fixed point) of each output column / row.
            var xs = new int[dstW];
            for (int x = 0; x < dstW; x++) xs[x] = (int)((long)x * srcW * 65536 / dstW);
            bool scaled = dstW != srcW || dstH != srcH;
            int sw = srcW, sh = srcH, stride = srcStride, ow = dstW, oh = dstH;

            Parallel.For(0, dstH / 2, yy =>
            {
                byte* uvRow = dst + ow * oh + yy * ow;
                for (int dy = 0; dy < 2; dy++)
                {
                    int y = yy * 2 + dy;
                    int sy = (int)((long)y * sh / oh);
                    byte* row = src + sy * stride;
                    byte* row2 = src + Math.Min(sy + 1, sh - 1) * stride;
                    byte* yRow = dst + y * ow;
                    for (int x = 0; x < ow; x++)
                    {
                        int sx = xs[x] >> 16;
                        int r, g, b;
                        if (scaled)
                        {
                            // 2×2 average: smooth enough for text when shrinking.
                            int sx2 = Math.Min(sx + 1, sw - 1) * 4, s1 = sx * 4;
                            b = (row[s1] + row[sx2] + row2[s1] + row2[sx2]) >> 2;
                            g = (row[s1 + 1] + row[sx2 + 1] + row2[s1 + 1] + row2[sx2 + 1]) >> 2;
                            r = (row[s1 + 2] + row[sx2 + 2] + row2[s1 + 2] + row2[sx2 + 2]) >> 2;
                        }
                        else { b = row[sx * 4]; g = row[sx * 4 + 1]; r = row[sx * 4 + 2]; }
                        yRow[x] = (byte)(((66 * r + 129 * g + 25 * b + 128) >> 8) + 16);
                        if (dy == 0 && (x & 1) == 0)
                        {
                            uvRow[x] = (byte)(((-38 * r - 74 * g + 112 * b + 128) >> 8) + 128);
                            uvRow[x + 1] = (byte)(((112 * r - 94 * g - 18 * b + 128) >> 8) + 128);
                        }
                    }
                }
            });
        }
        finally { hs.Free(); hd.Free(); }
    }
}
