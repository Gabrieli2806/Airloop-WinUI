using System.Globalization;

namespace DysonControl.Windows.Models;

/// <summary>
/// The device's last reported state, kept as the raw Dyson keys ("fpwr",
/// "fnsp"…) so nothing is lost, with typed readers on top.
/// </summary>
public sealed class DeviceState
{
    private readonly Dictionary<string, string> _state = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _sensors = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();

    public DeviceState(DysonFamily family) => Family = family;

    public DysonFamily Family { get; }
    public DateTimeOffset? LastStateAt { get; private set; }
    public DateTimeOffset? LastSensorsAt { get; private set; }

    public bool HasState { get { lock (_gate) return _state.Count > 0; } }

    public string? Raw(string key) { lock (_gate) return _state.TryGetValue(key, out var v) ? v : null; }
    public string? Sensor(string key) { lock (_gate) return _sensors.TryGetValue(key, out var v) ? v : null; }
    public bool Has(string key) { lock (_gate) return _state.ContainsKey(key); }

    /// <summary>
    /// Merges a "product-state" object. CURRENT-STATE sends plain values;
    /// STATE-CHANGE sends [old, new] pairs, of which the new one counts.
    /// </summary>
    public void MergeState(JsonObject productState)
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
                if (value is not null)
                    _state[key] = value;
            }
            LastStateAt = DateTimeOffset.Now;
        }
    }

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

    /// <summary>Applied right after a command so the UI does not wait for the echo.</summary>
    public void ApplyOptimistic(IReadOnlyDictionary<string, string> data)
    {
        lock (_gate)
        {
            foreach (var (key, value) in data)
                _state[key] = value;
        }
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
