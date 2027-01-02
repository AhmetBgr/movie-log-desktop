using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;

namespace MyPrivateWatchlist.Desktop;

/// <summary>Look of the tab bar. The colors follow the color theme of the app.</summary>
public static class TabStyle
{
    // Resource names, filled in by Apply
    public const string Strip = "TabStrip", Active = "TabActive", Hover = "TabHover", Text = "TabText";

    private static readonly ControlTemplate FlatButton = (ControlTemplate)XamlReader.Parse("""
        <ControlTemplate TargetType="Button" xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
            <Border x:Name="Back" Background="Transparent" CornerRadius="4">
                <ContentPresenter HorizontalAlignment="Center" VerticalAlignment="Center" />
            </Border>
            <ControlTemplate.Triggers>
                <Trigger Property="IsMouseOver" Value="True"><Setter TargetName="Back" Property="Background" Value="{DynamicResource TabHover}" /></Trigger>
                <Trigger Property="IsEnabled" Value="False"><Setter Property="Opacity" Value="0.35" /></Trigger>
            </ControlTemplate.Triggers>
        </ControlTemplate>
        """);

    public static void Apply(ResourceDictionary resources, string background, bool dark)
    {
        var page = (Color)ColorConverter.ConvertFromString(background);
        var text = dark ? Colors.White : Colors.Black;
        resources[Active] = Mix(page, text, 0);
        resources[Strip] = Mix(page, text, dark ? 0.10 : 0.09);
        resources[Hover] = Mix(page, text, dark ? 0.20 : 0.16);
        resources[Text] = Mix(page, text, 0.85);
    }

    public static Button IconButton(string glyph, string name, Action click, double size = 28, double glyphSize = 13)
    {
        var button = new Button
        {
            Template = FlatButton, Width = size, Height = size, Margin = new Thickness(3, 0, 0, 0), ToolTip = name, Focusable = false,
            Content = new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = glyphSize }
        };
        System.Windows.Automation.AutomationProperties.SetName(button, name);
        button.SetResourceReference(Control.ForegroundProperty, Text);
        button.Click += (_, _) => click();
        return button;
    }

    private static SolidColorBrush Mix(Color from, Color to, double amount)
    {
        byte Part(byte a, byte b) => (byte)Math.Round(a + (b - a) * amount);
        var brush = new SolidColorBrush(Color.FromRgb(Part(from.R, to.R), Part(from.G, to.G), Part(from.B, to.B)));
        brush.Freeze();
        return brush;
    }
}
