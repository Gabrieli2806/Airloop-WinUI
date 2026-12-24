using Windows.Graphics;

namespace DysonControl.Windows.Views;

/// <summary>
/// The notification-area menu, a small WinUI window: acrylic, rounded, borderless, placed by the tray and
/// closed when it loses focus (the window chrome is the library's <see cref="PopupChrome"/>). It controls
/// the selected fan directly.
/// </summary>
public sealed partial class TrayMenuWindow : Window
{
    private const double MenuWidth = 300;

    private DysonConnection? _fan;
    private bool _updating;

    public TrayMenuWindow()
    {
        InitializeComponent();
        Title = Loc.Get("Tray_MenuTitle");

        // Borderless, always on top, acrylic, rounded, themed like the main window, closes when it loses focus.
        PopupChrome.Configure(this);
        Root.Width = MenuWidth;

        DeviceManager.Instance.DeviceUpdated += OnDeviceUpdated;
        Closed += (_, _) =>
        {
            DeviceManager.Instance.DeviceUpdated -= OnDeviceUpdated;
            _speed.Flush();     // the menu closes as soon as it loses focus, which can be right after a change
        };

        _fan = DeviceManager.Instance.Selected;
        Render();
    }

    public void ShowNear(PointInt32 cursor) => PopupChrome.ShowNear(this, Root, MenuWidth, cursor);

    private void OnDeviceUpdated(DysonConnection c)
    {
        UiThread.Post(Render);      // any fan: one of the others may need a sign-in
    }

    private void Render()
    {
        _updating = true;
        try
        {
            var paused = SettingsService.Instance.Settings.Automation.Paused;
            AutomationsText.Text = paused ? Loc.Get("Tray_Resume") : Loc.Get("Tray_Pause");
            AutomationsState.Text = paused ? Loc.Get("Tray_Paused") : RulesText(SettingsService.Instance.Settings.Automation.AppRules.Count(r => r.Enabled));

            SignInItem.Visibility = DeviceManager.Instance.NeedsSignIn ? Visibility.Visible : Visibility.Collapsed;

            if (_fan is null)
            {
                DeviceName.Text = Loc.Get("Tray_NoDevice");
                PowerToggle.Visibility = SpeedRow.Visibility = OscillationItem.Visibility = NightItem.Visibility = Visibility.Collapsed;
                StatusText.Text = Loc.Get("Tray_AddOne");
                StatusDot.Fill = Ui.Brush("SystemFillColorCautionBrush");
                AirChip.Visibility = Visibility.Collapsed;
                return;
            }

            // What the fan last said is only shown while it still answers.
            bool connected = _fan.IsReady;
            var s = connected ? _fan.State : new DeviceState(_fan.State.Family);
            DeviceName.Text = _fan.Device.Name;
            StatusText.Text = connected ? (_fan.IsCloud ? Loc.Get("Tray_ConnectedCloud") : Loc.Get("Common_Connected")) : _fan.Status switch
            {
                ConnectionStatus.Connected or ConnectionStatus.Searching or ConnectionStatus.Connecting => Loc.Get("Common_Connecting"),
                ConnectionStatus.NotResponding => Loc.Get("Common_NotResponding"),
                ConnectionStatus.AuthFailed => Loc.Get("Control_StatusAuthFailed"),
                ConnectionStatus.NoCredentials => Loc.Get("Control_StatusNoCredentials"),
                _ => Loc.Get("Common_Offline"),
            };
            StatusDot.Fill = Ui.Brush(connected ? "SystemFillColorSuccessBrush"
                : _fan.Status is ConnectionStatus.Connected or ConnectionStatus.Searching or ConnectionStatus.Connecting ? "SystemFillColorCautionBrush"
                : "SystemFillColorCriticalBrush");

            var air = s.Pm25 is int pm ? $"PM2.5 {pm}" : null;
            if (s.TemperatureCelsius is double t) air = air is null ? $"{t:0.#} °C" : $"{air} · {t:0.#} °C";
            AirText.Text = air ?? "";
            AirChip.Visibility = air is null ? Visibility.Collapsed : Visibility.Visible;

            PowerToggle.IsOn = s.IsOn;
            AutoButton.IsChecked = s.IsAuto;
            if (s.Speed is int speed && DateTime.UtcNow > _speedEditUntil) SpeedSlider.Value = speed;
            OscillationState.Text = s.IsOscillating ? Loc.Get("Common_On") : Loc.Get("Common_Off");
            NightState.Text = s.IsNightMode ? Loc.Get("Common_On") : Loc.Get("Common_Off");

            foreach (var control in new Control[] { PowerToggle, SpeedSlider, AutoButton, OscillationItem, NightItem })
                control.IsEnabled = connected;
        }
        finally
        {
            _updating = false;

            // Rows come and go with the device: the window follows the content, or the bottom rows are cut.
            PopupChrome.Relayout(this, Root, MenuWidth);
        }
    }

    private static string RulesText(int count) => count == 1 ? Loc.Get("Tray_RulesOne") : Loc.GetFormat("Tray_Rules", count);

    // ------------------------------------------------------------ actions

    private void Send(Func<DysonConnection, Task<bool>> command)
    {
        if (_updating || _fan is null) return;
        _ = command(_fan);
    }

    private void Power_Toggled(object sender, RoutedEventArgs e) => Send(f => f.SetPowerAsync(PowerToggle.IsOn));
    private void Auto_Click(object sender, RoutedEventArgs e) => Send(f => f.SetAutoAsync(AutoButton.IsChecked == true));
    private void Oscillation_Click(object sender, RoutedEventArgs e) => Send(f => f.SetOscillationAsync(!f.State.IsOscillating));
    private void Night_Click(object sender, RoutedEventArgs e) => Send(f => f.SetNightModeAsync(!f.State.IsNightMode));

    private readonly DelayedSend _speed = new(TimeSpan.FromMilliseconds(400), TimeProvider.System);
    private DateTime _speedEditUntil;

    /// <summary>Sent shortly after the slider stops moving, whether dragged, clicked or keyed.</summary>
    private void Speed_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (_updating || _fan is not { } fan) return;
        _speedEditUntil = DateTime.UtcNow.AddSeconds(2);
        var speed = (int)e.NewValue;
        _speed.Set(() =>
        {
            if (fan.State.Speed != speed || fan.State.IsAuto)
                _ = fan.SetSpeedAsync(speed);
        });
    }

    private async void Automations_Click(object sender, RoutedEventArgs e)
    {
        await AutomationService.Instance.SetPausedAsync(!SettingsService.Instance.Settings.Automation.Paused);
        Render();
    }

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        Close();
        App.MainWindow.BringToFront();
    }

    private void SignIn_Click(object sender, RoutedEventArgs e)
    {
        Close();
        App.ShowDevices();
    }

    private void Exit_Click(object sender, RoutedEventArgs e)
    {
        _speed.Flush();     // before the connections close
        Close();
        _ = App.Closing.ExitAsync();
    }
}
