using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Material.Icons;
using Material.Icons.Avalonia;

namespace Hakata.Controls;

/// <summary>
/// A <see cref="Button"/> whose content is a Material icon, optionally followed by a label.
/// It stays a Button on purpose: wrapping one would swallow Click, Command and the button styles.
/// </summary>
public class IconButton : Button
{
    public static readonly StyledProperty<MaterialIconKind> IconProperty =
        AvaloniaProperty.Register<IconButton, MaterialIconKind>(nameof(Icon));

    public static readonly StyledProperty<string?> LabelProperty =
        AvaloniaProperty.Register<IconButton, string?>(nameof(Label));

    public static readonly StyledProperty<double> IconSizeProperty =
        AvaloniaProperty.Register<IconButton, double>(nameof(IconSize), 14d);

    static IconButton()
    {
        IconProperty.Changed.AddClassHandler<IconButton>((b, _) => b.ScheduleRebuild());
        LabelProperty.Changed.AddClassHandler<IconButton>((b, _) => b.ScheduleRebuild());
        IconSizeProperty.Changed.AddClassHandler<IconButton>((b, _) => b.ScheduleRebuild());
    }

    bool initializing;
    bool needsRebuild;
    IDisposable? fontSizeSubscription;

    public override void BeginInit()
    {
        initializing = true;
        base.BeginInit();
    }

    public override void EndInit()
    {
        base.EndInit();
        initializing = false;
        if (needsRebuild)
        {
            needsRebuild = false;
            Rebuild();
        }
    }

    void ScheduleRebuild()
    {
        if (initializing) { needsRebuild = true; return; }
        Rebuild();
    }

    public MaterialIconKind Icon
    {
        get => GetValue(IconProperty);
        set => SetValue(IconProperty, value);
    }

    /// <summary>Optional text after the icon; leave empty for an icon-only button.</summary>
    public string? Label
    {
        get => GetValue(LabelProperty);
        set => SetValue(LabelProperty, value);
    }

    public double IconSize
    {
        get => GetValue(IconSizeProperty);
        set => SetValue(IconSizeProperty, value);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (Label is { Length: > 0 } && fontSizeSubscription is null)
            Rebuild();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        fontSizeSubscription?.Dispose();
        fontSizeSubscription = null;
        base.OnDetachedFromVisualTree(e);
    }

    void Rebuild()
    {
        fontSizeSubscription?.Dispose();
        fontSizeSubscription = null;
        var icon = new MaterialIcon { Kind = Icon, IconSize = IconSize, VerticalAlignment = VerticalAlignment.Center };
        if (Label is not { Length: > 0 })
        {
            Content = icon;
            return;
        }
        var text = new TextBlock { Text = Label, VerticalAlignment = VerticalAlignment.Center };
        // match the button's font: a TextBlock built here does not pick up the Button FontSize style itself
        fontSizeSubscription = text.Bind(TextBlock.FontSizeProperty, this.GetObservable(FontSizeProperty));
        // the colour is inherited from the button, so disabled and accent labels follow it
        Content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            Children = { icon, text },
        };
    }
}
