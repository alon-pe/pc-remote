using System.IO;
using System.Net;

namespace PcRemote.Services;

/// <summary>The page a phone opens after scanning the "Get the app" QR code.</summary>
internal static class InstallPage
{
    public static string Render(AppSettings settings, string userAgent)
    {
        string ua = userAgent.ToLowerInvariant();
        bool isIos = ua.Contains("iphone") || ua.Contains("ipad") || (ua.Contains("macintosh") && ua.Contains("mobile"));
        bool isAndroid = ua.Contains("android");
        bool hasApk = WebServer.HasApk;
        string name = WebUtility.HtmlEncode(settings.PcName);
        string iosUrl = WebUtility.HtmlEncode(settings.IosInstallUrl ?? "");

        string android = hasApk
            ? """
              <a class="btn" href="/download/android">Download for Android</a>
              <ol>
                <li>Open the downloaded <b>PcRemote.apk</b>.</li>
                <li>If asked, allow your browser to install unknown apps.</li>
                <li>Open PC Remote and tap <b>Scan QR</b>, then scan the <b>Connect</b> code on your PC.</li>
              </ol>
              """
            : """<p class="warn">The Android app hasn't been added to this PC yet. Put <code>PcRemote.apk</code> in the app's <code>mobile</code> folder.</p>""";

        string ios = iosUrl.Length > 0
            ? $"""<a class="btn" href="{iosUrl}">Get it for iPhone / iPad</a>"""
            : """<p class="warn">iPhone and iPad apps can only be installed from the App Store or TestFlight. Ask the PC owner to add the link in PC Remote's settings.</p>""";

        string body = isIos ? ios : isAndroid ? android : $"<h2>Android</h2>{android}<h2>iPhone / iPad</h2>{ios}";

        return $$"""
            <!doctype html>
            <html lang="en"><head>
            <meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
            <title>PC Remote</title>
            <style>
              :root { color-scheme: light dark; --bg:#0f1115; --fg:#e8eaf0; --muted:#9aa3b2; --acc:#4f8cff; --card:#1a1d24; }
              @media (prefers-color-scheme: light) { :root { --bg:#f5f6f8; --fg:#14161b; --muted:#5b6475; --card:#fff; } }
              body { margin:0; font:16px/1.5 system-ui,-apple-system,Segoe UI,Roboto,sans-serif; background:var(--bg); color:var(--fg); }
              main { max-width:480px; margin:0 auto; padding:32px 16px; }
              .card { background:var(--card); border-radius:16px; padding:24px; }
              h1 { font-size:24px; margin:0 0 4px; } h2 { font-size:17px; margin:24px 0 8px; }
              .sub { color:var(--muted); margin:0 0 24px; }
              .btn { display:block; text-align:center; background:var(--acc); color:#fff; text-decoration:none; padding:14px; border-radius:12px; font-weight:600; }
              ol { padding-left:20px; color:var(--muted); } .warn { color:var(--muted); }
              code { font-size:14px; }
            </style></head>
            <body><main><div class="card">
              <h1>PC Remote</h1>
              <p class="sub">Install the app to control <b>{{name}}</b> from this device.</p>
              {{body}}
            </div></main></body></html>
            """;
    }
}
