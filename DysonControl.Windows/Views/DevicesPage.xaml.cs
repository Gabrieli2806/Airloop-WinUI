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

            var edit = new Button { Content = new FontIcon { Glyph = "", FontSize = 14 }, Padding = new Thickness(10, 8, 10, 8) };
            ToolTipService.SetToolTip(edit, "Rename or set the address");
            AutomationProperties.SetName(edit, $"Edit {device.Name}");
            edit.Click += (_, _) => _ = EditAsync(device);

            var remove = new Button { Content = new FontIcon { Glyph = "", FontSize = 14 }, Padding = new Thickness(10, 8, 10, 8) };
            ToolTipService.SetToolTip(remove, "Remove");
            AutomationProperties.SetName(remove, $"Remove {device.Name}");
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
            ConnectionStatus.Connected => c.IsCloud ? "Connected · via Dyson cloud" : $"Connected · {c.Device.Host}",
            ConnectionStatus.Searching => "Searching the network…",
            ConnectionStatus.Connecting => c.StatusDetail ?? "Connecting…",
            ConnectionStatus.AuthFailed => "Credentials refused. Sign in again below.",
            ConnectionStatus.NoCredentials => "No password saved. Add it again.",
            ConnectionStatus.Unreachable => $"Offline · {c.StatusDetail}",
            _ => "Disconnected",
        };
        dot.Fill = (Brush)Application.Current.Resources[c.Status switch
        {
            ConnectionStatus.Connected => "SystemFillColorSuccessBrush",
            ConnectionStatus.AuthFailed or ConnectionStatus.NoCredentials or ConnectionStatus.Unreachable => "SystemFillColorCriticalBrush",
            _ => "SystemFillColorCautionBrush",
        }];
    }

    private async Task EditAsync(SavedDevice device)
    {
        var name = new TextBox { Header = "Name", Text = device.Name };
        var host = new TextBox { Header = "IP address", Text = device.Host, PlaceholderText = "Empty to find it automatically" };
        var panel = new StackPanel { Spacing = 12, MinWidth = 320 };
        panel.Children.Add(name);
        panel.Children.Add(host);

        var dialog = new ContentDialog
        {
            Title = "Edit device",
            Content = panel,
            PrimaryButtonText = "Save",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            return;

        var newHost = host.Text.Trim();
        if (newHost.Length > 0 && !IPAddress.TryParse(newHost, out _) && Uri.CheckHostName(newHost) == UriHostNameType.Unknown)
            return;

        device.Name = string.IsNullOrWhiteSpace(name.Text) ? device.Name : name.Text.Trim();
        device.Host = newHost;
        await DeviceManager.Instance.RestartAsync(device.Serial);
    }

    private async Task RemoveAsync(SavedDevice device)
    {
        var dialog = new ContentDialog
        {
            Title = $"Remove {device.Name}?",
            Content = "Its saved password is deleted too. You can add it again from your account at any time.",
            PrimaryButtonText = "Remove",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot,
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            await DeviceManager.Instance.RemoveAsync(device.Serial);
    }

    // ------------------------------------------------------------ account

    private async void RequestCode_Click(object sender, RoutedEventArgs e)
    {
        var email = EmailBox.Text.Trim();
        var country = CountryBox.Text.Trim().ToUpperInvariant();
        if (!email.Contains('@'))
        {
            ShowCloud(InfoBarSeverity.Warning, "Enter the email of your Dyson account.");
            return;
        }
        if (country.Length != 2)
        {
            ShowCloud(InfoBarSeverity.Warning, "Enter the two-letter country of your account, for example ES or US.");
            return;
        }

        var settings = SettingsService.Instance.Settings;
        settings.LastEmail = email;
        settings.Country = country;
        SettingsService.Instance.Save();

        _cloud?.Dispose();
        _cloud = new DysonCloudClient(country);
        await RunCloudAsync("Asking Dyson for a code…", async ct =>
        {
            await _cloud.RequestCodeAsync(email, ct);
            VerifyPanel.Visibility = Visibility.Visible;
            RequestCodeButton.Content = "Send a new code";
            ShowCloud(InfoBarSeverity.Informational, $"Dyson sent a code to {email}. Enter it with your password.");
            CodeBox.Focus(FocusState.Programmatic);
        });
    }

    private async void SignIn_Click(object sender, RoutedEventArgs e)
    {
        if (_cloud is null) return;
        if (PasswordBox.Password.Length == 0 || CodeBox.Text.Trim().Length == 0)
        {
            ShowCloud(InfoBarSeverity.Warning, "Enter both the password and the code from the email.");
            return;
        }

        await RunCloudAsync("Signing in…", async ct =>
        {
            await _cloud.VerifyAsync(PasswordBox.Password, CodeBox.Text, ct);
            PasswordBox.Password = "";
            if (_cloud.Token is { } token)
                CredentialStore.SaveAccountToken(token);
            CloudBusyText.Text = "Reading your devices…";
            var devices = await _cloud.GetDevicesAsync(ct);
            if (devices.Count == 0)
            {
                ShowCloud(InfoBarSeverity.Warning, "Signed in, but the account has no supported fans or purifiers.");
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
            RequestCodeButton.Content = "Email me a code";
            ShowCloud(InfoBarSeverity.Success,
                $"Added {string.Join(", ", devices.Select(d => d.Name))}. The app is now looking for {(devices.Count == 1 ? "it" : "them")} on your network.");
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
            ShowCloud(InfoBarSeverity.Error, $"Could not reach Dyson: {ex.Message}");
        }
        catch (OperationCanceledException)
        {
            ShowCloud(InfoBarSeverity.Error, "Dyson took too long to answer. Try again.");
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
            ShowManual(InfoBarSeverity.Warning, "Enter the serial number, for example AB1-EU-HJA1234A.");
            return;
        }
        if (ProductCombo.SelectedItem is not DysonProduct product)
        {
            ShowManual(InfoBarSeverity.Warning, "Pick the model.");
            return;
        }
        if (SecretBox.Password.Length == 0)
        {
            ShowManual(InfoBarSeverity.Warning, "Enter the password.");
            return;
        }
        if (host.Length > 0 && !IPAddress.TryParse(host, out _))
        {
            ShowManual(InfoBarSeverity.Warning, "The IP address is not valid. Leave it empty to find the device automatically.");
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
        ShowManual(InfoBarSeverity.Success, "Added. Its status appears in the list above.");
    }

    private void ShowManual(InfoBarSeverity severity, string message)
    {
        ManualResult.Severity = severity;
        ManualResult.Message = message;
        ManualResult.IsOpen = true;
    }
}
