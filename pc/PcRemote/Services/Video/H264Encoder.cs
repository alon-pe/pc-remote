using System.Runtime.InteropServices;
using Vortice.MediaFoundation;

namespace PcRemote.Services.Video;

/// <summary>
/// H.264 encoder from Windows' Media Foundation: the graphics chip's hardware encoder when there is one
/// (Intel Quick Sync, NVIDIA NVENC, AMD AMF — all "async" MFTs), else Microsoft's software encoder.
/// Low-latency mode, one NV12 frame in → one Annex-B access unit (start codes, SPS/PPS before keyframes) out.
/// Not thread-safe: use from one thread.
/// </summary>
public sealed class H264Encoder : IDisposable
{
    public int Width { get; }
    public int Height { get; }
    public string Name { get; }
    public bool Hardware { get; }

    private readonly IMFTransform _mft;
    private readonly IMFMediaEventGenerator? _events; // hardware (async) encoders only
    private readonly ICodecAPI? _codec;
    private readonly int _fps;
    private bool _needInput;        // async: the encoder already asked for a frame we haven't given yet
    private long _frameNo;
    private bool _forceKey = true;

    static H264Encoder() => MediaFactory.MFStartup(false);

    /// <summary>Creates an encoder; tries hardware first unless <paramref name="allowHardware"/> is false.</summary>
    public static H264Encoder Create(int width, int height, int fps, int bitrate, bool allowHardware = true)
    {
        if (allowHardware)
        {
            try { return new H264Encoder(width, height, fps, bitrate, hardware: true); }
            catch (Exception ex) { Log.Write($"Video: hardware H.264 encoder unavailable ({ex.Message}); using software"); }
        }
        return new H264Encoder(width, height, fps, bitrate, hardware: false);
    }

