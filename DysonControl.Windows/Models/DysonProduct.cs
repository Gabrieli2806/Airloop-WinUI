namespace DysonControl.Windows.Models;

/// <summary>Which command set a device speaks. Link models are the 2016–2018 generation.</summary>
public enum DysonFamily
{
    /// <summary>TP02, DP01, HP02: power and auto both live in "fmod".</summary>
    Link,
    /// <summary>TP04 and later: "fpwr" for power, "auto" for auto mode.</summary>
    Modern,
}

/// <summary>What one product type can do, so the UI only shows controls that work.</summary>
public sealed record DysonProduct(
    string Code,
    string Name,
    DysonFamily Family,
    bool HasHeat = false,
    bool HasHumidifier = false,
    bool HasAirflowDirection = false,
    bool HasOscillationAngles = false,
    bool HasFormaldehyde = false,
    bool HasNo2 = false,
    bool IsBigQuiet = false)
{
    /// <summary>
    /// Product types by their MQTT root topic. Variant codes (438K, 527E…)
    /// share the base model's command set; the K/E/M suffix is only part of
    /// the topic, which is why both forms are listed.
    /// </summary>
    private static readonly Dictionary<string, DysonProduct> Catalog = new(StringComparer.OrdinalIgnoreCase)
    {
        ["475"] = new("475", "Pure Cool Link tower (TP02)", DysonFamily.Link),
        ["469"] = new("469", "Pure Cool Link desk (DP01)", DysonFamily.Link),
        ["455"] = new("455", "Pure Hot+Cool Link (HP02)", DysonFamily.Link, HasHeat: true),
        ["438"] = new("438", "Pure Cool (TP04)", DysonFamily.Modern, HasAirflowDirection: true, HasOscillationAngles: true, HasNo2: true),
        ["438E"] = new("438E", "Purifier Cool (E series)", DysonFamily.Modern, HasAirflowDirection: true, HasOscillationAngles: true, HasNo2: true),
        ["438K"] = new("438K", "Purifier Cool (K series, TP07/TP09)", DysonFamily.Modern, HasAirflowDirection: true, HasOscillationAngles: true, HasFormaldehyde: true, HasNo2: true),
        ["438M"] = new("438M", "Purifier Cool (M series)", DysonFamily.Modern, HasAirflowDirection: true, HasOscillationAngles: true, HasNo2: true),
        ["520"] = new("520", "Pure Cool desk (DP04)", DysonFamily.Modern, HasAirflowDirection: true, HasOscillationAngles: true, HasNo2: true),
        ["527"] = new("527", "Pure Hot+Cool (HP04)", DysonFamily.Modern, HasHeat: true, HasAirflowDirection: true, HasOscillationAngles: true, HasNo2: true),
        ["527E"] = new("527E", "Purifier Hot+Cool (HP07)", DysonFamily.Modern, HasHeat: true, HasAirflowDirection: true, HasOscillationAngles: true, HasNo2: true),
        ["527K"] = new("527K", "Purifier Hot+Cool Formaldehyde (HP09)", DysonFamily.Modern, HasHeat: true, HasAirflowDirection: true, HasOscillationAngles: true, HasFormaldehyde: true, HasNo2: true),
        ["527M"] = new("527M", "Purifier Hot+Cool (HP1)", DysonFamily.Modern, HasHeat: true, HasAirflowDirection: true, HasOscillationAngles: true, HasNo2: true),
        ["358"] = new("358", "Pure Humidify+Cool (PH01)", DysonFamily.Modern, HasHumidifier: true, HasAirflowDirection: true, HasOscillationAngles: true, HasNo2: true),
        ["358E"] = new("358E", "Purifier Humidify+Cool (PH03)", DysonFamily.Modern, HasHumidifier: true, HasAirflowDirection: true, HasOscillationAngles: true, HasNo2: true),
        ["358K"] = new("358K", "Purifier Humidify+Cool Formaldehyde (PH04)", DysonFamily.Modern, HasHumidifier: true, HasAirflowDirection: true, HasOscillationAngles: true, HasFormaldehyde: true, HasNo2: true),
        ["358M"] = new("358M", "Purifier Humidify+Cool (PH05)", DysonFamily.Modern, HasHumidifier: true, HasAirflowDirection: true, HasOscillationAngles: true, HasNo2: true),
        ["664"] = new("664", "Purifier Big+Quiet (BP02/BP03/BP04)", DysonFamily.Modern, HasAirflowDirection: true, HasFormaldehyde: true, HasNo2: true, IsBigQuiet: true),
    };

    /// <summary>Codes the manual-add form offers, in a sensible order.</summary>
    public static IReadOnlyList<DysonProduct> All { get; } = Catalog.Values.ToList();

    /// <summary>Vacuums and lights also appear in the cloud manifest; this app ignores them.</summary>
    public static bool IsSupported(string code) => Catalog.ContainsKey(code);

    public static DysonProduct Get(string code) =>
        Catalog.TryGetValue(code, out var product)
            ? product
            // An unknown newer purifier most likely speaks the modern set.
            : new DysonProduct(code, $"Dyson {code}", DysonFamily.Modern, HasAirflowDirection: true, HasOscillationAngles: true);
}
