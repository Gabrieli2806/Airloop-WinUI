using System.Globalization;
using System.Text;
using DysonControl.Windows.Services.Mqtt;

namespace DysonControl.Windows.Services;

public enum ConnectionStatus
{
    Disconnected,
    Searching,
    Connecting,
    Connected,
    /// <summary>The device answered but refused the credentials; retrying will not help.</summary>
    AuthFailed,
    /// <summary>No credentials saved for this device.</summary>
    NoCredentials,
    /// <summary>Not found on the network; the connection keeps retrying.</summary>
    Unreachable,
}

/// <summary>
/// One device: keeps an MQTT session to it open, reconnects when it drops,
/// tracks its state and sends commands. Events fire on background threads.
/// </summary>
public sealed class DysonConnection : IAsyncDisposable
{
    private readonly SavedDevice _device;
    private readonly CancellationTokenSource _life = new();
    private MiniMqttClient? _client;
    private Task? _runner;
    private TaskCompletionSource? _dropped;

    public DysonConnection(SavedDevice device)
    {
        _device = device;
        State = new DeviceState(device.Product.Family);
    }

    public SavedDevice Device => _device;
    public DysonProduct Product => _device.Product;
    public DeviceState State { get; }
    public ConnectionStatus Status { get; private set; } = ConnectionStatus.Disconnected;

    /// <summary>True while connected through Dyson's cloud proxy instead of the device's own broker.</summary>
    public bool IsCloud { get; private set; }

    /// <summary>When the device last refused a local connection; the cloud is used for a while after that.</summary>
    private DateTimeOffset? _localRefusedAt;
    public string? StatusDetail { get; private set; }

    public event Action<DysonConnection>? StateChanged;
    public event Action<DysonConnection>? StatusChanged;

    private string CommandTopic => $"{_device.Topic}/{_device.Serial}/command";

    public void Start() => _runner ??= Task.Run(() => RunAsync(_life.Token));

    /// <summary>Drops the current session so the loop reconnects now, e.g. after the address changed.</summary>
    public void Reconnect() => _dropped?.TrySetResult();

