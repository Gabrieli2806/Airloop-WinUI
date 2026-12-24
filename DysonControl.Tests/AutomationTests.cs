using System.Diagnostics;

namespace DysonControl.Tests;

public class AutomationTests
{
    /// <summary>The automations on fake fans, with a made-up list of running apps.</summary>
    private sealed class Desk
    {
        public readonly AutomationSettings Settings = new();
        public readonly HashSet<string> Running = new(StringComparer.OrdinalIgnoreCase);
        public readonly List<string> Notes = [];
        public readonly AutomationService Service;

        public Desk(params Rig[] rigs)
        {
            Service = new AutomationService(() => rigs.Select(r => r.Connection).ToList(), () => Settings, () => { }, () => [.. Running], rigs[0].Time);
            Service.Applied += note => { lock (Notes) Notes.Add(note); };
        }

        public AppRule Rule(string process, FanAction onStart, CloseBehavior onClose = CloseBehavior.Restore)
        {
            var rule = new AppRule { Process = process, DisplayName = process, OnStart = onStart, OnClose = onClose };
            Settings.AppRules.Add(rule);
            return rule;
        }

        public void Event(PcEvent e, FanAction action)
        {
            Settings.For(e).Enabled = true;
            Settings.For(e).Action = action;
        }
    }

    private static readonly FanAction Speed7 = new() { Power = true, Speed = 7 };
    private const string Speed7Order = "fpwr=ON auto=OFF fnsp=0007", Speed4Order = "fpwr=ON auto=OFF fnsp=0004";

    /// <summary>A tick, letting the clock run in case it waits for a fan that does not answer.</summary>
    private static async Task Tick(Desk desk, Rig rig)
    {
        var tick = desk.Service.TickAsync();
        await rig.AdvanceUntil(() => tick.IsCompleted, 20);
        await tick;
    }

    // ------------------------------------------------------------ app rules and a fan that is away

    [Fact]
    public async Task A_rule_that_starts_while_the_fan_is_away_applies_when_it_is_back()
    {
        await using var rig = new Rig();
        var desk = new Desk(rig);
        desk.Rule("game", Speed7);
        desk.Running.Add("game");
        await desk.Service.TickAsync().WaitAsync(TimeSpan.FromSeconds(3));

        await rig.ReadyAsync();
        await Tick(desk, rig);
        await Tick(desk, rig);
        Assert.Equal([$"1:{Speed7Order}"], rig.Fan.AllOrders);
    }

    [Fact]
    public async Task A_rule_whose_app_closed_meanwhile_never_applies()
    {
        await using var rig = new Rig();
        var desk = new Desk(rig);
        desk.Rule("game", Speed7, CloseBehavior.TurnOff);
        desk.Running.Add("game");
        await Tick(desk, rig);
        desk.Running.Clear();
        await Tick(desk, rig);

        await rig.ReadyAsync();
        await Tick(desk, rig);
        await Wait.Settle();
        Assert.Empty(rig.Fan.AllOrders);
    }

    [Fact]
    public async Task An_app_that_closes_while_the_fan_is_away_is_undone_when_it_is_back()
    {
        await using var rig = await new Rig().ReadyAsync();
        var desk = new Desk(rig);
        desk.Rule("game", Speed7);
        desk.Running.Add("game");
        await Tick(desk, rig);

        rig.Fan.DropConnections();
        await rig.NextTryAsync();
        desk.Running.Clear();
        await Tick(desk, rig);
        rig.Connection.Reconnect();
        await Wait.Until(() => rig.Connection.IsReady);
        await Tick(desk, rig);
        Assert.Equal([$"1:{Speed7Order}", $"2:{Speed4Order}"], rig.Fan.AllOrders);
    }

