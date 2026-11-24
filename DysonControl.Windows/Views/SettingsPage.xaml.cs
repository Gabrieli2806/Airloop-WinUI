using Windows.ApplicationModel;

namespace DysonControl.Windows.Views;

public sealed partial class SettingsPage : Page
{
    private bool _loading = true;

    public SettingsPage()
    {
        InitializeComponent();
        var settings = SettingsService.Instance.Settings;
        Select(ThemeCombo, settings.ThemeMode);
        Select(BackdropCombo, settings.BackdropType);
        TrayToggle.IsOn = settings.MinimizeToTray;
        StartupToggle.IsOn = settings.StartWithWindows;

        try
        {
            var v = Package.Current.Id.Version;
            VersionText.Text = $"Version {v.Major}.{v.Minor}.{v.Build}.{v.Revision}";
        }
        catch
        {
        }

        Loaded += async (_, _) =>
        {
            // Windows may have turned the startup task off from Task Manager.
            try
            {
                var task = await StartupTask.GetAsync("DysonControlStartup");
                StartupToggle.IsOn = task.State is StartupTaskState.Enabled or StartupTaskState.EnabledByPolicy;
            }
            catch
            {
            }
            _loading = false;
        };
    }

    private static void Select(ComboBox combo, string tag) =>
        combo.SelectedItem = combo.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == tag) ?? combo.Items[0];

    private void Theme_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ThemeCombo.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        SettingsService.Instance.Settings.ThemeMode = tag;
        SettingsService.Instance.Save();
        ThemeService.Instance.ApplyTheme(tag);
    }

    private void Backdrop_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (BackdropCombo.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        SettingsService.Instance.Settings.BackdropType = tag;
        SettingsService.Instance.Save();
        ThemeService.Instance.ApplyBackdrop(tag);
    }

    private void Tray_Toggled(object sender, RoutedEventArgs e)
    {
        SettingsService.Instance.Settings.MinimizeToTray = TrayToggle.IsOn;
        SettingsService.Instance.Save();
    }

    private async void Startup_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var wanted = StartupToggle.IsOn;
        var ok = await ThemeService.Instance.SetStartWithWindowsAsync(wanted);
        SettingsService.Instance.Settings.StartWithWindows = ok ? wanted : !wanted;
        SettingsService.Instance.Save();
        if (!ok)
        {
            _loading = true;
            StartupToggle.IsOn = !wanted;
            _loading = false;
        }
    }
}
