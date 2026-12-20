using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PcRemote.Installer;

/// <summary>The setup window shown by PcRemote-Setup.exe (or PcRemote.exe --install).</summary>
public sealed class InstallerWindow : Window
{
    private readonly CheckBox _desktop, _autostart, _launch, _admin;
    private readonly Button _install, _cancel;
    private readonly TextBlock _status;
    private bool _done;

    private Brush B(string key) => (Brush)Application.Current.FindResource(key);

    public InstallerWindow()
    {
        Title = "Install PC Remote";
        Width = 520;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = B("Bg");
        Icon = BitmapFrame.Create(new Uri("pack://application:,,,/Assets/PcRemote.ico"));

        var root = new StackPanel { Margin = new Thickness(28) };
        var header = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 18) };
        header.Children.Add(new Image { Source = Icon, Width = 48, Height = 48, Margin = new Thickness(0, 0, 14, 0) });
        var titles = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        titles.Children.Add(new TextBlock { Text = "PC Remote", FontSize = 22, FontWeight = FontWeights.Bold });
        titles.Children.Add(new TextBlock { Text = "Control this PC from your phone or tablet", Foreground = B("Muted") });
        header.Children.Add(titles);
        root.Children.Add(header);

        root.Children.Add(new TextBlock
        {
            Text = Installation.IsInstalled ? "PC Remote is already installed. Installing again updates it and keeps your settings."
                                            : "PC Remote will be installed for your Windows account. No administrator rights needed.",
            TextWrapping = TextWrapping.Wrap,
            Foreground = B("Fg"),
        });
        root.Children.Add(new TextBlock
        {
            Text = $"Location: {Installation.InstallDir}",
            TextWrapping = TextWrapping.Wrap,
            Foreground = B("Muted"),
            FontSize = 12,
            Margin = new Thickness(0, 6, 0, 14),
        });

        root.Children.Add(new CheckBox { Content = "Add to the Start menu", IsChecked = true, IsEnabled = false });
        _desktop = new CheckBox { Content = "Add a desktop shortcut", IsChecked = true };
        _autostart = new CheckBox { Content = "Start PC Remote when I sign in to Windows (in the tray)", IsChecked = true };
        _launch = new CheckBox { Content = "Open PC Remote when setup finishes", IsChecked = true };
        _admin = new CheckBox
        {
            Content = new TextBlock
            {
                Text = "Always run as administrator. Lets your phone control admin apps (Task Manager, installers) and lets phones " +
                       "in through Windows Firewall on every network, including work networks. Asks for admin permission once.",
                TextWrapping = TextWrapping.Wrap,
            },
            IsChecked = AdminMode.Enabled,
            Margin = new Thickness(0, 8, 0, 0),
        };
        root.Children.Add(_desktop);
        root.Children.Add(_autostart);
        root.Children.Add(_admin);
        root.Children.Add(_launch);

        _status = new TextBlock { Foreground = B("Muted"), Margin = new Thickness(0, 14, 0, 0), TextWrapping = TextWrapping.Wrap };
        root.Children.Add(_status);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        _install = new Button { Content = Installation.IsInstalled ? "Update" : "Install", Style = (Style)Application.Current.FindResource("Primary"), MinWidth = 100 };
        _cancel = new Button { Content = "Cancel", Margin = new Thickness(8, 0, 0, 0), MinWidth = 90 };
        _install.Click += async (_, _) => await DoInstall();
        _cancel.Click += (_, _) => Close();
        buttons.Children.Add(_install);
        buttons.Children.Add(_cancel);
        root.Children.Add(buttons);
        Content = root;
    }

    private async Task DoInstall()
    {
        if (_done)
        {
            if (_launch.IsChecked == true)
                Process.Start(new ProcessStartInfo(Installation.InstalledExe, "--show") { UseShellExecute = true }); // hands over to the admin task if set
            Close();
            return;
        }

        // A running PC Remote locks the installed file.
        var running = Installation.RunningCopies();
        if (running.Count > 0)
        {
            var answer = MessageBox.Show(this, "PC Remote is running. Close it and continue?", "PC Remote setup", MessageBoxButton.OKCancel, MessageBoxImage.Question);
            if (answer != MessageBoxResult.OK) return;
            foreach (var p in running)
            {
                try { p.Kill(); p.WaitForExit(5000); }
                catch
                {
                    MessageBox.Show(this, "PC Remote is running as administrator, so setup can't close it. Exit it from its tray icon, then try again.", "PC Remote setup");
                    return;
                }
            }
        }

        _install.IsEnabled = _cancel.IsEnabled = _desktop.IsEnabled = _autostart.IsEnabled = false;
        bool desktop = _desktop.IsChecked == true, autostart = _autostart.IsChecked == true;
        try
        {
            await Task.Run(() => Installation.Install(desktop, autostart, new Progress<string>(s => Dispatcher.Invoke(() => _status.Text = s))));
            bool admin = _admin.IsChecked == true;
            if (admin != AdminMode.Enabled)
            {
                _status.Text = admin ? "Setting up administrator mode (Windows asks for permission)…" : "Turning off administrator mode…";
                try { await AdminMode.SetAsync(admin, Installation.InstalledExe); }
                catch (Exception ex) { MessageBox.Show(this, $"Administrator mode: {ex.Message}", "PC Remote setup"); }
            }
            _status.Text = "PC Remote is installed. You'll find it in the Start menu" + (desktop ? " and on the desktop." : ".");
            _status.Foreground = B("Ok");
            _install.Content = "Finish";
            _install.IsEnabled = true;
            _done = true;
        }
        catch (Exception ex)
        {
            _status.Text = $"Setup failed: {ex.Message}";
            _status.Foreground = B("Danger");
            _install.IsEnabled = _cancel.IsEnabled = _desktop.IsEnabled = _autostart.IsEnabled = true;
        }
    }

    /// <summary>"--uninstall" from Settings → Apps.</summary>
    public static void RunUninstall(bool quiet)
    {
        bool deleteSettings = false;
        if (!quiet)
        {
            var r = MessageBox.Show(
                "Uninstall PC Remote?\n\nYes = remove PC Remote and also delete its settings (saved PCs password, phone history).\n" +
                "No = remove PC Remote but keep its settings for a later reinstall.",
                "Uninstall PC Remote", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            if (r == MessageBoxResult.Cancel) return;
            deleteSettings = r == MessageBoxResult.Yes;
        }

        foreach (var p in Installation.RunningCopies())
        {
            try { p.Kill(); p.WaitForExit(5000); } catch { }
        }

        // Fingerprint unlock / lock-screen parts need admin rights to remove.
        if (Unlock.UnlockSetup.IsInstalled)
        {
            try { Unlock.UnlockSetup.RunElevatedAsync("--remove-unlock").GetAwaiter().GetResult(); }
            catch (Exception ex)
            {
                if (!quiet) MessageBox.Show($"The fingerprint-unlock parts couldn't be removed: {ex.Message}\nYou can remove them later by running PC Remote's setup again.", "Uninstall PC Remote");
            }
        }
        // "Always run as administrator": its sign-in task and firewall rule need admin rights to remove too.
        if (AdminMode.Enabled)
        {
            try { AdminMode.RemoveAsync().GetAwaiter().GetResult(); }
            catch (Exception ex)
            {
                if (!quiet) MessageBox.Show($"The run-as-administrator task couldn't be removed: {ex.Message}\nRemove \"{AdminMode.TaskName}\" in Task Scheduler, or run PC Remote's setup again.", "Uninstall PC Remote");
            }
        }
        Installation.Uninstall(deleteSettings);
        if (!quiet) MessageBox.Show("PC Remote was uninstalled.", "Uninstall PC Remote");
    }
}
