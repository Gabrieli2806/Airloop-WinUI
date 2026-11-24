namespace DysonControl.Windows.Models;

/// <summary>
/// A device the user added. The MQTT password is not stored here: it lives in
/// the Windows credential locker (see <see cref="Services.CredentialStore"/>).
/// </summary>
public sealed class SavedDevice
{
    public string Serial { get; set; } = "";
    public string Name { get; set; } = "";

    /// <summary>Product type as used in MQTT topics, variant included (e.g. 438K).</summary>
    public string ProductType { get; set; } = "";

    /// <summary>MQTT topic prefix when the account gives one that differs from <see cref="ProductType"/>.</summary>
    public string TopicRoot { get; set; } = "";

    [JsonIgnore]
    public string Topic => string.IsNullOrEmpty(TopicRoot) ? ProductType : TopicRoot;

    /// <summary>Last known address. Empty means "find it on the network".</summary>
    public string Host { get; set; } = "";

    public string Firmware { get; set; } = "";

    [JsonIgnore]
    public DysonProduct Product => DysonProduct.Get(ProductType);
}

public sealed class AppSettings
{
    public List<SavedDevice> Devices { get; set; } = [];
    public string? SelectedSerial { get; set; }

    /// <summary>"System", "Light" or "Dark".</summary>
    public string ThemeMode { get; set; } = "System";

    /// <summary>"Mica", "MicaAlt", "Acrylic" or "None".</summary>
    public string BackdropType { get; set; } = "Mica";

    public bool MinimizeToTray { get; set; } = true;
    public bool StartWithWindows { get; set; }

    /// <summary>Two-letter country used for the Dyson account sign-in.</summary>
    public string Country { get; set; } = "";
    public string LastEmail { get; set; } = "";

    public AutomationSettings Automation { get; set; } = new();
}
