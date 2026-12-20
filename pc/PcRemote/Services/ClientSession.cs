using System.Text.Json;

namespace PcRemote.Services;

/// <summary>One connected phone, over Wi-Fi (WebSocket) or Bluetooth LE.</summary>
public abstract class ClientSession
{
    private static int _nextId;

    public int Id { get; } = Interlocked.Increment(ref _nextId);
    public abstract string Transport { get; }
    public virtual string Address => "";
    public string DeviceName { get; set; } = "Phone";

    /// <summary>Connected from outside this PC's own networks (over the internet). No unlocking from there.</summary>
    public bool IsRemote { get; init; }
    public bool Authenticated { get; set; }

    /// <summary>Set right after the v2 handshake: from then on everything is sealed (docs/PROTOCOL.md).</summary>
    public SecureChannel? Secure { get; set; }
    public string? Nonce { get; set; }
    public int FailedAttempts { get; set; }

    /// <summary>1.5.1: it sent its sign-in ("auth"); a connection that doesn't within 20 s is closed.</summary>
    public bool AuthStarted { get; set; }
    public DateTime ConnectedAt { get; } = DateTime.Now;

    /// <summary>Keys another PC's viewer holds down on this PC (virtual-key code, extended): let go when it leaves, so a
    /// lost key-up can't leave Alt or Ctrl stuck here.</summary>
    public HashSet<(ushort Vk, bool Ext)> HeldKeys { get; } = [];

    /// <summary>While the PC asks about this device with the device limit reached: who Allow disconnects.</summary>
    public string? Replaces { get; set; }

    // ---- "Use its screens" (1.3.8): another PC shows this PC's extra (virtual) screens on its monitors.

    /// <summary>This connection carries a further screen for <see cref="CompanionOf"/> (the same PC's main connection):
    /// it isn't counted as a device, asked about, or kept after the main one goes.</summary>
    public ClientSession? CompanionOf { get; set; }

    /// <summary>Secret the main connection got ("xsjoin") that lets its further screen connections in.</summary>
    public string? CompanionToken { get; set; }

    /// <summary>1.5.0: a "pc-" device proved with its identity key that it's the PC its id says
    /// (<see cref="PcKey"/> = that key's fingerprint). Unproven PCs are never trusted or friends.</summary>
    public bool PcVerified { get; set; }
    public string PcKey { get; set; } = "";

    /// <summary>1.5.0: a PC that isn't a friend asks for something in its sign-in ({mode, friend, card}): one
    /// question here instead of "allow?" then "be friends?".</summary>
    public System.Text.Json.JsonElement? Request { get; set; }

    /// <summary>Its request was accepted with "also be friends": welcome carries this PC's card.</summary>
    public bool SendFriendCard { get; set; }

    /// <summary>The PC on the other end shows this PC's screens ("xsstate"); <see cref="ScreensPaused"/> while paused.</summary>
    public bool ScreensMode { get; set; }
    public bool ScreensPaused { get; set; }
    /// <summary>Its monitors (number, showing now) and whether its mouse and keyboard work this PC (1.4.0).</summary>
    public List<(int N, bool On)> Screens { get; set; } = [];
    public bool ScreensInput { get; set; }

    /// <summary>1.5.1: mouse across the edge: this PC's side facing that PC ("left"/"right", "" = off); its pointer
    /// goes back there past it. <see cref="ScreensEdge"/>: that PC's setting, for the bar's menu.</summary>
    public string EdgeSide { get; set; } = "";
    public string ScreensEdge { get; set; } = "";

    /// <summary>1.5.1 shared clipboard: files saved from it since its last "xsclipdone" (put on the clipboard then).</summary>
    public List<string> ClipSaved { get; } = [];

    /// <summary>Last time the phone sent mouse/keyboard/screen input (pings and frame acks don't count).</summary>
    public DateTime LastActivity { get; set; } = DateTime.Now;

