using Avalonia;
using Avalonia.Controls.Primitives;
using Material.Icons;

namespace Hakata.Controls;

/// <summary>
/// A compact status pill (<c>Border.pill</c> + <c>TextBlock.chip</c>), with an optional leading Material icon.
/// Template lives in App.axaml.
/// </summary>
public class ChipBadge : TemplatedControl
{
    public static readonly StyledProperty<string?> TextProperty =
        AvaloniaProperty.Register<ChipBadge, string?>(nameof(Text));

    public static readonly StyledProperty<MaterialIconKind?> IconProperty =
        AvaloniaProperty.Register<ChipBadge, MaterialIconKind?>(nameof(Icon));

    public static readonly StyledProperty<double> IconSizeProperty =
        AvaloniaProperty.Register<ChipBadge, double>(nameof(IconSize), 12d);

    public string? Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public MaterialIconKind? Icon
    {
        get => GetValue(IconProperty);
        set => SetValue(IconProperty, value);
    }

    public double IconSize
    {
        get => GetValue(IconSizeProperty);
        set => SetValue(IconSizeProperty, value);
    }
}
