using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using PcRemote.Services;

namespace PcRemote;

/// <summary>
/// Trust (1.2.15): Home › Trusted devices (My phone on top, then the trusted devices), the shield on each Connected
/// row and its right-click menu, and the shared steps: trust, stop trusting, choose My phone.
/// </summary>
public partial class MainWindow
{
    private const string MyPhoneGlyph = ""; // Home: "my own phone" (placeholder until a better icon is picked)

    private static readonly Geometry ShieldGeometry = Geometry.Parse(
        "M12,2.5 L4.5,5.4 L4.5,11.2 C4.5,16 7.7,20.1 12,21.5 C16.3,20.1 19.5,16 19.5,11.2 L19.5,5.4 Z");
    private static readonly Geometry CheckGeometry = Geometry.Parse("M8.6,12.2 L11,14.6 L15.6,9.7");

    /// <summary>The trust shield: filled with a check when trusted, an outline when not.</summary>
    private UIElement ShieldIcon(bool trusted)
    {
        var c = new Canvas { Width = 24, Height = 24 };
        c.Children.Add(new Path
        {
            Data = ShieldGeometry, StrokeThickness = 1.6, StrokeLineJoin = PenLineJoin.Round,
            Stroke = trusted ? B("Accent") : B("Muted"), Fill = trusted ? B("Accent") : Brushes.Transparent,
        });
        if (trusted)
            c.Children.Add(new Path
            {
                Data = CheckGeometry, Stroke = Brushes.White, StrokeThickness = 1.9,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round,
            });
        return new Viewbox { Width = 17, Height = 17, Child = c };
    }

    private UIElement MyPhoneIcon() => new TextBlock
    {
        Text = MyPhoneGlyph, FontFamily = (FontFamily)FindResource("Icons"), FontSize = 16, Foreground = B("Accent"),
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
    };

    /// <summary>The trust button of a device: My phone icon, filled shield (trusted) or outline (not trusted).</summary>
    private (UIElement Icon, string Tip) TrustLook(KnownPhone? d, string name)
    {
        if (d?.MyPhone == true) return (MyPhoneIcon(), $"My phone: connects without asking. Click to remove {name} as My phone (you choose whether it stays trusted)");
        if (d?.RemoteAllowed == true) return (ShieldIcon(true), $"Trusted: connects without asking. Click to stop trusting {name}");
        return (ShieldIcon(false), $"Not trusted: {name} is asked about every time it connects. Click to trust it");
    }

    private Button TrustButton(KnownPhone d)
    {
        string name = d.Name.Length > 0 ? d.Name : "this device";
        var (icon, tip) = TrustLook(d, name);
        var b = new Button { Style = (Style)FindResource("IconButton"), Content = icon, ToolTip = tip };
        System.Windows.Automation.AutomationProperties.SetName(b, tip);
        b.Click += async (_, _) => await ToggleTrustAsync(d.PhoneId, d.Name);
        return b;
    }

    private KnownPhone? Known(string phoneId)
    {
        if (phoneId.Length == 0) return null;
        lock (A.Settings) return A.Settings.KnownPhones.FirstOrDefault(p => p.PhoneId == phoneId);
    }

    /// <summary>My phone: asks whether it stays trusted. Trusted: stop trusting, after asking. Otherwise: trust it.</summary>
    private async Task ToggleTrustAsync(string phoneId, string name)
    {
        var d = Known(phoneId);
        if (d is { MyPhone: true }) await RemoveMyPhoneAsync(d);
        else if (d is { RemoteAllowed: true }) await StopTrustingAsync(d);
        else Trust(phoneId, name);
    }

    private void Trust(string phoneId, string name)
    {
        if (phoneId.Length == 0) return;
        lock (A.Settings)
        {
            var d = A.Settings.KnownPhones.FirstOrDefault(p => p.PhoneId == phoneId);
            if (d == null) A.Settings.KnownPhones.Insert(0, d = new KnownPhone { PhoneId = phoneId, Name = name, LastSeen = DateTime.Now });
            d.RemoteAllowed = true;
            A.Settings.Save();
        }
        AddActivity($"Trusted {name}");
        TrustChanged();
    }

    private static string NameOf(KnownPhone k) => k.Name.Length > 0 ? k.Name : "Phone";

    private static bool CanUnlock(KnownPhone d) => d.TrustedKey != null || d.PreApproved;

    private static string UnlockNote(KnownPhone d) =>
        CanUnlock(d) ? " Remove also turns off its fingerprint unlock." : "";

