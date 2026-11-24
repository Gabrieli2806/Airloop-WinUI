using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml.Input;
using Windows.Graphics;
using WinRT;
using WinRT.Interop;

namespace DysonControl.Windows.Views;

/// <summary>
/// The notification-area menu, built as a small WinUI window the same way
/// as InputMapper's: acrylic, rounded, borderless, placed by the tray and
/// closed when it loses focus. It controls the selected fan directly.
/// </summary>
public sealed partial class TrayMenuWindow : Window
{
    private const double MenuWidth = 300;
    private const int EdgeGap = 8;

    private readonly IntPtr _hwnd;
    private readonly AppWindow _appWindow;
    private DesktopAcrylicController? _acrylic;
    private SystemBackdropConfiguration? _backdropConfig;
    private DysonConnection? _fan;
    private bool _updating;

    public TrayMenuWindow()
    {
        InitializeComponent();

        _hwnd = WindowNative.GetWindowHandle(this);
        _appWindow = AppWindow.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(_hwnd));
        Title = "Airloop menu";

        if (_appWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.SetBorderAndTitleBar(false, false);
            presenter.IsAlwaysOnTop = true;
            presenter.IsResizable = false;
            presenter.IsMinimizable = false;
            presenter.IsMaximizable = false;
        }
        _appWindow.IsShownInSwitchers = false;
        Root.Width = MenuWidth;

        // The menu follows the app's theme, like the main window.
        Root.RequestedTheme = SettingsService.Instance.Settings.ThemeMode switch
        {
            "Light" => ElementTheme.Light,
            "Dark" => ElementTheme.Dark,
            _ => ElementTheme.Default,
        };

        StripWindowFrame();
        RoundCorners();
        SetUpBackdrop();

        Activated += (_, args) =>
        {
            if (args.WindowActivationState == WindowActivationState.Deactivated) Close();
        };
        DeviceManager.Instance.DeviceUpdated += OnDeviceUpdated;
        Closed += (_, _) =>
        {
            DeviceManager.Instance.DeviceUpdated -= OnDeviceUpdated;
            _acrylic?.Dispose();
            _acrylic = null;
            _backdropConfig = null;
        };

