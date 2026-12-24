using System.Globalization;

namespace DysonControl.Windows.Models;

/// <summary>How an order to the device ended.</summary>
public enum OrderResult
{
    /// <summary>The device reported every value that was asked for.</summary>
    Confirmed,
    /// <summary>A newer order changed the same settings before the device answered.</summary>
    Superseded,
    /// <summary>The device never reported it (lost, ignored, or the session ended).</summary>
    NotConfirmed,
}

/// <summary>Values sent to the device and not yet reported back by it.</summary>
public sealed class Order
{
    private readonly TaskCompletionSource<OrderResult> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal HashSet<string> Waiting { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Completes when the device answers, or when the values are dropped.</summary>
    public Task<OrderResult> Done => _done.Task;

    internal void End(OrderResult result) => _done.TrySetResult(result);
}

/// <summary>
/// The device's state as raw Dyson keys ("fpwr", "fnsp"…), so nothing is
/// lost, with typed readers on top. What the device reported and what was
/// only asked for are kept apart: the readers show the asked value while an
/// answer is awaited, so the UI does not lag, and <see cref="Confirmed"/>
/// gives the reported values alone, which is what the automations decide on.
/// </summary>
public sealed class DeviceState
{
    private readonly Dictionary<string, string> _state = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (string Value, Order Order)> _pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _sensors = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();

    public DeviceState(DysonFamily family) => Family = family;

    public DysonFamily Family { get; }
    public DateTimeOffset? LastStateAt { get; private set; }
    public DateTimeOffset? LastSensorsAt { get; private set; }

    public bool HasState { get { lock (_gate) return _state.Count > 0; } }

    /// <summary>True once the device has reported its whole state in the current session.</summary>
    public bool IsFresh { get; private set; }

    public string? Raw(string key)
    {
        lock (_gate)
            return _pending.TryGetValue(key, out var p) ? p.Value : _state.TryGetValue(key, out var v) ? v : null;
    }

    public string? Sensor(string key) { lock (_gate) return _sensors.TryGetValue(key, out var v) ? v : null; }
    public bool Has(string key) { lock (_gate) return _state.ContainsKey(key); }
    public bool IsPending(string key) { lock (_gate) return _pending.ContainsKey(key); }

    /// <summary>A copy with only what the device itself reported.</summary>
    public DeviceState Confirmed()
    {
        var copy = new DeviceState(Family);
        lock (_gate)
        {
            foreach (var (key, value) in _state)
                copy._state[key] = value;
            copy.IsFresh = IsFresh;
        }
        return copy;
    }

    /// <summary>
    /// Merges a "product-state" object. CURRENT-STATE sends plain values;
    /// STATE-CHANGE sends [old, new] pairs, of which the new one counts.
    /// A report that still carries the old value does not end an order: it
    /// can have crossed with it on the way.
    /// </summary>
    /// <param name="whole">True for CURRENT-STATE, the answer that carries everything.</param>
    public void MergeState(JsonObject productState, bool whole)
    {
        lock (_gate)
        {
            foreach (var (key, node) in productState)
            {
                var value = node switch
                {
                    JsonArray { Count: > 1 } pair => pair[1]?.ToString(),
                    JsonValue v => v.ToString(),
                    _ => null,
                };
                if (value is null)
                    continue;
                _state[key] = value;
                if (_pending.TryGetValue(key, out var pending) && SameValue(key, value, pending.Value))
                {
                    _pending.Remove(key);
                    Settle(pending.Order, key, OrderResult.Confirmed);
                }
            }
            LastStateAt = DateTimeOffset.Now;
            if (whole)
            {
                IsFresh = true;
                _nextWhole.TrySetResult();
                _nextWhole = NewSignal();
            }
        }
    }

    private TaskCompletionSource _nextWhole = NewSignal();
    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes with the next CURRENT-STATE. Ask for it before requesting the state.</summary>
    public Task NextWholeState() { lock (_gate) return _nextWhole.Task; }

    public void MergeSensors(JsonObject data)
    {
        lock (_gate)
        {
            foreach (var (key, node) in data)
            {
                if (node is JsonValue v)
                    _sensors[key] = v.ToString();
            }
            LastSensorsAt = DateTimeOffset.Now;
        }
    }

    /// <summary>
    /// Notes the values of a command that is about to be sent. A value the
    /// device already reports is not waited for: it sends no change for it.
    /// </summary>
    public Order BeginOrder(IReadOnlyDictionary<string, string> data)
    {
        var order = new Order();
        lock (_gate)
        {
            foreach (var (key, value) in data)
            {
                bool replaced = _pending.Remove(key, out var older);
                if (replaced || !_state.TryGetValue(key, out var reported) || !SameValue(key, reported, value))
                {
                    _pending[key] = (value, order);
                    order.Waiting.Add(key);
                }
                if (replaced)
                    Settle(older.Order, key, OrderResult.Superseded);
            }
            if (order.Waiting.Count == 0)
                order.End(OrderResult.Confirmed);
        }
        return order;
    }

    /// <summary>Gives up on an order: the readers go back to what the device reported.</summary>
    public void Drop(Order order)
    {
        lock (_gate)
        {
            foreach (var key in order.Waiting)
                _pending.Remove(key);
            order.Waiting.Clear();
            order.End(OrderResult.NotConfirmed);
        }
    }

