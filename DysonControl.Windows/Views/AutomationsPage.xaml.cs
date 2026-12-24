using Microsoft.UI.Xaml.Automation;
using Windows.Storage.Pickers;

namespace DysonControl.Windows.Views;

public sealed partial class AutomationsPage : Page
{
    private bool _loading = true;

    private static AutomationSettings Auto => SettingsService.Instance.Settings.Automation;

    public AutomationsPage()
    {
        InitializeComponent();
        EnabledToggle.IsOn = !Auto.Paused;
        ShowActivity();
        BuildRules();

        Loaded += async (_, _) =>
        {
            AutomationService.Instance.ActiveChanged += OnActiveChanged;
            AutomationService.Instance.Applied += OnApplied;
            _loading = false;
            await Task.CompletedTask;
        };
        Unloaded += (_, _) =>
        {
            AutomationService.Instance.ActiveChanged -= OnActiveChanged;
            AutomationService.Instance.Applied -= OnApplied;
        };
    }

    private void OnActiveChanged() => UiThread.Post(BuildRules);
    private void OnApplied(string _) => UiThread.Post(ShowActivity);

    private void ShowActivity() =>
        ActivityText.Text = Auto.Paused ? Loc.Get("Automations_Paused")
            : AutomationService.Instance.LastActivity is { } last ? Loc.GetFormat("Automations_Last", last)
            : Loc.Get("Automations_NothingYet");

