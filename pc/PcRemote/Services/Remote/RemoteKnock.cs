using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace PcRemote.Services.Remote;

/// <summary>
/// The knocking side of internet access, for this PC controlling another one with an invite link (the phone does
/// the same in mobile/lib/remote_link.dart): learn this side's public UDP address, post an encrypted knock to the
/// other PC's meeting-point topic, and wait for its offer.
/// </summary>
public static class RemoteKnock
{
    public sealed record Offer(List<string> WsUrls, List<IPEndPoint> PcUdp, Socket? Socket, uint ConnId, byte[] Tag);

    /// <summary>The "rk" field for auth: HMAC of the challenge nonce with the link's auth key.</summary>
    public static string Proof(string remoteKey, string nonce)
    {
        using var h = new HMACSHA256(RemoteAccess.Derive(RemoteAccess.FromB64Url(remoteKey), "pcremote-auth"));
        return Convert.ToHexString(h.ComputeHash(Encoding.UTF8.GetBytes(nonce))).ToLowerInvariant();
    }

    public static async Task<Offer> KnockAsync(string remoteKey, CancellationToken ct, string meetingPoint = RemoteAccess.DefaultMeetingPoint)
    {
        var rk = RemoteAccess.FromB64Url(remoteKey);
        string url = $"{meetingPoint.TrimEnd('/')}/{RemoteAccess.TopicFor(rk)}";
        uint cid = (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue);
        string id = RemoteAccess.B64Url(RandomNumberGenerator.GetBytes(8));

        // UDP for hole punching: the other PC punches to this socket's public address.
        Socket? udp = null;
        var mine = new List<string>();
        try
        {
            udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            try { udp.IOControl(-1744830452, [0], null); } catch { } // ignore ICMP "unreachable" errors
            udp.Bind(new IPEndPoint(IPAddress.Any, 0));
            var mapped = await Stun.MappedEndpointAsync(udp, ct);
            if (mapped != null) mine.Add(mapped.ToString());
            int port = ((IPEndPoint)udp.LocalEndPoint!).Port;
            mine.AddRange(WebServer.GetLocalIPv4().Take(3).Select(ip => $"{ip}:{port}"));
        }
        catch { udp?.Dispose(); udp = null; mine.Clear(); }

        var knock = new JsonObject { ["t"] = "knock", ["id"] = id, ["ts"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds() };
        if (mine.Count > 0)
        {
            knock["udp"] = new JsonArray(mine.Select(a => (JsonNode)a).ToArray());
            knock["cid"] = cid;
        }

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        try
        {
            using var resp = await http.PostAsync(url, new StringContent(RemoteAccess.Seal(rk, knock.ToJsonString())), ct);
            resp.EnsureSuccessStatusCode();
            string since = (string?)JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct))?["id"] ?? "30s";

            var end = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < end)
            {
                await Task.Delay(900, ct);
                var text = await http.GetStringAsync($"{url}/json?poll=1&since={since}", ct);
                foreach (var line in text.Split((char)10, StringSplitOptions.RemoveEmptyEntries))
                {
                    var evt = JsonNode.Parse(line);
                    if ((string?)evt?["event"] != "message") continue;
                    var json = RemoteAccess.Open(rk, (string?)evt["message"] ?? "");
                    if (json == null) continue;
                    var m = JsonNode.Parse(json);
                    if ((string?)m?["t"] != "offer" || (string?)m["re"] != id) continue;

                    var ws = (m["addrs"] as JsonArray)?.Select(a => (string?)a ?? "").Where(a => a.Length > 0).ToList() ?? [];
                    var pcUdp = (long?)m["cid"] == cid
                        ? (m["udp"] as JsonArray)?.Select(a => IPEndPoint.TryParse((string?)a ?? "", out var ep) ? ep : null)
                            .Where(ep => ep != null && ep.AddressFamily == AddressFamily.InterNetwork).Cast<IPEndPoint>().ToList() ?? []
                        : [];
                    if (pcUdp.Count == 0) { udp?.Dispose(); udp = null; }
                    var tag = UdpLink.PunchTag(RemoteAccess.Derive(rk, "pcremote-auth"), cid);
                    var offer = new Offer(ws, pcUdp, udp, cid, tag);
                    udp = null; // handed over
                    return offer;
                }
            }
            throw new TimeoutException("The PC didn't answer over the internet. Is it on, with PC Remote running and \"Allow access over the internet\" on?");
        }
        catch (HttpRequestException ex)
        {
            throw new InvalidOperationException($"Couldn't reach the internet meeting point (ntfy.sh): {ex.Message}");
        }
        finally { udp?.Dispose(); }
    }
}