    /// <summary>Asks, then: not trusted and not My phone. Next time it connects, the PC asks about it.</summary>
    private async Task StopTrustingAsync(KnownPhone d)
    {
        string msg = $"Next time it connects, you'll be asked on this PC." +
                     (CanUnlock(d) ? " It also won't be able to unlock this PC with fingerprint." : "");
        if (ChoiceWindow.Ask(this, $"Stop trusting {NameOf(d)}?", msg, "Cancel", "Stop trusting") != 1) return;
        await UntrustAsync(d);
    }

    /// <summary>Not trusted, not My phone, no fingerprint unlock.</summary>
    private async Task UntrustAsync(KnownPhone d)
    {
        if (CanUnlock(d))
        {
            var err = await A.Host.Unlock.SetTrustedAsync(d, false);
            if (err != null) MessageBox.Show(this, $"{NameOf(d)} may still be able to unlock this PC: {err}\n\nCheck Settings › Unlock with phone.", "PC Remote");
        }
        lock (A.Settings)
        {
            d.RemoteAllowed = false;
            d.MyPhone = false;
            A.Settings.Save();
        }
        A.Host.ForgetRecent(d.PhoneId);
        AddActivity($"Stopped trusting {NameOf(d)}");
        TrustChanged();
        RefreshUnlockUi();
    }

    /// <summary>The Home icon on My phone: it stops being My phone; keep it trusted, or stop trusting it too.</summary>
    private async Task RemoveMyPhoneAsync(KnownPhone d)
    {
        int a = ChoiceWindow.Ask(this, $"{NameOf(d)} stops being My phone",
            "Keep trusted: it moves to Also trusted and still connects without asking. Remove: it's asked about every time it connects." + UnlockNote(d),
            "Cancel", "Remove", "Keep trusted");
        if (a == 0) return;
        if (a == 1) { await UntrustAsync(d); return; }
        lock (A.Settings) { d.MyPhone = false; d.RemoteAllowed = true; A.Settings.Save(); }
        AddActivity($"{NameOf(d)} is no longer My phone (still trusted)");
        TrustChanged();
    }

    /// <summary>Makes [p] My phone. If another phone is My phone, asks whether that one stays trusted.</summary>
    private async Task SetMyPhoneAsync(KnownPhone p)
    {
        KnownPhone? mine;
        lock (A.Settings) mine = A.Settings.KnownPhones.FirstOrDefault(x => x.MyPhone);
        if (mine == p) return;
        bool untrustOld = false;
        if (mine != null)
        {
            int a = ChoiceWindow.Ask(this, $"Make {NameOf(p)} My phone?",
                $"{NameOf(mine)} stops being My phone. Keep trusted: it moves to Also trusted. Remove: it's asked about every time it connects." + UnlockNote(mine),
                "Cancel", "Remove", "Keep trusted");
            if (a == 0) return;
            untrustOld = a == 1;
        }
        lock (A.Settings)
        {
            if (mine != null) { mine.MyPhone = false; mine.RemoteAllowed = true; }
            p.MyPhone = true;
            A.Settings.Save();
        }
        AddActivity($"{NameOf(p)} is My phone");
        if (untrustOld) await UntrustAsync(mine!);
        else TrustChanged();
    }

    private void TrustChanged()
    {
        RenderWhoConnected(); // also the Trusted devices card and the "Send to my phone" buttons
        RefreshDevices();
        _ = A.Host.ShareLinkKeysAsync(); // a phone that just became trusted / My phone can now get messages
    }

    // ---- Home › Trusted devices: My phone on top, then the trusted devices

