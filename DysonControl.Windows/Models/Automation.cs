namespace DysonControl.Windows.Models;

/// <summary>
/// What to do to a fan. Every field left null means "leave it as it is", so
/// one action can be as small as "turn on" or set several things at once.
/// </summary>
public sealed class FanAction
{
    /// <summary>True turns on, false turns off (and the rest is ignored), null leaves power alone.</summary>
    public bool? Power { get; set; }

    /// <summary>1–10, 0 for auto mode, null to keep.</summary>
    public int? Speed { get; set; }

    public bool? Oscillation { get; set; }

    /// <summary>Sweep in degrees (45, 90, 180, 350); only applied with oscillation on.</summary>
    public int? OscillationAngle { get; set; }

    public bool? NightMode { get; set; }
    public bool? FrontAirflow { get; set; }

    [JsonIgnore]
    public bool IsEmpty => Power is null && Speed is null && Oscillation is null && NightMode is null && FrontAirflow is null;

    public FanAction Clone() => (FanAction)MemberwiseClone();

    /// <summary>"Turn on · speed 7 · oscillation 90°", for lists and the tray.</summary>
    public string Describe()
    {
        if (Power == false)
            return Loc.Get("Describe_TurnOff");

        var parts = new List<string>();
        if (Power == true) parts.Add(Loc.Get("Describe_TurnOn"));
        if (Speed is 0) parts.Add(Loc.Get("Describe_Auto"));
        else if (Speed is int s) parts.Add(Loc.GetFormat("Describe_Speed", s));
        if (Oscillation == true) parts.Add(OscillationAngle is int a ? Loc.GetFormat("Describe_OscillationAngle", a) : Loc.Get("Describe_OscillationOn"));
        else if (Oscillation == false) parts.Add(Loc.Get("Describe_OscillationOff"));
        if (NightMode is bool n) parts.Add(n ? Loc.Get("Describe_NightOn") : Loc.Get("Describe_NightOff"));
        if (FrontAirflow is bool f) parts.Add(f ? Loc.Get("Describe_Front") : Loc.Get("Describe_Back"));

        if (parts.Count == 0)
            return Loc.Get("Describe_Nothing");
        var text = string.Join(" · ", parts);
        return char.ToUpperInvariant(text[0]) + text[1..];
    }
}

public enum CloseBehavior
{
    /// <summary>Put the fan back the way it was before the app opened.</summary>
    Restore,
    TurnOff,
    Nothing,
}

/// <summary>"When this app is running, do this to the fan."</summary>
public sealed class AppRule
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public bool Enabled { get; set; } = true;

    /// <summary>Executable name without ".exe", compared case-insensitively.</summary>
    public string Process { get; set; } = "";

    /// <summary>What the executable calls itself ("Visual Studio Code"), for the list.</summary>
    public string DisplayName { get; set; } = "";

    /// <summary>Where the executable was, for its icon.</summary>
    public string? ExePath { get; set; }

    /// <summary>Device serial, or null for every device.</summary>
    public string? DeviceSerial { get; set; }

    public FanAction OnStart { get; set; } = new() { Power = true, Speed = 7 };
    public CloseBehavior OnClose { get; set; } = CloseBehavior.Restore;
}

public enum PcEvent
{
    /// <summary>Windows started (the app was launched by its startup task).</summary>
    Startup,
    Shutdown,
    Sleep,
    Wake,
    Lock,
    Unlock,
}

/// <summary>What to do to the fans when the PC turns on, off, sleeps…</summary>
public sealed class PcEventRule
{
    public PcEvent Event { get; set; }
    public bool Enabled { get; set; }
    public string? DeviceSerial { get; set; }
    public FanAction Action { get; set; } = new();
}

public sealed class AutomationSettings
{
    /// <summary>One switch to stop every rule, from Automations or the tray.</summary>
    public bool Paused { get; set; }

    public List<AppRule> AppRules { get; set; } = [];

    public List<PcEventRule> PcRules { get; set; } =
    [
        new() { Event = PcEvent.Startup, Action = new FanAction { Power = true } },
        new() { Event = PcEvent.Shutdown, Action = new FanAction { Power = false } },
        new() { Event = PcEvent.Sleep, Action = new FanAction { Power = false } },
        new() { Event = PcEvent.Wake, Action = new FanAction { Power = true } },
        new() { Event = PcEvent.Lock, Action = new FanAction { Power = false } },
        new() { Event = PcEvent.Unlock, Action = new FanAction { Power = true } },
    ];

    public PcEventRule For(PcEvent e)
    {
        var rule = PcRules.FirstOrDefault(r => r.Event == e);
        if (rule is null)
        {
            rule = new PcEventRule { Event = e };
            PcRules.Add(rule);
        }
        return rule;
    }
}
