using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PcRemote.Services;
using PcRemote.Unlock;

namespace PcRemote;

/// <summary>The "Unlock with phone" card.</summary>
public partial class MainWindow
{
    private bool _unlockBusy;

    private Brush B(string key) => (Brush)FindResource(key);

    private TextBlock Text(string text, string brush = "Muted", double top = 0, bool bold = false) => new()
    {
        Text = text,
        TextWrapping = TextWrapping.Wrap,
        Foreground = B(brush),
        Margin = new Thickness(0, top, 0, 0),
        FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
    };

    private Button Btn(string text, RoutedEventHandler click, string? style = null, double top = 10)
    {
        var b = new Button { Content = text, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, top, 0, 0) };
        if (style != null) b.Style = (Style)FindResource(style);
        b.Click += click;
        return b;
    }

    public async void RefreshUnlockUi()
    {
        if (_unlockBusy) return;
        var u = A.Host.Unlock;
        var p = UnlockPanel;
        p.Children.Clear();

        // ---- company-managed PC: blocked unless explicitly overridden
        if (u.Blocked)
        {
            var box = new StackPanel();
            box.Children.Add(Text("Blocked on this PC", "Danger", bold: true));
            box.Children.Add(Text($"This looks like a company-managed PC: {u.ManagedReason}.", "Fg", 6));
            box.Children.Add(Text("Fingerprint unlock adds a sign-in option to the Windows lock screen and stores your Windows password on this PC. " +
                                  "On a work PC that can break company security policy, get flagged by IT, or stop working after an update.", top: 6));
            box.Children.Add(Btn("Override and allow on this PC…", (_, _) => AskOverride(), "DangerButton", 12));
            p.Children.Add(new Border
            {
                Background = B("DangerBg"), BorderBrush = B("Danger"), BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8), Padding = new Thickness(12), Child = box,
            });
            return;
        }

        if (u.ManagedReason != null)
        {
            p.Children.Add(Text("Allowed on this company-managed PC because you overrode the block.", "Warn"));
            p.Children.Add(Btn("Undo the override", async (_, _) =>
            {
                A.Settings.UnlockOverrideManaged = false;
                A.Settings.Save();
                if (UnlockSetup.IsInstalled) await RunUnlockStep("--remove-unlock");
                RefreshUnlockUi();
            }, top: 4));
        }

        // ---- not installed
        if (!UnlockSetup.IsInstalled)
        {
            p.Children.Add(Text("Unlock this PC from a trusted phone with its fingerprint. Setting up adds a \"PC Remote\" sign-in option " +
                                "to the Windows lock screen and a small background service (one Windows admin prompt). " +
                                "You'll need your Windows account password; a PIN can't be used.", top: 6));
            if (!UnlockSetup.HasEmbeddedProvider)
            {
                p.Children.Add(Text("This build of PC Remote doesn't include the lock-screen component yet.", "Warn", 8));
                return;
            }
            p.Children.Add(Btn("Set up", async (_, _) => { await RunUnlockStep("--setup-unlock"); RefreshUnlockUi(); }, "Primary"));
            return;
        }

        var st = await u.RefreshStatusAsync();
        p.Children.Clear();
        if (u.ManagedReason != null) p.Children.Add(Text("Allowed on this company-managed PC (override).", "Warn"));
        if (st == null)
        {
            p.Children.Add(Text("The unlock service isn't responding.", "Warn"));
            p.Children.Add(Btn("Repair (set up again)", async (_, _) => { await RunUnlockStep("--setup-unlock"); RefreshUnlockUi(); }));
            p.Children.Add(Btn("Remove", async (_, _) => { await RunUnlockStep("--remove-unlock"); RefreshUnlockUi(); }, top: 6));
            return;
        }
        if (st["mine"]?.GetValue<bool>() == false)
        {
            p.Children.Add(Text($"Set up by another Windows user ({(string?)st["user"]}).", "Fg"));
            p.Children.Add(Btn("Remove", async (_, _) => { await RunUnlockStep("--remove-unlock"); RefreshUnlockUi(); }));
            return;
        }

        // ---- password
        bool setUp = st["setUp"]?.GetValue<bool>() == true;
        bool noPw = st["noPassword"]?.GetValue<bool>() == true;
        p.Children.Add(Text(setUp
            ? (noPw ? $"Ready for {(string?)st["user"]} (account without a password). If you add a Windows password later, untick the box below and enter it."
                    : $"Ready for {(string?)st["user"]}. If you change your Windows password, enter the new one here.")
            : "Step 1: enter your Windows account password (not your PIN). It's stored encrypted so only Windows itself can read it.",
            setUp ? "Ok" : "Fg"));
        var noPwBox = new CheckBox
        {
            Content = "My Windows account has no password (it signs in without one)",
            IsChecked = noPw,
            Margin = new Thickness(0, 8, 0, 0),
        };
        var pw = new PasswordBox { Margin = new Thickness(0, 8, 0, 0), IsEnabled = !noPw };
        noPwBox.Click += (_, _) => pw.IsEnabled = noPwBox.IsChecked != true;
        var saveRow = new StackPanel { Orientation = Orientation.Horizontal };
        saveRow.Children.Add(Btn(setUp ? "Update" : "Save", async (_, _) =>
        {
            bool none = noPwBox.IsChecked == true;
            var r = none
                ? await UnlockClient.Command("set_password", ("noPassword", true))
                : await UnlockClient.Command("set_password", ("password", pw.Password));
            pw.Password = "";
            if (r?["ok"]?.GetValue<bool>() != true) MessageBox.Show(this, UnlockClient.Reason(r), "PC Remote");
            else foreach (var id in await u.ApplyPreApprovalsAsync()) await NotifyPhoneStatus(id);
            RefreshUnlockUi();
        }, "Primary", 8));
        p.Children.Add(noPwBox);
        p.Children.Add(pw);
        p.Children.Add(saveRow);

        // ---- typing on the lock screen from the phone
        var lockInput = new CheckBox
        {
            Content = "Allow controlling the lock screen from your phone or a trusted PC (see it, move the pointer and type your PIN there)",
            IsChecked = st["lockInput"]?.GetValue<bool>() == true,
            Margin = new Thickness(0, 14, 0, 0),
            ToolTip = "Only while you're signed in and the PC is locked, and only over PC Remote's encrypted connection. Off by default.",
        };
        lockInput.Click += async (_, _) =>
        {
            var err = await u.SetLockInputAsync(lockInput.IsChecked == true);
            if (err != null) MessageBox.Show(this, err, "PC Remote");
            RefreshUnlockUi();
        };
        p.Children.Add(lockInput);

        // ---- trusted phones (from the device history)
        p.Children.Add(Text(setUp ? "Phones allowed to unlock this PC:" : "Step 2: tick the phones allowed to unlock this PC:", "Fg", 16, bold: true));
        var phones = A.Settings.KnownPhones;
        if (phones.Count == 0) p.Children.Add(Text("No phones have connected yet.", top: 4));
        foreach (var phone in phones)
        {
            bool trusted = u.IsTrusted(phone.PhoneId);
            bool pending = !trusted && phone.UnlockKey != null;
            bool early = !trusted && phone.PreApproved; // ticked before everything was set up
            var label = new StackPanel();
            label.Children.Add(new TextBlock { Text = phone.Name, Foreground = B("Fg") });
            label.Children.Add(Text(
                trusted ? $"Can unlock · last seen {phone.LastSeen:g}"
                : early && !setUp ? "Allowed: becomes active once you save the password above"
                : early ? "Allowed: becomes active when you set up fingerprint unlock on the phone (tap the PC name ▸ Set up fingerprint unlock)"
                : pending ? "Asks to unlock this PC: tick to allow"
                : "Tick to allow. Then on the phone: tap the PC name ▸ Set up fingerprint unlock",
                pending && !early ? "Warn" : "Muted"));
            var cb = new CheckBox { Content = label, IsChecked = trusted || early, Margin = new Thickness(0, 6, 0, 0) };
            cb.Click += async (_, _) =>
            {
                var err = await u.SetTrustedAsync(phone, cb.IsChecked == true);
                // A phone that can unlock this PC connects while it's locked, where nobody can click Allow: ★ trusted.
                if (err == null && cb.IsChecked == true) { lock (A.Settings) { phone.RemoteAllowed = true; A.Settings.Save(); } RenderWhoConnected(); }
                if (err != null) MessageBox.Show(this, err, "PC Remote");
                await NotifyPhoneStatus(phone.PhoneId);
                RefreshUnlockUi();
            };
            p.Children.Add(cb);
        }

        p.Children.Add(Btn("Remove fingerprint unlock from this PC", async (_, _) =>
        {
            if (MessageBox.Show(this, "Remove the lock-screen option, the background service and the saved password?", "PC Remote",
                    MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            await RunUnlockStep("--remove-unlock");
            RefreshUnlockUi();
        }, top: 16));
    }

    /// <summary>Tells a connected phone its new status right away (ticked = ready, unticked = pending).</summary>
    private async Task NotifyPhoneStatus(string phoneId)
    {
        var sessions = A.Host.Sessions.Where(x => x.PhoneId == phoneId).ToList();
        if (sessions.Count == 0) return;
        string status = await A.Host.Unlock.PhoneStatusAsync(phoneId);
        foreach (var s in sessions) _ = s.SendJsonAsync(new { t = "unlock_status", unlock = status });
    }

    private async Task RunUnlockStep(string step)
    {
        _unlockBusy = true;
        try { await UnlockSetup.RunElevatedAsync(step); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "PC Remote"); }
        finally { _unlockBusy = false; }
    }

    /// <summary>The strict confirmation behind the red override button.</summary>
    private void AskOverride()
    {
        var confirm = new TextBox { Margin = new Thickness(0, 6, 0, 0) };
        var permission = new CheckBox { Content = "I'm allowed to change how this PC signs in (I own it, or IT approved it).", Margin = new Thickness(0, 12, 0, 0) };
        var go = new Button { Content = "Override and allow", Style = (Style)FindResource("DangerButton"), IsEnabled = false, Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "Cancel" };
        void Update() => go.IsEnabled = permission.IsChecked == true && confirm.Text.Trim() == "ALLOW";
        confirm.TextChanged += (_, _) => Update();
        permission.Click += (_, _) => Update();

        var body = new StackPanel { Margin = new Thickness(20) };
        body.Children.Add(Text("Allow fingerprint unlock on a company-managed PC?", "Danger", bold: true));
        body.Children.Add(Text($"This PC is {A.Host.Unlock.ManagedReason}.", "Fg", 8));
        body.Children.Add(Text("Your company may not allow third-party sign-in options. It could be flagged, removed by IT, or block sign-in policies. " +
                               "Your normal password / PIN / fingerprint sign-in keeps working either way.", top: 8));
        body.Children.Add(permission);
        body.Children.Add(Text("Type ALLOW to confirm:", "Fg", 12));
        body.Children.Add(confirm);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        buttons.Children.Add(go);
        buttons.Children.Add(cancel);
        body.Children.Add(buttons);

        var dlg = new Window
        {
            Title = "PC Remote — override", Owner = this, Width = 460, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize,
            Background = B("Card"), Content = body, Icon = Icon,
        };
        go.Click += (_, _) => { dlg.DialogResult = true; };
        cancel.Click += (_, _) => { dlg.DialogResult = false; };
        if (dlg.ShowDialog() == true)
        {
            A.Settings.UnlockOverrideManaged = true;
            A.Settings.Save();
            Log.Write($"Fingerprint unlock: user overrode the company-managed block ({A.Host.Unlock.ManagedReason})");
            RefreshUnlockUi();
        }
    }
}
