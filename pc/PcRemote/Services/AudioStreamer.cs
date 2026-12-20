using Concentus;
using Concentus.Enums;
using NAudio.Wave;

namespace PcRemote.Services;

/// <summary>
/// Sends what this PC plays to a viewer: WASAPI loopback capture → 48 kHz stereo → Opus (20 ms frames, 96 kbit/s).
/// Packet on the frame stream: 'A' ‖ Opus frame. No acks: a late audio packet is simply played late or dropped
/// by the viewer's buffer.
/// </summary>
public sealed class AudioStreamer : IDisposable
{
    private const int Rate = 48000, Channels = 2, FrameSamples = 960; // 20 ms
    private readonly ClientSession _session;
    private readonly WasapiLoopbackCapture _capture;
    private readonly IOpusEncoder _encoder;
    private readonly List<float> _pending = new(FrameSamples * Channels * 4);
    private readonly byte[] _packet = new byte[1 + 4000];
    private double _resamplePos;
    private float _lastL, _lastR;

    public AudioStreamer(ClientSession session)
    {
        _session = session;
        _encoder = OpusCodecFactory.CreateEncoder(Rate, Channels, OpusApplication.OPUS_APPLICATION_AUDIO, null);
        _encoder.Bitrate = 96000;
        _capture = new WasapiLoopbackCapture();
        _capture.DataAvailable += OnData;
        _capture.StartRecording();
        Log.Write($"Sound to {session.DeviceName}: {_capture.WaveFormat}");
    }

    private void OnData(object? sender, WaveInEventArgs e)
    {
        var f = _capture.WaveFormat;
        int ch = f.Channels;
        int frames = e.BytesRecorded / f.BlockAlign;
        if (frames == 0 || ch == 0) return;
        bool isFloat = f.Encoding == WaveFormatEncoding.IeeeFloat || (f.Encoding == WaveFormatEncoding.Extensible && f.BitsPerSample == 32);

        float Sample(int frame, int c)
        {
            int o = frame * f.BlockAlign + c * (f.BitsPerSample / 8);
            return isFloat ? BitConverter.ToSingle(e.Buffer, o)
                : f.BitsPerSample == 16 ? BitConverter.ToInt16(e.Buffer, o) / 32768f
                : f.BitsPerSample == 24 ? ((e.Buffer[o] << 8 | e.Buffer[o + 1] << 16 | e.Buffer[o + 2] << 24) >> 8) / 8388608f
                : BitConverter.ToInt32(e.Buffer, o) / 2147483648f;
        }

        // To 48 kHz stereo (linear interpolation when the device runs at another rate; extra channels dropped).
        double step = f.SampleRate / (double)Rate;
        lock (_pending)
        {
            if (f.SampleRate == Rate)
            {
                for (int i = 0; i < frames; i++)
                {
                    _pending.Add(Sample(i, 0));
                    _pending.Add(ch > 1 ? Sample(i, 1) : Sample(i, 0));
                }
            }
            else
            {
                while (_resamplePos < frames)
                {
                    int i = (int)_resamplePos;
                    double t = _resamplePos - i;
                    float l1 = Sample(i, 0), r1 = ch > 1 ? Sample(i, 1) : l1;
                    float l0 = i == 0 ? _lastL : Sample(i - 1, 0), r0 = i == 0 ? _lastR : (ch > 1 ? Sample(i - 1, 1) : Sample(i - 1, 0));
                    _pending.Add((float)(l0 + (l1 - l0) * t));
                    _pending.Add((float)(r0 + (r1 - r0) * t));
                    _resamplePos += step;
                }
                _resamplePos -= frames;
                _lastL = Sample(frames - 1, 0);
                _lastR = ch > 1 ? Sample(frames - 1, 1) : _lastL;
            }

            var frame = new float[FrameSamples * Channels];
            while (_pending.Count >= frame.Length)
            {
                _pending.CopyTo(0, frame, 0, frame.Length);
                _pending.RemoveRange(0, frame.Length);
                int len = _encoder.Encode(frame, FrameSamples, _packet.AsSpan(1), _packet.Length - 1);
                if (len <= 0) continue;
                _packet[0] = (byte)'A';
                _ = _session.SendBinaryAsync(_packet.AsSpan(0, 1 + len).ToArray());
            }
        }
    }

    public void Dispose()
    {
        try { _capture.StopRecording(); } catch { }
        _capture.Dispose();
    }
}
