using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Hakata.Controls;
using Hakata.ViewModels;

namespace Hakata.Views.Main;

public partial class TranslationOptionsBar : UserControl
{
    PresetsViewModel? attachedPresets;

    internal TextBox PresetNameInput => NewPresetBox;

    public TranslationOptionsBar()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => SyncPresetSubscription();
        AttachedToVisualTree += (_, _) => SyncPresetSubscription();
        DetachedFromVisualTree += (_, _) => DetachPresets();
        if (SavePresetButton.Flyout is { } flyout)
        {
            flyout.Opened += (_, _) => Dispatcher.UIThread.Post(() =>
            {
                NewPresetBox.Focus();
                NewPresetBox.SelectAll();
            }, DispatcherPriority.Input);
        }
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
