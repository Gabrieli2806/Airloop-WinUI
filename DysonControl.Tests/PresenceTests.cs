namespace DysonControl.Tests;

/// <summary>A fan that goes silent, one that refuses the local network, a sign-in that expires.</summary>
public class PresenceTests
{
    // ------------------------------------------------------------ a fan that does not answer

    private static void Unplug(Rig rig) => rig.Fan.ReportsState = rig.Fan.Obeys = false;
    private static void PlugIn(Rig rig) => rig.Fan.ReportsState = rig.Fan.Obeys = true;

    private static async Task<Rig> SilentAsync()
    {
        var rig = await new Rig().ReadyAsync();
        Unplug(rig);
        await rig.AdvanceUntil(() => rig.Connection.Status == ConnectionStatus.NotResponding, 91);
        return rig;
    }

    [Fact]
    public async Task An_open_connection_to_a_silent_fan_does_not_count_as_connected()
    {
        await using var rig = await new Rig().ReadyAsync();
        Unplug(rig);
        await rig.AdvanceUntil(() => rig.Fan.StateRequests == 2, 61);
        Assert.True(rig.Connection.IsReady);            // one poll can get lost

        await rig.AdvanceUntil(() => rig.Connection.Status == ConnectionStatus.NotResponding, 31);
        Assert.False(rig.Connection.IsReady);
        Assert.NotNull(rig.Connection.LastHeardAt);
    }

    [Fact]
    public async Task A_fan_that_answers_again_is_back_on_the_same_connection()
    {
        await using var rig = await SilentAsync();
        PlugIn(rig);
        await rig.AdvanceUntil(() => rig.Connection.IsReady, 31);
        Assert.Equal(ConnectionStatus.Connected, rig.Connection.Status);
        Assert.Equal(1, rig.Fan.Connections);
    }

    [Fact]
    public async Task An_answer_at_the_very_moment_the_fan_is_given_up_is_not_lost()
    {
        await using var rig = await new Rig().ReadyAsync();     // its clock stands still: only this test polls
        var fan = rig.Connection;
        int session = fan.Session;
        var answer = """{"msg":"CURRENT-STATE","product-state":{"fpwr":"ON"}}"""u8.ToArray();

        // The two meet again and again for a few seconds, each time with other small delays, to come
        // across every point of the poll. Correct code passes whatever the timing.
        int round = 0, answered = 0;
        var answers = Task.Run(() =>
        {
            for (int i = 1; ; i++)
            {
                SpinWait.SpinUntil(() => Volatile.Read(ref round) is var now && (now == i || now < 0));
                if (Volatile.Read(ref round) < 0) return;
                Thread.SpinWait(i % 40);
                fan.OnMessage(session, answer);
                Volatile.Write(ref answered, i);
            }
        });
        bool lost = false;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 1; !lost && clock.Elapsed < TimeSpan.FromSeconds(4); i++)
        {
            fan.CountPoll(session);         // takes the last answer into account
            fan.CountPoll(session);         // the first one without any
            Volatile.Write(ref round, i);
            Thread.SpinWait(i / 40 % 40);
            fan.CountPoll(session);         // the second, while an answer comes in
            SpinWait.SpinUntil(() => Volatile.Read(ref answered) == i);

            lost = !fan.IsReady;            // whichever was first, the fan has answered since
        }
        Volatile.Write(ref round, -1);
        await answers;
        Assert.False(lost);

