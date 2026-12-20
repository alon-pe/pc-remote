using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace PcRemote.Services.Video;

/// <summary>
/// Grabs one monitor as BGRA pixels, with the mouse pointer drawn in.
/// Uses DXGI Desktop Duplication (a few ms per frame, only wakes up when the screen changes); falls back to the
/// old GDI copy (~25 ms) when duplication isn't available (rotated screens, some remote sessions, older drivers).
/// </summary>
public sealed class FrameGrabber : IDisposable
{
    public int Width { get; }
    public int Height { get; }
    public int Stride => Width * 4;

    /// <summary>The latest picture, pointer included. Valid until the next <see cref="Grab"/>.</summary>
    public byte[] Pixels { get; }

    public bool UsingDuplication => _dup != null;

    /// <summary>Draw the mouse pointer into the picture (phones); a PC viewer shows its own pointer instead.</summary>
    public bool DrawPointer { get; set; } = true;

    private readonly MonitorInfo _mon;
    private readonly byte[] _clean; // the screen without the pointer
    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context;
    private IDXGIOutputDuplication? _dup;
    private ID3D11Texture2D? _staging;
    private bool _haveFrame;
    private DateTime _retryDuplicationAt = DateTime.MaxValue;
    private (int X, int Y, IntPtr Shape) _lastCursor = (int.MinValue, 0, 0);

    public FrameGrabber(MonitorInfo mon)
    {
        _mon = mon;
        Width = mon.Width;
        Height = mon.Height;
        Pixels = new byte[Width * Height * 4];
        _clean = new byte[Width * Height * 4];
        try { StartDuplication(); }
        catch (Exception ex)
        {
            Log.Write($"Video: desktop duplication unavailable for {mon.DeviceName} ({ex.Message}); using GDI capture for now");
            StopDuplication();
            _retryDuplicationAt = DateTime.UtcNow.AddSeconds(2); // e.g. the previous stream hadn't let go yet
        }
    }

    private void StartDuplication()
    {
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        for (uint a = 0; factory.EnumAdapters1(a, out var adapter).Success; a++)
        {
            using (adapter)
            {
                for (uint o = 0; adapter.EnumOutputs(o, out var output).Success; o++)
                {
                    using (output)
                    {
                        var desc = output.Description;
                        if (!string.Equals(desc.DeviceName, _mon.DeviceName, StringComparison.OrdinalIgnoreCase)) continue;
                        if (desc.Rotation is not (ModeRotation.Identity or ModeRotation.Unspecified))
                            throw new NotSupportedException("rotated screen");
                        D3D11.D3D11CreateDevice(adapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport,
                            [FeatureLevel.Level_11_0, FeatureLevel.Level_10_1, FeatureLevel.Level_10_0], out _device, out _context).CheckError();
                        using var output1 = output.QueryInterface<IDXGIOutput1>();
                        _dup = output1.DuplicateOutput(_device);
                        var dd = _dup.Description.ModeDescription;
                        if (dd.Width != Width || dd.Height != Height) throw new NotSupportedException($"size {dd.Width}x{dd.Height}");
                        _staging = _device!.CreateTexture2D(new Texture2DDescription
                        {
                            Width = (uint)Width, Height = (uint)Height, MipLevels = 1, ArraySize = 1,
                            Format = Format.B8G8R8A8_UNorm, SampleDescription = new SampleDescription(1, 0),
                            Usage = ResourceUsage.Staging, CPUAccessFlags = CpuAccessFlags.Read,
                        });
                        return;
                    }
                }
            }
        }
        throw new InvalidOperationException("screen not found");
    }

    private void StopDuplication()
    {
        _staging?.Dispose(); _staging = null;
        _dup?.Dispose(); _dup = null;
        _context?.Dispose(); _context = null;
        _device?.Dispose(); _device = null;
    }