        _fan = DeviceManager.Instance.Selected;
        Render();
    }

    public void ShowNear(int cursorX, int cursorY)
    {
        Activate();
        Root.UpdateLayout();
        Root.Measure(new global::Windows.Foundation.Size(MenuWidth, double.PositiveInfinity));

        double dpi = GetDpiForWindow(_hwnd) / 96.0;
        int width = (int)Math.Ceiling(MenuWidth * dpi);
        int height = (int)Math.Ceiling(Math.Max(Root.DesiredSize.Height, 120) * dpi);
        _appWindow.Resize(new SizeInt32(width, height));

        var work = WorkArea(cursorX, cursorY);
        int x = Math.Clamp(cursorX - width / 2, work.X + EdgeGap, work.X + work.Width - width - EdgeGap);
        int y = cursorY - height - EdgeGap;
        if (y < work.Y + EdgeGap) y = Math.Min(cursorY + EdgeGap, work.Y + work.Height - height - EdgeGap);
        _appWindow.Move(new PointInt32(x, Math.Max(y, work.Y + EdgeGap)));

        SetForegroundWindow(_hwnd);
    }

    private void OnDeviceUpdated(DysonConnection c)
    {
        if (c == _fan) DispatcherQueue.TryEnqueue(Render);
    }

    private void Render()
    {
        _updating = true;
        try
        {
            var paused = SettingsService.Instance.Settings.Automation.Paused;
            AutomationsText.Text = paused ? "Resume automations" : "Pause automations";
            AutomationsState.Text = paused ? "Paused" : $"{SettingsService.Instance.Settings.Automation.AppRules.Count(r => r.Enabled)} rules";

            if (_fan is null)
            {
                DeviceName.Text = "No device yet";
                PowerToggle.Visibility = SpeedRow.Visibility = OscillationItem.Visibility = NightItem.Visibility = Visibility.Collapsed;
                StatusText.Text = "Add one in Airloop";
                StatusDot.Fill = Brush("SystemFillColorCautionBrush");
                AirChip.Visibility = Visibility.Collapsed;
                return;
            }

            var s = _fan.State;
            bool connected = _fan.Status == ConnectionStatus.Connected;
            DeviceName.Text = _fan.Device.Name;
            StatusText.Text = connected ? (_fan.IsCloud ? "Connected · cloud" : "Connected") : _fan.Status switch
            {
                ConnectionStatus.Searching or ConnectionStatus.Connecting => "Connecting",
                _ => "Offline",
            };
            StatusDot.Fill = Brush(connected ? "SystemFillColorSuccessBrush"
                : _fan.Status is ConnectionStatus.Searching or ConnectionStatus.Connecting ? "SystemFillColorCautionBrush"
                : "SystemFillColorCriticalBrush");

            var air = s.Pm25 is int pm ? $"PM2.5 {pm}" : null;
            if (s.TemperatureCelsius is double t) air = air is null ? $"{t:0.#} °C" : $"{air} · {t:0.#} °C";
            AirText.Text = air ?? "";
            AirChip.Visibility = air is null ? Visibility.Collapsed : Visibility.Visible;

            PowerToggle.IsOn = s.IsOn;
            AutoButton.IsChecked = s.IsAuto;
            if (s.Speed is int speed && DateTime.UtcNow > _speedEditUntil) SpeedSlider.Value = speed;
            OscillationState.Text = s.IsOscillating ? "On" : "Off";
            NightState.Text = s.IsNightMode ? "On" : "Off";

            foreach (var control in new Control[] { PowerToggle, SpeedSlider, AutoButton, OscillationItem, NightItem })
                control.IsEnabled = connected;
        }
        finally
        {
            _updating = false;
        }
    }

    private static Brush Brush(string key) => (Brush)Application.Current.Resources[key];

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

    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _speedTimer;
    private DateTime _speedEditUntil;

    /// <summary>Sent shortly after the slider stops moving, whether dragged, clicked or keyed.</summary>
    private void Speed_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (_updating) return;
        _speedEditUntil = DateTime.UtcNow.AddSeconds(2);
        if (_speedTimer is null)
        {
            _speedTimer = DispatcherQueue.CreateTimer();
            _speedTimer.Interval = TimeSpan.FromMilliseconds(400);
            _speedTimer.IsRepeating = false;
            _speedTimer.Tick += (_, _) => SendSpeed();
        }
        _speedTimer.Stop();
        _speedTimer.Start();
    }

    private void SendSpeed()
    {
        var speed = (int)SpeedSlider.Value;
        if (_fan is null || (_fan.State.Speed == speed && !_fan.State.IsAuto)) return;
        Send(f => f.SetSpeedAsync(speed));
    }

    private async void Automations_Click(object sender, RoutedEventArgs e)
    {
        await AutomationService.Instance.SetPausedAsync(!SettingsService.Instance.Settings.Automation.Paused);
        Render();
    }

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        Close();
        (Application.Current as App)?.ShowWindow();
    }

    private void Exit_Click(object sender, RoutedEventArgs e)
    {
        Close();
        (Application.Current as App)?.ExitApp();
    }

    // ------------------------------------------------------------ chrome (as InputMapper)

    private void SetUpBackdrop()
    {
        if (!DesktopAcrylicController.IsSupported()) return;
        try
        {
            _backdropConfig = new SystemBackdropConfiguration { IsInputActive = true, Theme = SystemBackdropTheme.Default };
            _acrylic = new DesktopAcrylicController { Kind = DesktopAcrylicKind.Base };
            _acrylic.SetSystemBackdropConfiguration(_backdropConfig);
            _acrylic.AddSystemBackdropTarget(this.As<ICompositionSupportsSystemBackdrop>());
        }
        catch
        {
            _acrylic = null;
        }
    }

    /// <summary>A borderless presenter still draws a thin frame unless its styles are removed.</summary>
    private void StripWindowFrame()
    {
        long style = GetWindowLongPtr(_hwnd, -16).ToInt64();
        style &= ~(0x00C00000L | 0x00040000L | 0x00800000L | 0x00400000L | 0x00080000L);
        SetWindowLongPtr(_hwnd, -16, (IntPtr)style);

        long ex = GetWindowLongPtr(_hwnd, -20).ToInt64();
        ex &= ~(0x00000100L | 0x00000200L | 0x00020000L);
        ex |= 0x00000080L;      // tool window: no taskbar button
        SetWindowLongPtr(_hwnd, -20, (IntPtr)ex);

        SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0004 | 0x0010 | 0x0020);
    }

    private void RoundCorners()
    {
        int round = 2;
        DwmSetWindowAttribute(_hwnd, 33, ref round, sizeof(int));
    }

    private static RectInt32 WorkArea(int x, int y)
    {
        try
        {
            var area = DisplayArea.GetFromPoint(new PointInt32(x, y), DisplayAreaFallback.Nearest);
            if (area is not null) return area.WorkArea;
        }
        catch
        {
        }
        return DisplayArea.Primary.WorkArea;
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int GetDpiForWindow(IntPtr hwnd);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
