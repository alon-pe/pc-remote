using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PcRemote.Services;

namespace PcRemote.Viewer;

/// <summary>
/// <c>PcRemote.exe --screens-ui-test &lt;folder&gt;</c>: "Be its screens" with its real windows, against PC Remote
/// running on this PC (a test copy): the start panel, one monitor (the last one) showing a virtual screen, giving it
/// back and taking it again, then Stop. Saves screenshots and report.txt in [folder]. Mouse and keyboard aren't
/// taken (that would take the mouse of whoever uses this PC).
/// </summary>
public static class ScreensUiTest
{
    public static async Task RunAsync(string folder)
    {
        Directory.CreateDirectory(folder);
        var lines = new List<string>();
        void Ok(bool c, string m) => lines.Add($"{(c ? "PASS" : "FAIL")}  {m}");
        try
        {
            // The start panel, not modal here, for a picture.
            var panel = (Window)Activator.CreateInstance(typeof(ScreensStartWindow), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance,
                null, ["LAPTOP-EXAMPLE", "LAPTOP-EXAMPLE asks to use this PC's monitors as extra screens.", null, true], null)!;
            panel.Show();
            await Task.Delay(800);
            Save(panel, Path.Combine(folder, "start-panel.png"));
            panel.Close();

            var monitors = ScreensSession.Monitors();
            var last = monitors[^1];
            int before = Displays.GetMonitors().Count;
            var main = await PcClient.ConnectAsync("127.0.0.1", AppSettings.DefaultPort, null, CancellationToken.None);
            Ok(await main.LoginAsync(null) == null, "signed in to the test copy");
            await ScreensSession.StartAsync(main, async (n, secret) =>
            {
                var c = await PcClient.ConnectAsync("127.0.0.1", AppSettings.DefaultPort, null, CancellationToken.None);
                var err = await c.LoginAsync(null, null, (n, secret));
                return err == null ? c : throw new InvalidOperationException(err);
            }, new ScreensChoice(new HashSet<string> { last.DeviceName }, false));
            var session = ScreensSession.Current!;
            await Task.Delay(4000);
            int during = Displays.GetMonitors().Count;
            Ok(during == before + 1, $"one monitor chosen: one virtual screen added ({during} screens, was {before})");
            var win = Application.Current.Windows.OfType<ScreenWindow>().FirstOrDefault();
            Ok(win is { IsVisible: true }, "its window is showing, full screen on monitor " + monitors.Count);
            if (win != null) Save(win, Path.Combine(folder, "screen-window.png"));

            await session.SetScreenAsync(monitors.Count, false);
            await Task.Delay(1500);
            Ok(Displays.GetMonitors().Count == before && win is { IsVisible: false }, "Give this monitor back: the virtual screen goes, the window hides");
            await session.SetScreenAsync(monitors.Count, true);
            await Task.Delay(3000);
            Ok(Displays.GetMonitors().Count == before + 1 && win is { IsVisible: true }, "taking it again brings both back");
            session.Stop();
            await Task.Delay(2500);
            Ok(Displays.GetMonitors().Count == before && ScreensSession.Current == null, "Stop: everything back as it was");

            // 1.4.3: mouse and keyboard only (no monitor). Takes this PC's mouse for about 3 seconds.
            GetCursorPos(out var was);
            main = await PcClient.ConnectAsync("127.0.0.1", AppSettings.DefaultPort, null, CancellationToken.None);
            Ok(await main.LoginAsync(null) == null, "signed in again");
            await ScreensSession.StartAsync(main, (_, _) => throw new InvalidOperationException("no further screens expected"),
                new ScreensChoice(new HashSet<string>(), true));
            session = ScreensSession.Current!;
            await Task.Delay(1500);
            var banner = Application.Current.Windows.OfType<InputBanner>().FirstOrDefault();
            GetCursorPos(out var parked);
            var mid = banner?.Centre() ?? default;
            Ok(Displays.GetMonitors().Count == before && banner is { IsVisible: true } && session.InputActive,
                "no monitors, mouse and keyboard: no screen added, the banner shows, input goes to the other PC");
            Ok(Math.Abs(parked.X - mid.X) <= 2 && Math.Abs(parked.Y - mid.Y) <= 2, $"the pointer is parked on the banner ({parked.X},{parked.Y})");
            if (banner != null) Save(banner, Path.Combine(folder, "input-banner.png"));
            await session.SetScreenAsync(monitors.Count, true);
            await Task.Delay(3000);
            GetCursorPos(out parked);
            Ok(Displays.GetMonitors().Count == before + 1 && session.InputActive && !Application.Current.Windows.OfType<InputBanner>().Any(w => w.IsVisible)
               && Math.Abs(parked.X - (last.X + last.Width / 2)) <= 2,
                "a monitor added from there: the banner goes, the pointer is parked on that screen");
            session.SetUseInput(false);
            Ok(!session.InputActive, "mouse and keyboard handed back");
            session.Stop();
            await Task.Delay(2500);
            SetCursorPos(was.X, was.Y);
            Ok(Displays.GetMonitors().Count == before && ScreensSession.Current == null, "Stop: everything back as it was");
        }
        catch (Exception ex) { Ok(false, ex.ToString()); }
        File.WriteAllLines(Path.Combine(folder, "report.txt"), lines);
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT p);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);

    private static void Save(Window w, string path)
    {
        var root = (FrameworkElement)w.Content;
        var dpi = VisualTreeHelper.GetDpi(root);
        var bmp = new RenderTargetBitmap((int)(root.ActualWidth * dpi.DpiScaleX), (int)(root.ActualHeight * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen()) dc.DrawRectangle(new VisualBrush(root), null, new Rect(0, 0, root.ActualWidth, root.ActualHeight));
        bmp.Render(dv);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var f = File.Create(path);
        enc.Save(f);
    }
}
