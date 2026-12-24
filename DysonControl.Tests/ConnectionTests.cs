using System.Net;
using System.Net.Sockets;
using System.Text;

namespace DysonControl.Tests;

public class ConnectionTests
{
    // ------------------------------------------------------------ what was asked for and what the fan reported

    [Fact]
    public async Task Off_is_sent_again_when_the_first_one_was_never_confirmed()
    {
        await using var rig = await new Rig().ReadyAsync();
        rig.Fan.Obeys = false;

        Assert.True(await rig.Connection.SetPowerAsync(false));
        await Wait.Until(() => rig.Fan.AllOrders.Length == 1);
        _ = rig.Connection.ApplyAsync(new FanAction { Power = false });

        await Wait.Until(() => rig.Fan.AllOrders.Length == 2);
    }

    [Fact]
    public async Task An_ignored_order_is_dropped_after_asking_for_the_state_once()
    {
        await using var rig = await new Rig().ReadyAsync();
        rig.Fan.Obeys = false;

        await rig.Connection.SetPowerAsync(false);
        Assert.False(rig.Connection.State.IsOn);                // shown at once
        Assert.True(rig.Connection.State.Confirmed().IsOn);     // but not taken for a fact

        await rig.AdvanceUntil(() => rig.Connection.State.IsOn, 20);
        rig.Time.Advance(TimeSpan.FromSeconds(20));
        await Wait.Settle();
        Assert.Single(rig.Fan.AllOrders);
        Assert.Equal(2, rig.Fan.StateRequests);                 // the first one when it connected
    }

    [Fact]
    public async Task An_action_the_fan_ignores_is_not_reported_as_done()
    {
        await using var rig = await new Rig().ReadyAsync();
        rig.Fan.Obeys = false;
        var result = rig.Connection.ApplyAsync(new FanAction { Power = false });
        await rig.AdvanceUntil(() => result.IsCompleted, 20);
        Assert.Equal(ApplyResult.NotConfirmed, await result);
        Assert.Single(rig.Fan.AllOrders);
    }

