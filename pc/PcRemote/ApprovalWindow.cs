using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using PcRemote.Services;

namespace PcRemote;

/// <summary>
/// "Allow this device to control this PC?" for a phone or PC that isn't ★ trusted or My phone. Three answers:
/// this time, always (★), or no. Closes by itself (no) after <see cref="Seconds"/> seconds.
/// </summary>
public sealed class ApprovalWindow : Window
{
    public const int Seconds = 90;
    public Approval Answer { get; private set; } = Approval.No;

    public ApprovalWindow(string device, bool isPc, string route, string? replaces = null, int limit = 1)
    {
        Title = "PC Remote: allow this device?";
        SizeToContent = SizeToContent.WidthAndHeight;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Topmost = true;
        ShowInTaskbar = true;
        Background = (Brush)FindResource("Bg");
        FontFamily = (FontFamily)FindResource("UiFont");

        var p = new StackPanel { Margin = new Thickness(24), MaxWidth = 460 };
        p.Children.Add(new TextBlock
        {
            Text = $"Allow \"{device}\" to control this PC?",
            FontSize = 18, FontWeight = FontWeights.SemiBold, Foreground = (Brush)FindResource("Fg"), TextWrapping = TextWrapping.Wrap,
        });
        p.Children.Add(new TextBlock
        {
            Text = $"It's trying to connect {route}. Allow it only if you know this {(isPc ? "PC" : "phone")}.\n\n" +
                   "Allow this time: it can connect now (and reconnect within 10 minutes). Next time you're asked again.\n" +
                   "Always allow: it becomes trusted and connects without asking. Change that under Home › Trusted devices.",
            Margin = new Thickness(0, 10, 0, 0), Foreground = (Brush)FindResource("Body"), TextWrapping = TextWrapping.Wrap,
        });
        // The device limit is reached: Allow makes room by disconnecting the device connected longest.
        if (replaces != null)
            p.Children.Add(new Border
            {
                Background = (Brush)FindResource("WarnBg"), CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 8, 12, 8),
                Margin = new Thickness(0, 12, 0, 0),
                Child = new TextBlock
                {
                    Text = $"Allowing it disconnects \"{replaces}\" ({(limit == 1 ? "only 1 device at a time" : $"up to {limit} devices at a time")}: " +
                           "Settings › Devices connected at the same time). Don't allow keeps it connected.",
                    Foreground = (Brush)FindResource("Warn"), TextWrapping = TextWrapping.Wrap,
                },
            });
        var countdown = new TextBlock { Margin = new Thickness(0, 12, 0, 0), Foreground = (Brush)FindResource("Muted"), FontSize = 12 };
        p.Children.Add(countdown);

        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        Button Make(string text, Approval a, string? style = null)
        {
            var b = new Button { Content = text, Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(14, 6, 14, 6) };
            if (style != null) b.Style = (Style)FindResource(style);
            b.Click += (_, _) => { Answer = a; Close(); };
            return b;
        }
        buttons.Children.Add(Make("Don't allow", Approval.No));
        buttons.Children.Add(Make("Always allow (trust)", Approval.Trust));
        var once = Make("Allow this time", Approval.Once, "Primary");
        buttons.Children.Add(once);
        p.Children.Add(buttons);
        Content = p;

        int left = Seconds;
        void Tick() => countdown.Text = $"Not allowed automatically in {left} s.";
        Tick();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) => { if (--left <= 0) { Answer = Approval.No; Close(); } else Tick(); };
        Loaded += (_, _) => { timer.Start(); Activate(); };
        Closed += (_, _) => timer.Stop();
    }

    /// <summary>Lets code close the question without an answer (the device gave up).</summary>
    public void Cancel() { Answer = Approval.No; Close(); }
}
