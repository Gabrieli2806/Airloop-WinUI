using Microsoft.UI.Xaml.Automation;
using Windows.ApplicationModel;

namespace DysonControl.Windows.Views;

/// <summary>What the fans do when the PC starts, shuts down, sleeps, wakes, locks or unlocks.</summary>
public sealed partial class PcEventsPage : Page
{
    private static readonly PcEvent[] Events =
        [PcEvent.Startup, PcEvent.Shutdown, PcEvent.Sleep, PcEvent.Wake, PcEvent.Lock, PcEvent.Unlock];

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
        try
        {
            var task = await StartupTask.GetAsync("DysonControlStartup");
            StartupBar.IsOpen = task.State is not (StartupTaskState.Enabled or StartupTaskState.EnabledByPolicy);
        }
        catch
        {
            StartupBar.IsOpen = false;
        }
    }

    private async void EnableStartup_Click(object sender, RoutedEventArgs e)
    {
        if (await ThemeService.Instance.SetStartWithWindowsAsync(true))
        {
            SettingsService.Instance.Settings.StartWithWindows = true;
            SettingsService.Instance.Save();
        }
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

            var edit = RuleRows.IconButton("", $"Change what happens {AutomationService.Label(e).ToLowerInvariant()}");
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
            body.Children.Add(RuleRows.Caption("Windows gives apps a few seconds here, which is plenty for one command."));

        var dialog = new ContentDialog
        {
            Title = AutomationService.Label(rule.Event),
            Content = body,
            PrimaryButtonText = "Save",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            return;

        rule.DeviceSerial = FanActionEditor.SerialOf(device);
        rule.Action = editor.Read();
        rule.Enabled = true;        // editing a rule means wanting it
        SettingsService.Instance.Save();
        BuildPcEvents();
    }

}
