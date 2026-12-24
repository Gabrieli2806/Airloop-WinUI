using Microsoft.UI.Xaml.Automation;

namespace DysonControl.Windows.Views;

/// <summary>What the fans do when the PC starts, shuts down, sleeps, wakes, locks or unlocks.</summary>
public sealed partial class PcEventsPage : Page
{
    private static readonly PcEvent[] Events =
        [PcEvent.Startup, PcEvent.Shutdown, PcEvent.Sleep, PcEvent.Wake, PcEvent.Lock, PcEvent.Unlock];

    /// <summary>The id of the startup task in Package.appxmanifest.</summary>
    private const string StartupTaskId = "DysonControlStartup";

    private static AutomationSettings Auto => SettingsService.Instance.Settings.Automation;

    public PcEventsPage()
    {
        InitializeComponent();
        PausedBar.IsOpen = Auto.Paused;
        BuildPcEvents();
        Loaded += async (_, _) => await CheckStartupAsync();
    }

    private async Task CheckStartupAsync()
    {
        // The bar is for a task that is off. When there is no task at all (an unpackaged run) it stays closed.
        var state = await StartupTaskHelper.GetStateAsync(StartupTaskId);
        StartupBar.IsOpen = state != StartupState.Unavailable && !StartupTaskHelper.IsOn(state);
    }

    private async void EnableStartup_Click(object sender, RoutedEventArgs e)
    {
        await StartupTaskHelper.SetEnabledAsync(StartupTaskId, true);
        await CheckStartupAsync();
    }

    private async void Resume_Click(object sender, RoutedEventArgs e)
    {
        await AutomationService.Instance.SetPausedAsync(false);
        PausedBar.IsOpen = false;
    }


    private void BuildPcEvents()
    {
        PcEventList.Children.Clear();
        foreach (var e in Events)
        {
            var rule = Auto.For(e);

            var info = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            info.Children.Add(new TextBlock { Text = AutomationService.Label(e), Style = RuleRows.Res<Style>("BodyStrongTextBlockStyle") });
            info.Children.Add(RuleRows.Caption($"{rule.Action.Describe()} · {RuleRows.DeviceText(rule.DeviceSerial)}"));

            var toggle = new ToggleSwitch { IsOn = rule.Enabled, OnContent = "", OffContent = "", MinWidth = 0, VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetName(toggle, AutomationService.Label(e));
            toggle.Toggled += (_, _) =>
            {
                rule.Enabled = toggle.IsOn;
                SettingsService.Instance.Save();
            };

            var edit = RuleRows.IconButton("\uE70F", Loc.GetFormat("PcEvents_ChangeWhat", AutomationService.Label(e).ToLowerInvariant()));
            edit.Click += (_, _) => _ = EditPcEventAsync(rule);

            RuleRows.Row(PcEventList, new FontIcon { Glyph = RuleRows.Glyph(e), FontSize = 20, VerticalAlignment = VerticalAlignment.Center }, info, toggle, edit, null);
        }
    }

    private async Task EditPcEventAsync(PcEventRule rule)
    {
        var device = FanActionEditor.DevicePicker(rule.DeviceSerial);
        var editor = new FanActionEditor(rule.Action);
        var body = new StackPanel { Spacing = 14, MinWidth = 420 };
        body.Children.Add(device);
        body.Children.Add(editor.View);
        if (rule.Event is PcEvent.Shutdown or PcEvent.Sleep)
            body.Children.Add(RuleRows.Caption(Loc.Get("PcEvents_FewSeconds")));

        var dialog = new ContentDialog
        {
            Title = AutomationService.Label(rule.Event),
            Content = body,
            PrimaryButtonText = Loc.Get("Common_Save"),
            CloseButtonText = Loc.Get("Common_Cancel"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        if (await Dialogs.ShowAsync(dialog) != ContentDialogResult.Primary)
            return;

        rule.DeviceSerial = FanActionEditor.SerialOf(device);
        rule.Action = editor.Read();
        rule.Enabled = true;        // editing a rule means wanting it
        SettingsService.Instance.Save();
        BuildPcEvents();
    }

}