        fan.OnMessage(session, answer);
        Assert.Equal(ConnectionStatus.Connected, fan.Status);
    }

    [Fact]
    public async Task A_fan_that_only_answers_requests_for_its_state_stays_connected()
    {
        await using var rig = await new Rig().ReadyAsync();     // the fake one never answers for the sensors
        var seen = new List<ConnectionStatus>();
        rig.Connection.StatusChanged += c => { lock (seen) seen.Add(c.Status); };
        for (int i = 0; i < 20; i++)
        {
            rig.Time.Advance(TimeSpan.FromSeconds(30));
            await Task.Delay(40);
        }
        Assert.Empty(seen);
    }

    [Fact]
    public async Task Off_is_still_tried_on_a_fan_that_does_not_answer()
    {
        await using var rig = await SilentAsync();
        _ = rig.Connection.ApplyAsync(new FanAction { Power = false });
        await Wait.Until(() => rig.Fan.AllOrders.Contains("1:fpwr=OFF"));
    }

    [Fact]
    public async Task A_rule_sent_to_an_unplugged_fan_is_sent_again_when_it_is_back()
    {
        await using var rig = await new Rig().ReadyAsync();
        Unplug(rig);
        var settings = new AutomationSettings();
        settings.AppRules.Add(new AppRule { Process = "game", DisplayName = "game", OnStart = new FanAction { Speed = 7 } });
        var service = new AutomationService(() => [rig.Connection], () => settings, () => { }, () => ["game"], rig.Time);

        var tick = service.TickAsync();
        await rig.AdvanceUntil(() => tick.IsCompleted, 20);
        Assert.Single(rig.Fan.AllOrders);
        await rig.AdvanceUntil(() => rig.Connection.Status == ConnectionStatus.NotResponding, 91);
        PlugIn(rig);
        await rig.AdvanceUntil(() => rig.Connection.IsReady, 31);
        await service.TickAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(2, rig.Fan.AllOrders.Length);
        Assert.Equal("0007", rig.Fan.State["fnsp"]);
    }

    // ------------------------------------------------------------ a fan that refuses the local network

    [Fact]
    public async Task The_next_run_goes_straight_to_the_cloud()
    {
        SavedDevice device;
        await using (var first = new Rig { AccountToken = Rig.Token })
        {
            first.Fan.Answer = _ => 5;
            await first.ReadyAsync();
            Assert.Equal(1, first.Fan.Connections);
            Assert.True(first.Saves > 0);
            device = JsonSerializer.Deserialize<SavedDevice>(JsonSerializer.Serialize(first.Connection.Device))!;
        }
        await using var second = new Rig(saved: device) { AccountToken = Rig.Token };
        await second.ReadyAsync();
        Assert.True(second.Connection.IsCloud);
        Assert.Equal(0, second.Fan.Connections);
    }

    [Theory]
    [InlineData(1, 0.5)]
    [InlineData(2, 24)]
    [InlineData(3, 24 * 7)]
    [InlineData(9, 24 * 7)]
    public void The_local_network_is_tried_again_ever_less_often(int refusals, double hours)
    {
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var device = new SavedDevice();
        Assert.False(device.RefusesLocal(now));
        for (int i = 0; i < refusals; i++) device.NoteLocalRefusal(now);
        Assert.True(device.RefusesLocal(now + TimeSpan.FromHours(hours) - TimeSpan.FromSeconds(1)));
        Assert.False(device.RefusesLocal(now + TimeSpan.FromHours(hours)));
        Assert.False(device.RefusesLocal(now - TimeSpan.FromDays(1)));      // the PC's clock was set back
    }

    [Fact]
    public async Task A_local_connection_that_works_again_forgets_the_refusals()
    {
        var device = new SavedDevice { Serial = Rig.Serial, ProductType = "438K", Host = "127.0.0.1", LocalRefusals = 3, LocalRefusedAt = new(2025, 12, 1, 0, 0, 0, TimeSpan.Zero) };
        await using var rig = new Rig(saved: device) { AccountToken = Rig.Token };
        await rig.ReadyAsync();
        Assert.False(rig.Connection.IsCloud);
        Assert.Equal((0, null), (device.LocalRefusals, device.LocalRefusedAt));
    }

    [Fact]
    public async Task When_the_cloud_fails_the_local_network_is_tried_before_its_time()
    {
        var device = new SavedDevice { Serial = Rig.Serial, ProductType = "438K", Host = "127.0.0.1", LocalRefusals = 3, LocalRefusedAt = new(2025, 12, 31, 0, 0, 0, TimeSpan.Zero) };
        await using var rig = new Rig(saved: device) { AccountToken = Rig.Token, Iot = (_, _, _) => throw new HttpRequestException("no internet") };
        rig.Connection.Start();
        await rig.NextTryAsync();
        Assert.Equal(0, rig.Fan.Connections);
        rig.Time.Advance(TimeSpan.FromSeconds(15));
        await Wait.Until(() => rig.Connection.IsReady);
        Assert.False(rig.Connection.IsCloud);
    }

    [Fact]
    public void Nothing_new_is_saved_until_there_is_something_to_remember()
    {
        var json = JsonSerializer.Serialize(new SavedDevice());
        Assert.DoesNotContain("Local", json);
        Assert.DoesNotContain("NeedsSignIn", json);
        Assert.Null(JsonSerializer.Deserialize<SavedDevice>("""{"Serial":"X","Name":"Y","ProductType":"438K","TopicRoot":"","Host":"","Firmware":""}""")!.LocalRefusedAt);
    }

    // ------------------------------------------------------------ the sign-in notice

    [Fact]
    public async Task One_expiry_gives_one_notice_and_the_next_one_another()
    {
        await using var one = new Rig { AccountToken = Rig.Token };
        await using var two = new Rig("XX1-EU-TEST9999") { AccountToken = Rig.Token };
        Rig[] rigs = [one, two];
        int told = 0;
        SignInNotice NewRun() => new(() => rigs.Select(r => r.Connection).ToList(), () => { }, () => Interlocked.Increment(ref told));
        var notice = NewRun();
        bool expired = true;
        foreach (var rig in rigs)
        {
            rig.Fan.Answer = _ => 5;
            rig.Iot = (_, _, _) => expired
                ? throw new DysonCloudException("expired", authExpired: true)
                : Task.FromResult(new IotCredentials("x", "id", "auth", "token", "value", "signature"));
            rig.Connection.StatusChanged += c => notice.Update(c);
            rig.Connection.StateChanged += c => notice.Update(c);
            rig.Connection.Start();
            await rig.NextTryAsync();
        }
        Assert.Equal(1, told);

        // The tries in between, and a new run of the app, do not repeat it.
        notice = NewRun();
        one.Time.Advance(TimeSpan.FromMinutes(2));
        await Wait.Until(() => one.CredentialRequests == 2);
        Assert.Equal(TimeSpan.FromMinutes(4), await one.NextTryAsync());
        Assert.Equal(1, told);
        Assert.True(one.Connection.Device.NeedsSignIn);

        expired = false;
        foreach (var rig in rigs)
        {
            rig.Connection.Reconnect();
            await Wait.Until(() => rig.Connection.IsReady && !rig.Connection.Device.NeedsSignIn);
        }
        expired = true;
        one.Connection.Reconnect();
        await Wait.Until(() => told == 2);
    }

    [Fact]
    public async Task The_tries_after_an_expiry_do_not_repeat_the_notice()
    {
        await using var rig = new Rig { AccountToken = Rig.Token, Iot = (_, _, _) => throw new DysonCloudException("expired", authExpired: true) };
        rig.Fan.Answer = _ => 5;
        int told = 0;
        var notice = new SignInNotice(() => [rig.Connection], () => { }, () => Interlocked.Increment(ref told));
        rig.Connection.StatusChanged += notice.Update;
        rig.Connection.Start();
        foreach (var minutes in new[] { 2, 4, 8 })
        {
            Assert.Equal(TimeSpan.FromMinutes(minutes), await rig.NextTryAsync());
            int tries = rig.CredentialRequests;
            rig.Time.Advance(TimeSpan.FromMinutes(minutes));
            await Wait.Until(() => rig.CredentialRequests > tries);
        }
        await rig.NextTryAsync();
        Assert.Equal(1, told);
    }

    // ------------------------------------------------------------ a change just before the menu or the app closes

    [Fact]
    public void The_last_change_is_sent_when_its_slider_goes_away()
    {
        var time = new FakeTime();
        var sent = new List<int>();
        var delayed = new DelayedSend(TimeSpan.FromMilliseconds(400), time);
        delayed.Set(() => sent.Add(3));
        delayed.Set(() => sent.Add(5));
        delayed.Flush();
        Assert.Equal([5], sent);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal([5], sent);        // not twice

        delayed.Set(() => sent.Add(7));
        time.Advance(TimeSpan.FromMilliseconds(400));
        Assert.Equal([5, 7], sent);
    }

    [Fact]
    public async Task An_order_given_right_before_closing_still_reaches_the_fan()
    {
        await using var rig = await new Rig().ReadyAsync();
        _ = rig.Connection.SetSpeedAsync(7);
        await rig.Connection.DisposeAsync();
        await Wait.Until(() => rig.Fan.State["fnsp"] == "0007");
    }
}
