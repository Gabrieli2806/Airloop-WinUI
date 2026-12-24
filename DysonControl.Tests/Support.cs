global using System.Text.Json;
global using System.Text.Json.Nodes;
global using System.Text.Json.Serialization;
global using DysonControl.Windows.Helpers;
global using DysonControl.Windows.Models;
global using DysonControl.Windows.Services;
global using DysonControl.Windows.Services.Mqtt;
global using G2806.Common;
global using Xunit;

using System.Net;
using System.Net.Sockets;
using System.Text;

// AppLog is one file for the whole process.
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace DysonControl.Windows
{
    /// <summary>Stands in for the library's texts, which need WinUI.</summary>
    internal static class Loc
    {
        public static string Get(string key) => key;
        public static string GetFormat(string key, params object?[] args) => $"{key}[{string.Join('|', args)}]";
    }

    /// <summary>The credential decryption is not under test.</summary>
    internal static class DysonCredentials
    {
        public static string DecryptLocalCredentials(string _) => throw new NotSupportedException();
    }
}

namespace DysonControl.Tests
{
    /// <summary>A clock that only moves when the test says so.</summary>
    internal sealed class FakeTime : TimeProvider
    {
        private readonly List<FakeTimer> _timers = [];
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() { lock (_timers) return _now; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => GetUtcNow().Ticks;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new FakeTimer(this, callback, state);
            timer.Change(dueTime, period);
            return timer;
        }

        public void Advance(TimeSpan by)
        {
            var target = GetUtcNow() + by;
            while (true)
            {
                FakeTimer? next;
                lock (_timers)
                {
                    next = _timers.Where(t => t.Due <= target).MinBy(t => t.Due);
                    _now = next is null ? target : next.Due > _now ? next.Due!.Value : _now;
                    if (next is null) return;
                    next.Due = next.Period > TimeSpan.Zero ? _now + next.Period : null;
                }
                next.Fire();
            }
        }

        /// <summary>The waits running now, so a test can check how long a retry is put off.</summary>
        public List<TimeSpan> Waits() { lock (_timers) return _timers.Where(t => t.Due is not null).Select(t => t.Due!.Value - _now).ToList(); }

        private sealed class FakeTimer(FakeTime owner, TimerCallback callback, object? state) : ITimer
        {
            public DateTimeOffset? Due;
            public TimeSpan Period;
            public void Fire() => callback(state);

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (owner._timers)
                {
                    Due = dueTime < TimeSpan.Zero ? null : owner._now + dueTime;
                    Period = period;
                    if (!owner._timers.Contains(this)) owner._timers.Add(this);
                }
                return true;
            }

