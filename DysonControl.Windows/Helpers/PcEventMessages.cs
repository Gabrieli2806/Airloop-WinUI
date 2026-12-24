namespace DysonControl.Windows.Helpers;

/// <summary>Which PC event a window message stands for. Plain values in and out, so it can be tested.</summary>
public static class PcEventMessages
{
    public const uint WM_QUERYENDSESSION = 0x0011;
    public const uint WM_ENDSESSION = 0x0016;
    public const uint WM_POWERBROADCAST = 0x0218;
    public const uint WM_WTSSESSION_CHANGE = 0x02B1;
    private const int PBT_APMSUSPEND = 4, PBT_APMRESUMESUSPEND = 7, PBT_APMRESUMEAUTOMATIC = 0x12;
    private const int WTS_SESSION_LOCK = 7, WTS_SESSION_UNLOCK = 8;

    /// <summary>In lParam, a bit mask: only this app has to close (an installer needs its files); Windows goes on.</summary>
    private const nint ENDSESSION_CLOSEAPP = 1;

    public static PcEvent? Read(uint message, nuint wParam, nint lParam) => message switch
    {
        WM_ENDSESSION when wParam != 0 && IsSessionEnding(lParam) => PcEvent.Shutdown,
        WM_POWERBROADCAST => (int)wParam switch
        {
            PBT_APMSUSPEND => PcEvent.Sleep,
            PBT_APMRESUMESUSPEND or PBT_APMRESUMEAUTOMATIC => PcEvent.Wake,
            _ => null,
        },
        WM_WTSSESSION_CHANGE => (int)wParam switch
        {
            WTS_SESSION_LOCK => PcEvent.Lock,
            WTS_SESSION_UNLOCK => PcEvent.Unlock,
            _ => null,
        },
        _ => null,
    };

    /// <summary>True for a shutdown, a restart or a sign-out.</summary>
    public static bool IsSessionEnding(nint lParam) => (lParam & ENDSESSION_CLOSEAPP) == 0;
}
