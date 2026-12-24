using System.Globalization;
using System.Net;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Shapes;

namespace DysonControl.Windows.Views;

public sealed partial class DevicesPage : Page
{
    private const string FanPath = "F0 M12,2.5 A6.5,6 0 1 0 12,14.5 A6.5,6 0 1 0 12,2.5 Z M12,4.9 A4,3.6 0 1 1 12,12.1 A4,3.6 0 1 1 12,4.9 Z M10.6,14.2 L13.4,14.2 L14,19.4 L10,19.4 Z M7.5,19.4 L16.5,19.4 L16.5,21.4 L7.5,21.4 Z";

    private DysonCloudClient? _cloud;
    private readonly Dictionary<string, (TextBlock Status, Ellipse Dot)> _rows = new();

    public DevicesPage()
    {
        InitializeComponent();

        var settings = SettingsService.Instance.Settings;
        EmailBox.Text = settings.LastEmail;
        CountryBox.Text = string.IsNullOrEmpty(settings.Country) ? DefaultCountry() : settings.Country;
        ProductCombo.ItemsSource = DysonProduct.All;
        ProductCombo.SelectedIndex = 3;     // Pure Cool 438, the most common

        Loaded += (_, _) =>
        {
            DeviceManager.Instance.DevicesChanged += OnDevicesChanged;
            DeviceManager.Instance.DeviceUpdated += OnDeviceUpdated;
            BuildList();
        };
        Unloaded += (_, _) =>
        {
            DeviceManager.Instance.DevicesChanged -= OnDevicesChanged;
            DeviceManager.Instance.DeviceUpdated -= OnDeviceUpdated;
            _cloud?.Dispose();
        };
    }

    private static string DefaultCountry()
    {
        try { return RegionInfo.CurrentRegion.TwoLetterISORegionName; }
        catch { return "US"; }
    }

    // ------------------------------------------------------------ list

    private void OnDevicesChanged() => UiThread.Post(BuildList);

    private void OnDeviceUpdated(DysonConnection c) => UiThread.Post(() =>
    {
        if (_rows.TryGetValue(c.Device.Serial, out var row))
            ApplyStatus(c, row.Status, row.Dot);
    });

    private bool _firstBuildDone;