    private void RenderTrustedDevices()
    {
        List<KnownPhone> all;
        lock (A.Settings) all = A.Settings.KnownPhones.ToList();
        var now = A.Host.Sessions.Select(s => s.PhoneId).ToHashSet();
        string Seen(KnownPhone k) => now.Contains(k.PhoneId) ? "Connected now" : k.LastSeen == default ? "" : $"Last seen {Ago(k.LastSeen)}";

        var mine = all.FirstOrDefault(p => p.MyPhone);
        MyPhoneHeader.Children.Clear();
        if (mine != null)
        {
            string name = mine.Name.Length > 0 ? mine.Name : "Phone";
            var change = new Button { Style = (Style)FindResource("IconButton"), Content = "\uE8AB", ToolTip = "Change My phone" };
            System.Windows.Automation.AutomationProperties.SetName(change, "Change My phone");
            change.Click += ChooseMyPhone_Click;
            MyPhoneHeader.Children.Add(DeviceLine("\uE8EA", name, Seen(mine), true, ViewPhoneButton(mine), change, TrustButton(mine)));
        }
        else
        {
            // No phone yet: one line and a + that opens the list of phones.
            var add = new Button { Style = (Style)FindResource("IconButton"), Content = "\uE710", ToolTip = "Choose My phone", Foreground = B("Accent") };
            System.Windows.Automation.AutomationProperties.SetName(add, "Choose My phone");
            add.Click += ChooseMyPhone_Click;
            MyPhoneHeader.Children.Add(DeviceLine("\uE8EA", "No phone chosen", "", true, add));
        }

        TrustedList.Children.Clear();
        var trusted = all.Where(p => p.RemoteAllowed && !p.MyPhone).OrderByDescending(p => now.Contains(p.PhoneId)).ThenByDescending(p => p.LastSeen).ToList();
        foreach (var d in trusted.Take(6))
        {
            bool pc = d.PhoneId.StartsWith("pc-");
            var buttons = pc ? new[] { TrustButton(d) } : new[] { ViewPhoneButton(d), TrustButton(d) };
            TrustedList.Children.Add(DeviceLine(pc ? "\uE7F4" : "\uE8EA", d.Name.Length > 0 ? d.Name : "Unknown device", Seen(d), false, buttons));
        }
        if (trusted.Count > 6) TrustedList.Children.Add(Text($"And {trusted.Count - 6} more in Control a PC › Who connected.", top: 4));
        AlsoTrustedTitle.Visibility = trusted.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        TrustedHint.Text = trusted.Count == 0 && mine == null
            ? "No trusted devices. Any device not listed here is asked about on this PC every time it connects."
            : "Devices not listed here are asked about every time they connect.";
    }

    /// <summary>A compact row: device-type icon, name, status, one button.</summary>
    private Grid DeviceLine(string typeGlyph, string name, string status, bool accent, params Button[] buttons)
    {
        var g = new Grid { Margin = new Thickness(0, 4, 0, 4) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.Children.Add(new TextBlock
        {
            Text = typeGlyph, FontFamily = (FontFamily)FindResource("Icons"), FontSize = 16, Foreground = accent ? B("Accent") : B("Muted"),
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0),
        });
        var t = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        t.Children.Add(new TextBlock { Text = name, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = accent ? B("Accent") : B("Fg") });
        if (status.Length > 0) t.Children.Add(new TextBlock { Text = status, FontSize = 12, Foreground = B("Muted"), TextTrimming = TextTrimming.CharacterEllipsis });
        Grid.SetColumn(t, 1);
        g.Children.Add(t);
        for (int i = 0; i < buttons.Length; i++)
        {
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            buttons[i].VerticalAlignment = VerticalAlignment.Center;
            buttons[i].Margin = new Thickness(i == 0 ? 6 : 0, 0, i == buttons.Length - 1 ? -4 : 0, 0);
            Grid.SetColumn(buttons[i], 2 + i);
            g.Children.Add(buttons[i]);
        }
        return g;
    }

    // ---- Home › Connected: the shield on each row, and its right-click menu

    private async void TrustRow_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is DeviceRow row) await ToggleTrustAsync(row.Session.PhoneId, row.Session.DeviceName);
    }

    private void DeviceRow_RightClick(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not DeviceRow row) return;
        e.Handled = true;
        var s = row.Session;
        var d = Known(s.PhoneId);
        bool trusted = d is { MyPhone: true } or { RemoteAllowed: true };
        bool isPhone = !s.PhoneId.StartsWith("pc-");
        var menu = new ContextMenu { PlacementTarget = (UIElement)sender, Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint };
        MenuItem Item(string header, Action click, bool enabled = true)
        {
            var i = new MenuItem { Header = header, IsEnabled = enabled };
            i.Click += (_, _) => click();
            menu.Items.Add(i);
            return i;
        }
        if (s.CanReceiveFiles)
            Item("Send files…", () => SendFiles_Click(new FrameworkElement { Tag = row }, new RoutedEventArgs()));
        if (s.PhoneId.Length > 0)
        {
            if (d?.MyPhone == true) Item("Remove as My phone…", () => _ = RemoveMyPhoneAsync(d));
            else if (trusted) Item("Stop trusting…", () => _ = StopTrustingAsync(d!));
            else Item("Trust this device", () => Trust(s.PhoneId, s.DeviceName));
            if (isPhone)
            {
                if (d?.MyPhone != true) Item("Make it My phone", () =>
                {
                    if (Known(s.PhoneId) == null)
                        lock (A.Settings) A.Settings.KnownPhones.Insert(0, new KnownPhone { PhoneId = s.PhoneId, Name = s.DeviceName, LastSeen = DateTime.Now });
                    if (Known(s.PhoneId) is { } k) _ = SetMyPhoneAsync(k);
                });
            }
        }
        menu.Items.Add(new Separator());
        Item("Disconnect", () => s.Close());
        menu.IsOpen = true;
    }
}
