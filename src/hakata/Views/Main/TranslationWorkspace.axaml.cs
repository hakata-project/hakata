using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Hakata.Controls;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.ViewModels;

namespace Hakata.Views.Main;

public partial class TranslationWorkspace : UserControl
{
    readonly AutoScrollPin outputScrollPin;
    bool isExportingSound;
    bool hasFreshOutputSelection;
    bool bringCardIntoViewOnOpen;

    internal TextBox InputTextBox => InputBox;

    public TranslationWorkspace()
    {
        InitializeComponent();
        SpeakButton.AddHandler(PointerPressedEvent, OnSpeakForcePressed, RoutingStrategies.Tunnel);
        outputScrollPin = new AutoScrollPin(OutputScroll, postToBackground: true);

        OutputBox.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty)
            {
                hasFreshOutputSelection = false;
            }
            else if ((e.Property == TextBox.SelectionStartProperty || e.Property == TextBox.SelectionEndProperty) &&
                     OutputBox.IsFocused && DataContext is TranslateViewModel { InsightsVisible: true })
            {
                hasFreshOutputSelection = OutputBox.SelectionStart != OutputBox.SelectionEnd;
            }
        };

        AlternativesButton.Click += (_, _) => bringCardIntoViewOnOpen = true;
        InsightsButton.Click += (_, _) => bringCardIntoViewOnOpen = true;
        BackTranslateButton.Click += (_, _) => bringCardIntoViewOnOpen = true;
        VersionDiffButton.Click += (_, _) => bringCardIntoViewOnOpen = true;

        WatchResultCardVisibility(VersionDiffPanel, alwaysBringIntoView: true);
        WatchResultCardVisibility(BackTranslationPanel, alwaysBringIntoView: true);
        WatchResultCardVisibility(AlternativesPanel, alwaysBringIntoView: false);
        WatchResultCardVisibility(InsightsPanel, alwaysBringIntoView: false);
    }

    void WatchResultCardVisibility(ResultCard card, bool alwaysBringIntoView)
    {
        card.PropertyChanged += (_, e) =>
        {
            if (e.Property != IsVisibleProperty) return;
            if (ReferenceEquals(card, InsightsPanel) && !card.IsVisible)
                hasFreshOutputSelection = false;
            if (!card.IsVisible) return;
            var vm = DataContext as TranslateViewModel;
            if (!alwaysBringIntoView && !bringCardIntoViewOnOpen && vm?.IsExtraBusy != true)
                return;
            bringCardIntoViewOnOpen = false;
            Dispatcher.UIThread.Post(() =>
            {
                if (card.IsVisible) card.BringIntoView();
            }, DispatcherPriority.Loaded);
        };
    }

    public void FocusInput() => InputBox.Focus();

    public void ScrollOutputToEndIfPinned() => outputScrollPin.ScrollToEndIfPinned();

    public void ResetOutputScrollPin() => outputScrollPin.Reset();

    void OnInputAreaClick(object? sender, PointerPressedEventArgs e) => InputBox.Focus();

    void OnSpeakForcePressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is not TranslateViewModel vm) return;
        if (!e.KeyModifiers.HasFlag(KeyModifiers.Control)) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        e.Handled = true;
        vm.Speak.ForceToggleCommand.Execute(null);
    }

    async void OnPaste(object? sender, RoutedEventArgs e)
    {
        if (DataContext is TranslateViewModel vm)
            await SafeUi.Guard(vm.PasteAsync);
    }

    async void OnCopy(object? sender, RoutedEventArgs e)
    {
        if (DataContext is TranslateViewModel vm)
            await SafeUi.Guard(vm.CopyOutputAsync);
    }

    async void OnCopyAlternative(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not TranslateViewModel vm) return;
        if (sender is not Control { DataContext: Alternative { Text.Length: > 0 } alt }) return;
        await SafeUi.Guard(() => vm.CopyTextAsync(alt.Text));
    }

    async void OnCopyBackTranslation(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not TranslateViewModel vm || vm.BackTranslationText.Length == 0) return;
        await SafeUi.Guard(() => vm.CopyTextAsync(vm.BackTranslationText));
    }

    void OnOutputLostFocus(object? sender, RoutedEventArgs e)
    {
        if (DataContext is TranslateViewModel vm)
            vm.CommitOutputEdit();
    }

    void OnApplyAlternative(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not TranslateViewModel vm) return;
        if (sender is not Control { DataContext: Alternative { Text.Length: > 0 } alt }) return;
        if (vm.ApplyAlternative(alt.Text))
            OutputBox.CaretIndex = OutputBox.Text?.Length ?? 0;
    }

    async void OnApplyInsightVariant(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not TranslateViewModel vm) return;
        if (sender is not Control { DataContext: Alternative { Text.Length: > 0 } alt } control) return;
        var insight = FindInsightContext(control);
        var selStart = OutputBox.SelectionStart;
        var selEnd = OutputBox.SelectionEnd;
        if (selStart != selEnd && CanUseSelectionFastPath(OutputBox.Text, selStart, selEnd, insight))
        {
            hasFreshOutputSelection = false;
            var newCaret = vm.ApplyInsightVariant(insight, alt.Text, selStart, selEnd);
            if (newCaret < 0) return;
            OutputBox.SelectionStart = newCaret;
            OutputBox.SelectionEnd = newCaret;
            OutputBox.CaretIndex = newCaret;
            OutputBox.Focus();
            return;
        }
        hasFreshOutputSelection = false;

        if (vm.HasProvider)
        {
            await SafeUi.Guard(() => vm.ApplyInsightVariantAsync(insight, alt.Text));
            return;
        }

        var localCaret = vm.ApplyInsightVariant(insight, alt.Text, 0, 0);
        if (localCaret < 0) return;
        OutputBox.SelectionStart = localCaret;
        OutputBox.SelectionEnd = localCaret;
        OutputBox.CaretIndex = localCaret;
        OutputBox.Focus();
    }

    bool CanUseSelectionFastPath(string? output, int selStart, int selEnd, WordInsight? insight)
    {
        if (hasFreshOutputSelection) return true;
        if (string.IsNullOrEmpty(output) || insight is null) return false;
        var start = Math.Clamp(Math.Min(selStart, selEnd), 0, output.Length);
        var end = Math.Clamp(Math.Max(selStart, selEnd), 0, output.Length);
        if (end <= start) return false;
        var selected = output[start..end].Trim();
        if (selected.Length == 0) return false;
        return (!string.IsNullOrWhiteSpace(insight.Current) &&
                string.Equals(selected, insight.Current.Trim(), StringComparison.OrdinalIgnoreCase)) ||
               (!string.IsNullOrWhiteSpace(insight.Word) &&
                string.Equals(selected, insight.Word.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    static WordInsight? FindInsightContext(Control control)
    {
        for (var cur = control.Parent; cur is not null; cur = cur.Parent)
        {
            if (cur is StyledElement { DataContext: WordInsight insight })
                return insight;
        }
        return null;
    }

    async void OnExportSound(object? sender, RoutedEventArgs e) => await SafeUi.Guard(ExportSoundAsync);

    async Task ExportSoundAsync()
    {
        if (isExportingSound) return;
        if (DataContext is not TranslateViewModel vm) return;
        if (TopLevel.GetTopLevel(this) is not { } top) return;
        isExportingSound = true;
        try
        {
            var clip = await vm.Speak.ClipForExportAsync();
            if (clip is null) return;
            var (audio, mime) = clip.Value;
            var ext = mime switch
            {
                "audio/mpeg" => ".mp3",
                "audio/wav" or "audio/x-wav" => ".wav",
                "audio/ogg" => ".ogg",
                "audio/aiff" or "audio/x-aiff" => ".aiff",
                "audio/flac" => ".flac",
                "audio/webm" => ".webm",
                _ => ".audio",
            };
            var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = Loc.T("Workspace_SaveAudioTitle"),
                SuggestedFileName = "translation" + ext,
                DefaultExtension = ext.TrimStart('.'),
                FileTypeChoices = [new FilePickerFileType(Loc.T("Workspace_AudioFileType")) { Patterns = ["*" + ext] }],
            });
            if (file is null) return;
            await using var stream = await file.OpenWriteAsync();
            await stream.WriteAsync(audio);
            vm.Status = Loc.T("Workspace_AudioSaved", file.Name);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            vm.Status = ex.Message;
            vm.IsError = true;
        }
        finally
        {
            isExportingSound = false;
        }
    }
}
