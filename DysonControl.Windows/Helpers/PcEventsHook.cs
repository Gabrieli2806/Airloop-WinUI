using System.Runtime.InteropServices;

namespace DysonControl.Windows.Helpers;

/// <summary>
/// The main window's message hook for what the PC does: shutdown, sleep, wake, lock and unlock. The
/// automations act on these (PC events page). It never touches the tray icon (<see cref="TrayIcon"/> owns that).
/// </summary>
public sealed class PcEventsHook : IDisposable
{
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
            case PcEventMessages.WM_QUERYENDSESSION:
                // Asks Windows for the few seconds the "turn off" command needs. An installer that
                // only wants this app closed gets no such request: no rule runs for it.
                if (PcEventMessages.IsSessionEnding(lParam))
                    ShutdownBlockReasonCreate(_hwnd, Loc.Get("Tray_ShutdownReason"));
                result = 1;
                break;

            case PcEventMessages.WM_ENDSESSION when wParam != 0 && !_shutdownHandled:
                if (PcEventMessages.Read(message, wParam, lParam) is { } ending)
                {
                    _shutdownHandled = true;
                    AutomationService.Instance.OnPcEvent(ending);
                    ShutdownBlockReasonDestroy(_hwnd);
                }
                result = 0;
                break;

            case PcEventMessages.WM_POWERBROADCAST:
                if (PcEventMessages.Read(message, wParam, lParam) is { } power)
                    AutomationService.Instance.OnPcEvent(power);
                result = 1;
                break;

            case PcEventMessages.WM_WTSSESSION_CHANGE:
                if (PcEventMessages.Read(message, wParam, lParam) is { } session)
                    AutomationService.Instance.OnPcEvent(session);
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
