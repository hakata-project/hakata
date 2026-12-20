using System;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using Hakata.Infrastructure;

namespace Hakata.ViewModels;

/// <summary>UI-framework-agnostic key identifiers for main and quick-translate shortcuts.</summary>
public enum ShortcutKey
{
    None,
    Enter,
    K,
    N,
    V,
    C,
    S,
    B,
    I,
    O,
    Comma,
    P,
    Q,
    Escape,
    Digit0,
    Digit1,
    Digit2,
    Digit3,
    Digit4,
    Digit5,
    Digit6,
    Digit7,
    Digit8,
    Digit9,
}

/// <summary>Keyboard shortcuts and the clipboard actions behind them, split out of
/// <see cref="TranslateViewModel"/>. The window forwards its tunnelled KeyDown here; the three
/// things a model cannot do itself - focus the source box, open the Settings dialog, reach the
/// clipboard - go through <see cref="KeyboardHost"/>, which MainWindow assigns at construction.</summary>
public partial class TranslateViewModel
{
    internal IKeyboardHost? KeyboardHost { get; set; }

    internal interface IKeyboardHost
    {
        void FocusInput();
        Task OpenSettingsAsync();
        Task<string?> GetClipboardTextAsync();
        Task<bool> SetClipboardTextAsync(string text);
        Task<bool> TriggerInsightsShortcutAsync() => Task.FromResult(false);
        void OpenQuickTranslate() { }
    }

    static bool TryResolvePrimaryModifier(bool ctrl, bool alt, bool meta, bool? isMacOsOverride, out bool primary)
    {
        var isMacOs = isMacOsOverride ?? OperatingSystem.IsMacOS();
        primary = isMacOs ? meta : ctrl;
        var disallowed = isMacOs ? (alt || ctrl) : (alt || meta);
        return !disallowed;
    }

    internal bool WillHandleShortcut(ShortcutKey key, bool ctrl, bool shift,
        bool alt = false, bool meta = false, bool allowPasteShortcut = true,
        bool allowWorkspaceShortcuts = true, bool allowEscapeCancel = true) =>
        WillHandleShortcutForPlatform(key, ctrl, shift, alt, meta, allowPasteShortcut, allowWorkspaceShortcuts, allowEscapeCancel, isMacOsOverride: null);

    internal bool WillHandleShortcutForPlatform(ShortcutKey key, bool ctrl, bool shift,
        bool alt = false, bool meta = false, bool allowPasteShortcut = true,
        bool allowWorkspaceShortcuts = true, bool allowEscapeCancel = true, bool? isMacOsOverride = null)
    {
        if (!TryResolvePrimaryModifier(ctrl, alt, meta, isMacOsOverride, out var primary)) return false;
        if (primary && !shift && key is ShortcutKey.Enter or ShortcutKey.N or ShortcutKey.I)
            return allowWorkspaceShortcuts;
        if (primary && !shift && key is ShortcutKey.K or ShortcutKey.B or ShortcutKey.Comma or ShortcutKey.P)
            return true;
        if (primary && shift && key is ShortcutKey.C or ShortcutKey.S or ShortcutKey.Q)
            return true;
        if (primary && shift && key == ShortcutKey.V)
            return allowPasteShortcut;
        if (primary && !shift && key is >= ShortcutKey.Digit1 and <= ShortcutKey.Digit9)
            return true;
        if (allowEscapeCancel && !primary && !shift && key == ShortcutKey.Escape &&
            (IsBusy || IsExtraBusy || Dictation.IsRecording || Dictation.IsTranscribing || Speak.IsSpeaking || Speak.IsExporting))
            return true;
        return false;
    }

    public Task<bool> HandleShortcutAsync(ShortcutKey key, bool ctrl, bool shift,
        bool alt = false, bool meta = false, bool allowPasteShortcut = true,
        bool allowWorkspaceShortcuts = true, bool allowEscapeCancel = true) =>
        HandleShortcutForPlatformAsync(key, ctrl, shift, alt, meta, allowPasteShortcut, allowWorkspaceShortcuts, allowEscapeCancel, isMacOsOverride: null);

