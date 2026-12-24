using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;

namespace DysonControl.Windows.Services.Mqtt;

/// <summary>Thrown when the broker answers CONNECT with a non-zero return code.</summary>
public sealed class MqttConnectException(byte code) : Exception(Describe(code))
{
    public byte ReturnCode { get; } = code;

    /// <summary>Codes 4 and 5 both mean the serial/password pair was refused.</summary>
    public bool IsAuthFailure => ReturnCode is 4 or 5;

    private static string Describe(byte code) => code switch
    {
        1 => "The device refused the MQTT protocol version.",
        2 => "The device refused the client id.",
        3 => "The device's MQTT service is unavailable.",
        4 or 5 => "The device refused the credentials.",
        _ => $"The device refused the connection (code {code}).",
    };
}

/// <summary>The TCP connection opened but was closed before CONNACK.</summary>
public sealed class MqttHandshakeException(Exception inner)
    : IOException(Loc.Get("Mqtt_ClosedDuringSignIn"), inner);

/// <summary>
/// A small MQTT 3.1.1 / 3.1 client over TCP or any stream: CONNECT, SUBSCRIBE,
/// PUBLISH at QoS 0, and keep-alive. A Dyson's broker only ever needs these,
/// so a full library would mostly be weight.
/// </summary>
public sealed class MiniMqttClient : IAsyncDisposable
{
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private IDisposable? _transport;
    private Stream? _stream;
    private CancellationTokenSource? _cts;
    private Task? _readLoop;
    private Task? _pingLoop;
    private ushort _packetId;

    /// <summary>Raised on the reader thread for every PUBLISH from the broker.</summary>
    public event Action<string, byte[]>? MessageReceived;

    /// <summary>Raised once when the connection drops, with the reason if one is known.</summary>
    public event Action<Exception?>? Disconnected;

    public bool IsConnected => _stream is not null && _cts is { IsCancellationRequested: false };