    [Fact]
    public async Task A_fan_that_was_away_for_long_is_left_as_it_is()
    {
        await using var rig = await new Rig().ReadyAsync();
        var desk = new Desk(rig);
        desk.Rule("game", Speed7);
        desk.Running.Add("game");
        await Tick(desk, rig);
        rig.Connection.Reconnect();
        rig.Fan.ReportsState = false;
        rig.Fan.DropConnections();
        desk.Running.Clear();
        await Tick(desk, rig);

        rig.Time.Advance(AutomationService.ClosingExpires + TimeSpan.FromSeconds(1));
        rig.Fan.ReportsState = true;
        rig.Connection.Reconnect();
        await Wait.Until(() => rig.Connection.IsReady);
        await Tick(desk, rig);
        await Wait.Settle();
        Assert.Single(rig.Fan.AllOrders);
    }

    [Fact]
    public async Task An_ignored_rule_is_sent_once_per_connection_and_three_times_at_most()
    {
        await using var rig = await new Rig().ReadyAsync();
        rig.Fan.Obeys = false;
        var desk = new Desk(rig);
        desk.Rule("game", Speed7);
        desk.Running.Add("game");
        for (int connection = 1; connection <= 5; connection++)
        {
            for (int i = 0; i < 3; i++)
                await Tick(desk, rig);
            Assert.Equal(Math.Min(connection, 3), rig.Fan.AllOrders.Length);
            rig.Connection.Reconnect();
            await Wait.Until(() => rig.Connection.IsReady);
        }
        Assert.Contains("Activity_NotConfirmed", Assert.Single(desk.Notes));
    }

    [Fact]
    public async Task A_hand_over_between_two_apps_restores_nothing_in_between()
    {
        await using var rig = await new Rig().ReadyAsync();
        var desk = new Desk(rig);
        desk.Rule("one", Speed7);
        desk.Rule("two", new FanAction { Power = true, Speed = 9 });
        desk.Running.Add("one");
        await Tick(desk, rig);
        desk.Running.Clear();
        desk.Running.Add("two");
        await Tick(desk, rig);
        desk.Running.Clear();
        await Tick(desk, rig);
        Assert.Equal([$"1:{Speed7Order}", "1:fpwr=ON auto=OFF fnsp=0009", $"1:{Speed4Order}"], rig.Fan.AllOrders);
    }

    // ------------------------------------------------------------ putting the fan back

    [Fact]
    public async Task The_sweep_goes_back_too()
    {
        await using var rig = new Rig();
        rig.Fan.State["oson"] = "ON";
        await rig.ReadyAsync();
        var desk = new Desk(rig);
        desk.Rule("game", new FanAction { Oscillation = true, OscillationAngle = 90 });
        desk.Running.Add("game");
        await Tick(desk, rig);
        Assert.Equal("0135", rig.Fan.State["osal"]);
        desk.Running.Clear();
        await Tick(desk, rig);
        Assert.Equal(("0100", "0260", "ON"), (rig.Fan.State["osal"], rig.Fan.State["osau"], rig.Fan.State["oson"]));
    }

    [Fact]
    public async Task A_fan_that_was_off_gets_its_settings_back_before_it_is_turned_off()
    {
        await using var rig = new Rig();
        rig.Fan.State["fpwr"] = "OFF";
        await rig.ReadyAsync();
        var desk = new Desk(rig);
        desk.Rule("game", new FanAction { Power = true, Speed = 7, NightMode = true });
        desk.Running.Add("game");
        await Tick(desk, rig);
        int before = rig.Fan.AllOrders.Length;
        desk.Running.Clear();
        await Tick(desk, rig);
        Assert.Equal([$"1:{Speed4Order}", "1:nmod=OFF", "1:fpwr=OFF"], rig.Fan.AllOrders[before..]);
    }

    [Fact]
    public async Task A_fan_that_is_off_already_is_not_started_to_put_its_settings_back()
    {
        await using var rig = new Rig();
        rig.Fan.State["fpwr"] = "OFF";
        await rig.ReadyAsync();
        var desk = new Desk(rig);
        desk.Rule("game", Speed7);
        desk.Running.Add("game");
        await Tick(desk, rig);
        await rig.Connection.SetPowerAsync(false);
        await Wait.Until(() => !rig.Connection.State.Confirmed().IsOn);
        int before = rig.Fan.AllOrders.Length;
        desk.Running.Clear();
        await Tick(desk, rig);
        await Wait.Settle();
        Assert.Equal(before, rig.Fan.AllOrders.Length);
    }

