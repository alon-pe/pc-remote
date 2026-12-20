using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using PcRemote.Services;

namespace PcRemote.Viewer;

/// <summary>
/// "Be its screens" (1.4.0): which of this PC's monitors become screens for the other PC, and whether this PC's
/// mouse and keyboard work it. Each monitor shows its big number while this is open. Remembers the last choice.
/// </summary>
public sealed class ScreensStartWindow : Window
{
    private readonly List<(MonitorInfo Mon, CheckBox Box)> _boxes = [];
    private readonly CheckBox _input;
    private readonly List<Window> _numbers = [];
    private readonly Button _start;
    public ScreensChoice? Result { get; private set; }

    /// <summary>Asks; null when cancelled. [intro]: a line on top (e.g. "LAPTOP asks…"); [current]: ticked now.</summary>
    /// <param name="askFriend">1.5.0, a request from a PC that isn't a friend: an "Also be friends" tick.</param>
    /// <param name="closeAfter">Seconds after which it closes as Cancel (a request waits that long at most).</param>
    public static ScreensChoice? Ask(string pcName, string? intro, ScreensChoice? current = null, bool askFriend = false, int closeAfter = 0)
    {
        var w = new ScreensStartWindow(pcName, intro, current, askFriend);
        if (closeAfter > 0)
        {
            var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(closeAfter) };
            timer.Tick += (_, _) => { timer.Stop(); if (w.IsVisible) w.Close(); };
            timer.Start();
        }
        w.ShowDialog();
        return w.Result;
    }

    private readonly CheckBox? _friend;

    private ScreensStartWindow(string pcName, string? intro, ScreensChoice? current, bool askFriend = false)
    {
        Title = "PC Remote";
        Icon = Application.Current.MainWindow?.Icon;
        SizeToContent = SizeToContent.WidthAndHeight;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Topmost = true;
        var settings = App.Current.Settings;
        IReadOnlySet<string> ticked;
        bool useInput;
        lock (settings)
        {
            ticked = current?.Monitors ?? settings.ScreensMonitors.ToHashSet();
            useInput = current?.UseInput ?? settings.ScreensUseInput;
        }

        var p = new StackPanel { Margin = new Thickness(22, 18, 22, 18), MaxWidth = 460 };
        if (intro != null) p.Children.Add(new TextBlock { Text = intro, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) });
        p.Children.Add(new TextBlock { Text = $"Be {pcName}'s screens", FontSize = 18, FontWeight = FontWeights.SemiBold });
        p.Children.Add(new TextBlock
        {
            Text = $"The monitors you tick become extra screens for {pcName}: drag its windows onto them. " +
                   "You can give each one back, or take it again, any time (the tab at the top of each screen, or the bar on " + pcName + ").",
            TextWrapping = TextWrapping.Wrap, Opacity = 0.75, Margin = new Thickness(0, 6, 0, 12),
        });
        var monitors = ScreensSession.Monitors();
        for (int i = 0; i < monitors.Count; i++)
        {
            var m = monitors[i];
            var box = new CheckBox
            {
                Content = $"Monitor {i + 1}{(m.Primary ? " (main)" : "")} · {m.Width}×{m.Height}",
                IsChecked = ticked.Count == 0 || ticked.Contains(m.DeviceName),
                Margin = new Thickness(0, 3, 0, 3),
            };
            box.Checked += (_, _) => Validate();
            box.Unchecked += (_, _) => Validate();
            _boxes.Add((m, box));
            p.Children.Add(box);
        }
        _input = new CheckBox
        {
            Content = $"Use this PC's mouse and keyboard on {pcName}",
            IsChecked = useInput,
            Margin = new Thickness(0, 14, 0, 2),
        };
        _input.Checked += (_, _) => Validate();
        _input.Unchecked += (_, _) => Validate();
        p.Children.Add(_input);
        p.Children.Add(new TextBlock
        {
            Text = $"Like a mouse and keyboard plugged into {pcName}: the pointer moves over all its screens, its own too. " +
                   $"Ctrl+Alt+Shift+M gives them back to this PC, and again to {pcName}. Its own mouse and keyboard keep working. " +
                   "Tick no monitors to use only the mouse and keyboard.",
            TextWrapping = TextWrapping.Wrap, Opacity = 0.75, FontSize = 12, Margin = new Thickness(22, 0, 0, 0),
        });
        if (askFriend)
        {
            _friend = new CheckBox { Content = new TextBlock { Text = $"Also be friends with {pcName} (connect without asking next time)", TextWrapping = TextWrapping.Wrap }, IsChecked = true, Margin = new Thickness(0, 14, 0, 0) };
            p.Children.Add(_friend);
        }
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        _start = new Button { Content = current == null ? "Start" : "Apply", IsDefault = true, Padding = new Thickness(18, 5, 18, 5), Margin = new Thickness(0, 0, 8, 0) };
        _start.Click += (_, _) =>
        {
            Result = new ScreensChoice(_boxes.Where(b => b.Box.IsChecked == true).Select(b => b.Mon.DeviceName).ToHashSet(), _input.IsChecked == true, _friend?.IsChecked == true);
            Close();
        };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Padding = new Thickness(18, 5, 18, 5) };
        buttons.Children.Add(_start);
        buttons.Children.Add(cancel);
        p.Children.Add(buttons);
        Content = p;

        Loaded += (_, _) => ShowNumbers(monitors);
        Closed += (_, _) => { foreach (var n in _numbers) n.Close(); };
        Validate();
    }

    // At least one monitor, or the mouse and keyboard alone (1.4.3).
    private void Validate()
    {
        if (_start != null) _start.IsEnabled = _boxes.Any(b => b.Box.IsChecked == true) || _input.IsChecked == true;
    }

    /// <summary>A big number in the middle of each monitor, so the boxes are easy to match.</summary>
    private void ShowNumbers(List<MonitorInfo> monitors)
    {
        for (int i = 0; i < monitors.Count; i++)
        {
            var m = monitors[i];
            var w = new Window
            {
                WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = Brushes.Transparent, Topmost = true,
                ShowInTaskbar = false, ShowActivated = false, ResizeMode = ResizeMode.NoResize, Width = 220, Height = 220,
                Content = new Border
                {
                    Background = new SolidColorBrush(Color.FromArgb(0xD0, 0x15, 0x17, 0x1C)), CornerRadius = new CornerRadius(20),
                    Child = new TextBlock { Text = (i + 1).ToString(), FontSize = 130, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
                },
            };
            w.SourceInitialized += (_, _) =>
            {
                var hwnd = new WindowInteropHelper(w).Handle;
                // Its own size in physical pixels on that monitor's DPI is close enough: centred roughly.
                SetWindowPos(hwnd, IntPtr.Zero, m.X + m.Width / 2 - 110, m.Y + m.Height / 2 - 220, 0, 0, 0x0001 | 0x0004 | 0x0010);
            };
            w.Show();
            _numbers.Add(w);
        }
        Activate();
    }

    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
}
