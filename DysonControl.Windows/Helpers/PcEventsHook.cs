using System.Runtime.InteropServices;

namespace DysonControl.Windows.Helpers;

/// <summary>
/// The main window's message hook for what the PC does: shutdown, sleep, wake, lock and unlock. The
/// automations act on these (PC events page). It never touches the tray icon (<see cref="TrayIcon"/> owns that).
/// </summary>
public sealed class PcEventsHook : IDisposable
{
    private const uint WM_QUERYENDSESSION = 0x0011;
    private const uint WM_ENDSESSION = 0x0016;
    private const uint WM_POWERBROADCAST = 0x0218;
    private const uint WM_WTSSESSION_CHANGE = 0x02B1;
    private const int PBT_APMSUSPEND = 4, PBT_APMRESUMESUSPEND = 7, PBT_APMRESUMEAUTOMATIC = 0x12;
    private const int WTS_SESSION_LOCK = 7, WTS_SESSION_UNLOCK = 8;

    private readonly nint _hwnd;
    private readonly WindowMessageHook _hook;
    private readonly nint _suspendResume;
    private bool _shutdownHandled;

    public PcEventsHook(Window window)
    {
        _hwnd = window.GetHwnd();
        _hook = new WindowMessageHook(window);
        _hook.Message += OnMessage;

        // Lock/unlock, and suspend/resume on modern-standby PCs too.
        WTSRegisterSessionNotification(_hwnd, 0);
        _suspendResume = RegisterSuspendResumeNotification(_hwnd, 0);
    }

    private void OnMessage(uint message, nuint wParam, nint lParam, ref nint? result)
    {
        switch (message)
        {
            case WM_QUERYENDSESSION:
                // Asks Windows for the few seconds the "turn off" command needs.
                ShutdownBlockReasonCreate(_hwnd, Loc.Get("Tray_ShutdownReason"));
                result = 1;
                break;

            case WM_ENDSESSION when wParam != 0 && !_shutdownHandled:
                _shutdownHandled = true;
                AutomationService.Instance.OnPcEvent(PcEvent.Shutdown);
                ShutdownBlockReasonDestroy(_hwnd);
                result = 0;
                break;

            case WM_POWERBROADCAST:
                switch ((int)wParam)
                {
                    case PBT_APMSUSPEND: AutomationService.Instance.OnPcEvent(PcEvent.Sleep); break;
                    case PBT_APMRESUMESUSPEND or PBT_APMRESUMEAUTOMATIC: AutomationService.Instance.OnPcEvent(PcEvent.Wake); break;
                }
                result = 1;
                break;

            case WM_WTSSESSION_CHANGE:
                switch ((int)wParam)
                {
                    case WTS_SESSION_LOCK: AutomationService.Instance.OnPcEvent(PcEvent.Lock); break;
                    case WTS_SESSION_UNLOCK: AutomationService.Instance.OnPcEvent(PcEvent.Unlock); break;
                }
                result = 0;
                break;
        }
    }

    public void Dispose()
    {
        _hook.Message -= OnMessage;
        _hook.Dispose();
        try
        {
            WTSUnRegisterSessionNotification(_hwnd);
            if (_suspendResume != 0) UnregisterSuspendResumeNotification(_suspendResume);
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "PcEventsHook.Dispose");
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool ShutdownBlockReasonCreate(nint hwnd, string reason);
    [DllImport("user32.dll")] private static extern bool ShutdownBlockReasonDestroy(nint hwnd);
    [DllImport("wtsapi32.dll")] private static extern bool WTSRegisterSessionNotification(nint hwnd, int flags);
    [DllImport("wtsapi32.dll")] private static extern bool WTSUnRegisterSessionNotification(nint hwnd);
    [DllImport("user32.dll")] private static extern nint RegisterSuspendResumeNotification(nint recipient, int flags);
    [DllImport("user32.dll")] private static extern bool UnregisterSuspendResumeNotification(nint handle);
}
