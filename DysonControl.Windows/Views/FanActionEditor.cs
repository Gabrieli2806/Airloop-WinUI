namespace DysonControl.Windows.Views;

/// <summary>
/// The controls that describe a <see cref="FanAction"/>: one combo per
/// setting, each starting at "Leave as is". Used by the app rule and PC
/// event dialogs so both read the same.
/// </summary>
public sealed class FanActionEditor
{
    private readonly ComboBox _power = Combo("Power", "Leave as is", "Turn on", "Turn off");
    private readonly ComboBox _speed = Combo("Speed", ["Leave as is", "Auto", .. Enumerable.Range(1, 10).Select(i => i.ToString())]);
    private readonly ComboBox _oscillation = Combo("Oscillation", "Leave as is", "On", "Off");
    private readonly ComboBox _angle = Combo("Sweep", "Keep", "45°", "90°", "180°", "350°");
    private readonly ComboBox _night = Combo("Night mode", "Leave as is", "On", "Off");
    private readonly ComboBox _front = Combo("Airflow", "Leave as is", "Front", "Back (no breeze)");
    private static readonly int[] Angles = [45, 90, 180, 350];

    public FrameworkElement View { get; }

    public FanActionEditor(FanAction action, bool allowTurnOff = true)
    {
        if (!allowTurnOff) _power.Items.RemoveAt(2);

        _power.SelectedIndex = action.Power switch { true => 1, false when allowTurnOff => 2, _ => 0 };
        _speed.SelectedIndex = action.Speed switch { null => 0, 0 => 1, int s => Math.Clamp(s, 1, 10) + 1 };
        _oscillation.SelectedIndex = action.Oscillation switch { true => 1, false => 2, _ => 0 };
        _angle.SelectedIndex = action.OscillationAngle is int a && Array.IndexOf(Angles, a) is int i and >= 0 ? i + 1 : 0;
        _night.SelectedIndex = action.NightMode switch { true => 1, false => 2, _ => 0 };
        _front.SelectedIndex = action.FrontAirflow switch { true => 1, false => 2, _ => 0 };

        var grid = new Grid { ColumnSpacing = 12, RowSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        for (int r = 0; r < 3; r++) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Place(grid, _power, 0, 0);
        Place(grid, _speed, 0, 1);
        Place(grid, _oscillation, 1, 0);
        Place(grid, _angle, 1, 1);
        Place(grid, _night, 2, 0);
        Place(grid, _front, 2, 1);
        View = grid;

        _power.SelectionChanged += (_, _) => UpdateEnabled();
        _oscillation.SelectionChanged += (_, _) => UpdateEnabled();
        UpdateEnabled();
    }

    public FanAction Read()
    {
        if (_power.SelectedIndex == 2)
            return new FanAction { Power = false };

        return new FanAction
        {
            Power = _power.SelectedIndex == 1 ? true : null,
            Speed = _speed.SelectedIndex switch { 0 => null, 1 => 0, int i => i - 1 },
            Oscillation = _oscillation.SelectedIndex switch { 1 => true, 2 => false, _ => null },
            OscillationAngle = _oscillation.SelectedIndex == 1 && _angle.SelectedIndex > 0 ? Angles[_angle.SelectedIndex - 1] : null,
            NightMode = _night.SelectedIndex switch { 1 => true, 2 => false, _ => null },
            FrontAirflow = _front.SelectedIndex switch { 1 => true, 2 => false, _ => null },
        };
    }

    /// <summary>"Turn off" says everything, so the rest goes quiet.</summary>
    private void UpdateEnabled()
    {
        bool off = _power.SelectedIndex == 2;
        _speed.IsEnabled = _oscillation.IsEnabled = _night.IsEnabled = _front.IsEnabled = !off;
        _angle.IsEnabled = !off && _oscillation.SelectedIndex == 1;
    }

    private static void Place(Grid grid, FrameworkElement element, int row, int column)
    {
        Grid.SetRow(element, row);
        Grid.SetColumn(element, column);
        grid.Children.Add(element);
    }

    private static ComboBox Combo(string header, params string[] items)
    {
        var combo = new ComboBox { Header = header, HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var item in items) combo.Items.Add(item);
        return combo;
    }

    /// <summary>A device picker with "All devices" first; null means all.</summary>
    public static ComboBox DevicePicker(string? selectedSerial)
    {
        var combo = new ComboBox { Header = "Device", HorizontalAlignment = HorizontalAlignment.Stretch };
        combo.Items.Add(new ComboBoxItem { Content = "All devices", Tag = null });
        foreach (var device in SettingsService.Instance.Settings.Devices)
            combo.Items.Add(new ComboBoxItem { Content = device.Name, Tag = device.Serial });
        combo.SelectedItem = combo.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string?)i.Tag == selectedSerial) ?? combo.Items[0];
        return combo;
    }

    public static string? SerialOf(ComboBox picker) => (picker.SelectedItem as ComboBoxItem)?.Tag as string;
}
