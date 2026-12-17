using Avalonia;
using Avalonia.Controls.Primitives;

namespace Hakata.Controls;

/// <summary>
/// A disclosure <see cref="ToggleButton"/> with a chevron that rotates on check and a muted field label.
/// Template lives in App.axaml.
/// </summary>
public class DisclosureToggle : ToggleButton
{
    public static readonly StyledProperty<string?> LabelProperty =
        AvaloniaProperty.Register<DisclosureToggle, string?>(nameof(Label));

    public string? Label
    {
        get => GetValue(LabelProperty);
        set => SetValue(LabelProperty, value);
    }
}
