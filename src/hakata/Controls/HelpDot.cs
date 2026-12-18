using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Hakata.Infrastructure;

namespace Hakata.Controls;

/// <summary>
/// The small "?" beside a settings field. Hover shows the explanation as a tooltip, a click opens it
/// as a flyout, and keyboard or screen-reader users get it through the automation name: the old
/// TextBlock could only be discovered with a mouse.
/// </summary>
public class HelpDot : Button
{
    public static readonly StyledProperty<string?> ExplanationProperty =
        AvaloniaProperty.Register<HelpDot, string?>(nameof(Explanation));

    public HelpDot()
    {
        Content = "?";
        Focusable = true;
        Cursor = new Cursor(StandardCursorType.Help);
        Click += OnClick;
        Sync();
    }

    public string? Explanation
    {
        get => GetValue(ExplanationProperty);
        set => SetValue(ExplanationProperty, value);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Loc.Instance.LanguageChanged -= OnLanguageChanged;
        Loc.Instance.LanguageChanged += OnLanguageChanged;
        Sync();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Loc.Instance.LanguageChanged -= OnLanguageChanged;
        base.OnDetachedFromVisualTree(e);
    }

    void OnLanguageChanged() => Sync();

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ExplanationProperty) Sync();
    }

    void Sync()
    {
        AutomationProperties.SetName(this, Explanation ?? Loc.T("Controls_HelpDot_Help"));
        ToolTip.SetTip(this, Explanation);
    }

    void OnClick(object? sender, RoutedEventArgs e)
    {
        if (FlyoutBase.GetAttachedFlyout(this) is { IsOpen: true } existing)
        {
            existing.Hide();
            return;
        }
        if (Explanation is not { Length: > 0 } text) return;
        var flyout = new Flyout
        {
            Content = new TextBlock
            {
                Text = text,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 320,
                FontSize = 12,
            },
        };
        FlyoutBase.SetAttachedFlyout(this, flyout);
        flyout.ShowAt(this);
    }
}