    /// <summary>
    /// Waits up to <paramref name="timeoutMs"/> for a change. Returns true when <see cref="Pixels"/> holds a new
    /// picture (screen or pointer changed, or <paramref name="force"/>).
    /// </summary>
    public bool Grab(int timeoutMs, bool force)
    {
        // 1.5.2: while the PC is locked (and lock-screen control is on) the picture comes from the lock-screen helper.
        if (LockScreenSource is { } src && DateTime.UtcNow >= _nextLockShot)
        {
            _nextLockShot = DateTime.UtcNow.AddMilliseconds(250);
            var jpg = src(_mon);
            if (jpg != null)
            {
                if (!_lockedNow) Log.Write($"Video: showing the lock screen on {_mon.DeviceName}");
                _lockedNow = true;
                bool same = _lastLockJpg != null && jpg.AsSpan().SequenceEqual(_lastLockJpg);
                if (same && !force) { Thread.Sleep(Math.Min(timeoutMs, 50)); return false; }
                _lastLockJpg = jpg;
                DrawJpeg(jpg);
                Buffer.BlockCopy(_clean, 0, Pixels, 0, _clean.Length);
                return true;
            }
            if (_lockedNow) Log.Write($"Video: back to the desktop on {_mon.DeviceName}");
            _lockedNow = false;
            _lastLockJpg = null;
        }
        else if (_lockedNow) { Thread.Sleep(Math.Min(timeoutMs, 50)); return false; }

        bool changed = false;
        if (_dup == null && DateTime.UtcNow > _retryDuplicationAt)
        {
            try { StartDuplication(); _retryDuplicationAt = DateTime.MaxValue; Log.Write($"Video: desktop duplication back on for {_mon.DeviceName}"); }
            catch { StopDuplication(); _retryDuplicationAt = DateTime.UtcNow.AddSeconds(5); }
        }
        if (_dup != null)
        {
            try { changed = GrabDuplication(timeoutMs); }
            catch (Exception ex)
            {
                // Access lost (resolution change, UAC / lock screen, full-screen game...): try again next time.
                Log.Write($"Video: duplication lost ({ex.Message}), restarting");
                StopDuplication();
                try { StartDuplication(); } catch { StopDuplication(); _retryDuplicationAt = DateTime.UtcNow.AddSeconds(2); }
                if (_dup == null) { GrabGdi(); changed = true; }
            }
        }
        else
        {
            Thread.Sleep(Math.Min(timeoutMs, 30));
            GrabGdi();
            changed = true;
        }
        // A screen that never changes (e.g. a fresh, empty extra screen) never sends a first frame: copy it once.
        if (!_haveFrame && force) { GrabGdi(); changed = true; }
        if (!_haveFrame) return false;

        var cursor = DrawPointer ? CursorState() : _lastCursor;
        if (!changed && !force && cursor == _lastCursor) return false;
        _lastCursor = cursor;
        Buffer.BlockCopy(_clean, 0, Pixels, 0, _clean.Length);
        if (DrawPointer) DrawCursor();
        return true;
    }

    private bool GrabDuplication(int timeoutMs)
    {
        var r = _dup!.AcquireNextFrame((uint)timeoutMs, out var info, out var resource);
        if (r.Code == unchecked((int)0x887A0027)) return false; // DXGI_ERROR_WAIT_TIMEOUT: nothing changed
        r.CheckError();
        try
        {
            if (info.AccumulatedFrames == 0 && _haveFrame) return false; // only the pointer moved
            using var tex = resource!.QueryInterface<ID3D11Texture2D>();
            _context!.CopyResource(_staging!, tex);
            var map = _context.Map(_staging!, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            try
            {
                for (int y = 0; y < Height; y++)
                    Marshal.Copy(map.DataPointer + y * (int)map.RowPitch, _clean, y * Stride, Stride);
            }
            finally { _context.Unmap(_staging!, 0); }
            _haveFrame = true;
            return true;
        }
        finally
        {
            resource?.Dispose();
            _dup.ReleaseFrame();
        }
    }

    /// <summary>1.5.2: where lock-screen pictures come from (set by the app; null result = not locked).</summary>
    public static Func<MonitorInfo, byte[]?>? LockScreenSource { get; set; }
    private DateTime _nextLockShot;
    private bool _lockedNow;
    private byte[]? _lastLockJpg;

    private void DrawJpeg(byte[] jpg)
    {
        using var ms = new System.IO.MemoryStream(jpg);
        using var src = new Bitmap(ms);
        var h = GCHandle.Alloc(_clean, GCHandleType.Pinned);
        try
        {
            using var bmp = new Bitmap(Width, Height, Stride, PixelFormat.Format32bppRgb, h.AddrOfPinnedObject());
            using var g = Graphics.FromImage(bmp);
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
            g.DrawImage(src, 0, 0, Width, Height);
        }
        finally { h.Free(); }
        _haveFrame = true;
    }

    private void GrabGdi()
    {
        var h = GCHandle.Alloc(_clean, GCHandleType.Pinned);
        try
        {
            using var bmp = new Bitmap(Width, Height, Stride, PixelFormat.Format32bppRgb, h.AddrOfPinnedObject());
            using var g = Graphics.FromImage(bmp);
            g.CopyFromScreen(_mon.X, _mon.Y, 0, 0, new Size(Width, Height), CopyPixelOperation.SourceCopy);
        }
        finally { h.Free(); }
        _haveFrame = true;
    }

    private void DrawCursor()
    {
        var h = GCHandle.Alloc(Pixels, GCHandleType.Pinned);
        try
        {
            using var bmp = new Bitmap(Width, Height, Stride, PixelFormat.Format32bppRgb, h.AddrOfPinnedObject());
            CursorPainter.PaintCurrent(bmp, _mon);
        }
        finally { h.Free(); }
    }

    private static (int, int, IntPtr) CursorState()
    {
        var ci = new CURSORINFO { cbSize = Marshal.SizeOf<CURSORINFO>() };
        if (!GetCursorInfo(ref ci) || ci.flags != 1) return (int.MinValue, 0, 0);
        return (ci.x, ci.y, ci.hCursor);
    }

    public void Dispose() => StopDuplication();

    [StructLayout(LayoutKind.Sequential)]
    private struct CURSORINFO { public int cbSize, flags; public IntPtr hCursor; public int x, y; }

    [DllImport("user32.dll")] private static extern bool GetCursorInfo(ref CURSORINFO pci);
}
