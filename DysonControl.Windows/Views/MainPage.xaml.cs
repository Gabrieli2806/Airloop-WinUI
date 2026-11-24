namespace DysonControl.Windows.Views;

public sealed partial class MainPage : Page
{
    public UIElement TitleBarElement => titleBar;

    public static MainPage? Current { get; private set; }

    public MainPage()
    {
        InitializeComponent();
        Current = this;
        Loaded += (_, _) =>
        {
            // With nothing set up yet, the Devices page is the useful first stop.
            SelectNavTag(SettingsService.Instance.Settings.Devices.Count == 0 ? "devices" : "control");
            ApplyAdaptivePaneState();
        };
    }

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
        if (NavView.DisplayMode == NavigationViewDisplayMode.Minimal)
            NavView.IsPaneOpen = false;
    }

    private void NavView_DisplayModeChanged(NavigationView sender, NavigationViewDisplayModeChangedEventArgs args) =>
        ApplyAdaptivePaneState();

    private void TitleBar_PaneToggleRequested(TitleBar sender, object args) => NavView.IsPaneOpen = !NavView.IsPaneOpen;

    private void ApplyAdaptivePaneState() =>
        NavView.IsPaneOpen = NavView.DisplayMode != NavigationViewDisplayMode.Minimal;
}
