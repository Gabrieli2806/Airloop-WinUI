namespace DysonControl.Windows.Services;

/// <summary>
/// Runs the automations: app rules ("while this app runs, set the fan like
/// this") and PC events (startup, shutdown, sleep, lock…).
///
/// App rules stack per fan. The state before the first rule is kept, the
/// newest running rule wins, and when the last one ends the fan goes back
/// to that state (or off, or stays, as the rule says).
///
/// What a fan still has to be told is kept as its <see cref="Work"/> until the
/// fan takes it. A fan that is not connected gets it when it comes back, if it
/// still holds by then: each new event replaces the work before it.
/// </summary>
public sealed partial class AutomationService(
    Func<IReadOnlyList<DysonConnection>> fans,
    Func<AutomationSettings> settings,
    Action save,
    Func<HashSet<string>> runningProcesses,
    TimeProvider time)
{
    /// <summary>
    /// Sends per piece of work, at most one each time the fan starts to answer. A
    /// second one only helps when the first was lost while the fan was away; one
    /// that ignores it three times will not take the fourth.
    /// </summary>
    internal const int MaxAttempts = 3;

    /// <summary>An app closed this long ago: changing the fan now would only be a surprise.</summary>
    internal static readonly TimeSpan ClosingExpires = TimeSpan.FromMinutes(10);

    /// <summary>One thing to do on one fan.</summary>
    /// <param name="Action">Null puts the fan back as it was (<see cref="FanStack.Baseline"/>).</param>
    private sealed record Work(AppRule Rule, FanAction? Action, bool Closing, DateTimeOffset Since)
    {
        public int Attempts;
        public (DysonConnection Fan, int Contact)? Tried;
    }

    private sealed class FanStack
    {
        public FanSnapshot? Baseline;
        public readonly List<AppRule> Active = [];
        public Work? Work;

        /// <summary>A rule reached this fan and it has not been let go yet.</summary>
        public bool Touched;

        public void Release()
        {
            Baseline = null;
            Work = null;
            Touched = false;
        }
    }

    private readonly Dictionary<string, FanStack> _stacks = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, AppRule> _active = [];
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Timer? _timer;
    private string? _lastTickError;

    /// <summary>Raised when a rule starts or stops applying, on a background thread.</summary>
    public event Action? ActiveChanged;

    /// <summary>Raised after an automation changed a fan, for a short note in the UI.</summary>
    public event Action<string>? Applied;

    /// <summary>The last thing an automation did, with its time.</summary>
    public string? LastActivity { get; private set; }

    private void Report(string message)
    {
        LastActivity = $"{DateTime.Now:t} · {message}";
        Applied?.Invoke(LastActivity);
    }

    private AutomationSettings Settings => settings();

    public bool IsActive(AppRule rule) { lock (_active) return _active.ContainsKey(rule.Id); }

    public void Start() => _timer ??= new Timer(_ => _ = TickAsync(), null, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(2));

    public async Task SetPausedAsync(bool paused)
    {
        Settings.Paused = paused;
        save();
        SafeLog.Write(paused ? "Automations: paused" : "Automations: resumed");
        await UpdateAsync(releaseFirst: false);
    }

    /// <summary>
    /// Call after a rule was added, edited or removed. Running rules are let
    /// go and picked up again, so an edited action applies at once.
    /// </summary>
    public Task RulesChangedAsync() => UpdateAsync(releaseFirst: true);

    // ------------------------------------------------------------ app rules

    /// <summary>The timer's turn; skipped while the previous one is still waiting for a fan.</summary>
    internal async Task TickAsync()
    {
        if (!await _gate.WaitAsync(0))
            return;
        await RunAsync(releaseFirst: false);
    }

    private async Task UpdateAsync(bool releaseFirst)
    {
        await _gate.WaitAsync();
        await RunAsync(releaseFirst);
    }

    /// <summary>With <see cref="_gate"/> held, which it releases.</summary>
    private async Task RunAsync(bool releaseFirst)
    {
        try
        {
            var rules = Settings.AppRules.ToList();
            HashSet<string> running = Settings.Paused || rules.Count == 0 ? [] : runningProcesses();

            // Ended first. What they leave to do is replaced by a rule that starts now, so a
            // hand-over between two apps restores nothing in between.
            foreach (var rule in ActiveRules())
            {
                var current = rules.FirstOrDefault(r => r.Id == rule.Id);
                if (releaseFirst || current is null || !current.Enabled || Settings.Paused || !running.Contains(current.Process))
                    Close(rule);
            }

            foreach (var rule in rules)
            {
                if (rule.Enabled && !Settings.Paused && running.Contains(rule.Process) && !IsActive(rule))
                    Open(rule);
            }

            await Task.WhenAll(_stacks.Select(s => WorkOnAsync(s.Key, s.Value)));
            _lastTickError = null;
        }
        catch (Exception ex)
        {
            // This runs every 2 s: the same failure is written once.
            var error = SafeLog.Describe(ex);
            if (error != _lastTickError)
                SafeLog.Failure("Automations: the app rules could not be checked", ex);
            _lastTickError = error;
        }
        finally
        {
            _gate.Release();
        }
    }

    private List<AppRule> ActiveRules()
    {
        lock (_active)
            return _active.Values.ToList();
    }

    private void Open(AppRule rule)
    {
        lock (_active) _active[rule.Id] = rule;
        SafeLog.Write($"{LogName(rule)}: its app is running");

        foreach (var fan in Targets(rule.DeviceSerial))
        {
            if (!_stacks.TryGetValue(fan.Device.Serial, out var stack))
                _stacks[fan.Device.Serial] = stack = new FanStack();
            stack.Active.RemoveAll(r => r.Id == rule.Id);
            stack.Active.Add(rule);
            stack.Work = new Work(rule, rule.OnStart, Closing: false, time.GetUtcNow());
        }
        ActiveChanged?.Invoke();
    }

    private void Close(AppRule rule)
    {
        lock (_active) _active.Remove(rule.Id);
        SafeLog.Write($"{LogName(rule)}: ended");

        foreach (var stack in _stacks.Values)
        {
            if (stack.Active.RemoveAll(r => r.Id == rule.Id) == 0)
                continue;

            if (stack.Active.Count > 0)
            {
                // Another app's rule is still running: it takes over.
                stack.Work = new Work(stack.Active[^1], stack.Active[^1].OnStart, Closing: false, time.GetUtcNow());
            }
            else if (!stack.Touched || rule.OnClose == CloseBehavior.Nothing
                     || (rule.OnClose == CloseBehavior.Restore && stack.Baseline is null))
            {
                // The rule never got to the fan, or wants nothing at the end.
                stack.Release();
            }
            else
            {
                var action = rule.OnClose == CloseBehavior.TurnOff ? new FanAction { Power = false } : null;
                stack.Work = new Work(rule, action, Closing: true, time.GetUtcNow());
            }
        }
        ActiveChanged?.Invoke();
    }

    /// <summary>Tells one fan what is pending for it, if it is connected.</summary>
    private async Task WorkOnAsync(string serial, FanStack stack)
    {
        if (stack.Work is not { } work)
            return;
        if (work.Closing && time.GetUtcNow() - work.Since > ClosingExpires)
        {
            SafeLog.Write($"{LogName(work.Rule)}: the fan was away too long, it is left as it is");
            stack.Release();
            return;
        }

        var fan = fans().FirstOrDefault(c => c.Device.Serial.Equals(serial, StringComparison.OrdinalIgnoreCase));
        if (fan is not { IsReady: true })
            return;
        var now = (fan, fan.Contact);
        if (work.Tried == now)
            return;

        if (!work.Closing)
            stack.Baseline ??= fan.Snapshot();
        stack.Touched = true;
        var result = work.Action is { } action ? await fan.ApplyAsync(action) : await fan.RestoreAsync(stack.Baseline!);
        SafeLog.Write($"{LogName(work.Rule)}: {(work.Closing ? "closing" : "opening")} action: {result}");

        if (result == ApplyResult.NotReady)
            return;         // the connection went away: again when it is back
        if (result == ApplyResult.NotConfirmed)
        {
            work.Tried = now;
            if (++work.Attempts == 1)
                Report(Loc.GetFormat("Activity_NotConfirmed", work.Rule.DisplayName, fan.Device.Name));
            if (work.Attempts < MaxAttempts)
                return;
        }
        else
        {
            Report(!work.Closing
                ? Loc.GetFormat("Activity_Opened", work.Rule.DisplayName, work.Rule.OnStart.Describe().ToLowerInvariant(), fan.Device.Name)
                : Loc.GetFormat(work.Action is null ? "Activity_ClosedRestored" : "Activity_ClosedTurnedOff", work.Rule.DisplayName, fan.Device.Name));
        }

        if (work.Closing)
            stack.Release();
        else
            stack.Work = null;
    }

    /// <summary>For the log: tells rules apart without naming the app.</summary>
    private static string LogName(AppRule rule) => $"App rule {rule.Id[..Math.Min(4, rule.Id.Length)]}";

    private List<DysonConnection> Targets(string? serial) =>
        fans()
            .Where(c => serial is null || c.Device.Serial.Equals(serial, StringComparison.OrdinalIgnoreCase))
            .ToList();

    // ------------------------------------------------------------ PC events

    private bool _suspended;

    /// <summary>What still waits for a connection after a wake, an unlock or a startup.</summary>
    private readonly Dictionary<PcEvent, CancellationTokenSource> _waiting = [];

    /// <summary>
    /// How long Windows can be kept waiting. For a suspend it grants about
    /// two seconds before it stops the app in the middle of whatever it does.
    /// </summary>
    internal static TimeSpan LeavingLimit(PcEvent e) => e switch
    {
        PcEvent.Sleep => TimeSpan.FromSeconds(1.5),
        PcEvent.Lock => TimeSpan.FromSeconds(2),
        _ => TimeSpan.FromSeconds(4),
    };

    /// <summary>
    /// Shutdown, sleep and lock happen now or never: the fan must get the
    /// command before the network goes, so the caller waits a few seconds.
    /// Startup, wake and unlock wait for the connection to come back first.
    /// </summary>
    public void OnPcEvent(PcEvent e)
    {
        // Windows announces one suspend, and one resume, several times (a broadcast and a
        // registered notification; automatic, then user present). The first one counts.
        if (e == PcEvent.Sleep)
        {
            if (_suspended) return;
            _suspended = true;
        }
        else if (e == PcEvent.Wake)
        {
            if (!_suspended) return;
            _suspended = false;
        }

        // What an earlier event still waits to do no longer holds once the PC goes the other way.
        if (e is PcEvent.Shutdown or PcEvent.Sleep)
            Forget(PcEvent.Startup, PcEvent.Wake, PcEvent.Unlock);
        else if (e == PcEvent.Lock)
            Forget(PcEvent.Unlock);

        if (e == PcEvent.Wake)
        {
            // The old connections did not survive the sleep, even if nothing has noticed yet.
            foreach (var fan in fans())
                fan.Reconnect();
        }

        var rule = Settings.For(e);
        bool runs = rule.Enabled && !Settings.Paused && !rule.Action.IsEmpty;
        SafeLog.Write($"PC event: {e}{(runs ? "" : Settings.Paused ? " (automations paused)" : " (no rule)")}");
        if (!runs)
            return;

        if (e is PcEvent.Shutdown or PcEvent.Sleep or PcEvent.Lock)
        {
            using var limit = new CancellationTokenSource();
            var token = limit.Token;
            var work = Task.Run(() => Task.WhenAll(Targets(rule.DeviceSerial).Select(fan => RunPcRuleAsync(e, rule, fan, token))));
            // Blocks the window's thread on purpose: when it returns, Windows goes on.
            if (!work.Wait(LeavingLimit(e)))
                SafeLog.Write($"PC event: {e}: no confirmation in time");
            limit.Cancel();
            return;
        }

        var cancel = new CancellationTokenSource();
        lock (_waiting)
            _waiting[e] = cancel;
        _ = Task.Run(() => Task.WhenAll(Targets(rule.DeviceSerial).Select(async fan =>
        {
            if (await fan.WaitUntilReadyAsync(TimeSpan.FromSeconds(90), cancel.Token))
                await RunPcRuleAsync(e, rule, fan, cancel.Token);
            else
                SafeLog.Write($"PC event: {e}: {(cancel.IsCancellationRequested ? "no longer holds" : "the fan did not connect in time")}");
        })));
    }

    private void Forget(params PcEvent[] events)
    {
        lock (_waiting)
        {
            foreach (var e in events)
            {
                if (_waiting.Remove(e, out var cancel))
                    cancel.Cancel();
            }
        }
    }

    private async Task RunPcRuleAsync(PcEvent e, PcEventRule rule, DysonConnection fan, CancellationToken ct)
    {
        try
        {
            var result = await fan.ApplyAsync(rule.Action, ct);
            SafeLog.Write($"PC event: {e}: {result}");
            if (result == ApplyResult.Done)
                Report(Loc.GetFormat("Activity_PcEvent", Label(e), rule.Action.Describe().ToLowerInvariant(), fan.Device.Name));
            else if (result == ApplyResult.NotConfirmed)
                Report(Loc.GetFormat("Activity_NotConfirmed", Label(e), fan.Device.Name));
        }
        catch (Exception ex)
        {
            SafeLog.Failure($"PC event: {e}", ex);
        }
    }

    public static string Label(PcEvent e) => e switch
    {
        PcEvent.Startup => Loc.Get("PcEvent_Startup"),
        PcEvent.Shutdown => Loc.Get("PcEvent_Shutdown"),
        PcEvent.Sleep => Loc.Get("PcEvent_Sleep"),
        PcEvent.Wake => Loc.Get("PcEvent_Wake"),
        PcEvent.Lock => Loc.Get("PcEvent_Lock"),
        PcEvent.Unlock => Loc.Get("PcEvent_Unlock"),
        _ => e.ToString(),
    };
}
