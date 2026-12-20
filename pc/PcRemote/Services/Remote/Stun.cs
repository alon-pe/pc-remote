using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace PcRemote.Services.Remote;

/// <summary>
/// Minimal STUN client (RFC 5389 Binding request): asks a public server what address this PC's traffic
/// comes from. If that differs from the router's own address, there's a second router or the internet
/// provider shares one address between customers (CGNAT), and an opened port won't be reachable.
/// </summary>
public static class Stun
{
    public static readonly (string Host, int Port)[] Servers = [("stun.l.google.com", 19302), ("stun.cloudflare.com", 3478)];

    public static async Task<IPAddress?> PublicIPv4Async(CancellationToken ct = default)
    {
        foreach (var (host, port) in Servers)
        {
            try
            {
                var addrs = await Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, ct);
                if (addrs.Length == 0) continue;
                using var udp = new UdpClient(AddressFamily.InterNetwork);
                var tx = RandomNumberGenerator.GetBytes(12);
                var req = new byte[20];
                BinaryPrimitives.WriteUInt16BigEndian(req, 0x0001);          // Binding request
                BinaryPrimitives.WriteUInt32BigEndian(req.AsSpan(4), 0x2112A442); // magic cookie
                tx.CopyTo(req, 8);
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    await udp.SendAsync(req, req.Length, new IPEndPoint(addrs[0], port));
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    cts.CancelAfter(1500);
                    try
                    {
                        var r = await udp.ReceiveAsync(cts.Token);
                        var ip = Parse(r.Buffer, tx);
                        if (ip != null) return ip;
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
                }
            }
            catch { }
        }
        return null;
    }

    /// <summary>
    /// Asks a STUN server through <paramref name="socket"/> (UDP, IPv4) which public address and port the router
    /// gave it: the address a phone punches to. Call before anything else reads from the socket.
    /// </summary>
    public static async Task<IPEndPoint?> MappedEndpointAsync(Socket socket, CancellationToken ct = default)
    {
        foreach (var (host, port) in Servers)
        {
            try
            {
                var addrs = await Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, ct);
                if (addrs.Length == 0) continue;
                var tx = RandomNumberGenerator.GetBytes(12);
                var req = new byte[20];
                BinaryPrimitives.WriteUInt16BigEndian(req, 0x0001);
                BinaryPrimitives.WriteUInt32BigEndian(req.AsSpan(4), 0x2112A442);
                tx.CopyTo(req, 8);
                var buf = new byte[512];
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    socket.SendTo(req, new IPEndPoint(addrs[0], port));
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    cts.CancelAfter(800);
                    try
                    {
                        while (true)
                        {
                            var r = await socket.ReceiveFromAsync(buf, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), cts.Token);
                            if (ParseEndpoint(buf.AsSpan(0, r.ReceivedBytes).ToArray(), tx) is { } ep) return ep;
                        }
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
                    catch (SocketException) { }
                }
            }
            catch { }
        }
        return null;
    }

    private static IPAddress? Parse(byte[] b, byte[] tx) => ParseEndpoint(b, tx)?.Address;

    private static IPEndPoint? ParseEndpoint(byte[] b, byte[] tx)
    {
        if (b.Length < 20 || BinaryPrimitives.ReadUInt16BigEndian(b) != 0x0101) return null; // Binding success
        if (!b.AsSpan(8, 12).SequenceEqual(tx)) return null;
        int len = BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(2));
        int o = 20;
        while (o + 4 <= 20 + len && o + 4 <= b.Length)
        {
            int type = BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(o));
            int alen = BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(o + 2));
            int v = o + 4;
            if ((type == 0x0020 || type == 0x0001) && alen >= 8 && b[v + 1] == 0x01) // (XOR-)MAPPED-ADDRESS, IPv4
            {
                int port = BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(v + 2));
                var ip = b.AsSpan(v + 4, 4).ToArray();
                if (type == 0x0020) { port ^= 0x2112; ip[0] ^= 0x21; ip[1] ^= 0x12; ip[2] ^= 0xA4; ip[3] ^= 0x42; }
                return new IPEndPoint(new IPAddress(ip), port);
            }
            o = v + ((alen + 3) & ~3);
        }
        return null;
    }
}
