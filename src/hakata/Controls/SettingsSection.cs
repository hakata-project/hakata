using Avalonia;
using Avalonia.Controls;
using Material.Icons;

namespace Hakata.Controls;

/// <summary>
/// A settings card: the <c>Border.card.page</c> block with a section title, optional description,
/// and optional right-aligned header action over its fields. The template lives in App.axaml.
/// </summary>
public class SettingsSection : ContentControl
{
    public static readonly StyledProperty<string?> HeaderProperty =
        AvaloniaProperty.Register<SettingsSection, string?>(nameof(Header));

    public static readonly StyledProperty<string?> DescriptionProperty =
        AvaloniaProperty.Register<SettingsSection, string?>(nameof(Description));

    public static readonly StyledProperty<object?> HeaderActionProperty =
        AvaloniaProperty.Register<SettingsSection, object?>(nameof(HeaderAction));

    public static readonly StyledProperty<MaterialIconKind?> IconProperty =
        AvaloniaProperty.Register<SettingsSection, MaterialIconKind?>(nameof(Icon));

    public static readonly StyledProperty<double> SpacingProperty =
        AvaloniaProperty.Register<SettingsSection, double>(nameof(Spacing), 8d);

    /// <summary>Optional Material icon shown in a subtle badge beside the section header.</summary>
    public MaterialIconKind? Icon
    {
        get => GetValue(IconProperty);
        set => SetValue(IconProperty, value);
    }

    /// <summary>The section title shown above the content.</summary>
    public string? Header
    {
        get => GetValue(HeaderProperty);
        set => SetValue(HeaderProperty, value);
    }

    /// <summary>Optional muted subtitle under the section header.</summary>
    public string? Description
    {
        get => GetValue(DescriptionProperty);
        set => SetValue(DescriptionProperty, value);
    }

    /// <summary>Optional right-aligned content in the section header row.</summary>
    public object? HeaderAction
    {
        get => GetValue(HeaderActionProperty);
        set => SetValue(HeaderActionProperty, value);
    }

    /// <summary>Gap between the rows inside the card.</summary>
    public double Spacing
    {
        get => GetValue(SpacingProperty);
        set => SetValue(SpacingProperty, value);
    }
}
