using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace PcRemote.Services;

/// <summary>
/// Lets phones find this PC on the local network: they broadcast "PCREMOTE_DISCOVER" to UDP
/// <see cref="AppSettings.DiscoveryPort"/> and we answer with our name and WebSocket port.
/// </summary>
public sealed class DiscoveryService(RemoteHost host)
{
    private const string Request = "PCREMOTE_DISCOVER";
    private UdpClient? _udp;
    private CancellationTokenSource? _cts;

    public string? Error { get; private set; }

    public void Start()
    {
        try
        {
            _udp = new UdpClient(AddressFamily.InterNetwork);
            _udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _udp.Client.Bind(new IPEndPoint(IPAddress.Any, AppSettings.DiscoveryPort));
            _udp.EnableBroadcast = true;
            _cts = new CancellationTokenSource();
            _ = Task.Run(() => Loop(_cts.Token));
        }
        catch (Exception ex)
        {
            Error = ex.Message;
        }
    }

    private async Task Loop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _udp != null)
        {
            try
            {
                var r = await _udp.ReceiveAsync(ct);
                if (!Encoding.UTF8.GetString(r.Buffer).StartsWith(Request)) continue;

                var reply = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    t = "pc",
                    v = RemoteHost.ProtocolVersion,
                    name = host.Settings.PcName,
                    id = host.Settings.DeviceId,
                    port = host.Settings.Port,
                    pw = host.Settings.HasPassword,
                });
                await _udp.SendAsync(reply, r.RemoteEndPoint, ct);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch { /* ignore malformed packets / transient socket errors */ }
        }
    }

    public void Stop()
    {
        _cts?.Cancel();
        _udp?.Dispose();
        _udp = null;
    }
}
