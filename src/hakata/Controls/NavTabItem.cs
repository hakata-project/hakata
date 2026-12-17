using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Material.Icons;
using Material.Icons.Avalonia;

namespace Hakata.Controls;

/// <summary>
/// A navigation rail <see cref="TabItem"/> whose header pairs a Material icon with a label.
/// </summary>
public class NavTabItem : TabItem
{
    public static new readonly StyledProperty<MaterialIconKind> IconProperty =
        AvaloniaProperty.Register<NavTabItem, MaterialIconKind>(nameof(Icon));

    public static readonly StyledProperty<string?> LabelProperty =
        AvaloniaProperty.Register<NavTabItem, string?>(nameof(Label));

    static NavTabItem()
    {
        IconProperty.Changed.AddClassHandler<NavTabItem>((t, _) => t.ScheduleRebuild());
        LabelProperty.Changed.AddClassHandler<NavTabItem>((t, _) => t.ScheduleRebuild());
    }

    bool initializing;
    bool needsRebuild;

    public NavTabItem()
    {
        Classes.Add("nav");
    }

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

    public new MaterialIconKind Icon
    {
        get => GetValue(IconProperty);
        set => SetValue(IconProperty, value);
    }

    public string? Label
    {
        get => GetValue(LabelProperty);
        set => SetValue(LabelProperty, value);
    }

    void Rebuild()
    {
        Header = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 9,
            Children =
            {
                new MaterialIcon { Kind = Icon, IconSize = 16 },
                new TextBlock { Text = Label ?? "", VerticalAlignment = VerticalAlignment.Center },
            },
        };
    }
}