            public void Dispose() { lock (owner._timers) owner._timers.Remove(this); }
            public ValueTask DisposeAsync() { Dispose(); return default; }
        }
    }

    /// <summary>A Dyson and its MQTT broker on 127.0.0.1, on a free port.</summary>
    internal sealed class FakeFan : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly List<TcpClient> _clients = [];
        private readonly object _gate = new();

        public Dictionary<string, string> State { get; } = new()
        {
            ["fpwr"] = "ON", ["auto"] = "OFF", ["fnsp"] = "0004", ["oson"] = "OFF", ["ancp"] = "CUST",
            ["osal"] = "0100", ["osau"] = "0260", ["nmod"] = "OFF", ["fdir"] = "ON",
        };

        /// <summary>The CONNACK code for a protocol level; null closes the connection without an answer.</summary>
        public Func<byte, byte?> Answer { get; set; } = _ => 0;

        /// <summary>False: the fan takes commands but neither obeys nor reports them.</summary>
        public bool Obeys { get; set; } = true;

        /// <summary>False: requests for the state get no answer.</summary>
        public bool ReportsState { get; set; } = true;

        /// <summary>STATE-SET commands as "connection:key=value key=value".</summary>
        public List<string> Orders { get; } = [];
        public int Connections, StateRequests;
        public List<byte> Levels { get; } = [];
        public int Port { get; }

        public FakeFan()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = AcceptAsync();
        }

        public string[] AllOrders { get { lock (_gate) return [.. Orders]; } }

        public void DropConnections()
        {
            lock (_gate)
            {
                _clients.ForEach(c => c.Dispose());
                _clients.Clear();
            }
        }

        private async Task AcceptAsync()
        {
            try
            {
                while (true)
                {
                    var client = await _listener.AcceptTcpClientAsync();
                    int number;
                    lock (_gate) { _clients.Add(client); number = ++Connections; }
                    _ = ServeAsync(client, number);
                }
            }
            catch (Exception) { }
        }

        private async Task ServeAsync(TcpClient client, int number)
        {
            try
            {
                var stream = client.GetStream();
                while (true)
                {
                    var (header, body) = await ReadAsync(stream);
                    switch (header >> 4)
                    {
                        case 1:
                            byte level = body[2 + body[1]];
                            lock (_gate) Levels.Add(level);
                            if (Answer(level) is not { } code) { client.Dispose(); return; }
                            await stream.WriteAsync(new byte[] { 0x20, 2, 0, code });
                            if (code != 0) { client.Dispose(); return; }
                            break;
                        case 3:
                            int length = body[0] << 8 | body[1];
                            await HandleAsync(stream, number, JsonNode.Parse(body.AsSpan(2 + length))!);
                            break;
                    }
                }
            }
            catch (Exception) { }
        }

        private async Task HandleAsync(Stream stream, int number, JsonNode message)
        {
            JsonObject? reply = null;
            lock (_gate)
            {
                switch ((string?)message["msg"])
                {
                    case "REQUEST-CURRENT-STATE":
                        StateRequests++;
                        if (ReportsState)
                            reply = new JsonObject { ["msg"] = "CURRENT-STATE", ["product-state"] = new JsonObject(State.Select(s => KeyValuePair.Create(s.Key, (JsonNode?)s.Value))) };
                        break;
                    case "STATE-SET":
                        var data = message["data"]!.AsObject().ToDictionary(d => d.Key, d => (string)d.Value!);
                        Orders.Add($"{number}:{string.Join(' ', data.Select(d => $"{d.Key}={d.Value}"))}");
                        if (!Obeys) break;
                        var change = new JsonObject();
                        foreach (var (key, value) in data)
                        {
                            change[key] = new JsonArray(State.GetValueOrDefault(key, ""), value);
                            State[key] = value;
                        }
                        reply = new JsonObject { ["msg"] = "STATE-CHANGE", ["product-state"] = change };
                        break;
                }
            }
            if (reply is not null)
                await SendAsync(stream, reply.ToJsonString());
        }

        private static async Task SendAsync(Stream stream, string json)
        {
            var body = new List<byte> { 0, 1, (byte)'t' };
            body.AddRange(Encoding.UTF8.GetBytes(json));
            var packet = new List<byte> { 0x30 };
            for (int n = body.Count; ; n /= 128)
            {
                packet.Add((byte)(n % 128 | (n >= 128 ? 0x80 : 0)));
                if (n < 128) break;
            }
            packet.AddRange(body);
            await stream.WriteAsync(packet.ToArray());
        }

        private static async Task<(byte, byte[])> ReadAsync(Stream stream)
        {
            var one = new byte[1];
            await stream.ReadExactlyAsync(one);
            byte header = one[0];
            int length = 0, shift = 0;
            do
            {
                await stream.ReadExactlyAsync(one);
                length |= (one[0] & 0x7F) << shift;
                shift += 7;
            } while ((one[0] & 0x80) != 0);
            var body = new byte[length];
            await stream.ReadExactlyAsync(body);
            return (header, body);
        }

        public void Dispose()
        {
            _listener.Stop();
            DropConnections();
        }
    }

    /// <summary>A connection to a <see cref="FakeFan"/> with a clock of its own.</summary>
    internal sealed class Rig : IAsyncDisposable
    {
        public const string Serial = "XX1-EU-TEST1234", Password = "p4ss-local-secret", Token = "t0ken-account-secret";

        public FakeTime Time { get; } = new();
        public FakeFan Fan { get; } = new();
        public FakeFan Cloud { get; } = new();
        public DysonConnection Connection { get; }
        public string? AccountToken;
        public int CredentialRequests, Saves;
        public Func<string, string, CancellationToken, Task<IotCredentials>>? Iot;
        public Func<Task<string?>> Find = () => Task.FromResult<string?>(null);

        /// <param name="saved">A device of an earlier run, with what the app remembered of it.</param>
        public Rig(string serial = Serial, string host = "127.0.0.1", SavedDevice? saved = null)
        {
            var device = saved ?? new SavedDevice { Serial = serial, Name = "Test fan", ProductType = "438K", Host = host };
            Connection = new DysonConnection(device, new ConnectionServices
            {
                GetPassword = _ => Password,
                GetAccountToken = () => AccountToken,
                GetIotCredentials = (token, s, ct) =>
                {
                    Interlocked.Increment(ref CredentialRequests);
                    return Iot?.Invoke(token, s, ct) ?? Task.FromResult(new IotCredentials("cloud.invalid", "id", "auth", "token", "value", "signature"));
                },
                OpenCloud = async (_, ct) =>
                {
                    var tcp = new TcpClient();
                    await tcp.ConnectAsync(IPAddress.Loopback, Cloud.Port, ct);
                    return new CloudTransport(tcp.GetStream(), tcp);
                },
                FindAddress = (_, _, _) => Find(),
                SaveSettings = () => Interlocked.Increment(ref Saves),
                Time = Time,
                LocalPort = Fan.Port,
            }, "fan 1");
        }

        public async Task<Rig> ReadyAsync()
        {
            Connection.Start();
            await Wait.Until(() => Connection.IsReady);
            return this;
        }

        /// <summary>Lets the clock run, a second at a time, until something happens.</summary>
        public async Task AdvanceUntil(Func<bool> condition, int seconds)
        {
            for (int i = 0; i < seconds && !condition(); i++)
            {
                await Task.Delay(15);
                if (condition()) return;
                Time.Advance(TimeSpan.FromSeconds(1));
            }
            await Wait.Until(condition);
        }

        /// <summary>Waits until the loop sits in its pause before the next try, and says how long that is.</summary>
        public async Task<TimeSpan> NextTryAsync()
        {
            await Wait.Until(() => Connection.Status is ConnectionStatus.Unreachable or ConnectionStatus.AuthFailed && Time.Waits().Count == 1);
            return Time.Waits().Single();
        }

        public async ValueTask DisposeAsync()
        {
            await Connection.DisposeAsync();
            Fan.Dispose();
            Cloud.Dispose();
        }
    }

    internal static class Wait
    {
        public static async Task Until(Func<bool> condition, int milliseconds = 5000)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (!condition())
            {
                Assert.True(clock.ElapsedMilliseconds < milliseconds, "It did not happen in time.");
                await Task.Delay(10);
            }
        }

        /// <summary>Real time for something that must not happen to have its chance.</summary>
        public static Task Settle() => Task.Delay(250);
    }
}
