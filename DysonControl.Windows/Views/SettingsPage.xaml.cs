using Microsoft.UI.Xaml.Automation;

namespace DysonControl.Windows.Views;

public sealed partial class SettingsPage : Page
{
    /// <summary>The id of the startup task in Package.appxmanifest.</summary>
    private const string StartupTaskId = "DysonControlStartup";

    public SettingsPage()
    {
        InitializeComponent();
        var settings = SettingsService.Instance.Settings;

        Appearance.Changed += (theme, backdrop) =>
        {
            settings.ThemeMode = theme.ToString();
            settings.BackdropType = backdrop.ToString();
            SettingsService.Instance.Save();
        };

        TrayToggle.IsOn = settings.MinimizeToTray;

        // The cards are XAML, so the library does not name their toggles for screen readers.
        AutomationProperties.SetName(StartupToggle, Loc.Get("Settings_StartWithWindows.Text"));
        AutomationProperties.SetName(TrayToggle, Loc.Get("Settings_KeepRunningWhenClosed.Text"));

        // The real state lives in Windows (the user can turn the task off in Task Manager), not in settings.json.
        _ = StartupTaskHelper.BindAsync(StartupToggle, StartupTaskId, text =>
        {
            StartupNotice.Message = text ?? "";
            StartupNotice.IsOpen = text is not null;
            StartupNotice.Visibility = text is not null ? Visibility.Visible : Visibility.Collapsed;
        });

        About.Options = new AboutOptions
        {
            AppName = "Airloop",
            Tagline = Loc.Get("Settings_DysonFansAndPurifiers.Text"),
            Note = Loc.Get("Settings_AirloopIsNotAffiliated.Text"),
        };
    }

    private void Tray_Toggled(object sender, RoutedEventArgs e)
    {
        // Setting IsOn from the saved value raises Toggled too; only a real change is saved.
        if (SettingsService.Instance.Settings.MinimizeToTray == TrayToggle.IsOn) return;
        SettingsService.Instance.Settings.MinimizeToTray = TrayToggle.IsOn;
        SettingsService.Instance.Save();
    }
}
