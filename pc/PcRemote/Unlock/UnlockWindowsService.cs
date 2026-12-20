using System.ServiceProcess;
using PcRemote.Services;

namespace PcRemote.Unlock;

/// <summary>
/// The "PcRemoteUnlock" Windows service: PcRemote.exe started by Windows as SYSTEM with --unlock-service.
/// Installed only by "Set up" in the Unlock with phone section.
/// </summary>
public sealed class UnlockWindowsService : ServiceBase
{
    public const string Name = "PcRemoteUnlock";
    private UnlockServiceCore? _core;

    public UnlockWindowsService()
    {
        ServiceName = Name;
        CanHandleSessionChangeEvent = true;
        CanStop = true;
    }

    protected override void OnStart(string[] args)
    {
        _core = new UnlockServiceCore(UnlockStore.DefaultPath, serviceMode: true);
        _core.Start();
        Log.Write("Unlock service started");
    }

    protected override void OnStop()
    {
        _core?.Dispose();
        Log.Write("Unlock service stopped");
    }

    protected override void OnSessionChange(SessionChangeDescription change)
    {
        if (_core == null) return;
        switch (change.Reason)
        {
            case SessionChangeReason.SessionLock: _core.OnLocked(change.SessionId); break;
            case SessionChangeReason.SessionUnlock:
            case SessionChangeReason.SessionLogon:
            case SessionChangeReason.SessionLogoff: _core.OnUnlocked(); break;
        }
    }

    /// <summary>For testing without installing: same logic, pipes open to the current user, store in a given file.</summary>
    public static void RunConsole(string storePath)
    {
        using var core = new UnlockServiceCore(storePath, serviceMode: false);
        core.Start();
        Log.Write($"Unlock service (console test mode) using {storePath}");
        Thread.Sleep(Timeout.Infinite);
    }
}
