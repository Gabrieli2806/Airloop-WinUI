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

    /// <summary>
    /// When the device last refused a local connection, and how many times in a
    /// row. Some firmware refuses them all, and each try costs 3 to 13 s before
    /// the cloud is used, so the answer is remembered between runs.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? LocalRefusedAt { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int LocalRefusals { get; set; }

    /// <summary>
    /// The user was told to sign in again for this device, and it has not
    /// connected since. Kept between runs, so one expiry gives one notice.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool NeedsSignIn { get; set; }

    /// <summary>
    /// Whether the cloud goes first. The local network is tried again after half
    /// an hour, then after a day, then once a week: one refusal can be a session
    /// the device still holds, several in a row are its firmware.
    /// </summary>
    public bool RefusesLocal(DateTimeOffset now)
    {
        var wait = LocalRefusals switch { <= 1 => TimeSpan.FromMinutes(30), 2 => TimeSpan.FromDays(1), _ => TimeSpan.FromDays(7) };
        return LocalRefusedAt is { } at && now >= at && now - at < wait;
    }

    public void NoteLocalRefusal(DateTimeOffset now)
    {
        LocalRefusedAt = now;
        LocalRefusals++;
    }

    /// <summary>It accepted a local connection, or its address changed.</summary>
    /// <returns>False when there was nothing to forget.</returns>
    public bool ForgetLocalRefusals()
    {
        bool any = LocalRefusedAt is not null;
        LocalRefusedAt = null;
        LocalRefusals = 0;
        return any;
    }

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
