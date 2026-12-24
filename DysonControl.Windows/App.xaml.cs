using Microsoft.Windows.AppLifecycle;

namespace DysonControl.Windows;

public partial class App : Application
{
    public static Window MainWindow { get; private set; } = null!;

    /// <summary>Close-to-tray and the one exit path (the tray menu's Quit calls it).</summary>
    public static CloseToTray Closing { get; private set; } = null!;

    // Nothing that reads AppInfo, AppLog or settings belongs in a static initializer: those run before this constructor.

    public App()
    {
        // Development hook for checking a translation without changing the Windows
        // display language, e.g. AIRLOOP_LANG=es. The app otherwise follows Windows.
        Loc.ApplyDevLanguage("AIRLOOP_LANG");

        // The project and its data folder keep the old name: %LOCALAPPDATA%\DysonControl holds the saved devices.
        AppInfo.Initialize("Airloop", folderName: "DysonControl");

        // A dropped socket or a bad payload must never take the window down.
        CrashHandler.Install(this, keepRunning: true);
        InitializeComponent();
    }

    /// <summary>Brings the window forward on the page where the user signs in.</summary>
    public static void ShowDevices()
    {
        MainWindow.BringToFront();
        MainPage.Current?.SelectNavTag("devices");
    }

    protected override void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs e)
    {
        // --ui-shot <folder> (or AIRLOOP_UI_SHOT): the pages as PNG files, rendered off screen, then exit. Such a run
        // starts beside an open app, so it claims nothing, connects to no fan and runs no automation.
        var shots = UiShots.Folder("AIRLOOP_UI_SHOT");

        // One instance per user; a second launch brings the first one forward. The names are the old ones, so an
        // older build and this one exclude each other.
        AppActivationArguments? activation = null;
        if (shots is null && !SingleInstance.TryClaim("G2806.Airloop", out activation,
                mutexName: @"Local\DysonControl.SingleInstance", activateEventName: @"Local\DysonControl.Activate"))
        {
            Exit();
            return;
        }

        // Opens settings.json now, after the claim: only the one running copy touches the file.
        var settings = SettingsService.Instance.Settings;

        MainWindow = WindowSetup.Create(new MainWindowOptions
        {
            Title = "Airloop", IconPath = @"Assets\dysoncontrol.ico",
            // MinWidth measured on the installed app at 150 %: below 960 DIPs the Control page's power card
            // cuts its status chips in Spanish (English fits from 900); at 720 the title wrapped letter by letter.
            Width = 980, Height = 760, MinWidth = 960, MinHeight = 560,
        });

        var frame = new Frame();
        MainWindow.Content = frame;
        ThemeService.Instance.Initialize(MainWindow,
            AppearanceValues.ParseTheme(settings.ThemeMode), AppearanceValues.ParseBackdrop(settings.BackdropType));
        StorageNotice.Attach(MainWindow);
        frame.Navigate(typeof(MainPage));
        if (frame.Content is MainPage main)
            MainWindow.SetTitleBar(main.TitleBarElement);

        if (shots is not null)
        {
            UiShots.ShowOffScreen(MainWindow);
            _ = UiShots.RunAndExitAsync(MainWindow, shots, async shot =>
            {
                await shot.PageAsync("01-control", () => MainPage.Current?.SelectNavTag("control"));
                await shot.PageAsync("02-automations", () => MainPage.Current?.SelectNavTag("automations"));
                await shot.PageAsync("03-pc-events", () => MainPage.Current?.SelectNavTag("pcevents"));
                await shot.PageAsync("04-devices", () => MainPage.Current?.SelectNavTag("devices"));
                await shot.PageAsync("05-settings", () => MainPage.Current?.SelectSettings());
            });
            return;
        }

        var tray = new TrayIcon(MainWindow, @"Assets\dysoncontrol.ico", Loc.Get("Tray_Tooltip"));
        var menu = new TrayMenuHost(tray, cursor => { var m = new TrayMenuWindow(); m.ShowNear(cursor); return m; });
        tray.OpenRequested += () => MainWindow.BringToFront();
        var pcEvents = new PcEventsHook(MainWindow);

        Closing = new CloseToTray(MainWindow,
            onClose: () => SettingsService.Instance.Settings.MinimizeToTray ? CloseAction.Hide : CloseAction.Exit,
            onExit: async () =>
            {
                // Disconnects the fans; the library ends the exit after 8 s if a socket hangs.
                try { await DeviceManager.Instance.StopAsync(); }
                catch (Exception ex) { SafeLog.Failure("Stopping the device connections", ex); }
                SettingsService.Instance.Flush();
                return true;
            });
        Closing.Hidden += SettingsService.Instance.Flush;
        Closing.Track(tray);
        Closing.Track(menu);
        Closing.Track(pcEvents);

        // One notice per expiry, also across restarts: until it is seen to, the rules do nothing.
        var signIn = new SignInNotice(() => DeviceManager.Instance.Connections,
            () =>
            {
                SettingsService.Instance.Save();
                UiThread.Post(() => MainPage.Current?.ShowSignIn());
            },
            () => UiThread.Post(() => tray.ShowBalloon(Loc.Get("SignIn_Title"), Loc.Get("SignIn_Text"), warning: true)));
        DeviceManager.Instance.DeviceUpdated += signIn.Update;

        DeviceManager.Instance.Start();
        MainPage.Current?.ShowSignIn();     // still waiting since the last run
        AutomationService.Instance.Start();

        SingleInstance.Ready(MainWindow);       // a later launch brings this window forward
        if (StartupTaskHelper.LaunchedAtStartup(activation))
            AutomationService.Instance.OnPcEvent(PcEvent.Startup);      // stays in the tray
        else
            MainWindow.Activate();
    }
}