    /// <summary>
    /// The session ended. The last values stay on screen, but nothing is
    /// known for certain until the device reports again.
    /// </summary>
    public void EndSession()
    {
        lock (_gate)
        {
            IsFresh = false;
            foreach (var order in _pending.Values.Select(p => p.Order).Distinct().ToList())
            {
                order.Waiting.Clear();
                order.End(OrderResult.NotConfirmed);
            }
            _pending.Clear();
        }
    }

    private static void Settle(Order order, string key, OrderResult result)
    {
        if (order.Waiting.Remove(key) && order.Waiting.Count == 0)
            order.End(result);
    }

    /// <summary>Whether a reported value is the one that was asked for, in the device's own spelling.</summary>
    private static bool SameValue(string key, string reported, string asked)
    {
        if (reported.Equals(asked, StringComparison.OrdinalIgnoreCase))
            return true;
        if (key.Equals("oson", StringComparison.OrdinalIgnoreCase))
            return (reported, asked) is ("OION", "ON") or ("OIOF", "OFF");
        // The sleep timer counts down, so the first report can already be a minute lower.
        return key.Equals("sltm", StringComparison.OrdinalIgnoreCase)
            && ParseInt(reported) is int left && ParseInt(asked) is int set && left > 0 && set - left is >= 0 and <= 1;
    }

    // ------------------------------------------------------------ fan

    public bool IsOn => Family == DysonFamily.Link
        ? Raw("fmod") is "FAN" or "AUTO"
        : Raw("fpwr") == "ON";

    public bool IsAuto => Family == DysonFamily.Link
        ? Raw("fmod") == "AUTO"
        : Raw("auto") == "ON" || Raw("fnsp") == "AUTO";

    /// <summary>1–10, or null while the device picks the speed itself.</summary>
    public int? Speed => ParseInt(Raw("fnsp")) is int s and >= 1 and <= 10 ? s : null;

    /// <summary>Recent firmware reports "OION"/"OIOF" instead of ON/OFF.</summary>
    public bool IsOscillating => Raw("oson") is "ON" or "OION";

    /// <summary>The preset sweep in degrees, when the firmware uses presets.</summary>
    public int? OscillationPreset => ParseInt(Raw("ancp"));

    public bool IsBreeze => Raw("ancp") == "BRZE";

    public int? OscillationLow => ParseInt(Raw("osal"));
    public int? OscillationHigh => ParseInt(Raw("osau"));

    public bool IsNightMode => Raw("nmod") == "ON";

    /// <summary>True when air goes out the front, false when it is diffused backwards.</summary>
    public bool IsFrontAirflow => Raw("fdir") == "ON";

    public bool IsContinuousMonitoring => Raw("rhtm") == "ON";

    /// <summary>Minutes left on the sleep timer, or null when it is off.</summary>
    public int? SleepTimerMinutes => ParseInt(Raw("sltm")) is int m and > 0 ? m : null;

    // ------------------------------------------------------------ heat

    public bool IsHeating => Raw("hmod") == "HEAT";

    /// <summary>Heat target in °C. Dyson sends tenths of a kelvin.</summary>
    public double? HeatTargetCelsius => ParseInt(Raw("hmax")) is int k ? Math.Round(k / 10.0 - 273.15, 1) : null;

    // ------------------------------------------------------------ humidifier

    public bool IsHumidifying => Raw("hume") == "HUMD";
    public bool IsHumidityAuto => Raw("haut") == "ON";
    public int? HumidityTarget => ParseInt(Raw("humt"));

    // ------------------------------------------------------------ filters

    /// <summary>HEPA filter life in percent (modern models).</summary>
    public int? HepaFilterPercent => ParseInt(Raw("hflr"));
    public int? CarbonFilterPercent => ParseInt(Raw("cflr"));

    /// <summary>Hours left on the filter (Link models).</summary>
    public int? FilterHoursLeft => ParseInt(Raw("filf"));

    // ------------------------------------------------------------ sensors

    public double? TemperatureCelsius => ParseInt(Sensor("tact")) is int k and > 0 ? Math.Round(k / 10.0 - 273.15, 1) : null;
    public int? Humidity => ParseInt(Sensor("hact"));
    public int? Pm25 => ParseInt(Sensor("pm25"));
    public int? Pm10 => ParseInt(Sensor("pm10"));

    /// <summary>VOC index; modern models report it ×10.</summary>
    public double? Voc => Family == DysonFamily.Link
        ? ParseInt(Sensor("vact"))
        : ParseInt(Sensor("va10")) is int v ? v / 10.0 : null;

    /// <summary>NO2 index, reported ×10.</summary>
    public double? No2 => ParseInt(Sensor("noxl")) is int v ? v / 10.0 : null;

    /// <summary>Formaldehyde in mg/m³, reported ×1000.</summary>
    public double? Formaldehyde => ParseInt(Sensor("hchr")) is int v ? v / 1000.0 : null;

    /// <summary>Dust level 0–10 on Link models.</summary>
    public int? Dust => ParseInt(Sensor("pact"));

    /// <summary>
    /// Values like "INIT", "OFF" or "NONE" mean the sensor is warming up or
    /// off; they read as "no value".
    /// </summary>
    private static int? ParseInt(string? raw) =>
        int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;
}
