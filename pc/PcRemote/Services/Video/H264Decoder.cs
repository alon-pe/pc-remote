using System.Runtime.InteropServices;
using Vortice.MediaFoundation;

namespace PcRemote.Services.Video;

/// <summary>
/// Windows' H.264 decoder (Media Foundation), low-latency mode: one access unit in → its picture out right away
/// (no reordering delay). Produces NV12; <see cref="ToBgra"/> converts for display. Use from one thread.
/// </summary>
public sealed class H264Decoder : IDisposable
{
    private readonly IMFTransform _mft;
    private int _outW, _outH, _stride;
    private long _time;

    static H264Decoder() => MediaFactory.MFStartup(false);

    public H264Decoder()
    {
        var info = new RegisterTypeInfo { GuidMajorType = G.Video, GuidSubtype = G.H264 };
        using var list = MediaFactory.MFTEnumEx(G.DecoderCategory, 0x1u | 0x40u, info, null); // SYNCMFT | SORTANDFILTER
        _mft = (list.FirstOrDefault() ?? throw new NotSupportedException("no H.264 decoder")).ActivateObject<IMFTransform>();
        try { _mft.Attributes.Set(G.LowLatency, 1u); } catch { }
        var i = MediaFactory.MFCreateMediaType();
        i.Set(G.MajorType, G.Video);
        i.Set(G.Subtype, G.H264);
        _mft.SetInputType(0, i, 0);
        PickNv12Output();
        _mft.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, UIntPtr.Zero);
    }

    private void PickNv12Output()
    {
        for (int k = 0; ; k++)
        {
            var t = _mft.GetOutputAvailableType(0, k);
            if (t.GetGUID(G.Subtype) != G.NV12) continue;
            _mft.SetOutputType(0, t, 0);
            MediaFactory.MFGetAttributeSize(t, G.FrameSize, out uint w, out uint h);
            _outW = (int)w; _outH = (int)h;
            _stride = t.GetUInt32(G.DefaultStride, out uint st).Success ? (int)st : _outW;
            if (_stride <= 0) _stride = _outW;
            return;
        }
    }

    /// <summary>Decodes one access unit; returns the newest picture it produced, or null (needs more data / a keyframe).</summary>
    public Nv12Frame? Decode(byte[] au, int offset, int count)
    {
        using (var buf = MediaFactory.MFCreateMemoryBuffer(count))
        {
            buf.Lock(out var p, out _, out _);
            Marshal.Copy(au, offset, p, count);
            buf.Unlock();
            buf.CurrentLength = count;
            using var s = MediaFactory.MFCreateSample();
            s.AddBuffer(buf);
            s.SampleTime = _time;
            s.SampleDuration = 333_333;
            _time += 333_333;
            try { _mft.ProcessInput(0, s, 0); }
            catch { /* not accepting: drain below, the next packet goes in */ }
        }
        Nv12Frame? last = null;
        while (TryOutput(out var f)) last = f ?? last;
        return last;
    }

    private bool TryOutput(out Nv12Frame? frame)
    {
        frame = null;
        var info = _mft.GetOutputStreamInfo(0);
        using var s = MediaFactory.MFCreateSample();
        using (var b = MediaFactory.MFCreateMemoryBuffer(Math.Max(info.Size, Math.Max(_stride, 16) * Math.Max(_outH, 16) * 3 / 2)))
            s.AddBuffer(b);
        var odb = new OutputDataBuffer { StreamID = 0, Sample = s };
        var r = _mft.ProcessOutput(0, 1, ref odb, out _);
        odb.Events?.Dispose();
        if (r.Code == unchecked((int)0xC00D6D72)) return false; // needs more input
        if (r.Code == unchecked((int)0xC00D6D61)) { PickNv12Output(); return true; } // size known now
        if (r.Failure) return false;
        using var cb = s.ConvertToContiguousBuffer();
        cb.Lock(out var p, out _, out var len);
        var data = new byte[len];
        Marshal.Copy(p, data, 0, len);
        cb.Unlock();
        frame = new Nv12Frame(data, _outW, _outH, _stride);
        return true;
    }

    public void Dispose() => _mft.Dispose();

    /// <summary>
    /// NV12 → 32-bit BGRA (BT.601 limited range), the visible <paramref name="width"/> × <paramref name="height"/>
    /// part, into <paramref name="dst"/> with <paramref name="dstStride"/> bytes per row.
    /// </summary>
    public static unsafe void ToBgra(Nv12Frame f, int width, int height, IntPtr dst, int dstStride)
    {
        width = Math.Min(width, f.Width);
        height = Math.Min(height, f.Height);
        fixed (byte* src = f.Data)
        {
            byte* srcY = src;
            byte* srcUv = src + f.Stride * f.Height;
            byte* d0 = (byte*)dst;
            int stride = f.Stride, w = width;
            if (f.Stride * f.Height * 3 / 2 > f.Data.Length) return;
            var ys = (IntPtr)srcY; var uvs = (IntPtr)srcUv; var ds = (IntPtr)d0;
            Parallel.For(0, height, y =>
            {
                byte* yRow = (byte*)ys + y * stride;
                byte* uvRow = (byte*)uvs + (y / 2) * stride;
                uint* o = (uint*)((byte*)ds + y * dstStride);
                for (int x = 0; x < w; x++)
                {
                    int Y = (yRow[x] - 16) * 298;
                    int U = uvRow[x & ~1] - 128, V = uvRow[(x & ~1) + 1] - 128;
                    int r = (Y + 409 * V + 128) >> 8, g = (Y - 100 * U - 208 * V + 128) >> 8, b = (Y + 516 * U + 128) >> 8;
                    r = r < 0 ? 0 : r > 255 ? 255 : r; g = g < 0 ? 0 : g > 255 ? 255 : g; b = b < 0 ? 0 : b > 255 ? 255 : b;
                    o[x] = 0xFF000000u | (uint)(r << 16) | (uint)(g << 8) | (uint)b;
                }
            });
        }
    }

    private static class G
    {
        public static readonly Guid MajorType = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
        public static readonly Guid Subtype = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
        public static readonly Guid FrameSize = new("1652c33d-d6b2-4012-b834-72030849a37d");
        public static readonly Guid DefaultStride = new("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
        public static readonly Guid LowLatency = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");
        public static readonly Guid Video = new("73646976-0000-0010-8000-00AA00389B71");
        public static readonly Guid H264 = new("34363248-0000-0010-8000-00AA00389B71");
        public static readonly Guid NV12 = new("3231564E-0000-0010-8000-00AA00389B71");
        public static readonly Guid DecoderCategory = new("d6c02d4b-6833-45b4-971a-05a4b04bab91");
    }
}

/// <summary>One decoded picture: Y plane (Stride × Height) then interleaved UV (Stride × Height/2).</summary>
public sealed record Nv12Frame(byte[] Data, int Width, int Height, int Stride);
