namespace DysonControl.Windows.Helpers;

/// <summary>
/// Sends the last of a series of changes (a slider being dragged) a moment after
/// it stops. <see cref="Flush"/> sends it at once, for when what holds the
/// slider goes away. It keeps the value itself and needs no window.
/// </summary>
public sealed class DelayedSend
{
    private readonly TimeSpan _delay;
    private readonly ITimer _timer;
    private Action? _send;

    public DelayedSend(TimeSpan delay, TimeProvider time)
    {
        _delay = delay;
        _timer = time.CreateTimer(_ => Flush(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public void Set(Action send)
    {
        Volatile.Write(ref _send, send);
        _timer.Change(_delay, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Sends what still waits; nothing the second time.</summary>
    public void Flush() => Interlocked.Exchange(ref _send, null)?.Invoke();
}
