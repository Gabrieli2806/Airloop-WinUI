namespace DysonControl.Windows.Services;

/// <summary>Owns one <see cref="DysonConnection"/> per saved device.</summary>
public sealed class DeviceManager
{
    public static DeviceManager Instance { get; } = new();

    private readonly List<DysonConnection> _connections = [];
    private readonly object _gate = new();
    private int _attached;

    private readonly ConnectionServices _services = new()
    {
        GetPassword = CredentialStore.Get,
        GetAccountToken = CredentialStore.GetAccountToken,
        GetIotCredentials = async (token, serial, ct) =>
        {
            using var cloud = new DysonCloudClient(SettingsService.Instance.Settings.Country, token);
            return await cloud.GetIotCredentialsAsync(serial, ct).ConfigureAwait(false);
        },
        OpenCloud = (iot, ct) => ConnectionServices.OpenWebSocketAsync(new Uri($"wss://{iot.Endpoint}/mqtt"), iot, ct),
        FindAddress = (device, password, ct) => DysonDiscovery.FindAsync(device.Serial, device.ProductType, password, ct),
        SaveSettings = () => SettingsService.Instance.Save(),
    };

    /// <summary>Raised when a device is added or removed.</summary>
    public event Action? DevicesChanged;

    /// <summary>Raised for any device's state or status change, on a background thread.</summary>
    public event Action<DysonConnection>? DeviceUpdated;

    /// <summary>True while a fan waits for the user to sign in to the Dyson account again.</summary>
    public bool NeedsSignIn => Connections.Any(c => c.Device.NeedsSignIn);

    public IReadOnlyList<DysonConnection> Connections
    {
        get { lock (_gate) return _connections.ToList(); }
    }

    public DysonConnection? Selected
    {
        get
        {
            var serial = SettingsService.Instance.Settings.SelectedSerial;
            lock (_gate)
                return _connections.FirstOrDefault(c => c.Device.Serial == serial) ?? _connections.FirstOrDefault();
        }
    }

    public void Select(string serial)
    {
        SettingsService.Instance.Settings.SelectedSerial = serial;
        SettingsService.Instance.Save();
        DevicesChanged?.Invoke();
    }

    public void Start()
    {
        foreach (var device in SettingsService.Instance.Settings.Devices)
            Attach(device);
    }

    /// <summary>Adds or replaces a device and connects to it.</summary>
    public async Task AddOrUpdateAsync(SavedDevice device, string password)
    {
        CredentialStore.Save(device.Serial, password);

        var settings = SettingsService.Instance.Settings;
        var existing = settings.Devices.FindIndex(d => d.Serial.Equals(device.Serial, StringComparison.OrdinalIgnoreCase));
        if (existing >= 0)
        {
            // Keep the address already learned unless a new one was given.
            if (string.IsNullOrWhiteSpace(device.Host))
                device.Host = settings.Devices[existing].Host;
            settings.Devices[existing] = device;
        }
        else
        {
            settings.Devices.Add(device);
        }
        settings.SelectedSerial ??= device.Serial;
        SettingsService.Instance.Save();

        await DetachAsync(device.Serial);
        Attach(device);
        DevicesChanged?.Invoke();
    }

    public async Task RemoveAsync(string serial)
    {
        await DetachAsync(serial);
        CredentialStore.Remove(serial);
        var settings = SettingsService.Instance.Settings;
        settings.Devices.RemoveAll(d => d.Serial == serial);
        if (settings.SelectedSerial == serial)
            settings.SelectedSerial = settings.Devices.FirstOrDefault()?.Serial;
        SettingsService.Instance.Save();
        DevicesChanged?.Invoke();
    }

    /// <summary>Applies a changed name or address to a running connection.</summary>
    public async Task RestartAsync(string serial)
    {
        var device = SettingsService.Instance.Settings.Devices.FirstOrDefault(d => d.Serial == serial);
        if (device is null) return;
        SettingsService.Instance.Save();
        await DetachAsync(serial);
        Attach(device);
        DevicesChanged?.Invoke();
    }

    private void Attach(SavedDevice device)
    {
        var connection = new DysonConnection(device, _services, $"fan {Interlocked.Increment(ref _attached)}");
        connection.StateChanged += c => DeviceUpdated?.Invoke(c);
        connection.StatusChanged += c => DeviceUpdated?.Invoke(c);
        lock (_gate)
            _connections.Add(connection);
        connection.Start();
    }

    private async Task DetachAsync(string serial)
    {
        DysonConnection? old;
        lock (_gate)
        {
            old = _connections.FirstOrDefault(c => c.Device.Serial.Equals(serial, StringComparison.OrdinalIgnoreCase));
            if (old is not null)
                _connections.Remove(old);
        }
        if (old is not null)
            await old.DisposeAsync();
    }

    public async Task StopAsync()
    {
        foreach (var connection in Connections)
            await connection.DisposeAsync();
    }
}
