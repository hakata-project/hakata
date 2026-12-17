using System.Collections;
using System.Collections.Generic;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data;

namespace Hakata.Controls;

/// <summary>
/// One quality-tier routing row (tier label, provider picker, model picker, reasoning effort picker)
/// in <see cref="Views.Settings.ModelsPage"/>. Template lives in App.axaml.
/// </summary>
public class TierRoutingRow : TemplatedControl
{
    public static readonly StyledProperty<string?> TitleProperty =
        AvaloniaProperty.Register<TierRoutingRow, string?>(nameof(Title));

    public static readonly StyledProperty<string?> SubtitleProperty =
        AvaloniaProperty.Register<TierRoutingRow, string?>(nameof(Subtitle));

    public static readonly StyledProperty<bool> ShowProviderProperty =
        AvaloniaProperty.Register<TierRoutingRow, bool>(nameof(ShowProvider));

    public static readonly StyledProperty<IEnumerable?> ProvidersProperty =
        AvaloniaProperty.Register<TierRoutingRow, IEnumerable?>(nameof(Providers));

    public static readonly StyledProperty<object?> SelectedProviderProperty =
        AvaloniaProperty.Register<TierRoutingRow, object?>(nameof(SelectedProvider),
            defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<IDataTemplate?> ProviderTemplateProperty =
        AvaloniaProperty.Register<TierRoutingRow, IDataTemplate?>(nameof(ProviderTemplate));

    public static readonly StyledProperty<string?> ProviderToolTipProperty =
        AvaloniaProperty.Register<TierRoutingRow, string?>(nameof(ProviderToolTip));

    public static readonly StyledProperty<string?> ProviderAutomationNameProperty =
        AvaloniaProperty.Register<TierRoutingRow, string?>(nameof(ProviderAutomationName));

    public static readonly StyledProperty<string?> ModelTextProperty =
        AvaloniaProperty.Register<TierRoutingRow, string?>(nameof(ModelText),
            defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<IEnumerable<string>?> ModelsProperty =
        AvaloniaProperty.Register<TierRoutingRow, IEnumerable<string>?>(nameof(Models));

    public static readonly StyledProperty<IEnumerable<string>?> FavoriteModelsProperty =
        AvaloniaProperty.Register<TierRoutingRow, IEnumerable<string>?>(nameof(FavoriteModels));

    public static readonly StyledProperty<ICommand?> ToggleFavoriteCommandProperty =
        AvaloniaProperty.Register<TierRoutingRow, ICommand?>(nameof(ToggleFavoriteCommand));

    public static readonly StyledProperty<string?> ModelPlaceholderProperty =
        AvaloniaProperty.Register<TierRoutingRow, string?>(nameof(ModelPlaceholder));

    public static readonly StyledProperty<string?> ModelToolTipProperty =
        AvaloniaProperty.Register<TierRoutingRow, string?>(nameof(ModelToolTip));

    public static readonly StyledProperty<string?> ModelAutomationNameProperty =
        AvaloniaProperty.Register<TierRoutingRow, string?>(nameof(ModelAutomationName));

    public static readonly StyledProperty<IEnumerable?> EffortsProperty =
        AvaloniaProperty.Register<TierRoutingRow, IEnumerable?>(nameof(Efforts));

    public static readonly StyledProperty<object?> SelectedEffortProperty =
        AvaloniaProperty.Register<TierRoutingRow, object?>(nameof(SelectedEffort),
            defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<IDataTemplate?> EffortTemplateProperty =
        AvaloniaProperty.Register<TierRoutingRow, IDataTemplate?>(nameof(EffortTemplate));

    public static readonly StyledProperty<string?> EffortToolTipProperty =
        AvaloniaProperty.Register<TierRoutingRow, string?>(nameof(EffortToolTip));

    public static readonly StyledProperty<string?> EffortAutomationNameProperty =
        AvaloniaProperty.Register<TierRoutingRow, string?>(nameof(EffortAutomationName));

    public string? Title
    {
        get => GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public string? Subtitle
    {
        get => GetValue(SubtitleProperty);
        set => SetValue(SubtitleProperty, value);
    }

    public bool ShowProvider
    {
        get => GetValue(ShowProviderProperty);
        set => SetValue(ShowProviderProperty, value);
    }

    public IEnumerable? Providers
    {
        get => GetValue(ProvidersProperty);
        set => SetValue(ProvidersProperty, value);
    }

    public object? SelectedProvider
    {
        get => GetValue(SelectedProviderProperty);
        set => SetValue(SelectedProviderProperty, value);
    }

    public IDataTemplate? ProviderTemplate
    {
        get => GetValue(ProviderTemplateProperty);
        set => SetValue(ProviderTemplateProperty, value);
    }

    public string? ProviderToolTip
    {
        get => GetValue(ProviderToolTipProperty);
        set => SetValue(ProviderToolTipProperty, value);
    }

    public string? ProviderAutomationName
    {
        get => GetValue(ProviderAutomationNameProperty);
        set => SetValue(ProviderAutomationNameProperty, value);
    }

    public string? ModelText
    {
        get => GetValue(ModelTextProperty);
        set => SetValue(ModelTextProperty, value);
    }

    public IEnumerable<string>? Models
    {
        get => GetValue(ModelsProperty);
        set => SetValue(ModelsProperty, value);
    }

    public IEnumerable<string>? FavoriteModels
    {
        get => GetValue(FavoriteModelsProperty);
        set => SetValue(FavoriteModelsProperty, value);
    }

    public ICommand? ToggleFavoriteCommand
    {
        get => GetValue(ToggleFavoriteCommandProperty);
        set => SetValue(ToggleFavoriteCommandProperty, value);
    }

    public string? ModelPlaceholder
    {
        get => GetValue(ModelPlaceholderProperty);
        set => SetValue(ModelPlaceholderProperty, value);
    }

    public string? ModelToolTip
    {
        get => GetValue(ModelToolTipProperty);
        set => SetValue(ModelToolTipProperty, value);
    }

    public string? ModelAutomationName
    {
        get => GetValue(ModelAutomationNameProperty);
        set => SetValue(ModelAutomationNameProperty, value);
    }

    public IEnumerable? Efforts
    {
        get => GetValue(EffortsProperty);
        set => SetValue(EffortsProperty, value);
    }

    public object? SelectedEffort
    {
        get => GetValue(SelectedEffortProperty);
        set => SetValue(SelectedEffortProperty, value);
    }

    public IDataTemplate? EffortTemplate
    {
        get => GetValue(EffortTemplateProperty);
        set => SetValue(EffortTemplateProperty, value);
    }

    public string? EffortToolTip
    {
        get => GetValue(EffortToolTipProperty);
        set => SetValue(EffortToolTipProperty, value);
    }

    public string? EffortAutomationName
    {
        get => GetValue(EffortAutomationNameProperty);
        set => SetValue(EffortAutomationNameProperty, value);
    }
}