    private async void Enabled_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        await AutomationService.Instance.SetPausedAsync(!EnabledToggle.IsOn);
        ShowActivity();
        BuildRules();
    }

    // ------------------------------------------------------------ app rules

    private void BuildRules()
    {
        RuleList.Children.Clear();
        NoRulesText.Visibility = Auto.AppRules.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        foreach (var rule in Auto.AppRules.ToList())
        {
            var running = AutomationService.Instance.IsActive(rule);

            var title = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            title.Children.Add(new TextBlock
            {
                Text = rule.DisplayName,
                Style = RuleRows.Res<Style>("BodyStrongTextBlockStyle"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            });
            if (running)
            {
                title.Children.Add(new Border
                {
                    Background = Ui.Brush("AccentFillColorDefaultBrush"),
                    CornerRadius = new CornerRadius(10),
                    Padding = new Thickness(8, 1, 8, 1),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock { Text = Loc.Get("Automations_Running"), FontSize = 12, Foreground = Ui.Brush("TextOnAccentFillColorPrimaryBrush") },
                });
            }

            var info = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            info.Children.Add(title);
            info.Children.Add(RuleRows.Caption(Loc.GetFormat("Automations_Opens", rule.OnStart.Describe())));
            info.Children.Add(RuleRows.Caption(Loc.GetFormat("Automations_Closes", RuleRows.CloseText(rule.OnClose), RuleRows.DeviceText(rule.DeviceSerial), rule.Process)));

            var toggle = new ToggleSwitch { IsOn = rule.Enabled, OnContent = "", OffContent = "", MinWidth = 0, VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetName(toggle, Loc.GetFormat("Automations_RuleOn", rule.DisplayName));
            toggle.Toggled += async (_, _) =>
            {
                rule.Enabled = toggle.IsOn;
                SettingsService.Instance.Save();
                await AutomationService.Instance.RulesChangedAsync();
            };

            var edit = RuleRows.IconButton("\uE70F", Loc.GetFormat("Automations_Edit", rule.DisplayName));
            edit.Click += (_, _) => _ = EditRuleAsync(rule, isNew: false);
            var remove = RuleRows.IconButton("\uE74D", Loc.GetFormat("Automations_Remove", rule.DisplayName));
            remove.Click += async (_, _) =>
            {
                Auto.AppRules.Remove(rule);
                SettingsService.Instance.Save();
                await AutomationService.Instance.RulesChangedAsync();
                BuildRules();
            };

            RuleRows.Row(RuleList, AppIcons.IconElement(rule.ExePath, 28), info, toggle, edit, remove);
        }
    }

    private void AddAppFlyout_Opening(object sender, object e)
    {
        AddAppFlyout.Items.Clear();

        var taken = Auto.AppRules.Select(r => r.Process).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var running = AppIcons.RunningApps().Where(a => !taken.Contains(a.Process)).ToList();

        if (running.Count == 0)
        {
            AddAppFlyout.Items.Add(new MenuFlyoutItem { Text = Loc.Get("Automations_NoOtherApps"), IsEnabled = false });
        }
        else
        {
            AddAppFlyout.Items.Add(new MenuFlyoutItem { Text = Loc.Get("Automations_OpenNow"), IsEnabled = false });
            foreach (var app in running.Take(25))
            {
                var item = new MenuFlyoutItem { Text = app.DisplayName };
                ToolTipService.SetToolTip(item, app.WindowTitle is { Length: > 0 } t ? $"{app.Process}.exe · {t}" : $"{app.Process}.exe");
                _ = SetIconAsync(item, app.Path);
                item.Click += (_, _) => _ = AddAsync(app);
                AddAppFlyout.Items.Add(item);
            }
        }

        AddAppFlyout.Items.Add(new MenuFlyoutSeparator());
        var browse = new MenuFlyoutItem { Text = Loc.Get("Automations_Browse"), Icon = new FontIcon { Glyph = "\uE8E5" } };
        browse.Click += async (_, _) => await BrowseAsync();
        AddAppFlyout.Items.Add(browse);
    }

    private static async Task SetIconAsync(MenuFlyoutItem item, string? path)
    {
        if (await AppIcons.ForPathAsync(path) is { } icon)
            item.Icon = new ImageIcon { Source = icon };
    }

    private async Task BrowseAsync()
    {
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
        picker.FileTypeFilter.Add(".exe");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow));
        var file = await picker.PickSingleFileAsync();
        if (file is not null)
            await AddAsync(AppIcons.FromExecutable(file.Path));
    }

    private async Task AddAsync(AppChoice app)
    {
        var rule = new AppRule
        {
            Process = app.Process,
            DisplayName = app.DisplayName,
            ExePath = app.Path,
            DeviceSerial = SettingsService.Instance.Settings.Devices.Count == 1 ? null : DeviceManager.Instance.Selected?.Device.Serial,
        };
        await EditRuleAsync(rule, isNew: true);
    }

    private async Task EditRuleAsync(AppRule rule, bool isNew)
    {
        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        header.Children.Add(AppIcons.IconElement(rule.ExePath, 24));
        header.Children.Add(new TextBlock { Text = rule.DisplayName, VerticalAlignment = VerticalAlignment.Center });

        var device = FanActionEditor.DevicePicker(rule.DeviceSerial);
        var opens = new FanActionEditor(rule.OnStart);
        var closes = new ComboBox { Header = Loc.Get("Automations_WhenItCloses"), HorizontalAlignment = HorizontalAlignment.Stretch };
        closes.Items.Add(Loc.Get("Automations_CloseRestore"));
        closes.Items.Add(Loc.Get("Automations_CloseTurnOff"));
        closes.Items.Add(Loc.Get("Automations_CloseLeave"));
        closes.SelectedIndex = (int)rule.OnClose;

        var body = new StackPanel { Spacing = 14, MinWidth = 420 };
        body.Children.Add(device);
        body.Children.Add(new TextBlock { Text = Loc.Get("Automations_WhenItOpens"), Style = RuleRows.Res<Style>("BodyStrongTextBlockStyle") });
        body.Children.Add(opens.View);
        body.Children.Add(closes);

        var dialog = new ContentDialog
        {
            Title = header,
            Content = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            PrimaryButtonText = isNew ? Loc.Get("Common_Add") : Loc.Get("Common_Save"),
            CloseButtonText = Loc.Get("Common_Cancel"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        if (await Dialogs.ShowAsync(dialog) != ContentDialogResult.Primary)
            return;

        rule.DeviceSerial = FanActionEditor.SerialOf(device);
        rule.OnStart = opens.Read();
        rule.OnClose = (CloseBehavior)Math.Max(0, closes.SelectedIndex);
        if (isNew) Auto.AppRules.Add(rule);
        SettingsService.Instance.Save();
        await AutomationService.Instance.RulesChangedAsync();
        BuildRules();
    }

}
