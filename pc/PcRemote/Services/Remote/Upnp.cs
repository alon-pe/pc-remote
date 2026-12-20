using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace PcRemote.Services.Remote;

/// <summary>
/// Opens a port on the home router with UPnP IGD (what games and Parsec use), so a phone on the internet can
/// reach this PC directly. SSDP finds the router, then SOAP AddPortMapping / DeletePortMapping /
/// GetExternalIPAddress on its WANIPConnection (or WANPPPConnection) service.
/// </summary>
public sealed class Upnp
{
    private static readonly HttpClient Http = new(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(4) };

    private string? _controlUrl, _serviceType;
    private IPAddress? _localIp;

    public string? RouterName { get; private set; }

    /// <summary>Finds the router's port-mapping service. False if there's none (UPnP off, or no router answering).</summary>
    public async Task<bool> DiscoverAsync(CancellationToken ct = default)
    {
        if (_controlUrl != null) return true;
        foreach (var st in new[] { "urn:schemas-upnp-org:service:WANIPConnection:2", "urn:schemas-upnp-org:service:WANIPConnection:1",
                                   "urn:schemas-upnp-org:service:WANPPPConnection:1", "urn:schemas-upnp-org:device:InternetGatewayDevice:1" })
        {
            foreach (var (location, local) in await SearchAsync(st, ct))
            {
                try
                {
                    if (await ReadDescriptionAsync(location, ct)) { _localIp = local; return true; }
                }
                catch { /* try the next answer */ }
            }
        }
        return false;
    }

    private static async Task<List<(Uri Location, IPAddress Local)>> SearchAsync(string st, CancellationToken ct)
    {
        var found = new List<(Uri, IPAddress)>();
        string req = $"M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nMAN: \"ssdp:discover\"\r\nMX: 2\r\nST: {st}\r\n\r\n";
        var bytes = Encoding.ASCII.GetBytes(req);
        // One socket per local IPv4 address, so the search goes out on the network that has the router.
        var sockets = new List<(UdpClient, IPAddress)>();
        foreach (var ip in WebServer.GetLocalIPv4())
        {
            try
            {
                var addr = IPAddress.Parse(ip);
                var u = new UdpClient(new IPEndPoint(addr, 0));
                sockets.Add((u, addr));
                await u.SendAsync(bytes, bytes.Length, new IPEndPoint(IPAddress.Parse("239.255.255.250"), 1900));
            }
            catch { }
        }
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(2500);
            var tasks = sockets.Select(async pair =>
            {
                var (u, addr) = pair;
                try
                {
                    while (!cts.IsCancellationRequested)
                    {
                        var r = await u.ReceiveAsync(cts.Token);
                        var text = Encoding.ASCII.GetString(r.Buffer);
                        var m = Regex.Match(text, @"^LOCATION:\s*(\S+)", RegexOptions.IgnoreCase | RegexOptions.Multiline);
                        if (m.Success && Uri.TryCreate(m.Groups[1].Value.Trim(), UriKind.Absolute, out var loc))
                            lock (found) if (!found.Any(f => f.Item1 == loc)) found.Add((loc, addr));
                        if (found.Count > 0) cts.CancelAfter(300); // first answer: give others a moment, then stop
                    }
                }
                catch { }
            }).ToList();
            await Task.WhenAll(tasks);
        }
        finally { foreach (var (u, _) in sockets) u.Dispose(); }
        return found;
    }

    private async Task<bool> ReadDescriptionAsync(Uri location, CancellationToken ct)
    {
        var xml = XDocument.Parse(await Http.GetStringAsync(location, ct));
        XNamespace ns = "urn:schemas-upnp-org:device-1-0";
        RouterName = xml.Descendants(ns + "friendlyName").FirstOrDefault()?.Value;
        foreach (var svc in xml.Descendants(ns + "service"))
        {
            string type = svc.Element(ns + "serviceType")?.Value ?? "";
            if (!type.Contains(":WANIPConnection:") && !type.Contains(":WANPPPConnection:")) continue;
            string control = svc.Element(ns + "controlURL")?.Value ?? "";
            if (control.Length == 0) continue;
            _controlUrl = new Uri(location, control).ToString();
            _serviceType = type;
            return true;
        }
        return false;
    }

    /// <summary>The router's own internet address (may be a carrier-shared address that isn't reachable).</summary>
    public async Task<IPAddress?> GetExternalAddressAsync(CancellationToken ct = default)
    {
        var x = await SoapAsync("GetExternalIPAddress", "", ct);
        var v = x?.Descendants().FirstOrDefault(e => e.Name.LocalName == "NewExternalIPAddress")?.Value;
        return IPAddress.TryParse(v, out var ip) ? ip : null;
    }

    /// <summary>Forwards TCP <paramref name="externalPort"/> on the router to this PC's <paramref name="internalPort"/>.</summary>
    public async Task<bool> AddMappingAsync(int externalPort, int internalPort, int leaseSeconds, CancellationToken ct = default)
    {
        if (_localIp == null) return false;
        string args =
            "<NewRemoteHost></NewRemoteHost>" +
            $"<NewExternalPort>{externalPort}</NewExternalPort><NewProtocol>TCP</NewProtocol>" +
            $"<NewInternalPort>{internalPort}</NewInternalPort><NewInternalClient>{_localIp}</NewInternalClient>" +
            "<NewEnabled>1</NewEnabled><NewPortMappingDescription>PC Remote</NewPortMappingDescription>" +
            $"<NewLeaseDuration>{leaseSeconds}</NewLeaseDuration>";
        var r = await SoapAsync("AddPortMapping", args, ct);
        if (r != null) return true;
        // Some routers only accept permanent mappings (error 725): try again without a lease.
        if (leaseSeconds != 0 && LastError == 725) return await AddMappingAsync(externalPort, internalPort, 0, ct);
        return false;
    }

    public async Task DeleteMappingAsync(int externalPort, CancellationToken ct = default) =>
        await SoapAsync("DeletePortMapping",
            $"<NewRemoteHost></NewRemoteHost><NewExternalPort>{externalPort}</NewExternalPort><NewProtocol>TCP</NewProtocol>", ct);

    /// <summary>UPnP error code of the last failed call (718 = port taken by another PC, 725 = only permanent leases).</summary>
    public int LastError { get; private set; }

    private async Task<XDocument?> SoapAsync(string action, string args, CancellationToken ct)
    {
        if (_controlUrl == null || _serviceType == null) return null;
        string body =
            "<?xml version=\"1.0\"?><s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" " +
            "s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\"><s:Body>" +
            $"<u:{action} xmlns:u=\"{SecurityElement.Escape(_serviceType)}\">{args}</u:{action}></s:Body></s:Envelope>";
        using var req = new HttpRequestMessage(HttpMethod.Post, _controlUrl)
        {
            Content = new StringContent(body, Encoding.UTF8, "text/xml"),
        };
        req.Headers.TryAddWithoutValidation("SOAPAction", $"\"{_serviceType}#{action}\"");
        try
        {
            using var resp = await Http.SendAsync(req, ct);
            string text = await resp.Content.ReadAsStringAsync(ct);
            if (resp.IsSuccessStatusCode) { LastError = 0; return XDocument.Parse(text); }
            var code = Regex.Match(text, @"<errorCode>(\d+)</errorCode>");
            LastError = code.Success ? int.Parse(code.Groups[1].Value) : (int)resp.StatusCode;
            return null;
        }
        catch
        {
            LastError = -1;
            return null;
        }
    }
}
