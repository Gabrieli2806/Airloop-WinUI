using System.Diagnostics;

namespace DysonControl.Windows.Services;

/// <summary>
/// Runs the automations: app rules ("while this app runs, set the fan like
/// this") and PC events (startup, shutdown, sleep, lock…).
///
/// App rules stack per fan. The state before the first rule is kept, the
/// newest running rule wins, and when the last one ends the fan goes back
/// to that state (or off, or stays, as the rule says).
/// </summary>
public sealed class AutomationService
{
    public static AutomationService Instance { get; } = new();

    private sealed class FanStack
    {
        public FanAction? Baseline;
        public readonly List<AppRule> Active = [];
    }

    private readonly Dictionary<string, FanStack> _stacks = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, AppRule> _active = [];
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Timer? _timer;
    private DateTime _lastWake;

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

    private AutomationSettings Settings => SettingsService.Instance.Settings.Automation;

    public bool IsActive(AppRule rule) { lock (_active) return _active.ContainsKey(rule.Id); }

    public void Start() => _timer ??= new Timer(_ => _ = TickAsync(), null, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(2));

    public async Task SetPausedAsync(bool paused)
    {
        Settings.Paused = paused;
        SettingsService.Instance.Save();
        if (paused)
            await ReleaseAllAsync();
        else
            await TickAsync();
    }

    /// <summary>
    /// Call after a rule was added, edited or removed. Running rules are let
    /// go and picked up again, so an edited action applies at once.
    /// </summary>
    public async Task RulesChangedAsync()
    {
        await ReleaseAllAsync();
        await TickAsync(force: true);
    }

    // ------------------------------------------------------------ app rules

    private async Task TickAsync(bool force = false)
    {
        if (!await _gate.WaitAsync(force ? 5000 : 0))
            return;
        try
        {
            var rules = Settings.AppRules;
            HashSet<string> running = Settings.Paused || rules.Count == 0 ? [] : RunningProcessNames();

            // Ended first, so a hand-over between two apps restores nothing in between.
            foreach (var rule in ActiveRules().ToList())
            {
                var current = rules.FirstOrDefault(r => r.Id == rule.Id);
                if (current is null || !current.Enabled || Settings.Paused || !running.Contains(current.Process))
                    await DeactivateAsync(rule);
            }

            foreach (var rule in rules)
            {
                if (rule.Enabled && !Settings.Paused && running.Contains(rule.Process) && !IsActive(rule))
                    await ActivateAsync(rule);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Automation] Tick failed: {ex.Message}");
        }
        finally
        {
            _gate.Release();
        }
    }

    private IEnumerable<AppRule> ActiveRules()
    {
        lock (_active)
            return _active.Values.ToList();
    }

    private static HashSet<string> RunningProcessNames()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var process in Process.GetProcesses())
        {
            try { names.Add(process.ProcessName); } catch { }
            finally { process.Dispose(); }
        }
        return names;
    }

    private async Task ActivateAsync(AppRule rule)
    {
        lock (_active) _active[rule.Id] = rule;
        ActiveChanged?.Invoke();

        foreach (var fan in Targets(rule.DeviceSerial))
        {
            var stack = StackFor(fan);
            if (stack.Active.Count == 0)
            {
                // The fan may still be connecting (the app just started).
                await fan.WaitUntilReadyAsync(TimeSpan.FromSeconds(30));
                stack.Baseline = fan.State.HasState ? fan.Snapshot() : null;
            }
            stack.Active.RemoveAll(r => r.Id == rule.Id);
            stack.Active.Add(rule);
            if (await fan.ApplyAsync(rule.OnStart))
                Report($"{rule.DisplayName} opened: {rule.OnStart.Describe().ToLowerInvariant()} on {fan.Device.Name}");
        }
    }

    private async Task DeactivateAsync(AppRule rule)
    {
        lock (_active) _active.Remove(rule.Id);
        ActiveChanged?.Invoke();

        foreach (var (serial, stack) in _stacks.ToList())
        {
            if (stack.Active.RemoveAll(r => r.Id == rule.Id) == 0)
                continue;
            var fan = DeviceManager.Instance.Connections.FirstOrDefault(c => c.Device.Serial == serial);
            if (fan is null)
                continue;

            if (stack.Active.Count > 0)
            {
                // Another app's rule is still running: it takes over.
                await fan.ApplyAsync(stack.Active[^1].OnStart);
                continue;
            }

            var back = rule.OnClose switch
            {
                CloseBehavior.Restore => stack.Baseline,
                CloseBehavior.TurnOff => new FanAction { Power = false },
                _ => null,
            };
            stack.Baseline = null;
            if (back is not null && await fan.ApplyAsync(back))
                Report($"{rule.DisplayName} closed: {(rule.OnClose == CloseBehavior.Restore ? "restored" : "turned off")} {fan.Device.Name}");
        }
    }

    private async Task ReleaseAllAsync()
    {
        await _gate.WaitAsync();
        try
        {
            foreach (var rule in ActiveRules().ToList())
                await DeactivateAsync(rule);
        }
        finally
        {
            _gate.Release();
        }
    }

    private FanStack StackFor(DysonConnection fan)
    {
        if (!_stacks.TryGetValue(fan.Device.Serial, out var stack))
            _stacks[fan.Device.Serial] = stack = new FanStack();
        return stack;
    }

    private static List<DysonConnection> Targets(string? serial) =>
        DeviceManager.Instance.Connections
            .Where(c => serial is null || c.Device.Serial.Equals(serial, StringComparison.OrdinalIgnoreCase))
            .ToList();

    // ------------------------------------------------------------ PC events

    /// <summary>
    /// Shutdown, sleep and lock happen now or never: the fan must get the
    /// command before the network goes, so the caller waits a few seconds.
    /// Startup, wake and unlock wait for the connection to come back first.
    /// </summary>
    public void OnPcEvent(PcEvent e)
    {
        if (e == PcEvent.Wake)
        {
            // Resume arrives twice (automatic, then user present).
            if (DateTime.UtcNow - _lastWake < TimeSpan.FromSeconds(20)) return;
            _lastWake = DateTime.UtcNow;
            foreach (var fan in DeviceManager.Instance.Connections)
                fan.Reconnect();
        }

        var rule = Settings.For(e);
        if (!rule.Enabled || Settings.Paused || rule.Action.IsEmpty)
            return;

        bool leaving = e is PcEvent.Shutdown or PcEvent.Sleep or PcEvent.Lock;
        var work = Task.Run(async () =>
        {
            foreach (var fan in Targets(rule.DeviceSerial))
            {
                if (!leaving && !await fan.WaitUntilReadyAsync(TimeSpan.FromSeconds(90)))
                    continue;
                if (await fan.ApplyAsync(rule.Action))
                    Report($"{Label(e)}: {rule.Action.Describe().ToLowerInvariant()} on {fan.Device.Name}");
            }
        });

        if (leaving)
        {
            // Publishing is a few milliseconds; the wait only covers a slow network.
            try { work.Wait(TimeSpan.FromSeconds(e == PcEvent.Lock ? 2 : 4)); } catch { }
        }
    }

    public static string Label(PcEvent e) => e switch
    {
        PcEvent.Startup => "When Windows starts",
        PcEvent.Shutdown => "When the PC shuts down or you sign out",
        PcEvent.Sleep => "When the PC goes to sleep",
        PcEvent.Wake => "When the PC wakes up",
        PcEvent.Lock => "When you lock the PC",
        PcEvent.Unlock => "When you unlock the PC",
        _ => e.ToString(),
    };
}
