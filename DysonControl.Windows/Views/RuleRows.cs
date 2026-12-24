using Microsoft.UI.Xaml.Automation;

namespace DysonControl.Windows.Views;

/// <summary>The card rows shared by the Automations and PC events pages.</summary>
public static class RuleRows
{

    public static void Row(Panel list, FrameworkElement icon, FrameworkElement info, Control toggle, Button edit, Button? remove)
    {
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        icon.Width = Math.Max(icon.Width, 28);
        grid.Children.Add(icon);
        Grid.SetColumn(info, 1); grid.Children.Add(info);
        Grid.SetColumn(toggle, 2); grid.Children.Add(toggle);
        Grid.SetColumn(edit, 3); grid.Children.Add(edit);
        if (remove is not null) { Grid.SetColumn(remove, 4); grid.Children.Add(remove); }

        list.Children.Add(new Border { Style = Res<Style>("CardStyle"), Child = grid });
    }

    public static Button IconButton(string glyph, string name)
    {
        var button = new Button
        {
            Content = new FontIcon { Glyph = glyph, FontSize = 14 },
            Padding = new Thickness(10, 8, 10, 8),
            VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTipService.SetToolTip(button, name);
        AutomationProperties.SetName(button, name);
        return button;
    }

    public static TextBlock Caption(string text) => new()
    {
        Text = text,
        Style = Res<Style>("SecondaryCaptionStyle"),
        TextTrimming = TextTrimming.CharacterEllipsis,
        TextWrapping = TextWrapping.NoWrap,
    };

    public static T Res<T>(string key) => (T)Application.Current.Resources[key];

    public static string CloseText(CloseBehavior b) => b switch
    {
        CloseBehavior.Restore => Loc.Get("Rule_CloseRestore"),
        CloseBehavior.TurnOff => Loc.Get("Rule_CloseTurnOff"),
        _ => Loc.Get("Rule_CloseLeave"),
    };

    public static string DeviceText(string? serial) =>
        serial is null ? Loc.Get("Rule_AllDevices")
            : SettingsService.Instance.Settings.Devices.FirstOrDefault(d => d.Serial == serial)?.Name ?? serial;

    public static string Glyph(PcEvent e) => e switch
    {
        PcEvent.Startup => "\uE7E8",
        PcEvent.Shutdown => "\uE7E8",
        PcEvent.Sleep => "\uE708",
        PcEvent.Wake => "\uE706",
        PcEvent.Lock => "\uE72E",
        PcEvent.Unlock => "\uE785",
        _ => "\uE945",
    };
}
