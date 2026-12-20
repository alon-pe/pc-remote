using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Net.WebSockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace PcRemote.Services;

/// <summary>
/// Wi-Fi transport: one Kestrel server on <see cref="AppSettings.Port"/> serving
///   /ws       WebSocket control channel (JSON text frames, JPEG binary frames for screen view)
///   /install  the "Get the app" page phones land on after scanning the install QR code
///   /download/android  the APK, if mobile\PcRemote.apk exists next to the exe
/// </summary>
public sealed class WebServer(RemoteHost host)
{
    private WebApplication? _app;

    public int Port { get; private set; }
    public string? Error { get; private set; }
    public bool Running => _app != null;

    /// <summary>An APK next to the exe (mobile\PcRemote.apk) wins; otherwise the one embedded at build time.</summary>
    public static string ApkPath => Path.Combine(AppContext.BaseDirectory, "mobile", "PcRemote.apk");

    public static bool HasApk =>
        File.Exists(ApkPath) || typeof(WebServer).Assembly.GetManifestResourceInfo("PcRemote.apk") != null;

    private static Stream? OpenApk() =>
        File.Exists(ApkPath) ? File.OpenRead(ApkPath) : typeof(WebServer).Assembly.GetManifestResourceStream("PcRemote.apk");

    public async Task StartAsync()
    {
        Port = host.Settings.Port;
        try
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(o => o.ListenAnyIP(Port));
            var app = builder.Build();

            app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(15) });

            // From the internet only the encrypted control channel answers, and only with internet access on.
            app.Use(async (ctx, next) =>
            {
                if (Remote.RemoteAccess.IsRemoteAddress(ctx.Connection.RemoteIpAddress)
                    && (ctx.Request.Path != "/ws" || !host.Remote.Enabled))
                {
                    ctx.Response.StatusCode = 404;
                    return;
                }
                await next();
            });

            app.MapGet("/", () => Results.Redirect("/install"));
            app.MapGet("/favicon.ico", () =>
                typeof(WebServer).Assembly.GetManifestResourceStream("PcRemote.ico") is { } ico
                    ? Results.Stream(ico, "image/x-icon")
                    : Results.NotFound());
            app.MapGet("/install", (HttpContext ctx) => Results.Content(InstallPage.Render(host.Settings, ctx.Request.Headers.UserAgent.ToString()), "text/html; charset=utf-8"));
            app.MapGet("/info", () => Results.Json(new { name = host.Settings.PcName, id = host.Settings.DeviceId, pw = host.Settings.HasPassword, v = RemoteHost.ProtocolVersion }));
            app.MapGet("/download/android", () =>
                OpenApk() is { } apk
                    ? Results.Stream(apk, "application/vnd.android.package-archive", "PcRemote.apk")
                    : Results.NotFound("The Android app hasn't been added to this PC yet."));

            app.Map("/ws", async (HttpContext ctx) =>
            {
                if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 400; return; }
                using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
                var ip = ctx.Connection.RemoteIpAddress;
                var shown = ip == null ? "" : ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4().ToString() : ip.ToString();
                var session = new WsSession(ws, shown) { IsRemote = Remote.RemoteAccess.IsRemoteAddress(ip) };
                host.Register(session);
                try { await session.RunAsync(host, ctx.RequestAborted); }
                finally { host.Unregister(session); }
            });

            await app.StartAsync();
            _app = app;
            Error = null;
        }
        catch (Exception ex)
        {
            Error = ex is IOException or SocketException || ex.InnerException is SocketException
                ? $"Port {Port} is already in use."
                : ex.Message;
        }
    }

    public async Task StopAsync()
    {
        if (_app == null) return;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await _app.StopAsync(cts.Token);
            await _app.DisposeAsync();
        }
        catch { /* shutting down anyway */ }
        _app = null;
    }

    /// <summary>LAN IPv4 addresses, best first (this PC's hotspot while it's on, then interfaces with a default gateway, Wi-Fi/Ethernet).</summary>
    public static List<string> GetLocalIPv4()
    {
        var result = new List<(string ip, int score)>();
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up) continue;
            if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            var props = ni.GetIPProperties();
            bool hasGateway = props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
            string desc = (ni.Description + " " + ni.Name).ToLowerInvariant();
            bool virtualAdapter = desc.Contains("virtual") || desc.Contains("hyper-v") || desc.Contains("vmware") || desc.Contains("vpn") || desc.Contains("wsl");
            foreach (var ua in props.UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                var ip = ua.Address.ToString();
                if (ip.StartsWith("169.254.")) continue;
                int score = (hasGateway ? 10 : 0) + (virtualAdapter ? -5 : 0) + (ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ? 2 : 0);
                result.Add((ip, score));
            }
        }
        var list = result.OrderByDescending(r => r.score).Select(r => r.ip).Distinct().ToList();
        // This PC's hotspot first: a phone that joined it can only reach the PC there.
        var hotspot = Hotspot.Address();
        if (hotspot != null && list.Remove(hotspot)) list.Insert(0, hotspot);
        return list;
    }
}

