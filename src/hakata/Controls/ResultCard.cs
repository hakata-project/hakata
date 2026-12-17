using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;

namespace Hakata.Controls;

/// <summary>
/// A dismissible card in the translation output pane: header title, optional action buttons,
/// close button, optional status/error description, and body content. Template lives in App.axaml.
/// </summary>
public class ResultCard : ContentControl
{
    public static readonly StyledProperty<string?> HeaderProperty =
        AvaloniaProperty.Register<ResultCard, string?>(nameof(Header));

    public static readonly StyledProperty<object?> HeaderActionsProperty =
        AvaloniaProperty.Register<ResultCard, object?>(nameof(HeaderActions));

    public static readonly StyledProperty<string?> DescriptionProperty =
        AvaloniaProperty.Register<ResultCard, string?>(nameof(Description));

    public static readonly StyledProperty<bool> DescriptionIsErrorProperty =
        AvaloniaProperty.Register<ResultCard, bool>(nameof(DescriptionIsError));

    public static readonly StyledProperty<ICommand?> CloseCommandProperty =
        AvaloniaProperty.Register<ResultCard, ICommand?>(nameof(CloseCommand));

    public static readonly StyledProperty<string?> CloseTipProperty =
        AvaloniaProperty.Register<ResultCard, string?>(nameof(CloseTip));

    public static readonly StyledProperty<string?> CloseAutomationNameProperty =
        AvaloniaProperty.Register<ResultCard, string?>(nameof(CloseAutomationName));

    public string? Header
    {
        get => GetValue(HeaderProperty);
        set => SetValue(HeaderProperty, value);
    }

    public object? HeaderActions
    {
        get => GetValue(HeaderActionsProperty);
        set => SetValue(HeaderActionsProperty, value);
    }

    public string? Description
    {
        get => GetValue(DescriptionProperty);
        set => SetValue(DescriptionProperty, value);
    }

    public bool DescriptionIsError
    {
        get => GetValue(DescriptionIsErrorProperty);
        set => SetValue(DescriptionIsErrorProperty, value);
    }

    public ICommand? CloseCommand
    {
        get => GetValue(CloseCommandProperty);
        set => SetValue(CloseCommandProperty, value);
    }

    public string? CloseTip
    {
        get => GetValue(CloseTipProperty);
        set => SetValue(CloseTipProperty, value);
    }

    public string? CloseAutomationName
    {
        get => GetValue(CloseAutomationNameProperty);
        set => SetValue(CloseAutomationNameProperty, value);
    }
}
