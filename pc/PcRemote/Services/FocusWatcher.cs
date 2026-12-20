using System.Diagnostics;
using System.Windows.Automation;

namespace PcRemote.Services;

/// <summary>
/// Notices when keyboard focus lands in a text field on the PC (a search box, a form field, Notepad...)
/// so the phone can pop up its keyboard. Uses Windows UI Automation, the same API screen readers use.
/// Runs only while a phone is connected.
/// </summary>
public sealed class FocusWatcher
{
    private Thread? _thread;
    private AutomationFocusChangedEventHandler? _handler;
    private bool _lastWasText;
    private int _lastElementHash;

    /// <summary>(isTextField) — raised for every focus move into a text field, and once when focus leaves them.</summary>
    public event Action<bool>? FocusChanged;

    public bool Running => _handler != null;

    public void Start()
    {
        if (_thread != null) return;
        // UI Automation event handlers must be registered off the WPF UI thread.
        _thread = new Thread(() =>
        {
            _handler = OnFocusChanged;
            try { Automation.AddAutomationFocusChangedEventHandler(_handler); }
            catch (Exception ex) { Debug.WriteLine($"focus watcher: {ex.Message}"); _handler = null; }
        }) { IsBackground = true, Name = "FocusWatcher" };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    public void Stop()
    {
        var h = _handler;
        _handler = null;
        _thread = null;
        if (h == null) return;
        Task.Run(() =>
        {
            try { Automation.RemoveAutomationFocusChangedEventHandler(h); } catch { }
        });
    }

    private void OnFocusChanged(object sender, AutomationFocusChangedEventArgs e)
    {
        if (sender is not AutomationElement el) return;
        bool text;
        int hash;
        try
        {
            text = IsTextInput(el);
            hash = el.GetHashCode() ^ string.Join(",", el.GetRuntimeId()).GetHashCode();
        }
        catch { return; } // element vanished mid-query

        // Report every new text field (clicking a second box should pop the keyboard again),
        // but only the first move away from text fields.
        if (text ? hash != _lastElementHash || !_lastWasText : _lastWasText)
        {
            _lastElementHash = hash;
            _lastWasText = text;
            FocusChanged?.Invoke(text);
        }
    }

    private static bool IsTextInput(AutomationElement el)
    {
        var c = el.Current;
        if (!c.IsEnabled || !c.IsKeyboardFocusable && !c.HasKeyboardFocus) return false;
        if (c.IsPassword) return true;

        if (c.ControlType == ControlType.Edit) return !IsReadOnly(el, defaultReadOnly: false);
        // Documents: Word, Notepad, rich editors. Browser pages are read-only documents, so they don't count.
        if (c.ControlType == ControlType.Document) return !IsReadOnly(el, defaultReadOnly: true);
        if (c.ControlType == ControlType.ComboBox) return el.TryGetCurrentPattern(ValuePattern.Pattern, out var p) && !((ValuePattern)p).Current.IsReadOnly;
        return false;
    }

    private static bool IsReadOnly(AutomationElement el, bool defaultReadOnly) =>
        el.TryGetCurrentPattern(ValuePattern.Pattern, out var p) ? ((ValuePattern)p).Current.IsReadOnly : defaultReadOnly;
}
