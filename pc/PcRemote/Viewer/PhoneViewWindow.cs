using System.Buffers.Binary;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PcRemote.Services;
using PcRemote.Services.Video;

namespace PcRemote.Viewer;

/// <summary>
/// Shows a trusted phone's screen (View phone on Home › Trusted devices). The phone sends H.264 the same way this PC
/// sends it to phones ('V' ‖ flags ‖ width u16 BE ‖ height u16 BE ‖ Annex-B); each packet is confirmed with
/// {t: "pvack"} so the phone never has more than a few on the way.
///
/// Control (when the phone has PC Remote's accessibility service on, {t: "pvctl", on}): a click is a tap, holding
/// still for half a second a long press, dragging a swipe (the finger follows the path, at the drag's speed), the
/// wheel scrolls, right-click is Back; the bar has Back, Home, Recent apps and Notifications. Sent as
/// {t: "pvin", g: [x, y, …], ms} with points 0..1 across the phone's screen, or {t: "pvin", a: "back"|…}.
/// </summary>
public sealed class PhoneViewWindow : Window
{
    private readonly ClientSession _session;
    private readonly Image _image = new() { Stretch = Stretch.Uniform };
    private readonly TextBlock _status = new() { Foreground = Brushes.White, Opacity = 0.7, FontSize = 12, Margin = new Thickness(10, 6, 10, 6) };
    private WriteableBitmap? _bitmap;
    private readonly H264Decoder _decoder = new();
    private readonly object _gate = new();
    private readonly Queue<byte[]> _packets = new();
    private readonly AutoResetEvent _ready = new(false);
    private volatile bool _closing;
    private bool _phoneEnded;
    private int _frames, _bytes, _w, _h;
    private bool _paused, _control;
    private readonly StackPanel _keys = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(4, 2, 4, 2) };
    private readonly TextBlock _pausedNote = new()
    {
        Foreground = Brushes.White, FontSize = 16, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(24),
        Visibility = Visibility.Collapsed,
    };

    public PhoneViewWindow(ClientSession session, int w, int h)
    {
        _session = session;
        Title = $"{session.DeviceName} — PC Remote";
        Background = Brushes.Black;
        Icon = Application.Current.MainWindow?.Icon;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        // The phone's shape, about 85% of the screen's height.
        if (w > 0 && h > 0) FitTo(w, h); else { Height = SystemParameters.WorkArea.Height * 0.85; Width = Math.Max(320, (Height - 76) * 9 / 19.5 + 16); }

        var root = new DockPanel();
        foreach (var (glyph, tip, a) in new[] { ("\uE72B", "Back (or right-click)", "back"), ("\uE80F", "Home", "home"),
                     ("\uE7C4", "Recent apps", "recents"), ("\uEA8F", "Notifications", "notifications") })
        {
            var b = new Button
            {
                Content = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 16, ToolTip = tip,
                Width = 44, Height = 34, Margin = new Thickness(2, 0, 2, 0), Foreground = Brushes.White,
                Template = BarButtonTemplate(), IsEnabled = false,
            };
            ToolTipService.SetShowOnDisabled(b, true);
            System.Windows.Automation.AutomationProperties.SetName(b, tip);
            b.Click += (_, _) => Global(a);
            _keys.Children.Add(b);
        }
        var barRow = new DockPanel();
        DockPanel.SetDock(_keys, Dock.Left);
        barRow.Children.Add(_keys);
        _status.VerticalAlignment = VerticalAlignment.Center;
        _status.TextTrimming = TextTrimming.CharacterEllipsis;
        barRow.Children.Add(_status);
        var bar = new Border { Background = new SolidColorBrush(Color.FromRgb(24, 24, 24)), Child = barRow };
        DockPanel.SetDock(bar, Dock.Bottom);
        root.Children.Add(bar);
        var picture = new Grid();
        picture.Children.Add(_image);
        picture.Children.Add(new Border { Background = new SolidColorBrush(Color.FromArgb(170, 0, 0, 0)), Child = _pausedNote,
            Visibility = Visibility.Collapsed });
        root.Children.Add(picture);
        Content = root;
        _cover = (Border)picture.Children[1];
        _status.Text = $"Waiting for {session.DeviceName}'s screen…";

        var tick = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        tick.Tick += (_, _) =>
        {
            if (_phoneEnded) return;
            if (_paused) _status.Text = $"{_session.DeviceName}'s screen · paused on the phone";
            else if (_w > 0) _status.Text = $"{(_control ? "click to tap, drag to swipe" : "watching only (turn on control on the phone)")} · {_frames} fps · {_bytes * 8 / 1e6:F1} Mbit/s · {_w}×{_h}";
            _frames = 0; _bytes = 0;
        };
        tick.Start();
        Closed += (_, _) =>
        {
            tick.Stop();
            _closing = true;
            _ready.Set();
            if (!_phoneEnded) _ = _session.SendJsonAsync(new { t = "pv", on = false, reason = $"{PcRemote.App.Current.Settings.PcName} stopped watching." });
        };
        new Thread(DecodeLoop) { IsBackground = true, Name = "PhoneView decode" }.Start();

        _image.MouseLeftButtonDown += Image_Down;
        _image.MouseMove += Image_Move;
        _image.MouseLeftButtonUp += Image_Up;
        _image.MouseRightButtonUp += (_, e) => { if (_control) { Global("back"); e.Handled = true; } };
        _image.MouseWheel += Image_Wheel;
        _press.Tick += (_, _) => LongPress();
        _wheelSend.Tick += (_, _) => SendWheel();
    }

    /// <summary>A packet from the phone (any thread). Older ones are kept: every picture builds on the one before.</summary>
    public void OnPacket(byte[] p)
    {
        if (_closing) return;
        lock (_gate) _packets.Enqueue(p);
        _ready.Set();
    }

    private readonly Border _cover;

    /// <summary>The phone's shape: upright about 85% of the screen's height, sideways about 85% of its width.</summary>
    private void FitTo(int w, int h)
    {
        var area = SystemParameters.WorkArea;
        if (w > h)
        {
            Width = Math.Min(area.Width * 0.85, (area.Height * 0.85 - 76) * w / h + 16);
            Height = (Width - 16) * h / w + 76;
        }
        else
        {
            Height = area.Height * 0.85;
            Width = Math.Max(320, (Height - 76) * w / h + 16);
        }
    }

    /// <summary>A plain round-cornered button for the bar: the glyph centred, a light fill on hover, dim when off.
    /// (The app's own button style pads too much for a 16 px icon and cut it off.)</summary>
    private static ControlTemplate BarButtonTemplate()
    {
        var border = new FrameworkElementFactory(typeof(Border)) { Name = "bg" };
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
        border.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        var content = new FrameworkElementFactory(typeof(ContentPresenter));
        content.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
        content.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(content);
        var t = new ControlTemplate(typeof(Button)) { VisualTree = border };
        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty, new SolidColorBrush(Color.FromArgb(50, 255, 255, 255)), "bg"));
        var pressed = new Trigger { Property = System.Windows.Controls.Primitives.ButtonBase.IsPressedProperty, Value = true };
        pressed.Setters.Add(new Setter(Border.BackgroundProperty, new SolidColorBrush(Color.FromArgb(90, 255, 255, 255)), "bg"));
        var off = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
        off.Setters.Add(new Setter(UIElement.OpacityProperty, 0.35));
        t.Triggers.Add(hover);
        t.Triggers.Add(pressed);
        t.Triggers.Add(off);
        return t;
    }

    /// <summary>The phone says whether it can be controlled (its accessibility service is on).</summary>
    public void SetControl(bool on)
    {
        if (on != _control) Log.Write($"Phone screen: control {(on ? "on" : "off")} on {_session.DeviceName}");
        _control = on;
        foreach (UIElement b in _keys.Children) b.IsEnabled = on;
        _image.Cursor = on ? System.Windows.Input.Cursors.Hand : null;
    }

    // ---- control: mouse → finger

    private readonly List<(double X, double Y)> _path = [];
    private readonly System.Diagnostics.Stopwatch _held = new();
    private readonly System.Windows.Threading.DispatcherTimer _press = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly System.Windows.Threading.DispatcherTimer _wheelSend = new() { Interval = TimeSpan.FromMilliseconds(90) };
    private bool _down, _pressed, _moved;
    private Point _downAt;
    private double _wheel;
    private (double X, double Y) _wheelAt;

    private bool CanControl => _control && !_paused && !_phoneEnded && _w > 0;

    /// <summary>A point on the picture as 0..1 across the phone's screen (the picture keeps the phone's shape, centred).</summary>
    private (double X, double Y) ToPhone(Point p)
    {
        double aw = _image.ActualWidth, ah = _image.ActualHeight;
        double scale = Math.Min(aw / _w, ah / _h);
        double ox = (aw - _w * scale) / 2, oy = (ah - _h * scale) / 2;
        return (Math.Clamp((p.X - ox) / (_w * scale), 0, 1), Math.Clamp((p.Y - oy) / (_h * scale), 0, 1));
    }

    private void Image_Down(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (!CanControl) return;
        _down = true; _pressed = false; _moved = false;
        _downAt = e.GetPosition(_image);
        _path.Clear();
        _path.Add(ToPhone(_downAt));
        _held.Restart();
        _press.Start();
        _image.CaptureMouse();
        e.Handled = true;
    }

    private void Image_Move(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_down || _pressed) return;
        var p = e.GetPosition(_image);
        if (!_moved && (p - _downAt).Length < 8) return;
        _moved = true;
        _press.Stop();
        var q = ToPhone(p);
        var last = _path[^1];
        if (Math.Abs(q.X - last.X) + Math.Abs(q.Y - last.Y) > 0.004 && _path.Count < 190) _path.Add(q);
    }

    private void Image_Up(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (!_down) return;
        _down = false;
        _press.Stop();
        _image.ReleaseMouseCapture();
        e.Handled = true;
        if (_pressed) return; // the long press went already
        if (!_moved) { Gesture([_path[0]], 50); return; } // tap
        _path.Add(ToPhone(e.GetPosition(_image)));
        Gesture(_path, Math.Clamp(_held.ElapsedMilliseconds, 60, 3000)); // swipe at the drag's speed
    }

    /// <summary>Held still for half a second: a long press (a bit longer on the phone, so it counts as one).</summary>
    private void LongPress()
    {
        _press.Stop();
        if (!_down || _moved) return;
        _pressed = true;
        Gesture([_path[0]], 700);
    }

    private void Image_Wheel(object sender, System.Windows.Input.MouseWheelEventArgs e)
    {
        if (!CanControl) return;
        _wheel += e.Delta / 120.0;
        _wheelAt = ToPhone(e.GetPosition(_image));
        if (!_wheelSend.IsEnabled) _wheelSend.Start();
        e.Handled = true;
    }

    /// <summary>Wheel notches gathered for a moment → one swipe (wheel up = content up = the finger moves down).</summary>
    private void SendWheel()
    {
        _wheelSend.Stop();
        double d = Math.Clamp(_wheel * 0.12, -0.6, 0.6);
        _wheel = 0;
        if (Math.Abs(d) < 0.01) return;
        var (x, y) = _wheelAt;
        double from = Math.Clamp(y - d / 2, 0.05, 0.95), to = Math.Clamp(y + d / 2, 0.05, 0.95);
        Gesture([(x, from), (x, to)], 160);
    }

    private void Gesture(List<(double X, double Y)> pts, long ms)
    {
        var flat = new List<double>(pts.Count * 2);
        foreach (var (x, y) in pts) { flat.Add(Math.Round(x, 4)); flat.Add(Math.Round(y, 4)); }
        _ = _session.SendJsonAsync(new { t = "pvin", g = flat, ms });
    }

    private void Global(string a)
    {
        if (CanControl) _ = _session.SendJsonAsync(new { t = "pvin", a });
    }

    /// <summary>The phone stopped sharing or disconnected: the window goes away.</summary>
    public void PhoneEnded(string why)
    {
        _phoneEnded = true;
        Log.Write($"Phone screen: {why}");
        Close();
    }

    /// <summary>The phone paused, or is picking another app or the entire screen.</summary>
    public void SetPaused(bool paused, string why)
    {
        _paused = paused;
        _pausedNote.Text = why.Length > 0 ? why : $"Paused on {_session.DeviceName}.";
        _pausedNote.Visibility = _cover.Visibility = paused ? Visibility.Visible : Visibility.Collapsed;
    }

    private void DecodeLoop()
    {
        while (!_closing)
        {
            _ready.WaitOne(500);
            while (!_closing)
            {
                byte[]? p;
                lock (_gate) p = _packets.Count > 0 ? _packets.Dequeue() : null;
                if (p == null) break;
                try { DecodeOne(p); } catch (Exception ex) { Log.Write($"Phone screen: decode failed: {ex.Message}"); }
                _ = _session.SendJsonAsync(new { t = "pvack" });
            }
        }
        _decoder.Dispose();
    }

    private void DecodeOne(byte[] p)
    {
        if (p.Length <= 6 || p[0] != (byte)'V') return;
        _bytes += p.Length;
        int w = BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(2)), h = BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(4));
        var pic = _decoder.Decode(p, 6, p.Length - 6);
        if (pic == null) return;
        Dispatcher.Invoke(() =>
        {
            if (_closing) return;
            if (_bitmap == null || _bitmap.PixelWidth != w || _bitmap.PixelHeight != h)
            {
                _bitmap = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgr32, null);
                _image.Source = _bitmap;
            }
            _bitmap.Lock();
            H264Decoder.ToBgra(pic, w, h, _bitmap.BackBuffer, _bitmap.BackBufferStride);
            _bitmap.AddDirtyRect(new Int32Rect(0, 0, w, h));
            _bitmap.Unlock();
            // Turned sideways or back: the window takes the new shape (same height).
            if (_w > 0 && (_w > _h) != (w > h) && WindowState == WindowState.Normal) FitTo(w, h);
            if (_w == 0) Log.Write($"Phone screen: first picture from {_session.DeviceName}, {w}x{h}");
            _w = w; _h = h;
            _frames++;
        });
    }
}
