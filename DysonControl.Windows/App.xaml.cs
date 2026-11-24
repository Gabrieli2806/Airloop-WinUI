using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using WinRT.Interop;

namespace DysonControl.Windows;

public partial class App : Application
{
    private Window? _window;
    private IntPtr _hwnd;
    private AppWindow? _appWindow;
    private static Mutex? _singleInstance;
    private static EventWaitHandle? _activateSignal;
    private bool _exiting;

    public static Window? MainWindow { get; private set; }

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) =>
        {
            // A dropped socket or a bad payload must never take the window down.
            System.Diagnostics.Debug.WriteLine($"[App] Unhandled: {e.Exception}");
            Log($"Unhandled: {e.Exception}");
            e.Handled = true;
        };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs e)
    {
        // One instance per user; a second launch brings the first one forward.
        _singleInstance = new Mutex(true, "Local\\DysonControl.SingleInstance", out bool createdNew);
        if (!createdNew)
        {
            try { EventWaitHandle.OpenExisting("Local\\DysonControl.Activate").Set(); } catch { }
            Exit();
            return;
        }
        _activateSignal = new EventWaitHandle(false, EventResetMode.AutoReset, "Local\\DysonControl.Activate");

        _window = new Window { Title = "Airloop", ExtendsContentIntoTitleBar = true };
        MainWindow = _window;
        _hwnd = WindowNative.GetWindowHandle(_window);
        _appWindow = AppWindow.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(_hwnd));
        _appWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "dysoncontrol.ico"));

        var scale = GetDpiForWindow(_hwnd) / 96.0;
        _appWindow.Resize(new global::Windows.Graphics.SizeInt32((int)(980 * scale), (int)(760 * scale)));
        _appWindow.Closing += AppWindow_Closing;

        UiThread.Initialize(_window.DispatcherQueue);

        var frame = new Frame();
        _window.Content = frame;
        ThemeService.Instance.Initialize(_window);
        frame.Navigate(typeof(MainPage));
        if (frame.Content is MainPage main)
            _window.SetTitleBar(main.TitleBarElement);

        Tray.Create(_hwnd, ShowTrayMenu);
        StartActivateListener();

        DeviceManager.Instance.Start();
        AutomationService.Instance.Start();

        var activation = Microsoft.Windows.AppLifecycle.AppInstance.GetCurrent().GetActivatedEventArgs();
        if (activation.Kind == Microsoft.Windows.AppLifecycle.ExtendedActivationKind.StartupTask)
            AutomationService.Instance.OnPcEvent(PcEvent.Startup);      // stays in the tray
        else
            _window.Activate();
    }

    private void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (!_exiting && SettingsService.Instance.Settings.MinimizeToTray)
        {
            args.Cancel = true;
            sender.Hide();
            return;
        }
        Shutdown();
    }

    private TrayMenuWindow? _trayMenu;

    private void ShowTrayMenu()
    {
        try { _trayMenu?.Close(); } catch { }
        GetCursorPos(out var point);
        _trayMenu = new TrayMenuWindow();
        _trayMenu.Closed += (_, _) => _trayMenu = null;
        _trayMenu.ShowNear(point.X, point.Y);
    }

    /// <summary>Leaves for real, also when closing the window only hides it.</summary>
    public void ExitApp()
    {
        _exiting = true;
        Shutdown();
        Exit();
    }

    public void ShowWindow()
    {
        _appWindow?.Show();
        ShowWindowNative(_hwnd, 9);     // SW_RESTORE
        SetForegroundWindow(_hwnd);
    }

    private void StartActivateListener()
    {
        var signal = _activateSignal;
        if (signal is null) return;
        new Thread(() =>
        {
            while (signal.WaitOne())
                UiThread.Post(ShowWindow);
        }) { IsBackground = true, Name = "ActivateListener" }.Start();
    }

    private void Shutdown()
    {
        Tray.Remove();
        try { DeviceManager.Instance.StopAsync().Wait(TimeSpan.FromSeconds(2)); } catch { }
    }

    /// <summary>Errors that were swallowed to keep the window up, so they can still be found.</summary>
    public static void Log(string message)
    {
        try
        {
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DysonControl");
            var file = Path.Combine(folder, "app.log");
            if (File.Exists(file) && new FileInfo(file).Length > 512 * 1024) File.Delete(file);
            File.AppendAllText(file, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
        }
        catch
        {
        }
    }

    [DllImport("user32.dll")] private static extern int GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll", EntryPoint = "ShowWindow")] private static extern bool ShowWindowNative(IntPtr hwnd, int cmd);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT point);
    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
}
