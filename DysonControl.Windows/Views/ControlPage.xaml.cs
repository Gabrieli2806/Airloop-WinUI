using System.Globalization;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;

namespace DysonControl.Windows.Views;

/// <summary>One reading on the air-quality card.</summary>
public sealed record Metric(string Label, string Value, string Unit, string Level, Brush LevelBrush);

public sealed partial class ControlPage : Page
{
    private DysonConnection? _device;

    /// <summary>Set while the UI is being filled from device state, so toggles do not echo back as commands.</summary>
    private bool _updating;

    /// <summary>
    /// Sliders send their value a moment after the user stops moving them,
    /// however they were moved (drag, click on the track, keyboard). Until
    /// then, state updates leave the slider alone so it does not jump back.
    /// </summary>
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _speedTimer, _rangeTimer;
    private DateTime _speedEditUntil, _rangeEditUntil;

    private Microsoft.UI.Dispatching.DispatcherQueueTimer Debounce(Action send)
    {
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(450);
        timer.IsRepeating = false;
        timer.Tick += (_, _) => send();
        return timer;
    }

    public ControlPage()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            DeviceManager.Instance.DevicesChanged += OnDevicesChanged;
            DeviceManager.Instance.DeviceUpdated += OnDeviceUpdated;
            OnDevicesChanged();
        };
        Unloaded += (_, _) =>
        {
            DeviceManager.Instance.DevicesChanged -= OnDevicesChanged;
            DeviceManager.Instance.DeviceUpdated -= OnDeviceUpdated;
        };
    }

    private void OnDevicesChanged() => UiThread.Post(() =>
    {
        var all = DeviceManager.Instance.Connections;
        _device = DeviceManager.Instance.Selected;

        _updating = true;
        DevicePicker.ItemsSource = all.Select(c => c.Device).ToList();
        DevicePicker.SelectedItem = _device?.Device;
        DevicePicker.Visibility = all.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        _updating = false;

        EmptyCard.Visibility = _device is null ? Visibility.Visible : Visibility.Collapsed;
        DevicePanel.Visibility = _device is null ? Visibility.Collapsed : Visibility.Visible;
        if (_device is null)
        {
            DeviceNameText.Text = "Control";
            DeviceModelText.Text = "Your Dyson, from the PC";
            return;
        }

        var product = _device.Product;
        DeviceNameText.Text = _device.Device.Name;
        DeviceModelText.Text = product.Name;
        HeatTabItem.Visibility = product.HasHeat ? Visibility.Visible : Visibility.Collapsed;
        HumidifyTabItem.Visibility = product.HasHumidifier ? Visibility.Visible : Visibility.Collapsed;
        if (Tabs.SelectedItem is not { Visibility: Visibility.Visible })
            Tabs.SelectedItem = AirflowTabItem;
        ShowTab();
        DirectionRow.Visibility = product.HasAirflowDirection ? Visibility.Visible : Visibility.Collapsed;
        OscillationPanel.Visibility = product.HasOscillationAngles ? Visibility.Visible : Visibility.Collapsed;
        Render();
    });

    private void OnDeviceUpdated(DysonConnection connection)
    {
        if (connection == _device)
            UiThread.Post(Render);
    }

    private void Render()
    {
        if (_device is null) return;
        var s = _device.State;
        var connected = _device.Status == ConnectionStatus.Connected;

        _updating = true;
        try
        {
            RenderStatus(connected);

            PowerToggle.IsOn = s.IsOn;
            PowerTitle.Text = !connected && !s.HasState ? "Not connected"
                : !s.IsOn ? "Off"
                : s.IsAuto ? "On · Auto"
                : s.Speed is int sp ? $"On · Speed {sp}" : "On";
            FanGlyph.Foreground = s.IsOn
                ? (Brush)Application.Current.Resources["AccentTextFillColorPrimaryBrush"]
                : (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];

            AutoToggle.IsOn = s.IsAuto;
            if (s.Speed is int speed && DateTime.UtcNow > _speedEditUntil)
                SpeedSlider.Value = speed;
            SpeedValue.Text = s.IsAuto ? "Auto" : s.Speed?.ToString(CultureInfo.CurrentCulture) ?? "–";

            OscillationToggle.IsOn = s.IsOscillating;
            RenderOscillation(s);

            DirectionToggle.IsOn = s.IsFrontAirflow;
            NightToggle.IsOn = s.IsNightMode;
            MonitoringToggle.IsOn = s.IsContinuousMonitoring;

            var sleep = s.SleepTimerMinutes;
            SleepDesc.Text = sleep is int m ? $"Turns off in {FormatMinutes(m)}" : "Turn off after a while";
            // The device counts down, so only "off" is matched exactly; a
            // running timer keeps whatever was last picked.
            if (sleep is null)
                SelectByTag(SleepCombo, 0);

            if (_device.Product.HasHeat)
            {
                HeatToggle.IsOn = s.IsHeating;
                if (s.HeatTargetCelsius is double t)
                    HeatTarget.Value = Math.Round(t);
            }

            if (_device.Product.HasHumidifier)
            {
                HumidifyToggle.IsOn = s.IsHumidifying;
                HumidityAutoToggle.IsOn = s.IsHumidityAuto;
                SelectByTag(HumidityTargetCombo, s.HumidityTarget);
            }

            var filter = s.HepaFilterPercent is int hepa ? $"Filter {hepa}%"
                : s.FilterHoursLeft is int hours ? $"Filter {hours} h left" : null;
            FilterChip.Text = filter ?? "";
            FilterChipBorder.Visibility = filter is null ? Visibility.Collapsed : Visibility.Visible;

            RenderMetrics(s);

            // Controls stay visible but inert while there is no session.
            foreach (var control in new Control[] { PowerToggle, AutoToggle, SpeedSlider, OscillationToggle, CenterSlider, WidthSlider,
                         DirectionToggle, NightToggle, SleepCombo, MonitoringToggle, HeatToggle, HeatTarget,
                         HumidifyToggle, HumidityAutoToggle, HumidityTargetCombo })
                control.IsEnabled = connected;
            SpeedSlider.IsEnabled = connected && !s.IsAuto;
            foreach (var preset in PresetButtons.Children.OfType<ToggleButton>())
                preset.IsEnabled = connected;
        }
        finally
        {
            _updating = false;
        }
    }

    private void RenderStatus(bool connected)
    {
        var device = _device!;
        StatusChip.Text = device.Status switch
        {
            ConnectionStatus.Connected => "Connected",
            ConnectionStatus.Searching => "Searching",
            ConnectionStatus.Connecting => "Connecting",
            ConnectionStatus.AuthFailed => "Sign-in needed",
            ConnectionStatus.NoCredentials => "No credentials",
            ConnectionStatus.Unreachable => "Offline",
            _ => "Disconnected",
        };
        StatusDot.Fill = (Brush)Application.Current.Resources[device.Status switch
        {
            ConnectionStatus.Connected => "SystemFillColorSuccessBrush",
            ConnectionStatus.AuthFailed or ConnectionStatus.NoCredentials or ConnectionStatus.Unreachable => "SystemFillColorCriticalBrush",
            _ => "SystemFillColorCautionBrush",
        }];
        HostChip.Text = device.IsCloud && device.Status == ConnectionStatus.Connected ? "Via Dyson cloud"
            : string.IsNullOrEmpty(device.Device.Host) ? device.Device.Serial : device.Device.Host;

        var problem = device.Status is ConnectionStatus.AuthFailed or ConnectionStatus.NoCredentials or ConnectionStatus.Unreachable;
        StatusBar.IsOpen = problem;
        if (problem)
        {
            StatusBar.Severity = device.Status == ConnectionStatus.Unreachable ? InfoBarSeverity.Warning : InfoBarSeverity.Error;
            StatusBar.Title = device.Status == ConnectionStatus.Unreachable ? "Can't reach the device" : "The device needs new credentials";
            StatusBar.Message = (device.StatusDetail ?? "") + (device.Status == ConnectionStatus.Unreachable ? " Retrying automatically." : "");
        }
    }

    private void RenderMetrics(DeviceState s)
    {
        var metrics = new List<Metric>();
        var product = _device!.Product;

        if (product.Family == DysonFamily.Link)
        {
            if (s.Dust is int dust) metrics.Add(Make("Dust", dust.ToString(CultureInfo.CurrentCulture), "/10", Grade(dust, 3, 6, 8)));
            if (s.Voc is double vocLink) metrics.Add(Make("VOC", vocLink.ToString("0", CultureInfo.CurrentCulture), "/10", Grade(vocLink, 3, 6, 8)));
        }
        else
        {
            if (s.Pm25 is int pm25) metrics.Add(Make("PM2.5", pm25.ToString(CultureInfo.CurrentCulture), "µg/m³", Grade(pm25, 35, 53, 70)));
            if (s.Pm10 is int pm10) metrics.Add(Make("PM10", pm10.ToString(CultureInfo.CurrentCulture), "µg/m³", Grade(pm10, 50, 75, 100)));
            if (s.Voc is double voc) metrics.Add(Make("VOC", voc.ToString("0.#", CultureInfo.CurrentCulture), "index", Grade(voc, 3, 6, 8)));
            if (product.HasNo2 && s.No2 is double no2) metrics.Add(Make("NO₂", no2.ToString("0.#", CultureInfo.CurrentCulture), "index", Grade(no2, 3, 6, 8)));
            if (product.HasFormaldehyde && s.Formaldehyde is double hcho)
                metrics.Add(Make("Formaldehyde", hcho.ToString("0.000", CultureInfo.CurrentCulture), "mg/m³", Grade(hcho, 0.099, 0.299, 0.499)));
        }

        if (s.TemperatureCelsius is double temp) metrics.Add(Make("Temperature", temp.ToString("0.0", CultureInfo.CurrentCulture), "°C", -1));
        if (s.Humidity is int hum) metrics.Add(Make("Humidity", hum.ToString(CultureInfo.CurrentCulture), "%", -1));

        MetricsRepeater.ItemsSource = metrics;

        var worst = metrics.Count == 0 ? -1 : WorstGrade;
        AirSummary.Text = metrics.Count == 0
            ? (s.IsContinuousMonitoring || s.IsOn ? "Waiting for sensor data…" : "Sensors are off. Turn on the fan or continuous monitoring.")
            : worst switch
            {
                0 => "Air quality is good",
                1 => "Air quality is fair",
                2 => "Air quality is poor",
                3 => "Air quality is very poor",
                _ => "Room conditions",
            };
        SensorsUpdated.Text = s.LastSensorsAt is { } at ? $"Updated {at:t}" : "";
        WorstGrade = -1;
    }

    private int WorstGrade { get; set; } = -1;

    private Metric Make(string label, string value, string unit, int grade)
    {
        WorstGrade = Math.Max(WorstGrade, grade);
        var (text, key) = grade switch
        {
            0 => ("Good", "SystemFillColorSuccessBrush"),
            1 => ("Fair", "SystemFillColorCautionBrush"),
            2 => ("Poor", "SystemFillColorCriticalBrush"),
            3 => ("Very poor", "SystemFillColorCriticalBrush"),
            _ => ("", "TextFillColorSecondaryBrush"),
        };
        return new Metric(label, value, unit, text, (Brush)Application.Current.Resources[key]);
    }

    /// <summary>Dyson app bands: up to good, fair, poor, then very poor.</summary>
    private static int Grade(double value, double good, double fair, double poor) =>
        value <= good ? 0 : value <= fair ? 1 : value <= poor ? 2 : 3;

    // ------------------------------------------------------------ commands

    private async void Send(Func<DysonConnection, Task<bool>> command)
    {
        if (_updating || _device is null) return;
        if (!await command(_device))
            UiThread.Post(Render);      // put the control back to the real state
    }

    private void PowerToggle_Toggled(object sender, RoutedEventArgs e) => Send(d => d.SetPowerAsync(PowerToggle.IsOn));
    private void AutoToggle_Toggled(object sender, RoutedEventArgs e) => Send(d => d.SetAutoAsync(AutoToggle.IsOn));
    private void OscillationToggle_Toggled(object sender, RoutedEventArgs e) => Send(d => d.SetOscillationAsync(OscillationToggle.IsOn));
    private void DirectionToggle_Toggled(object sender, RoutedEventArgs e) => Send(d => d.SetFrontAirflowAsync(DirectionToggle.IsOn));
    private void NightToggle_Toggled(object sender, RoutedEventArgs e) => Send(d => d.SetNightModeAsync(NightToggle.IsOn));
    private void MonitoringToggle_Toggled(object sender, RoutedEventArgs e) => Send(d => d.SetContinuousMonitoringAsync(MonitoringToggle.IsOn));
    private void HeatToggle_Toggled(object sender, RoutedEventArgs e) => Send(d => d.SetHeatAsync(HeatToggle.IsOn));
    private void HumidifyToggle_Toggled(object sender, RoutedEventArgs e) => Send(d => d.SetHumidifierAsync(HumidifyToggle.IsOn));
    private void HumidityAutoToggle_Toggled(object sender, RoutedEventArgs e) => Send(d => d.SetHumidityAutoAsync(HumidityAutoToggle.IsOn));

    private void SpeedSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_updating || SpeedValue is null) return;
        SpeedValue.Text = ((int)e.NewValue).ToString(CultureInfo.CurrentCulture);
        _speedEditUntil = DateTime.UtcNow.AddSeconds(2);
        _speedTimer ??= Debounce(SendSpeed);
        _speedTimer.Stop();
        _speedTimer.Start();
    }

    private void SendSpeed()
    {
        _speedEditUntil = DateTime.UtcNow.AddSeconds(1.5);
        var speed = (int)SpeedSlider.Value;
        if (_device?.State.Speed == speed && !_device.State.IsAuto) return;
        SpeedValue.Text = speed.ToString(CultureInfo.CurrentCulture);
        Send(d => d.SetSpeedAsync(speed));
    }

    // ------------------------------------------------------------ oscillation

    /// <summary>The sweep as the device reports it, or a preset width centred ahead.</summary>
    private static (int Low, int High) RangeOf(DeviceState s)
    {
        if (s.OscillationLow is int lo && s.OscillationHigh is int hi && hi > lo)
            return (lo, hi);
        int width = s.OscillationPreset is int p and > 0 ? p : 90;
        return (Math.Max(5, 180 - width / 2), Math.Min(355, 180 + width / 2));
    }

    private void RenderOscillation(DeviceState s)
    {
        var (low, high) = RangeOf(s);
        int width = high - low, center = (low + high) / 2;

        if (DateTime.UtcNow > _rangeEditUntil)
        {
            CenterSlider.Value = center;
            WidthSlider.Value = width;
            ShowRange(low, high);
        }

        foreach (var button in PresetButtons.Children.OfType<ToggleButton>())
        {
            button.IsChecked = (string)button.Tag == "breeze"
                ? s.IsBreeze
                : !s.IsBreeze && int.TryParse((string)button.Tag, out var preset) && Math.Abs(preset - width) <= 2 && Math.Abs(center - 180) <= 3;
        }

        OscillationDesc.Text = !s.IsOscillating ? "Sweep the airflow across the room"
            : s.IsBreeze ? "Breeze: sweep and speed vary like a natural breeze"
            : $"Sweeping {width}° from {low}° to {high}°";
    }

    /// <summary>Labels and the wedge drawn on the top-down sketch; 180° points to the front.</summary>
    private void ShowRange(int low, int high)
    {
        int center = (low + high) / 2;
        CenterText.Text = Math.Abs(center - 180) <= 3 ? "ahead" : center < 180 ? $"{180 - center}° right" : $"{center - 180}° left";
        WidthText.Text = $"{high - low}°";

        const double c = 56, r = 52;
        global::Windows.Foundation.Point At(int angle)
        {
            double radians = (90 + (angle - 180)) * Math.PI / 180;
            return new(c + r * Math.Cos(radians), c + r * Math.Sin(radians));
        }

        var figure = new PathFigure { StartPoint = new(c, c), IsClosed = true };
        figure.Segments.Add(new LineSegment { Point = At(low) });
        figure.Segments.Add(new ArcSegment
        {
            Point = At(high),
            Size = new global::Windows.Foundation.Size(r, r),
            SweepDirection = SweepDirection.Clockwise,
            IsLargeArc = high - low > 180,
        });
        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);
        SweepWedge.Data = geometry;
    }

    private (int Low, int High) SliderRange()
    {
        int center = (int)CenterSlider.Value, width = (int)WidthSlider.Value;
        int low = center - width / 2, high = low + width;
        // Slide the window back inside 5°–355° rather than shrinking it.
        if (low < 5) { high += 5 - low; low = 5; }
        if (high > 355) { low -= high - 355; high = 355; }
        return (Math.Max(5, low), high);
    }

    private void Range_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        // Also raised while the XAML loads (Minimum coerces the value), before the labels exist.
        if (_updating || CenterText is null || WidthText is null || SweepWedge is null) return;
        var (low, high) = SliderRange();
        ShowRange(low, high);
        _rangeEditUntil = DateTime.UtcNow.AddSeconds(2);
        _rangeTimer ??= Debounce(SendRange);
        _rangeTimer.Stop();
        _rangeTimer.Start();
    }

    private void SendRange()
    {
        // The device echo should land before the slider listens to state again.
        _rangeEditUntil = DateTime.UtcNow.AddSeconds(1.5);
        if (_device is null) return;
        var (low, high) = SliderRange();
        var s = _device.State;
        if (s.IsOscillating && !s.IsBreeze && s.OscillationLow == low && s.OscillationHigh == high) return;
        Send(d => d.SetOscillationRangeAsync(low, high));
    }

    private void Preset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton { Tag: string tag }) return;
        if (tag == "breeze")
            Send(d => d.SetBreezeAsync());
        else if (int.TryParse(tag, out var width))
            Send(d => d.SetOscillationRangeAsync(Math.Max(5, 180 - width / 2), Math.Min(355, 180 - width / 2 + width)));
        UiThread.Post(Render);
    }

    private void SleepCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TagOf(SleepCombo) is int minutes)
            Send(d => d.SetSleepTimerAsync(minutes));
    }

    private void HumidityTarget_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TagOf(HumidityTargetCombo) is int percent)
            Send(d => d.SetHumidityTargetAsync(percent));
    }

    private void HeatTarget_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (!double.IsNaN(args.NewValue))
            Send(d => d.SetHeatTargetAsync(args.NewValue));
    }

    private void DevicePicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_updating && DevicePicker.SelectedItem is SavedDevice device)
            DeviceManager.Instance.Select(device.Serial);
    }

    private void Tabs_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args) => ShowTab();

    private void ShowTab()
    {
        var tag = (Tabs.SelectedItem?.Tag as string) ?? "airflow";
        AirflowTab.Visibility = tag == "airflow" ? Visibility.Visible : Visibility.Collapsed;
        AirQualityTab.Visibility = tag == "air" ? Visibility.Visible : Visibility.Collapsed;
        HeatSection.Visibility = tag == "heat" ? Visibility.Visible : Visibility.Collapsed;
        HumidifySection.Visibility = tag == "humidify" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void AddDevice_Click(object sender, RoutedEventArgs e) => MainPage.Current?.SelectNavTag("devices");

    // ------------------------------------------------------------ helpers

    private static int? TagOf(ComboBox combo) =>
        combo.SelectedItem is ComboBoxItem { Tag: string tag } && int.TryParse(tag, out var value) ? value : null;

    private static void SelectByTag(ComboBox combo, int? value)
    {
        if (value is null) return;
        combo.SelectedItem = combo.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(i => i.Tag is string tag && tag == value.Value.ToString(CultureInfo.InvariantCulture));
    }

    private static int Nearest(int value, params int[] options) => options.MinBy(o => Math.Abs(o - value));

    private static string FormatMinutes(int minutes) =>
        minutes >= 60 ? $"{minutes / 60} h {minutes % 60:00} min" : $"{minutes} min";
}