    private void BuildList()
    {
        DeviceList.Children.Clear();
        _rows.Clear();
        var connections = DeviceManager.Instance.Connections;
        NoDevicesText.Visibility = connections.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        // Nothing to control yet: open the recommended way to add one, once.
        if (!_firstBuildDone && connections.Count == 0) AccountExpander.IsExpanded = true;
        _firstBuildDone = true;

        foreach (var connection in connections)
        {
            var device = connection.Device;
            var dot = new Ellipse { Width = 8, Height = 8, VerticalAlignment = VerticalAlignment.Center };
            var status = new TextBlock { Style = (Style)Application.Current.Resources["SecondaryCaptionStyle"] };
            ApplyStatus(connection, status, dot);

            var title = new TextBlock { Text = device.Name, Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"] };
            var model = new TextBlock
            {
                Text = $"{device.Product.Name} · {device.Serial}",
                Style = (Style)Application.Current.Resources["SecondaryCaptionStyle"],
            };

            var info = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            info.Children.Add(title);
            info.Children.Add(model);
            var statusLine = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            statusLine.Children.Add(dot);
            statusLine.Children.Add(status);
            info.Children.Add(statusLine);

            var edit = new Button { Content = new FontIcon { Glyph = "\uE70F", FontSize = 14 }, Padding = new Thickness(10, 8, 10, 8) };
            ToolTipService.SetToolTip(edit, Loc.Get("Devices_EditTip"));
            AutomationProperties.SetName(edit, Loc.GetFormat("Devices_Edit", device.Name));
            edit.Click += (_, _) => _ = EditAsync(device);

            var remove = new Button { Content = new FontIcon { Glyph = "\uE74D", FontSize = 14 }, Padding = new Thickness(10, 8, 10, 8) };
            ToolTipService.SetToolTip(remove, Loc.Get("Common_Remove"));
            AutomationProperties.SetName(remove, Loc.GetFormat("Devices_Remove", device.Name));
            remove.Click += (_, _) => _ = RemoveAsync(device);

            var grid = new Grid { ColumnSpacing = 12 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var icon = new PathIcon { Data = (Geometry)Microsoft.UI.Xaml.Markup.XamlBindingHelper.ConvertValue(typeof(Geometry), FanPath), Width = 24, Height = 24, VerticalAlignment = VerticalAlignment.Center };
            grid.Children.Add(icon);
            Grid.SetColumn(info, 1); grid.Children.Add(info);
            Grid.SetColumn(edit, 2); grid.Children.Add(edit);
            Grid.SetColumn(remove, 3); grid.Children.Add(remove);
            edit.VerticalAlignment = remove.VerticalAlignment = VerticalAlignment.Center;

            DeviceList.Children.Add(new Border { Style = (Style)Application.Current.Resources["CardStyle"], Child = grid });
            _rows[device.Serial] = (status, dot);
        }
    }

    private static void ApplyStatus(DysonConnection c, TextBlock text, Ellipse dot)
    {
        text.Text = c.Status switch
        {
            ConnectionStatus.Connected => c.IsCloud ? Loc.Get("Devices_ConnectedCloud") : Loc.GetFormat("Devices_ConnectedHost", c.Device.Host),
            ConnectionStatus.NotResponding => Loc.Get("Common_NotResponding"),
            ConnectionStatus.Searching => Loc.Get("Devices_Searching"),
            ConnectionStatus.Connecting => c.StatusDetail ?? Loc.Get("Devices_Connecting"),
            ConnectionStatus.AuthFailed => Loc.Get("Devices_AuthFailed"),
            ConnectionStatus.NoCredentials => Loc.Get("Devices_NoCredentials"),
            ConnectionStatus.Unreachable => Loc.GetFormat("Devices_Offline", c.StatusDetail ?? ""),
            _ => Loc.Get("Devices_Disconnected"),
        };
        dot.Fill = Ui.Brush(c.Status switch
        {
            ConnectionStatus.Connected => "SystemFillColorSuccessBrush",
            ConnectionStatus.AuthFailed or ConnectionStatus.NoCredentials or ConnectionStatus.Unreachable or ConnectionStatus.NotResponding => "SystemFillColorCriticalBrush",
            _ => "SystemFillColorCautionBrush",
        });
    }

    private async Task EditAsync(SavedDevice device)
    {
        var name = new TextBox { Header = Loc.Get("Devices_Name"), Text = device.Name };
        var host = new TextBox { Header = Loc.Get("Devices_IpAddress"), Text = device.Host, PlaceholderText = Loc.Get("Devices_IpPlaceholder") };
        var panel = new StackPanel { Spacing = 12, MinWidth = 320 };
        panel.Children.Add(name);
        panel.Children.Add(host);

        var dialog = new ContentDialog
        {
            Title = Loc.Get("Devices_EditTitle"),
            Content = panel,
            PrimaryButtonText = Loc.Get("Common_Save"),
            CloseButtonText = Loc.Get("Common_Cancel"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        if (await Dialogs.ShowAsync(dialog) != ContentDialogResult.Primary)
            return;

        var newHost = host.Text.Trim();
        if (newHost.Length > 0 && !IPAddress.TryParse(newHost, out _) && Uri.CheckHostName(newHost) == UriHostNameType.Unknown)
            return;

        device.Name = string.IsNullOrWhiteSpace(name.Text) ? device.Name : name.Text.Trim();
        if (device.Host != newHost)
            device.ForgetLocalRefusals();
        device.Host = newHost;
        await DeviceManager.Instance.RestartAsync(device.Serial);
    }

    private async Task RemoveAsync(SavedDevice device)
    {
        var dialog = new ContentDialog
        {
            Title = Loc.GetFormat("Devices_RemoveTitle", device.Name),
            Content = Loc.Get("Devices_RemoveText"),
            PrimaryButtonText = Loc.Get("Common_Remove"),
            CloseButtonText = Loc.Get("Common_Cancel"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot,
        };
        if (await Dialogs.ShowAsync(dialog) == ContentDialogResult.Primary)
            await DeviceManager.Instance.RemoveAsync(device.Serial);
    }

    // ------------------------------------------------------------ account

    private async void RequestCode_Click(object sender, RoutedEventArgs e)
    {
        var email = EmailBox.Text.Trim();
        var country = CountryBox.Text.Trim().ToUpperInvariant();
        if (!email.Contains('@'))
        {
            ShowCloud(InfoBarSeverity.Warning, Loc.Get("Devices_NeedEmail"));
            return;
        }
        if (country.Length != 2)
        {
            ShowCloud(InfoBarSeverity.Warning, Loc.Get("Devices_NeedCountry"));
            return;
        }

        var settings = SettingsService.Instance.Settings;
        settings.LastEmail = email;
        settings.Country = country;
        SettingsService.Instance.Save();

        _cloud?.Dispose();
        _cloud = new DysonCloudClient(country);
        await RunCloudAsync(Loc.Get("Devices_AskingCode"), async ct =>
        {
            await _cloud.RequestCodeAsync(email, ct);
            VerifyPanel.Visibility = Visibility.Visible;
            RequestCodeButton.Content = Loc.Get("Devices_SendNewCode");
            ShowCloud(InfoBarSeverity.Informational, Loc.GetFormat("Devices_CodeSent", email));
            CodeBox.Focus(FocusState.Programmatic);
        });
    }

    private async void SignIn_Click(object sender, RoutedEventArgs e)
    {
        if (_cloud is null) return;
        if (PasswordBox.Password.Length == 0 || CodeBox.Text.Trim().Length == 0)
        {
            ShowCloud(InfoBarSeverity.Warning, Loc.Get("Devices_NeedPasswordAndCode"));
            return;
        }

        await RunCloudAsync(Loc.Get("Devices_SigningIn"), async ct =>
        {
            await _cloud.VerifyAsync(PasswordBox.Password, CodeBox.Text, ct);
            PasswordBox.Password = "";
            if (_cloud.Token is { } token)
                CredentialStore.SaveAccountToken(token);
            CloudBusyText.Text = Loc.Get("Devices_Reading");
            var devices = await _cloud.GetDevicesAsync(ct);
            if (devices.Count == 0)
            {
                ShowCloud(InfoBarSeverity.Warning, Loc.Get("Devices_NoSupported"));
                return;
            }

            foreach (var d in devices)
            {
                await DeviceManager.Instance.AddOrUpdateAsync(new SavedDevice
                {
                    Serial = d.Serial,
                    Name = d.Name,
                    ProductType = d.ProductType,
                    TopicRoot = d.TopicRoot,
                    Firmware = d.Firmware,
                }, d.Password);
            }

            VerifyPanel.Visibility = Visibility.Collapsed;
            CodeBox.Text = "";
            RequestCodeButton.Content = Loc.Get("Devices_EmailMeCode");
            ShowCloud(InfoBarSeverity.Success,
                Loc.GetFormat(devices.Count == 1 ? "Devices_AddedOne" : "Devices_AddedMany", string.Join(", ", devices.Select(d => d.Name))));
        });
    }

    private async Task RunCloudAsync(string busyText, Func<CancellationToken, Task> work)
    {
        RequestCodeButton.IsEnabled = SignInButton.IsEnabled = false;
        CloudBusyText.Text = busyText;
        CloudBusy.Visibility = Visibility.Visible;
        CloudResult.IsOpen = false;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            await work(cts.Token);
        }
        catch (DysonCloudException ex)
        {
            ShowCloud(InfoBarSeverity.Error, ex.Message);
        }
        catch (HttpRequestException ex)
        {
            ShowCloud(InfoBarSeverity.Error, Loc.GetFormat("Devices_CouldNotReach", ex.Message));
        }
        catch (OperationCanceledException)
        {
            ShowCloud(InfoBarSeverity.Error, Loc.Get("Devices_TooSlow"));
        }
        catch (Exception ex)
        {
            ShowCloud(InfoBarSeverity.Error, ex.Message);
        }
        finally
        {
            RequestCodeButton.IsEnabled = SignInButton.IsEnabled = true;
            CloudBusy.Visibility = Visibility.Collapsed;
        }
    }

    private void ShowCloud(InfoBarSeverity severity, string message)
    {
        CloudResult.Severity = severity;
        CloudResult.Message = message;
        CloudResult.IsOpen = true;
    }

    // ------------------------------------------------------------ manual

    private void SsidBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!DysonCredentials.TryParseStickerSsid(SsidBox.Text, out var serial, out var type))
            return;
        SerialBox.Text = serial;
        var product = DysonProduct.All.FirstOrDefault(p => p.Code.Equals(type, StringComparison.OrdinalIgnoreCase));
        if (product is not null)
            ProductCombo.SelectedItem = product;
        SecretKind.SelectedIndex = 0;
    }

    private async void AddManual_Click(object sender, RoutedEventArgs e)
    {
        var serial = SerialBox.Text.Trim().ToUpperInvariant();
        var host = HostBox.Text.Trim();
        if (serial.Length < 8)
        {
            ShowManual(InfoBarSeverity.Warning, Loc.Get("Devices_NeedSerial"));
            return;
        }
        if (ProductCombo.SelectedItem is not DysonProduct product)
        {
            ShowManual(InfoBarSeverity.Warning, Loc.Get("Devices_NeedModel"));
            return;
        }
        if (SecretBox.Password.Length == 0)
        {
            ShowManual(InfoBarSeverity.Warning, Loc.Get("Devices_NeedPassword"));
            return;
        }
        if (host.Length > 0 && !IPAddress.TryParse(host, out _))
        {
            ShowManual(InfoBarSeverity.Warning, Loc.Get("Devices_BadIp"));
            return;
        }

        var password = SecretKind.SelectedIndex == 0
            ? DysonCredentials.FromStickerPassword(SecretBox.Password)
            : SecretBox.Password.Trim();

        await DeviceManager.Instance.AddOrUpdateAsync(new SavedDevice
        {
            Serial = serial,
            Name = string.IsNullOrWhiteSpace(NameBox.Text) ? product.Name : NameBox.Text.Trim(),
            ProductType = product.Code,
            Host = host,
        }, password);

        SecretBox.Password = "";
        ShowManual(InfoBarSeverity.Success, Loc.Get("Devices_AddedManual"));
    }

    private void ShowManual(InfoBarSeverity severity, string message)
    {
        ManualResult.Severity = severity;
        ManualResult.Message = message;
        ManualResult.IsOpen = true;
    }
}
