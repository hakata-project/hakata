using Avalonia.Controls;
using Avalonia.Input;
using Hakata.Infrastructure;
using Hakata.ViewModels;

namespace Hakata.Views.Main;

public partial class TranslationOptionsBar : UserControl
{
    PresetsViewModel? attachedPresets;

    internal TextBox PresetNameInput => NewPresetBox;

    public TranslationOptionsBar()
    {
        InitializeComponent();
        SourceBox.ItemFilter = FuzzyMatch.Matches;
        TargetBox.ItemFilter = FuzzyMatch.Matches;
        DataContextChanged += (_, _) => SyncPresetSubscription();
        AttachedToVisualTree += (_, _) => SyncPresetSubscription();
        DetachedFromVisualTree += (_, _) => DetachPresets();
    }

    void SyncPresetSubscription()
    {
        var next = (DataContext as TranslateViewModel)?.Presets;
        if (ReferenceEquals(attachedPresets, next)) return;
        DetachPresets();
        attachedPresets = next;
        if (attachedPresets is not null)
            attachedPresets.PresetCommitted += OnPresetCommitted;
    }

    void DetachPresets()
    {
        if (attachedPresets is null) return;
        attachedPresets.PresetCommitted -= OnPresetCommitted;
        attachedPresets = null;
    }

    void OnPresetCommitted() => SavePresetButton.Flyout?.Hide();

    void OnNewPresetKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || DataContext is not TranslateViewModel vm) return;
        e.Handled = true;
        if (vm.Presets.AddPresetCommand.CanExecute(null))
            vm.Presets.AddPresetCommand.Execute(null);
    }
}
