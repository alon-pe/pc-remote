using System.IO;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PcRemote;

/// <summary>
/// "--ui-shot &lt;folder&gt;": opens the main window off-screen, saves each tab (and the Settings page scrolled to
/// each subject) as a PNG, then closes. Nothing is started, so it can run next to a real PC Remote.
/// </summary>
internal static class UiShot
{
    public static async Task RunAsync(string folder)
    {
        Directory.CreateDirectory(folder);
        var w = new MainWindow { WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = 0, ShowActivated = false };
        // Two saved PCs in My PCs (in memory only): a friend with every button, and one over the internet.
        var settings = App.Current.Settings;
        settings.KnownPcs.Insert(0, new Services.KnownPc { Id = "shot-friend", Name = "DESKTOP-EXAMPLE", Host = "192.168.1.218", Friend = true, LastUsed = DateTime.Now });
        settings.KnownPcs.Insert(1, new Services.KnownPc { Id = "shot-remote", Name = "OFFICE-PC", RemoteKey = "x", LastUsed = DateTime.Now.AddHours(-3) });
        w.Show();
        w.RefreshStatus();
        w.RenderPcLists();
        await Task.Delay(800);
        // A long invite link in the boxes of "Control another PC": the Connect buttons must stay visible.
        foreach (var box in Descendants<System.Windows.Controls.TextBox>((DependencyObject)w.FindName("ViewerPanel")).Where(b => b.MaxLength == 0))
            box.Text = "pcremote://join?n=DESKTOP-EXAMPLE&id=0123456789ab&fp=" + new string('0', 64) + "&rk=" + new string('A', 43);
        foreach (var (tab, name) in new[] { ("HomeTab", "home"), ("ControlTab", "control"), ("UnlockTab", "unlock"), ("SettingsTab", "settings") })
        {
            ((ToggleButton)w.FindName(tab)).IsChecked = true;
            await Task.Delay(400);
            Save(w, Path.Combine(folder, $"{name}.png"));
        }
        // Home with no PCs (1.5.3: the search icon in the hint).
        var examples = settings.KnownPcs.Where(p => p.Id.StartsWith("shot-")).ToList();
        foreach (var p in examples) settings.KnownPcs.Remove(p);
        ((ToggleButton)w.FindName("HomeTab")).IsChecked = true;
        w.RenderPcLists();
        await Task.Delay(400);
        Save(w, Path.Combine(folder, "home-empty.png"));
        settings.KnownPcs.InsertRange(0, examples);
        w.RenderPcLists();
        ((ToggleButton)w.FindName("SettingsTab")).IsChecked = true;
        await Task.Delay(300);
        // Settings scrolled down, and the Home "Get the app" code.
        ((System.Windows.Controls.ScrollViewer)w.FindName("SettingsScroll")).ScrollToEnd();
        await Task.Delay(300);
        Save(w, Path.Combine(folder, "settings-end.png"));
        ((ToggleButton)w.FindName("HomeTab")).IsChecked = true;
        ((ToggleButton)w.FindName("GetAppRadio")).IsChecked = true;
        await Task.Delay(300);
        Save(w, Path.Combine(folder, "home-getapp.png"));
        // The Code tab: blank, then with a code (1.3.6).
        ((ToggleButton)w.FindName("CodeModeRadio")).IsChecked = true;
        await Task.Delay(300);
        Save(w, Path.Combine(folder, "home-code.png"));
        ((System.Windows.Controls.Button)w.FindName("GenerateCodeButton")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        await Task.Delay(300);
        Save(w, Path.Combine(folder, "home-code-live.png"));
        // Narrowest allowed size.
        w.Width = w.MinWidth;
        w.Height = w.MinHeight;
        ((ToggleButton)w.FindName("WifiModeRadio")).IsChecked = true;
        await Task.Delay(400);
        Save(w, Path.Combine(folder, "home-narrow.png"));
        // Control a PC at the narrowest size: the My PCs buttons move under the name (1.3.8).
        ((ToggleButton)w.FindName("ControlTab")).IsChecked = true;
        await Task.Delay(400);
        Save(w, Path.Combine(folder, "control-narrow.png"));
        // The red-dot bar, full and collapsed to its tab (1.4.4).
        var bar = new Viewer.ControlledBar();
        bar.ShowForPicture("Using the screens, mouse and keyboard of DESKTOP-EXAMPLE", 0, 0.8);
        await Task.Delay(300);
        Save(bar, Path.Combine(folder, "bar-full.png"));
        bar.ShowForPicture("", 1, 0.8);
        await Task.Delay(300);
        Save(bar, Path.Combine(folder, "bar-small.png"));
        bar.ShowForPicture("", 2, 0.8);
        await Task.Delay(300);
        Save(bar, Path.Combine(folder, "bar-collapsed.png"));
        bar.Close();
        // The "allow this device?" question (1.2.14).
        var ask = new ApprovalWindow("Samsung SM-S921B", false, "on this network (from 192.168.1.20)") { Left = -4000, ShowActivated = false };
        ask.Show();
        await Task.Delay(400);
        Save(ask, Path.Combine(folder, "ask-device.png"));
        ask.Cancel();
        var full = new ApprovalWindow("Pixel 8", false, "on this network (from 192.168.1.21)", "Samsung SM-S921B") { Left = -4000, ShowActivated = false };
        full.Show();
        await Task.Delay(400);
        Save(full, Path.Combine(folder, "ask-device-full.png"));
        full.Cancel();
        var choice = new ChoiceWindow("Samsung SM-S921B stops being My phone", "Keep trusted: it moves to Also trusted and still connects without asking. Remove: it's asked about every time it connects.", new[] { "Cancel", "Remove", "Keep trusted" }) { Left = -4000, ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual };
        choice.Show();
        await Task.Delay(400);
        Save(choice, Path.Combine(folder, "ask-myphone.png"));
        choice.Close();
        w.HideTray();
        w.Hide();
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var c = VisualTreeHelper.GetChild(root, i);
            if (c is T t) yield return t;
            foreach (var d in Descendants<T>(c)) yield return d;
        }
    }

    private static void Save(Window w, string path)
    {
        w.UpdateLayout();
        var content = (FrameworkElement)w.Content;
        var dpi = VisualTreeHelper.GetDpi(w);
        var bmp = new RenderTargetBitmap((int)(content.ActualWidth * dpi.DpiScaleX), (int)(content.ActualHeight * dpi.DpiScaleY),
            dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle((Brush)Application.Current.FindResource("Bg"), null, new Rect(0, 0, content.ActualWidth, content.ActualHeight));
            dc.DrawRectangle(new VisualBrush(content) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top },
                null, new Rect(0, 0, content.ActualWidth, content.ActualHeight));
        }
        bmp.Render(dv);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var f = File.Create(path);
        enc.Save(f);
    }
}