    [Fact]
    public async Task Off_is_sent_before_the_fan_has_reported_anything()
    {
        await using var rig = new Rig();
        rig.Fan.ReportsState = false;
        rig.Connection.Start();
        await Wait.Until(() => rig.Connection.Status == ConnectionStatus.Connected);

        Assert.Equal(ApplyResult.Done, await rig.Connection.ApplyAsync(new FanAction { Power = false }).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(["1:fpwr=OFF"], rig.Fan.AllOrders);
    }

    [Fact]
    public async Task Nothing_is_sent_for_what_the_fan_reports_already()
    {
        await using var rig = await new Rig().ReadyAsync();
        Assert.Equal(ApplyResult.Done, await rig.Connection.ApplyAsync(new FanAction { Power = true, Speed = 4, Oscillation = false }));
        await Wait.Settle();
        Assert.Empty(rig.Fan.AllOrders);
    }

    [Fact]
    public async Task The_firmwares_other_spelling_of_oscillation_confirms_the_order()
    {
        var state = new DeviceState(DysonFamily.Modern);
        var order = state.BeginOrder(new Dictionary<string, string> { ["oson"] = "ON" });
        state.MergeState(new JsonObject { ["oson"] = new JsonArray("OFF", "OION") }, whole: false);
        Assert.Equal(OrderResult.Confirmed, await order.Done.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    // ------------------------------------------------------------ sessions

    [Fact]
    public async Task After_reconnect_nothing_goes_through_the_old_session()
    {
        await using var rig = await new Rig().ReadyAsync();

        rig.Connection.Reconnect();
        Assert.False(rig.Connection.IsReady);
        Assert.True(await rig.Connection.WaitUntilReadyAsync(TimeSpan.FromSeconds(90)).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(ApplyResult.Done, await rig.Connection.ApplyAsync(new FanAction { Power = false }).WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.Equal(["2:fpwr=OFF"], rig.Fan.AllOrders);
    }

    [Fact]
    public async Task Reconnect_interrupts_the_wait_between_tries()
    {
        await using var rig = await new Rig().ReadyAsync();
        rig.Fan.DropConnections();
        Assert.Equal(TimeSpan.FromSeconds(15), await rig.NextTryAsync());

        rig.Connection.Reconnect();     // the clock does not move
        await Wait.Until(() => rig.Connection.IsReady);
        Assert.Equal(2, rig.Fan.Connections);
    }

    [Fact]
    public async Task A_dropped_connection_comes_back_by_itself()
    {
        await using var rig = await new Rig().ReadyAsync();
        rig.Fan.DropConnections();
        await rig.NextTryAsync();
        rig.Time.Advance(TimeSpan.FromSeconds(15));
        await Wait.Until(() => rig.Connection.IsReady && rig.Fan.Connections == 2);
    }

    // ------------------------------------------------------------ refused credentials

    [Fact]
    public async Task A_refused_local_password_falls_back_to_the_cloud()
    {
        await using var rig = new Rig { AccountToken = Rig.Token };
        rig.Fan.Answer = _ => 5;
        await rig.ReadyAsync();
        Assert.True(rig.Connection.IsCloud);
        Assert.Equal(1, rig.Fan.Connections);
    }

    [Fact]
    public async Task Without_an_account_a_refused_password_asks_for_sign_in_and_stops()
    {
        await using var rig = new Rig();
        rig.Fan.Answer = _ => 5;
        rig.Connection.Start();
        await Wait.Until(() => rig.Connection.Status == ConnectionStatus.AuthFailed);
        rig.Time.Advance(TimeSpan.FromHours(5));
        rig.Connection.Reconnect();
        await Wait.Settle();
        Assert.Equal(1, rig.Fan.Connections);
        Assert.Equal(ConnectionStatus.AuthFailed, rig.Connection.Status);
    }

    [Fact]
    public async Task A_cloud_refusal_is_retried_slowly_with_new_credentials_and_can_pass()
    {
        await using var rig = new Rig { AccountToken = Rig.Token };
        rig.Fan.Answer = _ => 5;
        rig.Cloud.Answer = _ => 5;
        rig.Connection.Start();

        int tries = 0;
        foreach (var minutes in new[] { 2, 4, 8, 16, 30, 30 })
        {
            tries++;
            await Wait.Until(() => rig.Cloud.Connections == tries);     // one per try: not again as MQTT 3.1
            Assert.Equal(TimeSpan.FromMinutes(minutes), await rig.NextTryAsync());
            Assert.Equal(tries, rig.CredentialRequests);
            if (tries == 6) rig.Cloud.Answer = _ => 0;
            rig.Time.Advance(TimeSpan.FromMinutes(minutes));
        }
        await Wait.Until(() => rig.Connection.IsReady);
    }

    [Fact]
    public async Task An_expired_sign_in_is_asked_for_and_retried_slowly()
    {
        await using var rig = new Rig { AccountToken = Rig.Token };
        rig.Fan.Answer = _ => 5;
        rig.Iot = (_, _, _) => throw new DysonCloudException("expired", authExpired: true);
        rig.Connection.Start();
        Assert.Equal(TimeSpan.FromMinutes(2), await rig.NextTryAsync());
        Assert.Equal(ConnectionStatus.AuthFailed, rig.Connection.Status);
        rig.Time.Advance(TimeSpan.FromMinutes(2));
        await Wait.Until(() => rig.CredentialRequests == 2);
        Assert.Equal(TimeSpan.FromMinutes(4), await rig.NextTryAsync());
    }

    [Fact]
    public async Task The_older_protocol_is_tried_when_the_cloud_refuses_the_version()
    {
        await using var rig = new Rig { AccountToken = Rig.Token };
        rig.Fan.Answer = _ => 5;
        rig.Cloud.Answer = level => level == 4 ? (byte)1 : (byte)0;
        await rig.ReadyAsync();
        Assert.Equal([4, 3], rig.Cloud.Levels);
    }

    [Fact]
    public async Task A_403_on_the_web_socket_counts_as_a_refusal()
    {
        using var server = new OneAnswerServer("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
        var iot = new IotCredentials("x", "id", "auth", "token", "value", "signature");
        var ex = await Assert.ThrowsAsync<DysonCloudException>(() =>
            ConnectionServices.OpenWebSocketAsync(new Uri($"ws://127.0.0.1:{server.Port}/mqtt"), iot, CancellationToken.None));
        Assert.True(ex.Refused);
        Assert.False(ex.AuthExpired);
    }

    // ------------------------------------------------------------ the log

    [Fact]
    public async Task The_log_tells_what_happened_and_never_who_or_where()
    {
        var file = Path.Combine(Path.GetTempPath(), $"airloop-test-{Guid.NewGuid():N}.log");
        AppLog.Initialize(file);
        const string email = "someone@example.com", answer = "body-of-the-answer";
        using var server = new OneAnswerServer($"HTTP/1.1 400 Bad Request\r\nContent-Length: {Rig.Serial.Length + email.Length + answer.Length + 2}\r\nConnection: close\r\n\r\n{Rig.Serial} {email} {answer}");
        try
        {
            await using (var rig = new Rig { AccountToken = Rig.Token })
            {
                rig.Fan.Answer = _ => 5;
                rig.Iot = async (token, serial, ct) =>
                {
                    using var cloud = new DysonCloudClient("US", token, new Uri($"http://127.0.0.1:{server.Port}"));
                    return await cloud.GetIotCredentialsAsync(serial, ct);
                };
                rig.Connection.Start();
                await rig.NextTryAsync();
                Assert.Contains(answer, rig.Connection.StatusDetail);       // the exception does carry it

                rig.Iot = (_, _, _) => throw new IOException($"{Rig.Password} at 192.168.77.5", new SocketException((int)SocketError.HostNotFound));
                rig.Connection.Reconnect();
                await rig.NextTryAsync();        // not by reading the file: that can keep a line from being written
            }

            await using (var rig = new Rig())
            {
                await rig.ReadyAsync();
                rig.Fan.Obeys = false;
                var result = rig.Connection.ApplyAsync(new FanAction { Power = false });
                await rig.AdvanceUntil(() => result.IsCompleted, 20);
                rig.Fan.DropConnections();
                await rig.NextTryAsync();
            }

            var log = File.ReadAllText(file);
            foreach (var expected in new[] { "MQTT code 5", "HTTP 400", "HostNotFound", "next try in 2 min", "Connected (local)", "state received", "fpwr=OFF NOT confirmed", "connection lost, next try in 15 s" })
                Assert.Contains(expected, log);
            foreach (var secret in new[] { Rig.Serial, Rig.Password, Rig.Token, email, answer, "127.0.0.1", "192.168.77.5", "Test fan" })
                Assert.DoesNotContain(secret, log, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            File.Delete(file);
        }
    }

    /// <summary>Gives every HTTP request the same answer.</summary>
    private sealed class OneAnswerServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        public int Port { get; }

        public OneAnswerServer(string answer)
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = Task.Run(async () =>
            {
                try
                {
                    while (true)
                    {
                        using var client = await _listener.AcceptTcpClientAsync();
                        _ = await client.GetStream().ReadAtLeastAsync(new byte[8192], 1);
                        await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes(answer));
                    }
                }
                catch (Exception) { }
            });
        }

        public void Dispose() => _listener.Stop();
    }
}