    internal async Task<bool> HandleShortcutForPlatformAsync(ShortcutKey key, bool ctrl, bool shift,
        bool alt = false, bool meta = false, bool allowPasteShortcut = true,
        bool allowWorkspaceShortcuts = true, bool allowEscapeCancel = true, bool? isMacOsOverride = null)
    {
        if (!TryResolvePrimaryModifier(ctrl, alt, meta, isMacOsOverride, out var primary)) return false;

        if (primary && !shift && key == ShortcutKey.Enter)
        {
            if (!allowWorkspaceShortcuts) return false;
            // Route through the command so its re-entry guard applies: a second Ctrl+Enter must not start
            // a run that cancels the one already streaming.
            if (TranslateCommand.CanExecute(null)) TranslateCommand.Execute(null);
            return true;
        }

        if (primary && !shift && key == ShortcutKey.K)
        {
            KeyboardHost?.FocusInput();
            return true;
        }

        if (primary && !shift && key == ShortcutKey.N)
        {
            if (!allowWorkspaceShortcuts) return false;
            ClearAllCommand.Execute(null);
            KeyboardHost?.FocusInput();
            return true;
        }

        if (primary && !shift && key == ShortcutKey.I)
        {
            if (!allowWorkspaceShortcuts) return false;
            if (KeyboardHost is { } host && await host.TriggerInsightsShortcutAsync())
                return true;
            if (InsightsCommand.CanExecute(null))
                await InsightsCommand.ExecuteAsync(null);
            return true;
        }

        if (primary && shift && key == ShortcutKey.V)
        {
            if (!allowPasteShortcut) return false;
            await PasteAsync();
            return true;
        }

        if (primary && shift && key == ShortcutKey.C)
        {
            await CopyOutputAsync();
            return true;
        }

        if (primary && shift && key == ShortcutKey.S)
        {
            if (SwapCommand.CanExecute(null)) SwapCommand.Execute(null);
            return true;
        }

        if (primary && shift && key == ShortcutKey.Q)
        {
            KeyboardHost?.OpenQuickTranslate();
            return true;
        }

        if (primary && !shift && key == ShortcutKey.B)
        {
            Chrome.ToggleSidebarCommand.Execute(null);
            return true;
        }

        if (primary && !shift && key == ShortcutKey.Comma)
        {
            if (KeyboardHost is { } host) await host.OpenSettingsAsync();
            return true;
        }

        // quick preset switch: the options panel can be hidden, so the picker is not always reachable
        if (primary && !shift && key is >= ShortcutKey.Digit1 and <= ShortcutKey.Digit9)
        {
            Presets.SelectIndex(key - ShortcutKey.Digit1);
            return true;
        }
        if (primary && !shift && key == ShortcutKey.P)
        {
            Presets.CycleNext();
            return true;
        }

        if (allowEscapeCancel && !primary && !shift && key == ShortcutKey.Escape)
        {
            if (IsBusy || IsExtraBusy || Dictation.IsRecording || Dictation.IsTranscribing || Speak.IsSpeaking || Speak.IsExporting)
            {
                Cancel();
                return true;
            }
        }

        return false;
    }

    /// <summary>Ctrl+Shift+V and the paste button: the clipboard's text into the source box.</summary>
    public async Task PasteAsync()
    {
        if (KeyboardHost is not { } host) return;
        if (await host.GetClipboardTextAsync() is { Length: > 0 } text)
        {
            if (IsError || (!IsBusy && !Dictation.IsRecording && !Dictation.IsTranscribing))
            {
                Status = "";
                IsError = false;
            }
            InputText = text;
            host.FocusInput();
        }
        else
        {
            Status = Loc.T("VM_Translate_ClipboardEmpty");
        }
    }

    /// <summary>The copy button: the translation onto the clipboard.</summary>
    [RelayCommand]
    public Task CopyOutputAsync()
    {
        if (string.IsNullOrEmpty(OutputText)) return Task.CompletedTask;
        return CopyTextAsync(OutputText);
    }

    /// <summary>Copies text and shows a two-second "Copied" acknowledgement - not the loss of the
    /// run's own status line, which comes back when the acknowledgement ends.</summary>
    public async Task CopyTextAsync(string text)
    {
        if (KeyboardHost is { } host)
        {
            if (!await host.SetClipboardTextAsync(text))
            {
                copiedStatusText = null;
                Cts.CancelAndDispose(ref copyStatusCts);
                Status = Loc.T("VM_Translate_CopyFailed");
                IsError = true;
                return;
            }
        }
        var copiedText = Loc.T("VM_Translate_Copied");
        if (!string.Equals(Status, copiedStatusText, StringComparison.Ordinal) &&
            !string.Equals(Status, copiedText, StringComparison.Ordinal))
        {
            statusBeforeCopy = Status;
            isErrorBeforeCopy = IsError;
            isTranslationErrorBeforeCopy = isTranslationError;
            showingStaleBeforeCopy = ShowStaleStatus;
            statusDetailBeforeCopy = StatusDetail;
            statusSettingsTabBeforeCopy = StatusSettingsTab;
        }
        copiedStatusText = copiedText;
        Status = copiedText;
        var nextCts = Cts.Replace(ref copyStatusCts, cancelPrevious: true);
        _ = RestoreStatusAfterCopyAsync(nextCts.Token);
    }

    CancellationTokenSource? copyStatusCts;
    string? copiedStatusText;
    string statusBeforeCopy = "";
    bool isErrorBeforeCopy;
    bool isTranslationErrorBeforeCopy;
    bool showingStaleBeforeCopy;
    string? statusDetailBeforeCopy;
    int? statusSettingsTabBeforeCopy;

    async Task RestoreStatusAfterCopyAsync(CancellationToken token)
    {
        try { await Task.Delay(2000, token); }
        catch (OperationCanceledException) { return; }
        if (!disposed && string.Equals(Status, copiedStatusText, StringComparison.Ordinal))
        {
            copiedStatusText = null;
            Status = statusBeforeCopy;
            IsError = isErrorBeforeCopy;
            isTranslationError = isTranslationErrorBeforeCopy;
            showingStaleStatus = showingStaleBeforeCopy && IsStale && !isErrorBeforeCopy;
            StatusDetail = statusDetailBeforeCopy;
            StatusSettingsTab = statusSettingsTabBeforeCopy;
            NotifyStatusPresentation();
            OnPropertyChanged(nameof(CanRetry));
        }
    }
}
