using System.Runtime.InteropServices;

namespace DysonControl.Windows.Helpers;

/// <summary>
/// Notification-area icon and the main window's message hook. A click opens
/// the WinUI tray menu (<see cref="Views.TrayMenuWindow"/>). The same hook
/// sees shutdown, sleep and lock, which the automations act on.
/// </summary>
public static class Tray
{
    private const uint WM_APP_TRAY = 0x8001;
    private const uint WM_QUERYENDSESSION = 0x0011;
    private const uint WM_ENDSESSION = 0x0016;
    private const uint WM_POWERBROADCAST = 0x0218;
    private const uint WM_WTSSESSION_CHANGE = 0x02B1;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_RBUTTONUP = 0x0205;
    private const int GWLP_WNDPROC = -4;
    private const uint NIM_ADD = 0, NIM_DELETE = 2;
    private const uint NIF_MESSAGE = 1, NIF_ICON = 2, NIF_TIP = 4;
    private const int PBT_APMSUSPEND = 4, PBT_APMRESUMESUSPEND = 7, PBT_APMRESUMEAUTOMATIC = 0x12;
    private const int WTS_SESSION_LOCK = 7, WTS_SESSION_UNLOCK = 8;

    private delegate IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    private static WndProc? _proc;      // kept alive: the native side holds a pointer to it
    private static IntPtr _oldProc;
    private static IntPtr _hwnd;
    private static NOTIFYICONDATA _data;
    private static Action? _onClick;
    private static bool _added;
    private static bool _shutdownHandled;

    public static void Create(IntPtr hwnd, Action onClick)
    {
        _hwnd = hwnd;
        _onClick = onClick;
        _proc = Hook;
        _oldProc = SetWindowLongPtr(hwnd, GWLP_WNDPROC, Marshal.GetFunctionPointerForDelegate(_proc));

        // Lock/unlock, and suspend/resume on modern-standby PCs too.
        WTSRegisterSessionNotification(hwnd, 0);
        RegisterSuspendResumeNotification(hwnd, 0);

        var icon = LoadImage(IntPtr.Zero, Path.Combine(AppContext.BaseDirectory, "Assets", "dysoncontrol.ico"), 1, 16, 16, 0x10);
        _data = new NOTIFYICONDATA
        {
            cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = hwnd,
            uID = 1,
            uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
            uCallbackMessage = WM_APP_TRAY,
            hIcon = icon,
            szTip = "Airloop for Dyson",
        };
        _added = Shell_NotifyIcon(NIM_ADD, ref _data);
    }

    public static void Remove()
    {
        if (!_added) return;
        _added = false;
        Shell_NotifyIcon(NIM_DELETE, ref _data);
    }

    private static IntPtr Hook(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WM_APP_TRAY:
                var mouse = (uint)(lParam.ToInt64() & 0xFFFF);
                if (mouse is WM_LBUTTONUP or WM_RBUTTONUP)
                    _onClick?.Invoke();
                return IntPtr.Zero;

            case WM_QUERYENDSESSION:
                // Asks Windows for the few seconds the "turn off" command needs.
                ShutdownBlockReasonCreate(hwnd, "Turning off your Dyson");
                return 1;

            case WM_ENDSESSION when wParam != IntPtr.Zero && !_shutdownHandled:
                _shutdownHandled = true;
                Services.AutomationService.Instance.OnPcEvent(Models.PcEvent.Shutdown);
                ShutdownBlockReasonDestroy(hwnd);
                return IntPtr.Zero;

            case WM_POWERBROADCAST:
                switch (wParam.ToInt32())
                {
                    case PBT_APMSUSPEND: Services.AutomationService.Instance.OnPcEvent(Models.PcEvent.Sleep); break;
                    case PBT_APMRESUMESUSPEND or PBT_APMRESUMEAUTOMATIC: Services.AutomationService.Instance.OnPcEvent(Models.PcEvent.Wake); break;
                }
                return 1;

            case WM_WTSSESSION_CHANGE:
                switch (wParam.ToInt32())
                {
                    case WTS_SESSION_LOCK: Services.AutomationService.Instance.OnPcEvent(Models.PcEvent.Lock); break;
                    case WTS_SESSION_UNLOCK: Services.AutomationService.Instance.OnPcEvent(Models.PcEvent.Unlock); break;
                }
                return IntPtr.Zero;
        }
        return CallWindowProc(_oldProc, hwnd, msg, wParam, lParam);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
    }

    [DllImport("user32.dll")] private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);
    [DllImport("user32.dll")] private static extern IntPtr CallWindowProc(IntPtr proc, IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern bool Shell_NotifyIcon(uint message, ref NOTIFYICONDATA data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr LoadImage(IntPtr instance, string name, uint type, int cx, int cy, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool ShutdownBlockReasonCreate(IntPtr hwnd, string reason);
    [DllImport("user32.dll")] private static extern bool ShutdownBlockReasonDestroy(IntPtr hwnd);
    [DllImport("wtsapi32.dll")] private static extern bool WTSRegisterSessionNotification(IntPtr hwnd, int flags);
    [DllImport("user32.dll")] private static extern IntPtr RegisterSuspendResumeNotification(IntPtr recipient, int flags);
}
