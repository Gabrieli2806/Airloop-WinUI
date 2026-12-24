namespace DysonControl.Windows.Views;

public sealed partial class MainPage : Page
{
    private readonly AdaptiveNav _pane;

    public UIElement TitleBarElement => titleBar;

    public static MainPage? Current { get; private set; }

    public MainPage()
    {
        InitializeComponent();
        _pane = AdaptiveNav.Attach(NavView, titleBar, new AdaptiveNavOptions { StartCollapsed = true });
        Current = this;

        // This page lives as long as the app. Signing in replaces the saved device.
        DeviceManager.Instance.DevicesChanged += () => UiThread.Post(ShowSignIn);
        Loaded += (_, _) =>
        {
            // With nothing set up yet, the Devices page is the useful first stop.
            SelectNavTag(SettingsService.Instance.Settings.Devices.Count == 0 ? "devices" : "control");
        };
    }

    /// <summary>Marks Devices while a fan waits for a new sign-in.</summary>
    public void ShowSignIn() =>
        SignInBadge.Visibility = DeviceManager.Instance.NeedsSignIn ? Visibility.Visible : Visibility.Collapsed;

    public void SelectNavTag(string tag)
    {
        foreach (var item in NavView.MenuItems.OfType<NavigationViewItem>())
        {
            if ((string?)item.Tag == tag)
            {
                NavView.SelectedItem = item;
                return;
            }
        }
    }

    public void SelectSettings() => NavView.SelectedItem = NavView.SettingsItem;

    private void NavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        var page = args.IsSettingsSelected
            ? typeof(SettingsPage)
            : (args.SelectedItem as NavigationViewItem)?.Tag switch
            {
                "devices" => typeof(DevicesPage),
                "automations" => typeof(AutomationsPage),
                "pcevents" => typeof(PcEventsPage),
                _ => typeof(ControlPage),
            };
        ContentFrame.Navigate(page);
    }
}
