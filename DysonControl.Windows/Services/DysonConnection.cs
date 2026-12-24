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
    /// <summary>The connection is open (to Dyson's cloud, usually) but the device itself no longer answers: unplugged, or without Wi-Fi.</summary>
    NotResponding,
    /// <summary>The device answered but refused the credentials; retrying will not help.</summary>
    AuthFailed,
    /// <summary>No credentials saved for this device.</summary>
    NoCredentials,
    /// <summary>Not found on the network; the connection keeps retrying.</summary>
    Unreachable,
}

/// <summary>How applying an automation to a fan ended.</summary>
public enum ApplyResult
{
    /// <summary>The device reports the settings that were asked for (also when nothing had to be sent).</summary>
    Done,
    /// <summary>Sent, but the device did not report it.</summary>
    NotConfirmed,
    /// <summary>There is no session, or the device has not reported its state in it yet.</summary>
    NotReady,
}

/// <summary>What an automation may change on a fan, as the device reported it, so it can be put back.</summary>
public sealed record FanSnapshot(bool IsOn, bool IsAuto, int? Speed, bool Oscillating, bool Breeze,
    int? OscillationPreset, int? OscillationLow, int? OscillationHigh, bool NightMode, bool? FrontAirflow);

/// <summary>
/// One device: keeps an MQTT session to it open, reconnects when it drops,
/// tracks its state and sends commands. Events fire on background threads.
/// </summary>
/// <remarks>
/// Every connection attempt has a number (<see cref="Session"/>). What an
/// older attempt still reports is ignored, so "connected" and the state
/// always belong to the current one.
///
/// Through the cloud, an open connection says nothing about the device, so it
/// is asked every 30 s (<see cref="PollAsync"/>) and has to answer.
/// </remarks>
public sealed class DysonConnection : IAsyncDisposable
{
    /// <summary>How long the device gets to report a change, and then to answer a request for its state.</summary>
    internal static readonly TimeSpan EchoTimeout = TimeSpan.FromSeconds(4);

    private readonly SavedDevice _device;
    private readonly ConnectionServices _services;
    private readonly string _label;
    private readonly CancellationTokenSource _life = new();
    private readonly object _sync = new();
    private MiniMqttClient? _client;
    private Task? _runner;
    private CancellationTokenSource? _attempt;
    private TaskCompletionSource _changed = NewSignal();
    private int _session;
    private int _contact;
    private int _applies;
    private readonly Retries _retries = new();

    /// <summary>Something arrived since the last poll; and polls in a row without that.</summary>
    private bool _heard;
    private int _unanswered;

    /// <summary>The cloud was tried first and failed: the next attempt starts with the local network.</summary>
    private bool _localNext;

    /// <param name="label">What the log calls this device ("fan 1"); it must not identify it.</param>
    public DysonConnection(SavedDevice device, ConnectionServices services, string label)
    {
        _device = device;
        _services = services;
        _label = label;
        State = new DeviceState(device.Product.Family);
    }

    public SavedDevice Device => _device;
    public DysonProduct Product => _device.Product;
    public DeviceState State { get; }
    public ConnectionStatus Status { get; private set; } = ConnectionStatus.Disconnected;

    /// <summary>The number of the current connection attempt.</summary>
    internal int Session { get { lock (_sync) return _session; } }

    /// <summary>True when the device has reported its state in the current session.</summary>
    public bool IsReady { get { lock (_sync) return Status == ConnectionStatus.Connected && State.IsFresh; } }

    /// <summary>
    /// True when something can be sent, even if the device does not seem to
    /// listen: turning it off as the PC shuts down is worth a try.
    /// </summary>
    private bool IsOpen => Status is ConnectionStatus.Connected or ConnectionStatus.NotResponding;

    /// <summary>True while connected through Dyson's cloud proxy instead of the device's own broker.</summary>
    public bool IsCloud { get; private set; }

    /// <summary>
    /// Goes up each time the device starts to answer: in a new session, or after
    /// it was silent. What was sent before may have been lost in between.
    /// </summary>
    public int Contact { get { lock (_sync) return _contact; } }

    /// <summary>When the last message of the device arrived.</summary>
    public DateTimeOffset? LastHeardAt { get; private set; }

    public string? StatusDetail { get; private set; }

    public event Action<DysonConnection>? StateChanged;
    public event Action<DysonConnection>? StatusChanged;

    private string CommandTopic => $"{_device.Topic}/{_device.Serial}/command";

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Start() => _runner ??= Task.Run(() => RunAsync(_life.Token));

