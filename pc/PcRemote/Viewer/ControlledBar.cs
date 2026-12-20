using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using PcRemote.Services;

namespace PcRemote.Viewer;

/// <summary>
/// A small always-on-top bar at the top of the main screen while another PC, or anything over the internet,
/// controls this PC: who it is, and a button to cut them off. (Phones on the same network don't show it.)
/// Three sizes (1.4.4, 1.4.5): the full bar (text and buttons); "–" makes it the small bar (red dot and icons:
/// screens, pause, stop; click the dot for the full bar again); "–" there makes it a tab (red dot and ▾, click to
/// open the bar again). Drag any of them left or right along the top. Size and place are remembered.
/// Pause (with another PC's mouse and keyboard in use) hands them back to it and takes them again, like
/// Ctrl+Alt+Shift+M there.
/// </summary>
public sealed class ControlledBar : Window
{
    private readonly TextBlock _text = new() { Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
    private List<ClientSession> _sessions = [];
    // Screens sessions whose mouse and keyboard were in use: Pause stays (as Resume) after they're handed back.
    private readonly HashSet<ClientSession> _inputUsed = [];
    private readonly Button _screens, _pause, _stop, _screensIcon, _pauseIcon, _stopIcon;
    private readonly TextBlock _dot;
    private readonly Border _full, _small, _tab;
    private bool _collapsed, _smallBar;
    private double _x; // the bar's middle, as a share of the work area's width

    // Dragging: where the mouse and the bar's middle were when it started (device-independent pixels).
    private Point? _dragFrom;
    private double _dragX;
    private bool _dragged;

    private static SolidColorBrush Red => new(Color.FromRgb(0xFF, 0x5A, 0x5A));
    private static SolidColorBrush Dark(byte alpha) => new(Color.FromArgb(alpha, 0x15, 0x17, 0x1C));

    public ControlledBar()
    {
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        SizeToContent = SizeToContent.WidthAndHeight;
        var settings = App.Current.Settings;
        lock (settings)
        {
            _x = Math.Clamp(settings.ControlledBarX, 0, 1);
            _collapsed = settings.ControlledBarCollapsed;
            _smallBar = settings.ControlledBarSmall;
        }

        // The full bar.
        _screens = TextBtn("Screens ▾", (b) => ShowScreensMenu(b));
        _pause = TextBtn("Pause", _ => TogglePause());
        _stop = TextBtn("Stop", _ => StopAll());
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(new TextBlock { Text = "●  ", Foreground = Red, VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(_text);
        row.Children.Add(_screens);
        row.Children.Add(_pause);
        row.Children.Add(_stop);
        row.Children.Add(FlatBtn("–", "Make this bar smaller (icons only)", () => SetSmall(true)));
        _full = Bar(row, new Thickness(14, 6, 4, 6));

        // The small bar: the red dot (click: the full bar again) and icons.
        _dot = new TextBlock { Text = "●", Foreground = Red, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 10, 0), Cursor = Cursors.Hand };
        _screensIcon = IconBtn("", "Screens: which of its monitors to use, its mouse and keyboard", b => ShowScreensMenu(b));
        _pauseIcon = IconBtn("", "", _ => TogglePause());
        _stopIcon = IconBtn("", "Stop", _ => StopAll());
        var smallRow = new StackPanel { Orientation = Orientation.Horizontal };
        smallRow.Children.Add(_dot);
        smallRow.Children.Add(_screensIcon);
        smallRow.Children.Add(_pauseIcon);
        smallRow.Children.Add(_stopIcon);
        smallRow.Children.Add(FlatBtn("–", "Make it just a tab (the red dot stays)", () => SetCollapsed(true)));
        _small = Bar(smallRow, new Thickness(10, 3, 4, 3));

        // Collapsed: the ▾ tab of the screen windows, with the red dot kept as a sign this PC is in use.
        var tabRow = new StackPanel { Orientation = Orientation.Horizontal };
        tabRow.Children.Add(new TextBlock { Text = "●", Foreground = Red, FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
        tabRow.Children.Add(new TextBlock { Text = "▾", Foreground = Brushes.White, FontSize = 11, VerticalAlignment = VerticalAlignment.Center });
        _tab = new Border { Background = Dark(0xC0), CornerRadius = new CornerRadius(0, 0, 8, 8), Padding = new Thickness(12, 1, 12, 3), Child = tabRow, Cursor = Cursors.Hand };

        foreach (var b in new[] { _full, _small, _tab })
        {
            b.MouseLeftButtonDown += DragStart;
            b.MouseMove += DragMove;
            b.MouseLeftButtonUp += DragEnd;
        }
        ShowSize();
        SizeChanged += (_, _) => Place();
    }

    private static Border Bar(UIElement child, Thickness padding) => new()
    {
        Background = Dark(0xE6), CornerRadius = new CornerRadius(0, 0, 10, 10), Padding = padding, Child = child,
        Cursor = Cursors.SizeWE, ToolTip = "Drag to move it left or right",
    };

    private static Button TextBtn(string text, Action<Button> click)
    {
        var b = new Button { Content = text, Padding = new Thickness(12, 2, 12, 2), Margin = new Thickness(0, 0, 6, 0), Cursor = Cursors.Arrow };
        b.Click += (_, _) => click(b);
        return b;
    }

    private static Button IconBtn(string glyph, string tip, Action<Button> click)
    {
        var b = new Button
        {
            Content = Glyph(glyph), Width = 32, Height = 26, Padding = new Thickness(0),
            Margin = new Thickness(0, 0, 4, 0), Cursor = Cursors.Arrow, ToolTip = tip,
        };
        b.Click += (_, _) => click(b);
        return b;
    }

    /// <summary>An icon: in a TextBlock of its own, as the app's button style sets its own font.</summary>
    private static TextBlock Glyph(string glyph) => new()
    {
        Text = glyph, FontSize = 13, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        FontFamily = Application.Current.TryFindResource("Icons") as FontFamily ?? new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
    };

    private static Button FlatBtn(string text, string tip, Action click)
    {
        var b = new Button
        {
            Content = text, Padding = new Thickness(8, 0, 8, 2), Background = Brushes.Transparent, BorderThickness = new Thickness(0),
            Foreground = Brushes.White, FontSize = 14, ToolTip = tip, Cursor = Cursors.Hand,
        };
        b.Click += (_, _) => click();
        return b;
    }

    /// <summary>Who counts: other PCs (viewer) and any connection from the internet.</summary>
    public static bool Shows(ClientSession s) => s.CompanionOf == null && (s.IsRemote || s.PhoneId.StartsWith("pc-"));

    public void Update(IEnumerable<ClientSession> all)
    {
        _sessions = all.Where(Shows).ToList();
        _inputUsed.RemoveWhere(s => !_sessions.Contains(s));
        foreach (var s in _sessions.Where(s => s.ScreensMode && s.ScreensInput)) _inputUsed.Add(s);
        if (_sessions.Count == 0) { Hide(); return; }
        string who = string.Join(", ", _sessions.Where(s => !s.ScreensMode).Select(s => s.DeviceName + (s.IsRemote ? " (internet)" : "")));
        var screens = _sessions.Where(s => s.ScreensMode).ToList();
        string shows = string.Join(", ", screens.Select(s => s.DeviceName));
        bool paused = screens.Count > 0 && screens.All(s => s.ScreensPaused);
        // What of each PC is in use: its screens, its mouse and keyboard (1.4.3: those alone too), or nothing now.
        static string Uses(ClientSession s) => (s.Screens.Any(x => x.On), s.ScreensInput) switch
        {
            (true, true) => $"the screens, mouse and keyboard of {s.DeviceName}",
            (true, false) => $"the screens of {s.DeviceName}",
            (false, true) => $"the mouse and keyboard of {s.DeviceName}",
            _ => $"{s.DeviceName} (no screens or mouse now)",
        };
        _text.Text = screens.Count == 0 ? $"Being controlled by {who}"
            : (paused ? $"{shows}: screens paused" : "Using " + string.Join(", ", screens.Select(Uses))) + (who.Length > 0 ? $" · controlled by {who}" : "");
        _tab.ToolTip = _text.Text + " (click to open, drag to move)";
        _dot.ToolTip = _text.Text + " (click for the full bar)";
        _screens.ToolTip = "Which of its monitors to use, its mouse and keyboard, pause";
        var screensShown = screens.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        _screens.Visibility = _screensIcon.Visibility = screensShown;

        // Pause: only while another PC's mouse and keyboard are (or were) in use here, and its screens aren't paused.
        var input = InputSessions();
        bool inputOn = input.Any(s => s.ScreensInput);
        string names = string.Join(", ", input.Select(s => s.DeviceName));
        _pause.Visibility = _pauseIcon.Visibility = input.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        _pause.Content = inputOn ? "Pause" : "Resume";
        _pauseIcon.Content = Glyph(inputOn ? "" : ""); // pause / play
        _pause.ToolTip = _pauseIcon.ToolTip = inputOn
            ? $"Hand {names}'s mouse and keyboard back to it (like Ctrl+Alt+Shift+M there)"
            : $"Use {names}'s mouse and keyboard here again (like Ctrl+Alt+Shift+M there)";
        _stop.ToolTip = _stopIcon.ToolTip = screens.Count > 0 ? "Stop: end the connection (its screens and mouse go back to it)" : "Stop: cut them off";
        if (!IsVisible) Show();
        Place();
    }

    private List<ClientSession> InputSessions() =>
        _sessions.Where(s => s.ScreensMode && !s.ScreensPaused && _inputUsed.Contains(s)).ToList();

    /// <summary>Hands the mouse and keyboard back (any in use) or takes them all again.</summary>
    private void TogglePause()
    {
        var input = InputSessions();
        bool on = !input.Any(s => s.ScreensInput);
        foreach (var s in input) _ = s.SendJsonAsync(new { t = "xsctl", input = on });
    }

    private void StopAll()
    {
        foreach (var s in _sessions) s.Close();
    }

    private void ShowSize() => Content = _collapsed ? _tab : _smallBar ? _small : _full;

    private void SetCollapsed(bool collapsed)
    {
        _collapsed = collapsed;
        ShowSize();
        var settings = App.Current.Settings;
        lock (settings) { settings.ControlledBarCollapsed = collapsed; settings.Save(); }
    }

    private void SetSmall(bool small)
    {
        _smallBar = small;
        ShowSize();
        var settings = App.Current.Settings;
        lock (settings) { settings.ControlledBarSmall = small; settings.Save(); }
    }

    // ---------------------------------------------------------------- dragging along the top

    private Point MouseOnScreen(MouseEventArgs e)
    {
        var p = PointToScreen(e.GetPosition(this));
        var source = PresentationSource.FromVisual(this);
        return source?.CompositionTarget != null ? source.CompositionTarget.TransformFromDevice.Transform(p) : p;
    }

    private void DragStart(object sender, MouseButtonEventArgs e)
    {
        _dragFrom = MouseOnScreen(e);
        _dragX = Left + ActualWidth / 2;
        _dragged = false;
        ((UIElement)sender).CaptureMouse();
        e.Handled = true;
    }

    private void DragMove(object sender, MouseEventArgs e)
    {
        if (_dragFrom is not { } from || e.LeftButton != MouseButtonState.Pressed) return;
        double dx = MouseOnScreen(e).X - from.X;
        if (!_dragged && Math.Abs(dx) < 4) return; // a click, not a drag
        _dragged = true;
        var area = SystemParameters.WorkArea;
        _x = Math.Clamp((_dragX + dx - area.Left) / area.Width, 0, 1);
        Place();
    }

    private void DragEnd(object sender, MouseButtonEventArgs e)
    {
        if (_dragFrom == null) return;
        _dragFrom = null;
        ((UIElement)sender).ReleaseMouseCapture();
        if (_dragged)
        {
            var settings = App.Current.Settings;
            lock (settings) { settings.ControlledBarX = _x; settings.Save(); }
        }
        else if (sender == _tab) SetCollapsed(false); // a click on the tab opens the bar again
        else if (sender == _small) SetSmall(false);   // a click on the small bar's red dot: the full bar
    }

    /// <summary>At the top of the main screen, its middle at [_x] of the width, kept fully on the screen.</summary>
    private void Place()
    {
        var area = SystemParameters.WorkArea;
        double w = ActualWidth;
        Left = Math.Clamp(area.Left + _x * area.Width - w / 2, area.Left, Math.Max(area.Left, area.Right - w));
        Top = area.Top;
    }

    /// <summary>For --ui-shot: the bar as it looks (0 full, 1 small, 2 tab) at [x], with Pause shown.</summary>
    internal void ShowForPicture(string text, int size, double x)
    {
        _text.Text = text;
        _x = x;
        _collapsed = size == 2;
        _smallBar = size == 1;
        ShowSize();
        if (!IsVisible) Show();
        Place();
    }

    /// <summary>Per PC showing this PC's screens: each of its monitors (on/off), its mouse and keyboard, pause/resume.</summary>
    private void ShowScreensMenu(Button from) => ShowScreensMenu(from, _sessions);

    /// <summary>Also used by Home's ⚙ on a PC that uses this PC's screens.</summary>
    public static void ShowScreensMenu(Button from, IEnumerable<ClientSession> sessions)
    {
        var menu = new ContextMenu { PlacementTarget = from, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        foreach (var s in sessions.Where(x => x.ScreensMode))
        {
            var target = s;
            if (menu.Items.Count > 0) menu.Items.Add(new Separator());
            foreach (var (n, on) in s.Screens)
            {
                var item = new MenuItem { Header = $"{s.DeviceName}: monitor {n}", IsCheckable = true, IsChecked = on, IsEnabled = !s.ScreensPaused };
                item.Click += (_, _) => _ = target.SendJsonAsync(new { t = "xsctl", screen = n, on = !on });
                menu.Items.Add(item);
            }
            var input = new MenuItem { Header = $"Use {s.DeviceName}'s mouse and keyboard", IsCheckable = true, IsChecked = s.ScreensInput };
            input.Click += (_, _) => _ = target.SendJsonAsync(new { t = "xsctl", input = !target.ScreensInput });
            menu.Items.Add(input);
            // 1.5.1: mouse across the edge (that PC's setting): where that PC is from this one.
            var edge = new MenuItem { Header = "Mouse across the screen edge" };
            string name = s.DeviceName.Replace(" (PC)", "");
            foreach (var (header, value) in new[] { ("Off (Ctrl+Alt+Shift+M only)", ""), ($"{name} is on the left of this PC", "right"), ($"{name} is on the right of this PC", "left") })
            {
                var item = new MenuItem { Header = header, IsCheckable = true, IsChecked = target.ScreensEdge == value };
                item.Click += (_, _) => _ = target.SendJsonAsync(new { t = "xsctl", edge = value });
                edge.Items.Add(item);
            }
            menu.Items.Add(edge);
            var pause = new MenuItem { Header = s.ScreensPaused ? "Resume" : "Pause (all its monitors back to it)" };
            pause.Click += (_, _) => _ = target.SendJsonAsync(new { t = "xsctl", pause = !target.ScreensPaused });
            menu.Items.Add(pause);
        }
        menu.IsOpen = true;
    }
}