    // ------------------------------------------------------------ PC events

    [Fact]
    public async Task Waking_up_sends_the_rule_through_the_new_connection_once()
    {
        await using var rig = await new Rig().ReadyAsync();
        var desk = new Desk(rig);
        desk.Event(PcEvent.Wake, Speed7);
        desk.Service.OnPcEvent(PcEvent.Sleep);
        desk.Service.OnPcEvent(PcEvent.Wake);
        await Wait.Until(() => rig.Fan.AllOrders.Length == 1);
        rig.Time.Advance(TimeSpan.FromMinutes(1));
        desk.Service.OnPcEvent(PcEvent.Wake);       // "the user is here", a minute later
        await Wait.Settle();
        Assert.Equal([$"2:{Speed7Order}"], rig.Fan.AllOrders);
        Assert.Equal(2, rig.Fan.Connections);
    }

    [Fact]
    public async Task Locking_the_PC_cancels_an_unlock_that_still_waits_for_the_fan()
    {
        await using var rig = new Rig();
        var desk = new Desk(rig);
        desk.Event(PcEvent.Unlock, Speed7);
        desk.Service.OnPcEvent(PcEvent.Unlock);
        desk.Service.OnPcEvent(PcEvent.Lock);
        await rig.ReadyAsync();
        await Wait.Settle();
        Assert.Empty(rig.Fan.AllOrders);
    }

    [Fact]
    public async Task Going_to_sleep_waits_a_second_and_a_half_at_most_and_tells_every_fan()
    {
        await using var silent = await new Rig().ReadyAsync();
        await using var other = await new Rig("XX1-EU-TEST9999").ReadyAsync();
        silent.Fan.Obeys = false;
        var desk = new Desk(silent, other);
        desk.Event(PcEvent.Sleep, new FanAction { Power = false });

        var clock = Stopwatch.StartNew();
        desk.Service.OnPcEvent(PcEvent.Sleep);
        Assert.InRange(clock.Elapsed.TotalSeconds, 1.3, 1.9);
        Assert.Equal(["1:fpwr=OFF"], silent.Fan.AllOrders);
        Assert.Equal(["1:fpwr=OFF"], other.Fan.AllOrders);
    }

    [Fact]
    public async Task Shutting_down_does_not_wait_longer_than_the_fan_needs()
    {
        await using var rig = await new Rig().ReadyAsync();
        var desk = new Desk(rig);
        desk.Event(PcEvent.Shutdown, new FanAction { Power = false });
        var clock = Stopwatch.StartNew();
        desk.Service.OnPcEvent(PcEvent.Shutdown);
        Assert.True(clock.Elapsed.TotalSeconds < 1);
        Assert.Equal("OFF", rig.Fan.State["fpwr"]);
        Assert.Contains("Activity_PcEvent[", Assert.Single(desk.Notes));
    }

    [Theory]
    [InlineData(0x16, 1, 0, PcEvent.Shutdown)]
    [InlineData(0x16, 1, unchecked((int)0x80000000), PcEvent.Shutdown)]     // signing out
    [InlineData(0x16, 1, 0x40000000, PcEvent.Shutdown)]                     // forced
    [InlineData(0x16, 1, 1, null)]                                          // an installer closes the app
    [InlineData(0x16, 1, 0x40000001, null)]
    [InlineData(0x16, 0, 0, null)]                                          // the shutdown was called off
    [InlineData(0x218, 4, 0, PcEvent.Sleep)]
    [InlineData(0x218, 7, 0, PcEvent.Wake)]
    [InlineData(0x218, 0x12, 0, PcEvent.Wake)]
    [InlineData(0x218, 0xA, 0, null)]
    [InlineData(0x2B1, 7, 0, PcEvent.Lock)]
    [InlineData(0x2B1, 8, 0, PcEvent.Unlock)]
    public void Window_messages_stand_for_these_events(uint message, int wParam, int lParam, PcEvent? expected) =>
        Assert.Equal(expected, PcEventMessages.Read(message, (nuint)wParam, lParam));
}