    /// <summary>
    /// Leaves the current session, attempt or wait and connects again now.
    /// When this returns the old session no longer counts: nothing is sent
    /// through it, and <see cref="IsReady"/> is false until the device reports
    /// in the new one. A connection that stopped for good stays stopped.
    /// </summary>
    public void Reconnect()
    {
        CancellationTokenSource? attempt;
        lock (_sync)
        {
            attempt = _attempt;
            if (attempt is null)
                return;
            _session++;
            State.EndSession();
            Status = ConnectionStatus.Connecting;
            StatusDetail = null;
            Pulse();
        }
        SafeLog.Write($"{_label}: reconnecting now");
        StatusChanged?.Invoke(this);
        // Not Cancel(): that could run the next attempt on the caller's thread, the window's one.
        try { _ = attempt.CancelAsync(); } catch (ObjectDisposedException) { }
    }

    private async Task RunAsync(CancellationToken life)
    {
        // Dyson's broker copes badly with connection churn: it keeps an old
        // session for about 90 s and resets new ones meanwhile. So retries
        // are slow on purpose, and a reset during sign-in waits 2 minutes.
        while (!life.IsCancellationRequested)
        {
            var attempt = CancellationTokenSource.CreateLinkedTokenSource(life);
            int session;
            lock (_sync)
            {
                _attempt = attempt;
                session = ++_session;
                State.EndSession();
            }

            try
            {
                if (await AttemptAsync(session, attempt.Token).ConfigureAwait(false) is not { } delay)
                    return;
                await Task.Delay(delay, _services.Time, attempt.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (attempt.IsCancellationRequested)
            {
                // The app is closing (the loop ends), or Reconnect wants a new attempt now.
            }
            finally
            {
                lock (_sync)
                    _attempt = null;
                attempt.Dispose();
            }
        }

        lock (_sync)
            _session++;
        SetStatus(Session, ConnectionStatus.Disconnected, null, "closed");
    }

    /// <summary>Failed attempts in a row. They start again from zero when the device reports its state.</summary>
    private sealed class Retries
    {
        public int Failures, Refusals;

        /// <summary>15 s, 30 s, 1 min… up to 5 min: something is out of reach and may be back soon.</summary>
        public TimeSpan AfterFailure() => TimeSpan.FromSeconds(Math.Min(300, 15 * Math.Pow(2, Math.Min(Failures++, 5))));

        /// <summary>
        /// 2, 4, 8, 16 and then every 30 min: Dyson's servers said no. Every
        /// try signs in again, so insisting could get the account blocked.
        /// </summary>
        public TimeSpan AfterRefusal() => TimeSpan.FromMinutes(Math.Min(30, 2 * Math.Pow(2, Math.Min(Refusals++, 5))));
    }

    /// <summary>One connection from start to end. Returns the wait before the next one, or null to stop trying.</summary>
    private async Task<TimeSpan?> AttemptAsync(int session, CancellationToken ct)
    {
        TimeSpan delay;
        try
        {
            var password = _services.GetPassword(_device.Serial);
            if (string.IsNullOrEmpty(password))
            {
                SetStatus(session, ConnectionStatus.NoCredentials, Loc.Get("Conn_NoPassword"), "no saved password");
                return null;
            }

            await ConnectAnyAsync(session, password, ct).ConfigureAwait(false);
            await RunSessionAsync(session, ct).ConfigureAwait(false);
            delay = _retries.AfterFailure();
            SetStatus(session, ConnectionStatus.Unreachable, Loc.GetFormat("Conn_NextTry", Loc.Get("Conn_Lost"), FormatDelay(delay)),
                $"connection lost, next try in {FormatDelay(delay)}");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (MqttConnectException ex) when (ex.IsAuthFailure)
        {
            // Only the device's own broker gets here, and only without an account to try the cloud with.
            SetStatus(session, ConnectionStatus.AuthFailed, Loc.Get("Conn_Refused"), $"stopped: {SafeLog.Describe(ex)}");
            return null;
        }
        catch (DysonCloudException ex) when (ex.Refused)
        {
            delay = _retries.AfterRefusal();
            var why = $"{SafeLog.Describe(ex)}, next try in {FormatDelay(delay)}";
            if (ex.AuthExpired)
                SetStatus(session, ConnectionStatus.AuthFailed, Loc.Get("Conn_LocalRefusedExpired"), why);
            else
                SetStatus(session, ConnectionStatus.Unreachable, Loc.GetFormat("Conn_NextTry", ex.Message, FormatDelay(delay)), why);
        }
        catch (MqttHandshakeException ex)
        {
            _retries.Failures++;
            delay = TimeSpan.FromSeconds(120);
            SetStatus(session, ConnectionStatus.Unreachable, _services.GetAccountToken() is null
                ? Loc.Get("Conn_LocalRefused")
                : Loc.Get("Conn_Closed"), $"{SafeLog.Describe(ex)}, next try in {FormatDelay(delay)}");
        }
        catch (Exception ex)
        {
            delay = _retries.AfterFailure();
            SetStatus(session, ConnectionStatus.Unreachable, Loc.GetFormat("Conn_NextTry", ex.Message, FormatDelay(delay)),
                $"{SafeLog.Describe(ex)}, next try in {FormatDelay(delay)}");
        }
        finally
        {
            MiniMqttClient? client;
            lock (_sync)
            {
                client = _client;
                _client = null;
                State.EndSession();
            }
            if (client is not null)
                await client.DisposeAsync().ConfigureAwait(false);
        }
        return delay;
    }

    /// <summary>
    /// Local first. Some firmware (seen on a TP07, ECG2PF.07.03) resets every
    /// local connection, so after a refusal the cloud proxy is used, and
    /// local is only tried again later (<see cref="SavedDevice.RefusesLocal"/>),
    /// or when the cloud does not work either.
    /// </summary>
    private async Task ConnectAnyAsync(int session, string password, CancellationToken ct)
    {
        var token = _services.GetAccountToken();
        if (token is null || _localNext || !_device.RefusesLocal(_services.Time.GetUtcNow()))
        {
            _localNext = false;
            try
            {
                await ConnectOnceAsync(session, password, ct).ConfigureAwait(false);
                IsCloud = false;
                if (_device.ForgetLocalRefusals())
                    _services.SaveSettings();
                return;
            }
            catch (Exception ex) when (token is not null && ex is MqttHandshakeException or MqttConnectException)
            {
                // Closed without an answer, or a clear no (the saved password may be
                // out of date): the account may still get in through the cloud.
                _device.NoteLocalRefusal(_services.Time.GetUtcNow());
                _services.SaveSettings();
                SafeLog.Failure($"{_label}: the local connection was refused, trying the cloud", ex);
            }
            catch (IOException ex) when (token is not null)
            {
                // Not found locally at all (another network, say): the cloud still works.
                SafeLog.Failure($"{_label}: not reachable locally, trying the cloud", ex);
            }
        }

        else
        {
            _localNext = true;      // unless the cloud works
        }

        await ConnectCloudAsync(session, token!, ct).ConfigureAwait(false);
        _localNext = false;
        IsCloud = true;
    }

    private async Task ConnectCloudAsync(int session, string token, CancellationToken ct)
    {
        SetStatus(session, ConnectionStatus.Connecting, Loc.Get("Conn_ViaCloud"), "through the cloud");
        var iot = await _services.GetIotCredentials(token, _device.Serial, ct).ConfigureAwait(false);

        // hass-dyson speaks MQTT 3.1.1 here and opendyson 3.1; whichever
        // the broker accepts is used.
        Exception? last = null;
        foreach (byte level in new byte[] { 4, 3 })
        {
            var transport = await _services.OpenCloud(iot, ct).ConfigureAwait(false);
            var client = new MiniMqttClient();
            try
            {
                await client.ConnectAsync(transport.Stream, transport.Owner, level, iot.ClientId,
                    null, null, TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
                Use(client, ct);
                return;
            }
            catch (Exception ex) when (ex is MqttHandshakeException or MqttConnectException { ReturnCode: 1 })
            {
                // Closed without an answer, or "unacceptable protocol version": the other one may do.
                last = ex;
                await client.DisposeAsync().ConfigureAwait(false);
            }
            catch (MqttConnectException ex) when (ex.IsAuthFailure)
            {
                // These credentials were issued a moment ago, so the no can pass. The loop asks for new ones, slowly.
                await client.DisposeAsync().ConfigureAwait(false);
                throw new DysonCloudException(Loc.Get("Conn_CloudRefused"), refused: true);
            }
            catch
            {
                await client.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
        throw new IOException(Loc.Get("Conn_CloudRefused"), last);
    }

    /// <summary>Makes a freshly connected client the current one, unless a new attempt was asked for meanwhile.</summary>
    private void Use(MiniMqttClient client, CancellationToken ct)
    {
        lock (_sync)
        {
            ct.ThrowIfCancellationRequested();
            _client = client;
        }
    }

    private static string FormatDelay(TimeSpan delay) =>
        delay.TotalSeconds < 60 ? $"{(int)delay.TotalSeconds} s" : $"{(int)delay.TotalMinutes} min";

    private async Task ConnectOnceAsync(int session, string password, CancellationToken ct)
    {
        var host = _device.Host;
        if (!string.IsNullOrWhiteSpace(host) && await TryConnectAsync(session, host, password, ct).ConfigureAwait(false))
            return;

        // No address yet, or the old one does not answer at all: the router
        // may have handed the device a new one.
        SetStatus(session, ConnectionStatus.Searching, Loc.Get("Conn_Looking"), "searching the network");
        var found = await _services.FindAddress(_device, password, ct).ConfigureAwait(false)
            ?? throw new IOException(Loc.Get("Conn_NotFound"));

        // Kept even if the next step fails, so later retries go straight to it.
        if (_device.Host != found)
        {
            _device.Host = found;
            _services.SaveSettings();
        }

        if (!await TryConnectAsync(session, found, password, ct).ConfigureAwait(false))
            throw new IOException(Loc.GetFormat("Conn_NoAnswer", found));
    }

    /// <summary>
    /// The client id is derived from the serial so a reconnect takes over
    /// the device's previous session, as hass-dyson does. If the broker
    /// resets that, one retry with a fresh id follows.
    /// </summary>
    /// <returns>False when nothing answers at the address. Auth failures and handshake resets throw.</returns>
    private async Task<bool> TryConnectAsync(int session, string host, string password, CancellationToken ct)
    {
        SetStatus(session, ConnectionStatus.Connecting, Loc.GetFormat("Conn_ConnectingTo", host), "on the local network");
        var stableId = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(_device.Serial)))
            .ToLowerInvariant()[..23];

        try
        {
            return await ConnectWithIdAsync(host, password, stableId, ct).ConfigureAwait(false);
        }
        catch (MqttHandshakeException)
        {
            await Task.Delay(TimeSpan.FromSeconds(3), _services.Time, ct).ConfigureAwait(false);
            return await ConnectWithIdAsync(host, password, Guid.NewGuid().ToString("N")[..23], ct).ConfigureAwait(false);
        }
    }

    private async Task<bool> ConnectWithIdAsync(string host, string password, string clientId, CancellationToken ct)
    {
        var client = new MiniMqttClient();
        try
        {
            await client.ConnectAsync(host, _services.LocalPort, clientId, _device.Serial, password, TimeSpan.FromSeconds(60), ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is MqttConnectException or MqttHandshakeException)
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            await client.DisposeAsync().ConfigureAwait(false);
            SafeLog.Failure($"{_label}: no answer at the saved address", ex);
            return false;
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        Use(client, ct);
        return true;
    }

    /// <summary>Serves the session until the connection drops.</summary>
    private async Task RunSessionAsync(int session, CancellationToken ct)
    {
        MiniMqttClient client;
        lock (_sync)
        {
            client = _client ?? throw new OperationCanceledException(ct);
            _heard = false;
            _unanswered = 0;
        }
        var dropped = NewSignal();
        client.Disconnected += reason =>
        {
            if (reason is not null)
                SafeLog.Failure($"{_label}: the connection dropped", reason);
            dropped.TrySetResult();
        };
        client.MessageReceived += (_, payload) => OnMessage(session, payload);

        var root = $"{_device.Topic}/{_device.Serial}/status";
        await client.SubscribeAsync($"{root}/current", ct).ConfigureAwait(false);
        await client.SubscribeAsync($"{root}/faults", ct).ConfigureAwait(false);

        SetStatus(session, ConnectionStatus.Connected, IsCloud ? Loc.Get("Conn_Cloud") : _device.Host, IsCloud ? "cloud" : "local");
        await Task.WhenAll(
            SendAsync(client, "REQUEST-CURRENT-STATE", null, ct),
            SendAsync(client, "REQUEST-PRODUCT-ENVIRONMENT-CURRENT-SENSOR-DATA", null, ct)).ConfigureAwait(false);

        // The device pushes state changes by itself; sensors are polled,
        // since most models only send them when asked.
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30), _services.Time);
        _ = Task.Run(async () =>
        {
            try
            {
                await PollAsync(client, session, timer, ct).ConfigureAwait(false);
            }
            catch { dropped.TrySetResult(); }
        }, CancellationToken.None);

        await dropped.Task.WaitAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();      // closing also stops the polls: that is no lost connection
    }

    /// <summary>
    /// Asks for the sensors every 30 s and notices when nothing comes back. The
    /// first time, the whole state is asked for as well, which every model
    /// answers, within a second as far as seen; if that and the sensors get
    /// nothing in another 30 s, the device is gone. So it is noticed after 60
    /// to 90 s of silence. Polls are counted, not time: a suspended PC asks nothing.
    /// </summary>
    private async Task PollAsync(MiniMqttClient client, int session, PeriodicTimer timer, CancellationToken ct)
    {
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            bool askState = CountPoll(session);
            await SendAsync(client, "REQUEST-PRODUCT-ENVIRONMENT-CURRENT-SENSOR-DATA", null, ct).ConfigureAwait(false);
            if (askState)
                await SendAsync(client, "REQUEST-CURRENT-STATE", null, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Notes whether anything came since the last poll. The verdict and the status
    /// change in one step: an answer that arrives at that very moment comes
    /// either before (it counts) or after (it brings the device back).
    /// </summary>
    /// <returns>True when the whole state has to be asked for as well.</returns>
    internal bool CountPoll(int session)
    {
        bool gone = false, askState;
        lock (_sync)
        {
            if (session != _session)
                return false;
            _unanswered = _heard ? 0 : _unanswered + 1;
            _heard = false;
            if (_unanswered >= 2 && Status == ConnectionStatus.Connected)
            {
                State.EndSession();
                gone = Change(ConnectionStatus.NotResponding, null, "no answer to two polls");
            }
            askState = !State.IsFresh || _unanswered > 0;
        }
        if (gone)
            StatusChanged?.Invoke(this);
        return askState;
    }

    internal void OnMessage(int session, byte[] payload)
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

        bool firstState = false, back = false;
        lock (_sync)
        {
            // A late message of a session that was left says nothing about the current one.
            if (session != _session)
                return;
            _heard = true;
            LastHeardAt = _services.Time.GetUtcNow();
            switch (message["msg"]?.ToString())
            {
                case "CURRENT-STATE":
                    if (message["product-state"] is JsonObject whole)
                    {
                        firstState = !State.IsFresh;
                        State.MergeState(whole, whole: true);
                        if (firstState)
                            _contact++;
                        if (Status == ConnectionStatus.NotResponding)
                            back = Change(ConnectionStatus.Connected, IsCloud ? Loc.Get("Conn_Cloud") : _device.Host, "it answers again");
                        _retries.Failures = _retries.Refusals = 0;
                    }
                    break;
                case "STATE-CHANGE":
                    if (message["product-state"] is JsonObject change)
                        State.MergeState(change, whole: false);
                    break;
                case "ENVIRONMENTAL-CURRENT-SENSOR-DATA":
                    if (message["data"] is JsonObject data)
                        State.MergeSensors(data);
                    break;
                default:
                    return;
            }
            Pulse();
        }
        if (firstState)
            SafeLog.Write($"{_label}: state received");
        if (back)
            StatusChanged?.Invoke(this);
        StateChanged?.Invoke(this);
    }

    private async Task SendAsync(MiniMqttClient client, string msg, IReadOnlyDictionary<string, string>? data, CancellationToken ct)
    {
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

    /// <summary>Sends a STATE-SET with raw Dyson keys. Returns false when it could not be sent.</summary>
    public async Task<bool> SetAsync(IReadOnlyDictionary<string, string> data) =>
        await OrderAsync(data, CancellationToken.None).ConfigureAwait(false) is not null;

    /// <summary>
    /// Sends one command, once. MQTT at QoS 0 does not say whether it arrived,
    /// so the values count as asked for until the device reports them
    /// (<see cref="WatchAsync"/>). Null when it could not be sent.
    /// </summary>
    private async Task<Order?> OrderAsync(IReadOnlyDictionary<string, string> data, CancellationToken ct)
    {
        MiniMqttClient client;
        int session;
        Order order;
        lock (_sync)
        {
            if (!IsOpen || _client is null)
                return null;
            client = _client;
            session = _session;
            order = State.BeginOrder(data);
        }
        StateChanged?.Invoke(this);

        var what = string.Join(' ', data.Select(d => $"{d.Key}={d.Value}"));
        try
        {
            await SendAsync(client, "STATE-SET", data, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            SafeLog.Failure($"{_label}: {what} could not be sent", ex);
            State.Drop(order);
            StateChanged?.Invoke(this);
            return null;
        }
        _ = WatchAsync(client, session, order, what);
        return order;
    }

    /// <summary>
    /// Waits for the device to report an order. If it does not, its state is
    /// asked for once and the values that are still missing are dropped. The
    /// command itself is not repeated: either it was lost with the link, or
    /// the device ignores it (a sweep under 30°, say) and would do so again.
    /// </summary>
    private async Task WatchAsync(MiniMqttClient client, int session, Order order, string what)
    {
        try
        {
            if (!await EndsWithinAsync(order.Done, EchoTimeout).ConfigureAwait(false))
            {
                var answer = State.NextWholeState();
                if (session == Session)
                    await SendAsync(client, "REQUEST-CURRENT-STATE", null, _life.Token).ConfigureAwait(false);
                await EndsWithinAsync(Task.WhenAny(order.Done, answer), EchoTimeout).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // The app is closing.
        }
        catch (Exception ex)
        {
            SafeLog.Failure($"{_label}: the state could not be asked for", ex);
        }

        State.Drop(order);      // nothing left to drop when the order already ended
        var result = await order.Done.ConfigureAwait(false);
        SafeLog.Write($"{_label}: {what} {(result switch
        {
            OrderResult.Confirmed => "confirmed",
            OrderResult.Superseded => "replaced by a newer order",
            _ => _life.IsCancellationRequested ? "not confirmed yet when the app closed" : "NOT confirmed by the device",
        })}");
        if (result == OrderResult.NotConfirmed)
            StateChanged?.Invoke(this);
    }

    private async Task<bool> EndsWithinAsync(Task task, TimeSpan time)
    {
        try
        {
            await task.WaitAsync(time, _services.Time, _life.Token).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    // ------------------------------------------------------------ commands

    private bool IsLink => Product.Family == DysonFamily.Link;

    public Task<bool> SetPowerAsync(bool on) => SetAsync(PowerData(on));

    private Dictionary<string, string> PowerData(bool on) => IsLink
        ? new() { ["fmod"] = on ? "FAN" : "OFF" }
        : new() { ["fpwr"] = on ? "ON" : "OFF" };

    public Task<bool> SetAutoAsync(bool auto) => SetAsync(AutoData(auto));

    private Dictionary<string, string> AutoData(bool auto) =>
        IsLink ? new() { ["fmod"] = auto ? "AUTO" : "FAN" }
        : auto ? new() { ["fpwr"] = "ON", ["auto"] = "ON" }
        : new() { ["auto"] = "OFF" };

    /// <summary>Speed 1–10. Picking a speed turns the fan on and leaves auto mode.</summary>
    public Task<bool> SetSpeedAsync(int speed) => SetAsync(SpeedData(speed));

    private Dictionary<string, string> SpeedData(int speed)
    {
        var value = Math.Clamp(speed, 1, 10).ToString("0000", CultureInfo.InvariantCulture);
        return IsLink
            ? new() { ["fmod"] = "FAN", ["fnsp"] = value }
            : new() { ["fpwr"] = "ON", ["auto"] = "OFF", ["fnsp"] = value };
    }

    public Task<bool> SetOscillationAsync(bool on) => SetAsync(OscillationData(on));

    private Dictionary<string, string> OscillationData(bool on)
    {
        var data = new Dictionary<string, string> { ["oson"] = on ? "ON" : "OFF" };
        if (on && !IsLink)
            data["fpwr"] = "ON";
        return data;
    }

    /// <summary>
    /// Sweep width in degrees (45, 90, 180, 350). Newer firmware has presets
    /// ("ancp"); older modern firmware takes a custom low/high pair, centred.
    /// </summary>
    public Task<bool> SetOscillationAngleAsync(int degrees) => SetAsync(AngleData(degrees));

    private Dictionary<string, string> AngleData(int degrees)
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
        return data;
    }

    /// <summary>
    /// Any sweep between 5° and 355° (180° is straight ahead), at least 30°
    /// wide, as models with "AdvanceOscillationDay1" accept.
    /// </summary>
    public Task<bool> SetOscillationRangeAsync(int low, int high) => SetAsync(RangeData(low, high));

    private static Dictionary<string, string> RangeData(int low, int high)
    {
        low = Math.Clamp(low, 5, 325);
        high = Math.Clamp(high, low + 30, 355);
        return new()
        {
            ["oson"] = "ON",
            ["fpwr"] = "ON",
            ["ancp"] = "CUST",
            ["osal"] = low.ToString("0000", CultureInfo.InvariantCulture),
            ["osau"] = high.ToString("0000", CultureInfo.InvariantCulture),
        };
    }

    /// <summary>Breeze: the fan varies its sweep and speed like a natural breeze. Newer firmware only.</summary>
    public Task<bool> SetBreezeAsync() => SetAsync(BreezeData());

    private static Dictionary<string, string> BreezeData() => new() { ["oson"] = "ON", ["fpwr"] = "ON", ["ancp"] = "BRZE" };

    public Task<bool> SetNightModeAsync(bool on) => SetAsync(NightData(on));
    private static Dictionary<string, string> NightData(bool on) => new() { ["nmod"] = on ? "ON" : "OFF" };

    public Task<bool> SetFrontAirflowAsync(bool front) => SetAsync(FrontData(front));
    private static Dictionary<string, string> FrontData(bool front) => new() { ["fdir"] = front ? "ON" : "OFF" };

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

    /// <summary>The settings an automation may change, as the device reported them, so they can be put back.</summary>
    public FanSnapshot Snapshot()
    {
        var s = State.Confirmed();
        return new FanSnapshot(s.IsOn, s.IsAuto, s.Speed, s.IsOscillating, s.IsBreeze,
            s.OscillationPreset, s.OscillationLow, s.OscillationHigh, s.IsNightMode,
            Product.HasAirflowDirection && s.Has("fdir") ? s.IsFrontAirflow : null);
    }

    /// <summary>
    /// Applies an action, skipping what the device reports is already so.
    /// Turning off needs no known state: it is also sent right after connecting.
    /// </summary>
    public Task<ApplyResult> ApplyAsync(FanAction action, CancellationToken ct = default)
    {
        var s = State.Confirmed();
        if (action.Power == false)
            return SendAllAsync(IsSo(s, !s.IsOn, PowerKey) ? [] : [PowerData(false)], ct);
        // Without the state, "leave power alone" cannot be kept: several commands also turn the fan on.
        if (!s.IsFresh)
            return Task.FromResult(ApplyResult.NotReady);

        var steps = new List<Dictionary<string, string>>();
        if (action.Power == true && !IsSo(s, s.IsOn, PowerKey))
            steps.Add(PowerData(true));

        // Settings only matter on a running fan, unless power is left alone.
        if (action.Power is null && !s.IsOn && action.Speed is null)
            return Task.FromResult(ApplyResult.Done);

        if (action.Speed is 0)
        {
            if (!IsSo(s, s.IsAuto, AutoKey)) steps.Add(AutoData(true));
        }
        else if (action.Speed is int speed && !IsSo(s, !s.IsAuto && s.Speed == speed, AutoKey, "fnsp"))
            steps.Add(SpeedData(speed));

        if (action.Oscillation == true && action.OscillationAngle is int angle && Product.HasOscillationAngles)
            steps.Add(AngleData(angle));
        else if (action.Oscillation is bool osc && !IsSo(s, osc == s.IsOscillating, "oson"))
            steps.Add(OscillationData(osc));

        if (action.NightMode is bool night && !IsSo(s, night == s.IsNightMode, "nmod"))
            steps.Add(NightData(night));

        if (action.FrontAirflow is bool front && Product.HasAirflowDirection && !IsSo(s, front == s.IsFrontAirflow, "fdir"))
            steps.Add(FrontData(front));

        return SendAllAsync(steps, ct);
    }

    /// <summary>
    /// Puts back what <see cref="Snapshot"/> kept. For a fan that was off, the
    /// settings go first, while it still runs because of the rule, and off goes
    /// last: whether a fan that is off takes them without starting is not known.
    /// For the same reason a sweep that was not in use is left as the rule set it.
    /// </summary>
    public Task<ApplyResult> RestoreAsync(FanSnapshot back, CancellationToken ct = default)
    {
        var s = State.Confirmed();
        if (!s.IsFresh)
            return Task.FromResult(ApplyResult.NotReady);
        if (!back.IsOn && !s.IsOn)
            return SendAllAsync(IsSo(s, true, PowerKey) ? [] : [PowerData(false)], ct);

        var steps = new List<Dictionary<string, string>>();
        if (!s.IsOn)
            steps.Add(PowerData(true));

        if (back.IsAuto)
        {
            if (!IsSo(s, s.IsAuto, AutoKey)) steps.Add(AutoData(true));
        }
        else if (back.Speed is int speed && !IsSo(s, !s.IsAuto && s.Speed == speed, AutoKey, "fnsp"))
            steps.Add(SpeedData(speed));

        if (!back.Oscillating)
        {
            if (!IsSo(s, !s.IsOscillating, "oson")) steps.Add(OscillationData(false));
        }
        else if (!IsSo(s, s.IsOscillating && s.IsBreeze == back.Breeze && s.OscillationPreset == back.OscillationPreset
                     && s.OscillationLow == back.OscillationLow && s.OscillationHigh == back.OscillationHigh, "oson", "ancp", "osal", "osau"))
        {
            steps.Add(back.Breeze ? BreezeData()
                : back.OscillationLow is int low && back.OscillationHigh is int high && high - low >= 30 ? RangeData(low, high)
                : back.OscillationPreset is int preset and > 0 ? AngleData(preset)
                : OscillationData(true));
        }

        if (!IsSo(s, back.NightMode == s.IsNightMode, "nmod"))
            steps.Add(NightData(back.NightMode));
        if (back.FrontAirflow is bool front && !IsSo(s, front == s.IsFrontAirflow, "fdir"))
            steps.Add(FrontData(front));

        if (!back.IsOn)
            steps.Add(PowerData(false));
        return SendAllAsync(steps, ct);
    }

    private string PowerKey => IsLink ? "fmod" : "fpwr";
    private string AutoKey => IsLink ? "fmod" : "auto";

    /// <summary>Something can be skipped only when the device reported it in this session and nothing else was asked since.</summary>
    private bool IsSo(DeviceState confirmed, bool so, params string[] keys) =>
        confirmed.IsFresh && so && !keys.Any(State.IsPending);

    /// <summary>Sends the commands in order, each one once, and waits for the device to report them.</summary>
    private async Task<ApplyResult> SendAllAsync(List<Dictionary<string, string>> steps, CancellationToken ct)
    {
        // A newer action ends the older one between two commands, so "off" is not followed by a late "speed 7".
        int apply = Interlocked.Increment(ref _applies);
        if (!IsOpen)
            return ApplyResult.NotReady;

        var orders = new List<Order>();
        foreach (var step in steps)
        {
            if (apply != Volatile.Read(ref _applies))
                break;
            if (await OrderAsync(step, ct).ConfigureAwait(false) is not { } order)
                return ApplyResult.NotReady;
            orders.Add(order);
        }

        try
        {
            var results = await Task.WhenAll(orders.Select(o => o.Done)).WaitAsync(ct).ConfigureAwait(false);
            return results.Contains(OrderResult.NotConfirmed) ? ApplyResult.NotConfirmed : ApplyResult.Done;
        }
        catch (OperationCanceledException)
        {
            return ApplyResult.NotConfirmed;
        }
    }

    /// <summary>
    /// Waits until the device has reported its state in the current session.
    /// False when the time runs out or the user has to do something first.
    /// </summary>
    public async Task<bool> WaitUntilReadyAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        using var limit = new CancellationTokenSource(timeout, _services.Time);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        while (true)
        {
            Task changed;
            lock (_sync)
            {
                if (IsReady)
                    return true;
                if (Status is ConnectionStatus.AuthFailed or ConnectionStatus.NoCredentials)
                    return false;
                changed = _changed.Task;
            }
            try { await changed.WaitAsync(either.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return false; }
        }
    }

    /// <summary>Wakes whoever waits for a change of status or state. Call it with <see cref="_sync"/> held.</summary>
    private void Pulse()
    {
        _changed.TrySetResult();
        _changed = NewSignal();
    }

    /// <param name="detail">For the user; it may name the device's address.</param>
    /// <param name="logged">For the log; it must not.</param>
    private void SetStatus(int session, ConnectionStatus status, string? detail, string logged)
    {
        lock (_sync)
        {
            if (session != _session || !Change(status, detail, logged))
                return;
        }
        StatusChanged?.Invoke(this);
    }

    /// <summary>
    /// The change itself, for whoever decides it while holding <see cref="_sync"/>.
    /// The caller raises <see cref="StatusChanged"/> after letting go of it.
    /// </summary>
    /// <returns>False when nothing changed.</returns>
    private bool Change(ConnectionStatus status, string? detail, string logged)
    {
        if (Status == status && StatusDetail == detail)
            return false;
        Status = status;
        StatusDetail = detail;
        Pulse();
        SafeLog.Write($"{_label}: {status} ({logged})");
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        if (_life.IsCancellationRequested) return;      // the second call does nothing
        _life.Cancel();
        if (_runner is not null)
        {
            try { await _runner.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); } catch { }
        }
        _life.Dispose();
    }
}
