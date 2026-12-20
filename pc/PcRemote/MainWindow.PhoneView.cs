using System.Windows;
using System.Windows.Controls;
using PcRemote.Services;
using PcRemote.Services.Remote;
using PcRemote.Viewer;

namespace PcRemote;

/// <summary>
/// View phone (1.6.0): the eye on My phone and on trusted phones (Home › Trusted devices) makes a 6-digit code just for
/// this. The phone types it in Enter a code, connects, and shares its screen (Android asks first); it shows in a
/// <see cref="PhoneViewWindow"/>. Watching only for now.
/// </summary>
public partial class MainWindow
{
    private ConnectCode? _viewCode;
    private Window? _viewDialog;
    private string? _viewPhoneId;

    private void SetUpPhoneView()
    {
        A.Host.OpenPhoneView = (s, w, h) => Dispatcher.Invoke(() =>
        {
            var dlg = _viewDialog;
            _viewDialog = null;
            dlg?.Close();
            var win = new PhoneViewWindow(s, w, h);
            win.Show();
            AddActivity($"{s.DeviceName} is showing its screen");
            return win;
        });
    }

    private Button ViewPhoneButton(KnownPhone d)
    {
        string name = d.Name.Length > 0 ? d.Name : "this phone";
        var b = new Button { Style = (Style)FindResource("IconButton"), Content = "", ToolTip = $"See {name}'s screen on this PC" };
        System.Windows.Automation.AutomationProperties.SetName(b, $"View {name}'s screen");
        b.Click += (_, _) => ShowViewPhoneCode(d);
        return b;
    }

    private void ShowViewPhoneCode(KnownPhone d)
    {
        string name = d.Name.Length > 0 ? d.Name : "the phone";
        StopViewCode();
        string mp = A.Settings.RemoteMeetingPoint.Length > 0 ? A.Settings.RemoteMeetingPoint : RemoteAccess.DefaultMeetingPoint;
        // The Connect link (this PC's current addresses) with share=1: the phone shares its screen instead of
        // controlling this PC. Only this phone may: the code alone isn't enough (see RemoteHost.OnPhoneView).
        var code = new ConnectCode(() => Dispatcher.Invoke(() => ConnectUri(WebServer.GetLocalIPv4(), bt: false) + "&share=1"), mp);
        _viewCode = code;
        _viewPhoneId = d.PhoneId;
        A.Host.WantPhoneView(d.PhoneId);
        string c = code.Start();

        var title = Text($"See {name}'s screen", "Fg", bold: true);
        var codeText = new TextBlock { Text = $"{c[..3]} {c[3..]}", FontSize = 40, FontWeight = FontWeights.SemiBold, Foreground = B("Accent"), Margin = new Thickness(0, 12, 0, 4) };
        var how = Text($"On {name}: open PC Remote, tap Enter a code and type this code. The phone asks before it shares " +
                       "its screen. Works once, for 10 minutes." +
                       (A.Host.Remote.Enabled ? "" : " The phone must be on this PC's network (Access from anywhere is off)."), "Muted", 6);
        how.TextWrapping = TextWrapping.Wrap;
        var state = Text("", "Fg", 10);
        state.TextWrapping = TextWrapping.Wrap;
        var cancel = new Button { Content = "Cancel", IsCancel = true, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        var body = new StackPanel { Margin = new Thickness(22) };
        body.Children.Add(title);
        body.Children.Add(codeText);
        body.Children.Add(how);
        body.Children.Add(state);
        body.Children.Add(cancel);
        var dlg = new Window
        {
            Title = "PC Remote", Owner = this, Width = 400, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = B("Card"), Content = body, Icon = Icon,
        };
        _viewDialog = dlg;
        code.Ended += used => Dispatcher.BeginInvoke(() =>
        {
            if (_viewDialog != dlg) return;
            if (used is { } u)
            {
                codeText.Visibility = Visibility.Collapsed;
                how.Visibility = Visibility.Collapsed;
                state.Text = $"{(u.Name.Length > 0 ? u.Name : name)} used the code. Waiting for it to allow sharing its screen…";
            }
            else state.Text = "The code expired. Close this and click View phone again for a new one.";
        });
        dlg.Closed += (_, _) =>
        {
            if (_viewDialog != dlg) return; // closed because the phone started sharing
            _viewDialog = null;
            StopViewCode();
        };
        dlg.Show();
    }

    private void StopViewCode()
    {
        _viewCode?.Dispose();
        _viewCode = null;
        if (_viewPhoneId != null) A.Host.CancelPhoneView(_viewPhoneId);
        _viewPhoneId = null;
    }
}
