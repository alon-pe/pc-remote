using System.Diagnostics;

namespace PcRemote.Services;

/// <summary>
/// "Use phone as an extra screen": each phone that turns it on gets its own virtual monitor. It stays while
/// the phone is connected and the toggle is on, survives short drop-outs (screen lock, Wi-Fi blip) for
/// <see cref="GracePeriod"/>, and is then unplugged — Windows moves its windows back to the real screens.
/// </summary>
public sealed class ExtraScreenManager : IDisposable
{
    public static readonly TimeSpan GracePeriod = TimeSpan.FromSeconds(30);

    private sealed class Entry
    {
        public required string PhoneId;
        public required string PhoneName;
        public required int VddIndex;
        public required string DeviceName;
        public ClientSession? Session;
        public CancellationTokenSource? Grace;
    }

    private readonly VirtualDisplay _vdd = new();
    private readonly Dictionary<string, Entry> _byPhone = new();
    private readonly SemaphoreSlim _lock = new(1, 1);

    /// <summary>Raised when a phone screen is added or removed.</summary>
    public event Action? Changed;

    /// <summary>
    /// Asked when a phone wants an extra screen but the driver isn't installed. The UI should ask the user and
    /// install it; return true once installed.
    /// </summary>
    public Func<string, Task<bool>>? InstallDriver { get; set; }

    public IReadOnlyList<(string Phone, string Device)> Active
    {
        get { lock (_byPhone) return _byPhone.Values.Select(e => (e.PhoneName, e.DeviceName)).ToList(); }
    }

    public bool IsPhoneScreen(string? device)
    {
        lock (_byPhone) return device != null && _byPhone.Values.Any(e => string.Equals(e.DeviceName, device, StringComparison.OrdinalIgnoreCase));
    }

    public MonitorInfo? MonitorFor(ClientSession s)
    {
        string? dev;
        lock (_byPhone) dev = _byPhone.Values.FirstOrDefault(e => e.Session == s)?.DeviceName;
        return Displays.Find(dev);
    }

    /// <summary>The phone screen windows should go to from the PC side (most recently added one).</summary>
    public MonitorInfo? AnyPhoneMonitor()
    {
        string? dev;
        lock (_byPhone) dev = _byPhone.Values.LastOrDefault()?.DeviceName;
        return Displays.Find(dev);
    }

    public async Task<MonitorInfo> EnableAsync(ClientSession s, string phoneId, int width, int height)
    {
        await _lock.WaitAsync();
        try
        {
            Entry? e;
            lock (_byPhone) _byPhone.TryGetValue(phoneId, out e);
            if (e != null && Displays.Find(e.DeviceName) is { } existing)
            {
                // Same phone coming back (reconnect, or toggled again): reuse its screen and keep its windows.
                e.Grace?.Cancel();
                e.Grace = null;
                e.Session = s;
                if (Fits(existing, width, height) == false)
                {
                    // Phone was rotated: switch the screen between portrait and landscape.
                    Displays.FitTo(e.DeviceName, width, height);
                    for (int i = 0; i < 30; i++)
                    {
                        await Task.Delay(100);
                        if (Displays.Find(e.DeviceName) is { } m && Fits(m, width, height) != false) break;
                    }
                }
                return Displays.Find(e.DeviceName) ?? existing;
            }

            if (!VirtualDisplay.IsDriverInstalled())
            {
                bool installed = InstallDriver != null && await InstallDriver(s.DeviceName);
                if (!installed) throw new InvalidOperationException("Extra screen needs a display driver on the PC, and it wasn't installed.");
            }

            var before = Displays.GetMonitors().Select(m => m.DeviceName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            int index = await _vdd.AddAsync();

            MonitorInfo? mon = null;
            for (int i = 0; i < 80 && mon == null; i++)
            {
                await Task.Delay(100);
                mon = Displays.GetMonitors().FirstOrDefault(m => !before.Contains(m.DeviceName));
                // Not there after 1.5 s: Windows is probably on "PC screen only" / "Duplicate" (Win+P).
                if (mon == null && i == 15) Displays.ExtendDesktop();
            }
            if (mon == null)
            {
                await _vdd.RemoveAsync(index);
                throw new InvalidOperationException("Windows didn't show the new screen. Try again, or restart the PC.");
            }

            Displays.FitTo(mon.DeviceName, width, height);
            await Task.Delay(300);
            mon = Displays.Find(mon.DeviceName) ?? mon;

            lock (_byPhone)
                _byPhone[phoneId] = new Entry { PhoneId = phoneId, PhoneName = s.DeviceName, VddIndex = index, DeviceName = mon.DeviceName, Session = s };
            Changed?.Invoke();
            return mon;
        }
        finally { _lock.Release(); }
    }

    public async Task DisableAsync(string phoneId)
    {
        await _lock.WaitAsync();
        try
        {
            Entry? e;
            lock (_byPhone)
            {
                if (!_byPhone.Remove(phoneId, out e)) return;
            }
            e.Grace?.Cancel();
            await _vdd.RemoveAsync(e.VddIndex);
            for (int i = 0; i < 30 && Displays.Find(e.DeviceName) != null; i++) await Task.Delay(100);
            Changed?.Invoke();
        }
        catch (Exception ex) { Debug.WriteLine($"remove extra screen: {ex.Message}"); }
        finally { _lock.Release(); }
    }

    /// <summary>The phone's connection dropped: keep its screen for a while in case it comes right back.</summary>
    public void SessionLost(ClientSession s)
    {
        Entry? e;
        lock (_byPhone) e = _byPhone.Values.FirstOrDefault(x => x.Session == s);
        if (e == null) return;
        e.Session = null;
        var cts = new CancellationTokenSource();
        e.Grace = cts;
        _ = Task.Delay(GracePeriod, cts.Token).ContinueWith(t =>
        {
            if (!t.IsCanceled) _ = DisableAsync(e.PhoneId);
        }, TaskScheduler.Default);
    }

    public async Task DisableAllAsync()
    {
        List<string> ids;
        lock (_byPhone) ids = _byPhone.Keys.ToList();
        foreach (var id in ids) await DisableAsync(id);
    }

    private static bool? Fits(MonitorInfo m, int w, int h) => w <= 0 || h <= 0 ? null : (m.Width >= m.Height) == (w >= h);

    public void Dispose() => _vdd.Dispose(); // stops the watchdog; any remaining virtual screens vanish
}
