using Concentus;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace PcRemote.Viewer;

/// <summary>Plays the other PC's sound ('A' ‖ Opus packets, 48 kHz stereo) with a short buffer.</summary>
public sealed class AudioPlayer : IDisposable
{
    private readonly IOpusDecoder _decoder = OpusCodecFactory.CreateDecoder(48000, 2, null);
    private readonly BufferedWaveProvider _buffer;
    private readonly WasapiOut _out;
    private readonly float[] _pcm = new float[5760 * 2]; // up to 120 ms
    private readonly byte[] _bytes = new byte[5760 * 2 * 4];

    public AudioPlayer()
    {
        _buffer = new BufferedWaveProvider(WaveFormat.CreateIeeeFloatWaveFormat(48000, 2))
        {
            BufferDuration = TimeSpan.FromSeconds(1),
            DiscardOnBufferOverflow = true,
        };
        _out = new WasapiOut(AudioClientShareMode.Shared, true, 60);
        _out.Init(_buffer);
        _out.Play();
    }

    /// <summary>One packet from the other PC (starting with 'A').</summary>
    public void Add(byte[] packet)
    {
        int samples;
        try { samples = _decoder.Decode(packet.AsSpan(1), _pcm, 5760, false); }
        catch { return; }
        if (samples <= 0) return;
        // More than ~250 ms waiting (e.g. after a hiccup): drop it so sound stays in step with the picture.
        if (_buffer.BufferedDuration > TimeSpan.FromMilliseconds(250)) _buffer.ClearBuffer();
        Buffer.BlockCopy(_pcm, 0, _bytes, 0, samples * 2 * 4);
        _buffer.AddSamples(_bytes, 0, samples * 2 * 4);
    }

    public void Dispose()
    {
        try { _out.Stop(); } catch { }
        _out.Dispose();
    }
}