    /// <summary>Last pointer move ("m" touchpad, "a" screen picture): on Bluetooth, pictures pause while the pointer moves.</summary>
    public DateTime LastTouchpadMove { get; set; } = DateTime.MinValue;

    /// <summary>Released when the phone touches the screen picture, so the next picture goes out right away.</summary>
    public SemaphoreSlim PictureNudge { get; } = new(0, 1);

    public void NudgePicture()
    {
        if (PictureNudge.CurrentCount == 0) { try { PictureNudge.Release(); } catch (SemaphoreFullException) { } }
    }

    /// <summary>Screen view needs bandwidth only Wi-Fi provides.</summary>
    public virtual bool SupportsScreen => false;

    /// <summary>Bluetooth: screen view is capped to small, low-quality frames.</summary>
    public virtual bool IsSlowLink => false;

    /// <summary>Why screen frames can't be delivered right now, or null if they can.</summary>
    public virtual string? ScreenUnavailableReason => null;

    // Screen streaming state (Wi-Fi only)
    public CancellationTokenSource? StreamCts { get; set; }

    /// <summary>Device name (e.g. \\.\DISPLAY2) of the monitor being streamed and targeted by taps; null = main.</summary>
    public string? StreamDevice { get; set; }

    /// <summary>Stable random id the phone app sends, so a reconnecting phone gets its extra screen back.</summary>
    public string PhoneId { get; set; } = "";

    /// <summary>Challenge the unlock service handed out to this phone, waiting for its fingerprint signature.</summary>
    public string? UnlockNonce { get; set; }

    /// <summary>Bluetooth packet size (ATT MTU) the phone says it negotiated; 0 if unknown.</summary>
    public int LinkMtu { get; set; }
    /// <summary>Pictures on the way to the phone at once: 2 on Wi-Fi (no waiting for each one), 1 on Bluetooth.</summary>
    public SemaphoreSlim FrameAck { get; } = new(2, 2);
    public int PicturesInFlight => IsSlowLink ? 1 : 2;

    // H.264 video (Wi-Fi): packets the phone hasn't confirmed yet are limited (see Video.VideoStreamer).
    /// <summary>1.5.1: video packets that may be on the way unconfirmed (fewer = less delay; "lowlat" asks for 2).</summary>
    public int VideoWindow { get; set; } = Video.VideoStreamer.MaxInFlight;
    public SemaphoreSlim VideoCredits { get; } = new(Video.VideoStreamer.MaxInFlight, Video.VideoStreamer.MaxInFlight);
    public volatile bool KeyframeRequested;
    public bool StreamIsExtra { get; set; }
    public bool StreamIsVideo { get; set; }

    /// <summary>Wants this PC's copied text (a viewer with "Share clipboard" on).</summary>
    public bool WantsClipboard { get; set; }

    /// <summary>The phone can receive files (it said so when signing in, PC Remote 1.2.12+).</summary>
    public bool CanReceiveFiles { get; set; }

    /// <summary>Files this PC is sending to this device (replies "fack" / "fdone" go here).</summary>
    public Viewer.FileSender? FilesOut { get; set; }

    /// <summary>This phone is showing its screen on this PC (View phone): where its video packets go.</summary>
    public Viewer.PhoneViewWindow? PhoneView { get; set; }

    /// <summary>Sending this PC's sound to the viewer, if it asked.</summary>
    public AudioStreamer? Audio { get; set; }

    /// <summary>Draw the mouse pointer into the video (false for a PC viewer, which shows its own).</summary>
    public bool StreamDrawsPointer { get; set; } = true;

    public abstract Task SendJsonAsync(object message);
    public virtual Task SendBinaryAsync(byte[] data) => Task.CompletedTask;
    public abstract void Close();

    protected static readonly JsonSerializerOptions JsonOpts = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    protected static byte[] Serialize(object message) => JsonSerializer.SerializeToUtf8Bytes(message, JsonOpts);

    public override string ToString() => $"{DeviceName} ({Transport})";
}