    /// <summary>Plain TCP, as the device's own broker on port 1883 expects.</summary>
    public async Task ConnectAsync(string host, int port, string clientId, string username, string password,
        TimeSpan keepAlive, CancellationToken ct)
    {
        var tcp = new TcpClient { NoDelay = true };
        _transport = tcp;
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(6));
            await tcp.ConnectAsync(host, port, timeout.Token).ConfigureAwait(false);
        }
        await HandshakeAsync(tcp.GetStream(), 4, clientId, username, password, keepAlive, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Any already-open byte stream, such as MQTT over a WebSocket to
    /// Dyson's cloud broker. The client owns the transport from here on.
    /// </summary>
    public Task ConnectAsync(Stream stream, IDisposable transport, byte protocolLevel, string clientId,
        string? username, string? password, TimeSpan keepAlive, CancellationToken ct)
    {
        _transport = transport;
        return HandshakeAsync(stream, protocolLevel, clientId, username, password, keepAlive, ct);
    }

    /// <param name="protocolLevel">4 for MQTT 3.1.1, 3 for MQTT 3.1 ("MQIsdp").</param>
    private async Task HandshakeAsync(Stream stream, byte protocolLevel, string clientId, string? username, string? password,
        TimeSpan keepAlive, CancellationToken ct)
    {
        _stream = stream;

        var body = new List<byte>();
        WriteString(body, protocolLevel == 3 ? "MQIsdp" : "MQTT");
        body.Add(protocolLevel);
        byte flags = 0x02;                  // clean session
        if (username is not null) flags |= 0x80;
        if (password is not null) flags |= 0x40;
        body.Add(flags);
        body.Add((byte)((int)keepAlive.TotalSeconds >> 8));
        body.Add((byte)((int)keepAlive.TotalSeconds & 0xFF));
        WriteString(body, clientId);
        if (username is not null) WriteString(body, username);
        if (password is not null) WriteString(body, password);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        (byte type, byte[] payload) reply;
        try
        {
            await SendAsync(0x10, body, timeout.Token).ConfigureAwait(false);
            reply = await ReadPacketAsync(stream, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or EndOfStreamException or System.Net.WebSockets.WebSocketException
                                   || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            // Dyson's broker closes the socket instead of sending CONNACK, for
            // a wrong password, while it still holds an earlier session, and
            // on firmware that refuses local clients altogether. Those cases
            // cannot be told apart here.
            throw new MqttHandshakeException(ex);
        }
        if (reply.type >> 4 != 2 || reply.payload.Length < 2)
            throw new IOException(Loc.Get("Mqtt_NotBroker"));
        if (reply.payload[1] != 0)
            throw new MqttConnectException(reply.payload[1]);

        _cts = new CancellationTokenSource();
        _readLoop = Task.Run(() => ReadLoopAsync(_cts.Token));
        _pingLoop = Task.Run(() => PingLoopAsync(keepAlive, _cts.Token));
    }

    public Task SubscribeAsync(string topic, CancellationToken ct = default)
    {
        var body = new List<byte>();
        var id = NextId();
        body.Add((byte)(id >> 8));
        body.Add((byte)(id & 0xFF));
        WriteString(body, topic);
        body.Add(0);                        // QoS 0 is what Dyson apps use
        return SendAsync(0x82, body, ct);
    }

    public Task PublishAsync(string topic, string payload, CancellationToken ct = default)
    {
        var body = new List<byte>();
        WriteString(body, topic);
        body.AddRange(Encoding.UTF8.GetBytes(payload));
        return SendAsync(0x30, body, ct);
    }

    private ushort NextId()
    {
        _packetId = (ushort)(_packetId == ushort.MaxValue ? 1 : _packetId + 1);
        return _packetId;
    }

    private async Task ReadLoopAsync(CancellationToken ct)
    {
        Exception? reason = null;
        try
        {
            while (!ct.IsCancellationRequested && _stream is not null)
            {
                var (header, payload) = await ReadPacketAsync(_stream, ct).ConfigureAwait(false);
                switch (header >> 4)
                {
                    case 3: HandlePublish(header, payload); break;
                    default: break;         // SUBACK, PINGRESP, PUBACK need nothing
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            reason = ex;
        }

        Fail(reason);
    }

    private void HandlePublish(byte header, byte[] payload)
    {
        int qos = (header >> 1) & 0x03;
        int topicLength = BinaryPrimitives.ReadUInt16BigEndian(payload);
        var topic = Encoding.UTF8.GetString(payload, 2, topicLength);
        int offset = 2 + topicLength;

        if (qos > 0)
        {
            var id = BinaryPrimitives.ReadUInt16BigEndian(payload.AsSpan(offset));
            offset += 2;
            // The broker resends a QoS 1 message until it is acknowledged.
            _ = AcknowledgeAsync(id);
        }

        var message = payload.AsSpan(offset).ToArray();
        try
        {
            MessageReceived?.Invoke(topic, message);
        }
        catch (Exception ex)
        {
            // Once per connection: a handler that fails on every message must not fill the log.
            if (!_handlerFailed)
                SafeLog.Failure("A message from the fan could not be handled", ex);
            _handlerFailed = true;
        }
    }

    private bool _handlerFailed;

    private async Task AcknowledgeAsync(ushort id)
    {
        try
        {
            await SendAsync(0x40, [(byte)(id >> 8), (byte)(id & 0xFF)], CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The connection is gone; the read loop reports that.
        }
    }

    private async Task PingLoopAsync(TimeSpan keepAlive, CancellationToken ct)
    {
        // Pinging at half the interval leaves room for one lost packet.
        var interval = TimeSpan.FromSeconds(Math.Max(5, keepAlive.TotalSeconds / 2));
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(interval, ct).ConfigureAwait(false);
                await SendAsync(0xC0, [], ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Fail(ex);
        }
    }

    private void Fail(Exception? reason)
    {
        var cts = Interlocked.Exchange(ref _cts, null);
        if (cts is null)
            return;
        cts.Cancel();
        try { _transport?.Dispose(); } catch { }
        Disconnected?.Invoke(reason);
    }

    private async Task SendAsync(byte header, IReadOnlyList<byte> body, CancellationToken ct)
    {
        var stream = _stream ?? throw new InvalidOperationException("Not connected.");
        var packet = new List<byte>(body.Count + 5) { header };
        int length = body.Count;
        do
        {
            byte digit = (byte)(length % 128);
            length /= 128;
            if (length > 0) digit |= 0x80;
            packet.Add(digit);
        } while (length > 0);
        packet.AddRange(body);

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await stream.WriteAsync(packet.ToArray(), ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static async Task<(byte Header, byte[] Payload)> ReadPacketAsync(Stream stream, CancellationToken ct)
    {
        var one = new byte[1];
        await stream.ReadExactlyAsync(one, ct).ConfigureAwait(false);
        byte header = one[0];

        int length = 0, multiplier = 1;
        for (int i = 0; i < 4; i++)
        {
            await stream.ReadExactlyAsync(one, ct).ConfigureAwait(false);
            length += (one[0] & 0x7F) * multiplier;
            if ((one[0] & 0x80) == 0) break;
            multiplier *= 128;
        }

        var payload = new byte[length];
        if (length > 0)
            await stream.ReadExactlyAsync(payload, ct).ConfigureAwait(false);
        return (header, payload);
    }

    private static void WriteString(List<byte> buffer, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        buffer.Add((byte)(bytes.Length >> 8));
        buffer.Add((byte)(bytes.Length & 0xFF));
        buffer.AddRange(bytes);
    }

    public async ValueTask DisposeAsync()
    {
        var cts = Interlocked.Exchange(ref _cts, null);
        if (cts is not null)
        {
            // A polite goodbye, but a dead link (after a sleep, say) must not hold up the next connection.
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            try { await SendAsync(0xE0, [], limit.Token).ConfigureAwait(false); } catch { }
            cts.Cancel();
        }
        try { _stream?.Dispose(); } catch { }
        try { _transport?.Dispose(); } catch { }
        _transport = null;
        _stream = null;
    }
}
