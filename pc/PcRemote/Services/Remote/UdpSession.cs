using System.Threading.Channels;

namespace PcRemote.Services.Remote;

/// <summary>
/// A phone connected over a punched UDP hole (see <see cref="UdpLink"/>). Carries exactly what a Wi-Fi WebSocket
/// does: kind 0 = text (the plaintext "hi" / "challenge" before encryption), kind 1 = binary 'E' ‖ stream ‖ sealed blob.
/// </summary>
internal sealed class UdpSession : ClientSession
{
    private readonly UdpLink _link;
    private readonly RemoteHost _host;
    private readonly object _sendGate = new();
    private readonly Channel<(byte Kind, byte[] Data)> _inbox = Channel.CreateUnbounded<(byte, byte[])>(new() { SingleReader = true });

    public UdpSession(UdpLink link, RemoteHost host)
    {
        _link = link;
        _host = host;
        IsRemote = RemoteAccess.IsRemoteAddress(link.Remote.Address);
        link.Received += (kind, data) => _inbox.Writer.TryWrite((kind, data));
        link.Closed += () => { _inbox.Writer.TryComplete(); host.Unregister(this); };
    }

    public override string Transport => "Internet";
    public override string Address => _link.Remote.ToString();
    public override bool SupportsScreen => true;

    public void Start()
    {
        _host.Register(this);
        _link.Start();
        _ = Task.Run(ProcessLoop);
    }

    /// <summary>One message at a time, in order (like the WebSocket receive loop).</summary>
    private async Task ProcessLoop()
    {
        await foreach (var (kind, data) in _inbox.Reader.ReadAllAsync())
        {
            try
            {
                if (Secure is { } sec)
                {
                    if (kind == 1 && data.Length > 2 && data[0] == 0x45)
                    {
                        var pt = sec.Open(data[1], data.AsSpan(2));
                        if (pt != null && data[1] == SecureChannel.JsonStream) await _host.HandleAsync(this, pt);
                        else if (pt != null && data[1] == SecureChannel.FrameStream) _host.HandleFrame(this, pt); // View phone
                        else if (sec.TooManyBad) { Log.Write($"{DeviceName} sent 3 messages in a row that couldn't be decrypted; disconnected"); Close(); return; }
                    }
                }
                else if (kind == 0)
                {
                    await _host.HandleAsync(this, data); // only the plaintext "hi" before encryption
                }
            }
            catch (Exception ex) { Log.Write($"Internet (UDP): {ex.Message}"); }
        }
    }

    public override Task SendJsonAsync(object message) => Send(Serialize(message), SecureChannel.JsonStream);
    public override Task SendBinaryAsync(byte[] data) => Send(data, SecureChannel.FrameStream);

    private Task Send(byte[] data, byte stream)
    {
        lock (_sendGate) // seal and queue in the same order (the counters must go out in order)
        {
            if (_link.IsClosed) return Task.CompletedTask;
            if (Secure is { } sec)
            {
                byte[] blob = sec.Seal(stream, data);
                var msg = new byte[blob.Length + 2];
                msg[0] = 0x45; msg[1] = stream;
                blob.CopyTo(msg, 2);
                _link.Send(1, msg);
            }
            else if (stream == SecureChannel.JsonStream)
            {
                _link.Send(0, data);
            }
        }
        return Task.CompletedTask;
    }

    public override void Close()
    {
        StreamCts?.Cancel();
        _ = Task.Run(async () =>
        {
            await Task.Delay(300); // let a last message ("kicked", "denied") go out
            _link.Dispose();
        });
    }
}