    private async Task RunAsync(CancellationToken ct)
    {
        // Dyson's broker copes badly with connection churn: it keeps an old
        // session for about 90 s and resets new ones meanwhile. So retries
        // are slow on purpose, and a reset during sign-in waits 2 minutes.
        int failures = 0;
        while (!ct.IsCancellationRequested)
        {
            var password = CredentialStore.Get(_device.Serial);
            if (string.IsNullOrEmpty(password))
            {
                SetStatus(ConnectionStatus.NoCredentials, "Add the device again to save its password.");
                return;
            }

            TimeSpan delay;
            try
            {
                await ConnectAnyAsync(password, ct).ConfigureAwait(false);
                failures = 0;
                await RunSessionAsync(ct).ConfigureAwait(false);
                delay = TimeSpan.FromSeconds(10);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (MqttConnectException ex) when (ex.IsAuthFailure)
            {
                SetStatus(ConnectionStatus.AuthFailed, "The device refused the saved credentials. Sign in again to refresh them.");
                return;
            }
            catch (DysonCloudException ex) when (ex.AuthExpired)
            {
                failures++;
                delay = TimeSpan.FromSeconds(120);
                SetStatus(ConnectionStatus.AuthFailed, "The device refuses local connections and the Dyson sign-in has expired. Sign in again in Devices.");
            }
            catch (MqttHandshakeException)
            {
                failures++;
                delay = TimeSpan.FromSeconds(120);
                SetStatus(ConnectionStatus.Unreachable, CredentialStore.GetAccountToken() is null
                    ? "The device refuses local connections. Sign in with your Dyson account in Devices so the app can use Dyson's cloud instead."
                    : "The device closed the connection. Next try in 2 min.");
            }
            catch (Exception ex)
            {
                failures++;
                delay = TimeSpan.FromSeconds(Math.Min(300, 15 * Math.Pow(2, Math.Min(failures - 1, 5))));
                SetStatus(ConnectionStatus.Unreachable, $"{ex.Message} Next try in {FormatDelay(delay)}.");
            }
            finally
            {
                if (_client is { } client)
                {
                    _client = null;
                    await client.DisposeAsync().ConfigureAwait(false);
                }
            }

            try
            {
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        SetStatus(ConnectionStatus.Disconnected, null);
    }

    /// <summary>
    /// Local first. Some firmware (seen on a TP09, ECG2PF.07.03) resets every
    /// local connection, so after a refusal the cloud proxy is used, and
    /// local is only tried again 30 minutes later.
    /// </summary>
    private async Task ConnectAnyAsync(string password, CancellationToken ct)
    {
        var token = CredentialStore.GetAccountToken();
        bool localRecentlyRefused = _localRefusedAt is { } at && DateTimeOffset.Now - at < TimeSpan.FromMinutes(30);

        if (token is null || !localRecentlyRefused)
        {
            try
            {
                await ConnectOnceAsync(password, ct).ConfigureAwait(false);
                IsCloud = false;
                _localRefusedAt = null;
                return;
            }
            catch (MqttHandshakeException) when (token is not null)
            {
                _localRefusedAt = DateTimeOffset.Now;
            }
            catch (IOException) when (token is not null)
            {
                // Not found locally at all (another network, say): the cloud still works.
            }
        }

        await ConnectCloudAsync(token!, ct).ConfigureAwait(false);
        IsCloud = true;
    }

    private async Task ConnectCloudAsync(string token, CancellationToken ct)
    {
        SetStatus(ConnectionStatus.Connecting, "Connecting through Dyson's cloud…");
        using var cloud = new DysonCloudClient(SettingsService.Instance.Settings.Country, token);
        var iot = await cloud.GetIotCredentialsAsync(_device.Serial, ct).ConfigureAwait(false);

        // hass-dyson speaks MQTT 3.1.1 here and opendyson 3.1; whichever
        // the broker accepts is used.
        MqttHandshakeException? last = null;
        foreach (byte level in new byte[] { 4, 3 })
        {
            var socket = new System.Net.WebSockets.ClientWebSocket();
            socket.Options.AddSubProtocol("mqtt");
            socket.Options.SetRequestHeader(iot.TokenKey, iot.TokenValue);
            socket.Options.SetRequestHeader("X-Amz-CustomAuthorizer-Name", iot.AuthorizerName);
            socket.Options.SetRequestHeader("X-Amz-CustomAuthorizer-Signature", iot.TokenSignature);

            var client = new MiniMqttClient();
            try
            {
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    timeout.CancelAfter(TimeSpan.FromSeconds(15));
                    await socket.ConnectAsync(new Uri($"wss://{iot.Endpoint}/mqtt"), timeout.Token).ConfigureAwait(false);
                }
                await client.ConnectAsync(new Mqtt.WebSocketByteStream(socket), socket, level, iot.ClientId,
                    null, null, TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
                _client = client;
                return;
            }
            catch (MqttHandshakeException ex)
            {
                last = ex;
                await client.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                await client.DisposeAsync().ConfigureAwait(false);
                socket.Dispose();
                throw;
            }
        }
        throw new IOException("Dyson's cloud refused the connection.", last);
    }

    private static string FormatDelay(TimeSpan delay) =>
        delay.TotalSeconds < 60 ? $"{(int)delay.TotalSeconds} s" : $"{(int)delay.TotalMinutes} min";

    private async Task ConnectOnceAsync(string password, CancellationToken ct)
    {
        var host = _device.Host;
        if (!string.IsNullOrWhiteSpace(host) && await TryConnectAsync(host, password, ct).ConfigureAwait(false))
            return;

        // No address yet, or the old one does not answer at all: the router
        // may have handed the device a new one.
        SetStatus(ConnectionStatus.Searching, "Looking for the device on the network…");
        var found = await DysonDiscovery.FindAsync(_device.Serial, _device.ProductType, password, ct).ConfigureAwait(false)
            ?? throw new IOException("Not found on the network. Check that the PC and the fan are on the same Wi-Fi.");

        // Kept even if the next step fails, so later retries go straight to it.
        if (_device.Host != found)
        {
            _device.Host = found;
            SettingsService.Instance.Save();
        }

        if (!await TryConnectAsync(found, password, ct).ConfigureAwait(false))
            throw new IOException($"Found at {found} but it does not answer.");
    }

    /// <summary>
    /// The client id is derived from the serial so a reconnect takes over
    /// the device's previous session, as hass-dyson does. If the broker
    /// resets that, one retry with a fresh id follows.
    /// </summary>
    /// <returns>False when nothing answers at the address. Auth failures and handshake resets throw.</returns>
    private async Task<bool> TryConnectAsync(string host, string password, CancellationToken ct)
    {
        SetStatus(ConnectionStatus.Connecting, $"Connecting to {host}…");
        var stableId = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(_device.Serial)))
            .ToLowerInvariant()[..23];

        try
        {
            return await ConnectWithIdAsync(host, password, stableId, ct).ConfigureAwait(false);
        }
        catch (MqttHandshakeException)
        {
            await Task.Delay(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
            return await ConnectWithIdAsync(host, password, Guid.NewGuid().ToString("N")[..23], ct).ConfigureAwait(false);
        }
    }

    private async Task<bool> ConnectWithIdAsync(string host, string password, string clientId, CancellationToken ct)
    {
        var client = new MiniMqttClient();
        try
        {
            await client.ConnectAsync(host, 1883, clientId, _device.Serial, password, TimeSpan.FromSeconds(60), ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is MqttConnectException or MqttHandshakeException)
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            await client.DisposeAsync().ConfigureAwait(false);
            return false;
        }

        _client = client;
        return true;
    }

    private async Task RunSessionAsync(CancellationToken ct)
    {
        var client = _client!;
        _dropped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dropped = _dropped;
        client.Disconnected += _ => dropped.TrySetResult();
        client.MessageReceived += OnMessage;

        var root = $"{_device.Topic}/{_device.Serial}/status";
        await client.SubscribeAsync($"{root}/current", ct).ConfigureAwait(false);
        await client.SubscribeAsync($"{root}/faults", ct).ConfigureAwait(false);

        SetStatus(ConnectionStatus.Connected, IsCloud ? "Dyson cloud" : _device.Host);
        await RequestStateAsync(ct).ConfigureAwait(false);

        // The device pushes state changes by itself; sensors are polled,
        // since most models only send them when asked.
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        var ticks = Task.Run(async () =>
        {
            try
            {
                while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                    await SendAsync("REQUEST-PRODUCT-ENVIRONMENT-CURRENT-SENSOR-DATA", null, ct).ConfigureAwait(false);
            }
            catch { dropped.TrySetResult(); }
        }, ct);

        await dropped.Task.WaitAsync(ct).ConfigureAwait(false);
        throw new IOException("Connection to the device was lost.");
    }

    private Task RequestStateAsync(CancellationToken ct) =>
        Task.WhenAll(
            SendAsync("REQUEST-CURRENT-STATE", null, ct),
            SendAsync("REQUEST-PRODUCT-ENVIRONMENT-CURRENT-SENSOR-DATA", null, ct));

    private void OnMessage(string topic, byte[] payload)
    {
        JsonObject? message;
        try
        {
            message = JsonNode.Parse(Encoding.UTF8.GetString(payload)) as JsonObject;
        }
        catch (JsonException)
        {
            return;
        }
        if (message is null)
            return;

        switch (message["msg"]?.ToString())
        {
            case "CURRENT-STATE":
            case "STATE-CHANGE":
                if (message["product-state"] is JsonObject state)
                    State.MergeState(state);
                break;
            case "ENVIRONMENTAL-CURRENT-SENSOR-DATA":
                if (message["data"] is JsonObject data)
                    State.MergeSensors(data);
                break;
            default:
                return;
        }
        StateChanged?.Invoke(this);
    }

    private async Task SendAsync(string msg, IReadOnlyDictionary<string, string>? data, CancellationToken ct)
    {
        var client = _client ?? throw new InvalidOperationException("The device is not connected.");
        var payload = new JsonObject
        {
            ["msg"] = msg,
            ["time"] = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
        };
        if (data is not null)
        {
            // "LAPP" is the reason code the Dyson app uses for a user change.
            payload["mode-reason"] = "LAPP";
            var body = new JsonObject();
            foreach (var (key, value) in data)
                body[key] = value;
            payload["data"] = body;
        }
        await client.PublishAsync(CommandTopic, payload.ToJsonString(), ct).ConfigureAwait(false);
    }

    /// <summary>Sends a STATE-SET with raw Dyson keys. Returns false when not connected.</summary>
    public async Task<bool> SetAsync(IReadOnlyDictionary<string, string> data)
    {
        if (Status != ConnectionStatus.Connected || _client is null)
            return false;
        try
        {
            State.ApplyOptimistic(data);
            StateChanged?.Invoke(this);
            await SendAsync("STATE-SET", data, _life.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Dyson] Command failed: {ex.Message}");
            return false;
        }
    }

    // ------------------------------------------------------------ commands

    private bool IsLink => Product.Family == DysonFamily.Link;

    public Task<bool> SetPowerAsync(bool on) => IsLink
        ? SetAsync(new Dictionary<string, string> { ["fmod"] = on ? "FAN" : "OFF" })
        : SetAsync(new Dictionary<string, string> { ["fpwr"] = on ? "ON" : "OFF" });

    public Task<bool> SetAutoAsync(bool auto)
    {
        if (IsLink)
            return SetAsync(new Dictionary<string, string> { ["fmod"] = auto ? "AUTO" : "FAN" });
        return SetAsync(auto
            ? new Dictionary<string, string> { ["fpwr"] = "ON", ["auto"] = "ON" }
            : new Dictionary<string, string> { ["auto"] = "OFF" });
    }

    /// <summary>Speed 1–10. Picking a speed turns the fan on and leaves auto mode.</summary>
    public Task<bool> SetSpeedAsync(int speed)
    {
        var value = Math.Clamp(speed, 1, 10).ToString("0000", CultureInfo.InvariantCulture);
        return IsLink
            ? SetAsync(new Dictionary<string, string> { ["fmod"] = "FAN", ["fnsp"] = value })
            : SetAsync(new Dictionary<string, string> { ["fpwr"] = "ON", ["auto"] = "OFF", ["fnsp"] = value });
    }

    public Task<bool> SetOscillationAsync(bool on)
    {
        var data = new Dictionary<string, string> { ["oson"] = on ? "ON" : "OFF" };
        if (on && !IsLink)
            data["fpwr"] = "ON";
        return SetAsync(data);
    }

    /// <summary>
    /// Sweep width in degrees (45, 90, 180, 350). Newer firmware has presets
    /// ("ancp"); older modern firmware takes a custom low/high pair, centred.
    /// </summary>
    public Task<bool> SetOscillationAngleAsync(int degrees)
    {
        var data = new Dictionary<string, string> { ["oson"] = "ON", ["fpwr"] = "ON" };
        if (State.Has("ancp") && !State.Has("osal"))
        {
            data["ancp"] = degrees.ToString("0000", CultureInfo.InvariantCulture);
        }
        else
        {
            int width = Math.Clamp(degrees, 45, 350);
            int low = Math.Max(5, 180 - width / 2);
            int high = Math.Min(355, low + width);
            data["ancp"] = "CUST";
            data["osal"] = low.ToString("0000", CultureInfo.InvariantCulture);
            data["osau"] = high.ToString("0000", CultureInfo.InvariantCulture);
        }
        return SetAsync(data);
    }

    /// <summary>
    /// Any sweep between 5° and 355° (180° is straight ahead), at least 30°
    /// wide, as models with "AdvanceOscillationDay1" accept.
    /// </summary>
    public Task<bool> SetOscillationRangeAsync(int low, int high)
    {
        low = Math.Clamp(low, 5, 325);
        high = Math.Clamp(high, low + 30, 355);
        return SetAsync(new Dictionary<string, string>
        {
            ["oson"] = "ON",
            ["fpwr"] = "ON",
            ["ancp"] = "CUST",
            ["osal"] = low.ToString("0000", CultureInfo.InvariantCulture),
            ["osau"] = high.ToString("0000", CultureInfo.InvariantCulture),
        });
    }

    /// <summary>Breeze: the fan varies its sweep and speed like a natural breeze. Newer firmware only.</summary>
    public Task<bool> SetBreezeAsync() =>
        SetAsync(new Dictionary<string, string> { ["oson"] = "ON", ["fpwr"] = "ON", ["ancp"] = "BRZE" });

    public Task<bool> SetNightModeAsync(bool on) =>
        SetAsync(new Dictionary<string, string> { ["nmod"] = on ? "ON" : "OFF" });

    public Task<bool> SetFrontAirflowAsync(bool front) =>
        SetAsync(new Dictionary<string, string> { ["fdir"] = front ? "ON" : "OFF" });

    public Task<bool> SetContinuousMonitoringAsync(bool on) =>
        SetAsync(new Dictionary<string, string> { ["rhtm"] = on ? "ON" : "OFF" });

    /// <summary>Minutes 1–540, or 0 to cancel the timer.</summary>
    public Task<bool> SetSleepTimerAsync(int minutes) =>
        SetAsync(new Dictionary<string, string>
        {
            ["sltm"] = minutes <= 0 ? "OFF" : Math.Clamp(minutes, 1, 540).ToString("0000", CultureInfo.InvariantCulture),
        });

    public Task<bool> SetHeatAsync(bool on)
    {
        var data = new Dictionary<string, string> { ["hmod"] = on ? "HEAT" : "OFF" };
        if (on)
        {
            if (IsLink) data["fmod"] = "FAN";
            else data["fpwr"] = "ON";
        }
        return SetAsync(data);
    }

    /// <summary>Target 1–37 °C, sent in tenths of a kelvin.</summary>
    public Task<bool> SetHeatTargetAsync(double celsius)
    {
        var kelvin10 = (int)Math.Round((Math.Clamp(celsius, 1, 37) + 273.15) * 10);
        return SetAsync(new Dictionary<string, string>
        {
            ["hmod"] = "HEAT",
            ["hmax"] = kelvin10.ToString("0000", CultureInfo.InvariantCulture),
        });
    }

    public Task<bool> SetHumidifierAsync(bool on) =>
        SetAsync(new Dictionary<string, string> { ["hume"] = on ? "HUMD" : "OFF" });

    public Task<bool> SetHumidityAutoAsync(bool on) =>
        SetAsync(new Dictionary<string, string> { ["haut"] = on ? "ON" : "OFF" });

    /// <summary>Target 30–70 % in steps of 10, which is what the device accepts.</summary>
    public Task<bool> SetHumidityTargetAsync(int percent)
    {
        int value = (int)Math.Round(Math.Clamp(percent, 30, 70) / 10.0) * 10;
        return SetAsync(new Dictionary<string, string>
        {
            ["hume"] = "HUMD",
            ["haut"] = "OFF",
            ["humt"] = value.ToString("0000", CultureInfo.InvariantCulture),
        });
    }

    // ------------------------------------------------------------ automations

    /// <summary>The settings an automation may change, as they are now, so they can be put back.</summary>
    public FanAction Snapshot()
    {
        var s = State;
        return new FanAction
        {
            Power = s.IsOn,
            Speed = s.IsAuto ? 0 : s.Speed,
            Oscillation = s.IsOscillating,
            NightMode = s.IsNightMode,
            FrontAirflow = Product.HasAirflowDirection && s.Has("fdir") ? s.IsFrontAirflow : null,
        };
    }

    /// <summary>
    /// Applies an action, skipping what is already so. Power goes first when
    /// turning on and last when turning off, so a restore to "off" does not
    /// leave the fan running at a changed speed.
    /// </summary>
    public async Task<bool> ApplyAsync(FanAction action)
    {
        if (Status != ConnectionStatus.Connected)
            return false;
        var s = State;
        bool ok = true;

        if (action.Power == false)
            return !s.IsOn || await SetPowerAsync(false).ConfigureAwait(false);

        if (action.Power == true && !s.IsOn)
            ok &= await SetPowerAsync(true).ConfigureAwait(false);

        // Settings only matter on a running fan, unless power is left alone.
        if (action.Power is null && !s.IsOn && action.Speed is null)
            return ok;

        if (action.Speed is 0 && !s.IsAuto)
            ok &= await SetAutoAsync(true).ConfigureAwait(false);
        else if (action.Speed is int speed and > 0 && (s.IsAuto || s.Speed != speed))
            ok &= await SetSpeedAsync(speed).ConfigureAwait(false);

        if (action.Oscillation == true && action.OscillationAngle is int angle && Product.HasOscillationAngles)
            ok &= await SetOscillationAngleAsync(angle).ConfigureAwait(false);
        else if (action.Oscillation is bool osc && osc != s.IsOscillating)
            ok &= await SetOscillationAsync(osc).ConfigureAwait(false);

        if (action.NightMode is bool night && night != s.IsNightMode)
            ok &= await SetNightModeAsync(night).ConfigureAwait(false);

        if (action.FrontAirflow is bool front && Product.HasAirflowDirection && front != s.IsFrontAirflow)
            ok &= await SetFrontAirflowAsync(front).ConfigureAwait(false);

        return ok;
    }

    /// <summary>Waits until the device is connected and its state is known, or the time runs out.</summary>
    public async Task<bool> WaitUntilReadyAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        var until = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < until && !ct.IsCancellationRequested)
        {
            if (Status == ConnectionStatus.Connected && State.HasState)
                return true;
            if (Status is ConnectionStatus.AuthFailed or ConnectionStatus.NoCredentials)
                return false;
            try { await Task.Delay(250, ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
        }
        return Status == ConnectionStatus.Connected && State.HasState;
    }

    private void SetStatus(ConnectionStatus status, string? detail)
    {
        if (Status == status && StatusDetail == detail)
            return;
        Status = status;
        StatusDetail = detail;
        StatusChanged?.Invoke(this);
    }

    public async ValueTask DisposeAsync()
    {
        _life.Cancel();
        _dropped?.TrySetResult();
        if (_runner is not null)
        {
            try { await _runner.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); } catch { }
        }
        if (_client is { } client)
            await client.DisposeAsync().ConfigureAwait(false);
        _life.Dispose();
    }
}