internal sealed class WsSession(WebSocket ws, string address) : ClientSession
{
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    public override string Transport => "Wi-Fi";
    public override string Address => address;
    public override bool SupportsScreen => true;

    public async Task RunAsync(RemoteHost host, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            WebSocketReceiveResult r;
            try { r = await ws.ReceiveAsync(buffer, ct); }
            catch { break; }

            if (r.MessageType == WebSocketMessageType.Close) break;
            message.Write(buffer, 0, r.Count);
            if (message.Length > 1024 * 1024) break; // nobody needs a 1 MB control message
            if (!r.EndOfMessage) continue;

            var data = message.GetBuffer().AsMemory(0, (int)message.Length);
            if (Secure is { } sec)
            {
                // Sealed: 'E' + stream + blob. Only JSON flows phone->PC.
                if (r.MessageType == WebSocketMessageType.Binary && data.Length > 2 && data.Span[0] == 0x45)
                {
                    var pt = sec.Open(data.Span[1], data.Span[2..]);
                    if (pt != null && data.Span[1] == SecureChannel.JsonStream) await host.HandleAsync(this, pt);
                    else if (pt != null && data.Span[1] == SecureChannel.FrameStream) host.HandleFrame(this, pt); // View phone
                    else if (sec.TooManyBad) { Log.Write($"{DeviceName} sent 3 messages in a row that couldn't be decrypted; disconnected"); break; }
                }
            }
            else if (r.MessageType == WebSocketMessageType.Text)
            {
                await host.HandleAsync(this, data); // only the plaintext "hi" is accepted before encryption
            }
            message.SetLength(0);
        }
    }

    public override Task SendJsonAsync(object message) => SendAsync(Serialize(message), SecureChannel.JsonStream);
    public override Task SendBinaryAsync(byte[] data) => SendAsync(data, SecureChannel.FrameStream);

    private async Task SendAsync(byte[] data, byte stream)
    {
        await _sendLock.WaitAsync();
        try
        {
            if (ws.State != WebSocketState.Open) return;
            if (Secure is { } sec)
            {
                // Seal under the send lock so counters go out in order.
                byte[] blob = sec.Seal(stream, data);
                var msg = new byte[blob.Length + 2];
                msg[0] = 0x45; msg[1] = stream;
                blob.CopyTo(msg, 2);
                await ws.SendAsync(msg, WebSocketMessageType.Binary, true, CancellationToken.None);
            }
            else if (stream == SecureChannel.JsonStream)
            {
                await ws.SendAsync(data, WebSocketMessageType.Text, true, CancellationToken.None); // challenge / denied only
            }
        }
        catch { /* connection dropped; receive loop will clean up */ }
        finally { _sendLock.Release(); }
    }

    /// <summary>
    /// Closes politely: waits for messages already queued (e.g. "you were replaced") to go out, then sends a
    /// close frame, and only aborts if the phone doesn't answer within a second.
    /// </summary>
    public override void Close()
    {
        StreamCts?.Cancel();
        _ = Task.Run(async () =>
        {
            try
            {
                await _sendLock.WaitAsync(TimeSpan.FromSeconds(1));
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                if (ws.State == WebSocketState.Open)
                    await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", cts.Token);
            }
            catch { }
            finally
            {
                try { ws.Abort(); } catch { }
            }
        });
    }
}
