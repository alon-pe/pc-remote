using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace PcRemote;

/// <summary>
/// A yes/no question at this PC that doesn't block anything while it's open and answers no by itself after
/// [seconds] (1.5.0: receive files?, be friends?, a PC's request). Optional tick box (e.g. "Also be friends").
/// [stillWanted]: checked every second; when it turns false (the device left) the question closes as no.
/// </summary>
public sealed class AskWindow : Window
{
    public bool Yes { get; private set; }
    public bool Ticked => _tick?.IsChecked == true;
    private readonly CheckBox? _tick;

    public static Task<(bool Yes, bool Ticked)> AskAsync(Window? owner, string title, string heading, string body, string yes, string no,
        string? tick = null, bool tickDefault = true, int seconds = ApprovalWindow.Seconds, Func<bool>? stillWanted = null)
    {
        var w = new AskWindow(title, heading, body, yes, no, tick, tickDefault, seconds, stillWanted);
        if (owner is { IsVisible: true }) w.Owner = owner;
        var done = new TaskCompletionSource<(bool, bool)>();
        w.Closed += (_, _) => done.TrySetResult((w.Yes, w.Yes && w.Ticked));
        w.Show();
        return done.Task;
    }

    private AskWindow(string title, string heading, string body, string yes, string no, string? tick, bool tickDefault, int seconds, Func<bool>? stillWanted)
    {
        Title = title;
        SizeToContent = SizeToContent.WidthAndHeight;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Topmost = true;
        ShowInTaskbar = true;
        Background = (Brush)FindResource("Bg");
        FontFamily = (FontFamily)FindResource("UiFont");

        var p = new StackPanel { Margin = new Thickness(24), MaxWidth = 460 };
        p.Children.Add(new TextBlock { Text = heading, FontSize = 18, FontWeight = FontWeights.SemiBold, Foreground = (Brush)FindResource("Fg"), TextWrapping = TextWrapping.Wrap });
        p.Children.Add(new TextBlock { Text = body, Margin = new Thickness(0, 10, 0, 0), Foreground = (Brush)FindResource("Body"), TextWrapping = TextWrapping.Wrap });
        if (tick != null)
        {
            _tick = new CheckBox { Content = tick, IsChecked = tickDefault, Margin = new Thickness(0, 14, 0, 0) };
            p.Children.Add(_tick);
        }
        var countdown = new TextBlock { Margin = new Thickness(0, 12, 0, 0), Foreground = (Brush)FindResource("Muted"), FontSize = 12 };
        p.Children.Add(countdown);
        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        var noButton = new Button { Content = no, Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(14, 6, 14, 6) };
        noButton.Click += (_, _) => { Yes = false; Close(); };
        var yesButton = new Button { Content = yes, Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(14, 6, 14, 6), Style = (Style)FindResource("Primary") };
        yesButton.Click += (_, _) => { Yes = true; Close(); };
        buttons.Children.Add(noButton);
        buttons.Children.Add(yesButton);
        p.Children.Add(buttons);
        Content = p;

        int left = seconds;
        void Tick() => countdown.Text = $"Answered \"{no}\" by itself in {left} s.";
        Tick();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) =>
        {
            if (--left <= 0 || stillWanted?.Invoke() == false) { Yes = false; Close(); }
            else Tick();
        };
        Loaded += (_, _) => { timer.Start(); Activate(); };
        Closed += (_, _) => timer.Stop();
    }
}