    private H264Encoder(int width, int height, int fps, int bitrate, bool hardware)
    {
        Width = width; Height = height; _fps = Math.Max(fps, 1); Hardware = hardware;
        var outInfo = new RegisterTypeInfo { GuidMajorType = G.Video, GuidSubtype = G.H264 };
        uint flags = hardware ? 0x4u | 0x40u : 0x1u | 0x40u; // HARDWARE | SORTANDFILTER  /  SYNCMFT | SORTANDFILTER
        using var list = MediaFactory.MFTEnumEx(G.EncoderCategory, flags, null, outInfo);
        var act = list.FirstOrDefault() ?? throw new NotSupportedException("no H.264 encoder");
        Name = act.GetString(G.FriendlyName);
        _mft = act.ActivateObject<IMFTransform>();
        try
        {
            if (hardware) _mft.Attributes.Set(G.AsyncUnlock, 1u);
            _mft.Attributes.Set(G.LowLatency, 1u);
            try { _codec = (ICodecAPI)Marshal.GetObjectForIUnknown(_mft.NativePointer); } catch { _codec = null; }
            SetCodec(G.CodecLowLatency, 1);
            SetCodec(G.CodecGopSize, (uint)(_fps * 10)); // a full picture every ~10 s heals any glitch
            SetCodec(G.CodecRateControl, 0);            // CBR: steady bandwidth
            SetCodec(G.CodecBFrames, 0);                // 1.5.1: no B-frames (each waits for a later picture: delay)

            var o = MediaFactory.MFCreateMediaType();
            o.Set(G.MajorType, G.Video); o.Set(G.Subtype, G.H264);
            o.Set(G.AvgBitrate, (uint)bitrate); o.Set(G.Interlace, 2u);
            o.Set(G.Profile, 77u); // Main profile: every phone decodes it in hardware
            MediaFactory.MFSetAttributeSize(o, G.FrameSize, (uint)width, (uint)height);
            MediaFactory.MFSetAttributeRatio(o, G.FrameRate, (uint)_fps, 1);
            MediaFactory.MFSetAttributeRatio(o, G.PixelAspect, 1, 1);
            _mft.SetOutputType(0, o, 0);

            var i = MediaFactory.MFCreateMediaType();
            i.Set(G.MajorType, G.Video); i.Set(G.Subtype, G.NV12); i.Set(G.Interlace, 2u);
            MediaFactory.MFSetAttributeSize(i, G.FrameSize, (uint)width, (uint)height);
            MediaFactory.MFSetAttributeRatio(i, G.FrameRate, (uint)_fps, 1);
            MediaFactory.MFSetAttributeRatio(i, G.PixelAspect, 1, 1);
            _mft.SetInputType(0, i, 0);

            if (hardware) _events = _mft.QueryInterface<IMFMediaEventGenerator>();
            _mft.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, UIntPtr.Zero);
            _mft.ProcessMessage(TMessageType.MessageNotifyStartOfStream, UIntPtr.Zero);
        }
        catch
        {
            _mft.Dispose();
            throw;
        }
    }

    /// <summary>The next frame comes out as a keyframe (e.g. the phone lost a packet or just joined).</summary>
    public void RequestKeyframe() => _forceKey = true;

    /// <summary>
    /// Encodes one NV12 frame (Width × Height). Returns the access units that came out, usually exactly one;
    /// none while a hardware encoder is still filling its pipeline.
    /// </summary>
    public List<(byte[] Data, bool Key)> Encode(byte[] nv12)
    {
        var outputs = new List<(byte[], bool)>();
        if (_forceKey) { _forceKey = false; SetCodec(G.CodecForceKeyFrame, 1); }

        if (_events == null)
        {
            Feed(nv12);
            while (TryDrain(outputs)) { }
            return outputs;
        }

        // Async (hardware) encoder: it tells us when it wants input and when output is ready.
        bool fed = false;
        if (_needInput) { Feed(nv12); fed = true; _needInput = false; }
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (DateTime.UtcNow < deadline)
        {
            using var ev = _events.GetEvent(0);
            switch ((int)ev.EventType)
            {
                case 601: // METransformNeedInput
                    if (!fed) { Feed(nv12); fed = true; }
                    else { _needInput = true; return outputs; } // ready for the next frame: done for now
                    break;
                case 602: // METransformHaveOutput
                    TryDrain(outputs);
                    if (fed && outputs.Count > 0 && _needInput) return outputs;
                    if (fed && outputs.Count > 0) return outputs;
                    break;
            }
        }
        throw new TimeoutException("the H.264 encoder stopped responding");
    }

    private void Feed(byte[] nv12)
    {
        var buf = MediaFactory.MFCreateMemoryBuffer(nv12.Length);
        buf.Lock(out var p, out _, out _);
        Marshal.Copy(nv12, 0, p, nv12.Length);
        buf.Unlock();
        buf.CurrentLength = nv12.Length;
        using var s = MediaFactory.MFCreateSample();
        s.AddBuffer(buf);
        buf.Dispose();
        long dur = 10_000_000L / _fps;
        s.SampleTime = _frameNo++ * dur;
        s.SampleDuration = dur;
        _mft.ProcessInput(0, s, 0);
    }

    private bool TryDrain(List<(byte[], bool)> outputs)
    {
        var info = _mft.GetOutputStreamInfo(0);
        bool provides = (info.Flags & 0x100) != 0; // MFT_OUTPUT_STREAM_PROVIDES_SAMPLES (hardware encoders)
        var odb = new OutputDataBuffer { StreamID = 0 };
        if (!provides)
        {
            var s = MediaFactory.MFCreateSample();
            using var b = MediaFactory.MFCreateMemoryBuffer(Math.Max(info.Size, Width * Height));
            s.AddBuffer(b);
            odb.Sample = s;
        }
        var r = _mft.ProcessOutput(0, 1, ref odb, out _);
        try
        {
            if (r.Code == unchecked((int)0xC00D6D72)) return false; // MF_E_TRANSFORM_NEED_MORE_INPUT
            if (r.Code == unchecked((int)0xC00D6D61))               // MF_E_TRANSFORM_STREAM_CHANGE
            {
                _mft.SetOutputType(0, _mft.GetOutputAvailableType(0, 0), 0);
                return true;
            }
            r.CheckError();
            using var b = odb.Sample.ConvertToContiguousBuffer();
            b.Lock(out var p, out _, out var len);
            var data = new byte[len];
            Marshal.Copy(p, data, 0, len);
            b.Unlock();
            outputs.Add((data, ContainsIdr(data)));
            return true;
        }
        finally
        {
            odb.Sample?.Dispose();
            odb.Events?.Dispose();
        }
    }

    /// <summary>True if this access unit has an IDR slice (NAL type 5): the phone can start decoding here.</summary>
    public static bool ContainsIdr(byte[] au)
    {
        for (int i = 0; i + 3 < au.Length; i++)
        {
            if (au[i] == 0 && au[i + 1] == 0 && (au[i + 2] == 1 || (au[i + 2] == 0 && i + 4 < au.Length && au[i + 3] == 1)))
            {
                int h = au[i + 2] == 1 ? i + 3 : i + 4;
                if (h < au.Length && (au[h] & 0x1F) == 5) return true;
                i = h - 1;
            }
        }
        return false;
    }

    private void SetCodec(Guid key, uint value)
    {
        if (_codec == null) return;
        try
        {
            var v = new PropVariant { vt = 19, uintVal = value }; // VT_UI4
            _codec.SetValue(ref key, ref v);
        }
        catch { /* not every encoder supports every setting */ }
    }

    public void Dispose()
    {
        try { _mft.ProcessMessage(TMessageType.MessageNotifyEndOfStream, UIntPtr.Zero); } catch { }
        if (_codec != null) try { Marshal.ReleaseComObject(_codec); } catch { }
        _events?.Dispose();
        _mft.Dispose();
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public uint uintVal;
    }

    [ComImport, Guid("901db4c7-31ce-41a2-85dc-8fa0bf41b8da"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICodecAPI
    {
        void IsSupported(); void IsModifiable(); void GetParameterRange(); void GetParameterValues();
        void GetDefaultValue(); void GetValue();
        void SetValue(ref Guid api, ref PropVariant value);
    }

    private static class G
    {
        public static readonly Guid MajorType = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
        public static readonly Guid Subtype = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
        public static readonly Guid FrameSize = new("1652c33d-d6b2-4012-b834-72030849a37d");
        public static readonly Guid FrameRate = new("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
        public static readonly Guid AvgBitrate = new("20332624-fb0d-4d9e-bd0d-cbf6786c102e");
        public static readonly Guid Interlace = new("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");
        public static readonly Guid PixelAspect = new("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6");
        public static readonly Guid Profile = new("ad76a80b-2d5c-4e0b-b375-64e520137036");
        public static readonly Guid AsyncUnlock = new("e5666d6b-3422-4eb6-a421-da7db1f8e207");
        public static readonly Guid LowLatency = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");
        public static readonly Guid Video = new("73646976-0000-0010-8000-00AA00389B71");
        public static readonly Guid H264 = new("34363248-0000-0010-8000-00AA00389B71");
        public static readonly Guid NV12 = new("3231564E-0000-0010-8000-00AA00389B71");
        public static readonly Guid EncoderCategory = new("f79eac7d-e545-4387-bdee-d647d7bde42a");
        public static readonly Guid FriendlyName = new("314ffbae-5b41-4c95-9c19-4e7d586face3");
        public static readonly Guid CodecLowLatency = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");
        public static readonly Guid CodecForceKeyFrame = new("398c1b98-8353-475a-9ef2-8f265d260345");
        public static readonly Guid CodecGopSize = new("95f31b26-95a4-41aa-9303-246a7fc6eef1");
        public static readonly Guid CodecBFrames = new("8d390aac-dc5c-4200-b57f-814d04babab2"); // AVEncMPVDefaultBPictureCount
        public static readonly Guid CodecRateControl = new("1c0608e9-370c-4710-8a58-cb6181c42423");
    }
}
