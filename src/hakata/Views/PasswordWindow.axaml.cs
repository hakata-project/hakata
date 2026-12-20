using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Hakata.Infrastructure;
using Material.Icons;

namespace Hakata.Views;

/// <summary>The profile-password dialog. Unlock mode has one field and a wrong password keeps the
/// dialog open with an error; set mode needs the password twice and confirms only when they match.</summary>
public partial class PasswordWindow : Window
{
    public sealed record ProfileUnlockResult(byte[]? Dek, bool SwitchProfile, bool ResetProfile = false);

    readonly bool setMode;
    readonly Func<string, bool>? tryUnlock;
    readonly string? profileName;
    readonly string? lockoutScope;
    internal readonly TaskCompletionSource<string?> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    bool switchRequested;
    bool resetRequested;
    bool isChecking;
    bool confirmBlurred;

    public PasswordWindow() : this(setMode: false, tryUnlock: null) { }

    internal PasswordWindow(
        bool setMode,
        Func<string, bool>? tryUnlock,
        string? profileName = null,
        bool allowSwitchProfile = false,
        bool allowResetProfile = false,
        string? lockoutScope = null,
        string? titleOverride = null,
        string? hintOverride = null,
        string? okLabelOverride = null)
    {
        this.setMode = setMode;
        this.tryUnlock = tryUnlock;
        this.profileName = profileName;
        this.lockoutScope = lockoutScope;
        InitializeComponent();
        ConfirmBox.IsVisible = setMode;
        SwitchProfileButton.IsVisible = !setMode && allowSwitchProfile;
        ResetProfileButton.IsVisible = !setMode && allowResetProfile;
        Title = titleOverride ?? (setMode ? Loc.T("Dialog_SetProfilePasswordTitle") : Loc.T("Dialog_UnlockProfileTitle"));
        TitleText.Text = titleOverride ?? (setMode
            ? (string.IsNullOrWhiteSpace(profileName)
                ? Loc.T("Dialog_SetAProfilePasswordTitle")
                : Loc.T("Dialog_SetNamedProfilePasswordTitle", profileName))
            : string.IsNullOrWhiteSpace(profileName)
                ? Loc.T("Dialog_UnlockProfileTitle")
                : Loc.T("Dialog_UnlockNamedProfileTitle", profileName));
        HintText.Text = hintOverride ?? (setMode
            ? Loc.T("Dialog_SetPasswordHint")
            : allowResetProfile
                ? $"{Loc.T("Dialog_UnlockPasswordHint")} {Loc.T("Dialog_UnlockForgotHint")}"
                : Loc.T("Dialog_UnlockPasswordHint"));
        OkButton.Content = okLabelOverride ?? (setMode ? Loc.T("Dialog_SetPasswordButton") : Loc.T("Dialog_Unlock"));
        PasswordBox.TextChanged += (_, _) => Validate();
        ConfirmBox.TextChanged += (_, _) =>
        {
            if (string.IsNullOrEmpty(ConfirmBox.Text))
                confirmBlurred = false;
            Validate();
        };
        ConfirmBox.LostFocus += (_, _) =>
        {
            confirmBlurred = true;
            Validate();
        };
        Opened += (_, _) =>
        {
            if (PasswordBox.IsEnabled) PasswordBox.Focus();
            else FocusLockoutFallback();
        };
        Closing += (_, e) =>
        {
            if (isChecking && e.CloseReason is not (WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown))
                e.Cancel = true;
        };
        Validate();
    }

    static string LockoutMessage => Loc.T("Dialog_PasswordLockout");

    void OnToggleRevealPassword(object? sender, RoutedEventArgs e)
    {
        if (isChecking || !PasswordBox.IsEnabled) return;
        PasswordBox.RevealPassword = !PasswordBox.RevealPassword;
        RevealPasswordButton.Icon = PasswordBox.RevealPassword ? MaterialIconKind.VisibilityOff : MaterialIconKind.Visibility;
    }

    void OnToggleRevealConfirm(object? sender, RoutedEventArgs e)
    {
        if (isChecking || !ConfirmBox.IsEnabled) return;
        ConfirmBox.RevealPassword = !ConfirmBox.RevealPassword;
        RevealConfirmButton.Icon = ConfirmBox.RevealPassword ? MaterialIconKind.VisibilityOff : MaterialIconKind.Visibility;
    }

    void FocusLockoutFallback()
    {
        if (SwitchProfileButton is { IsVisible: true, IsEnabled: true })
            SwitchProfileButton.Focus();
        else if (ResetProfileButton is { IsVisible: true, IsEnabled: true })
            ResetProfileButton.Focus();
        else if (CancelButton is { IsVisible: true, IsEnabled: true })
            CancelButton.Focus();
    }

    void ApplyLockoutState()
    {
        PasswordBox.IsEnabled = false;
        RevealPasswordButton.IsEnabled = false;
        RevealConfirmButton.IsEnabled = false;
        OkButton.IsEnabled = false;
        ErrorText.Text = LockoutMessage;
        ErrorText.IsVisible = true;
        if (IsVisible &&
            !SwitchProfileButton.IsKeyboardFocusWithin &&
            !ResetProfileButton.IsKeyboardFocusWithin &&
            !CancelButton.IsKeyboardFocusWithin)
        {
            FocusLockoutFallback();
        }
    }

    void SetBusy(bool busy)
    {
        isChecking = busy;
        BusyBar.IsVisible = busy;
        var passwordEnabled = !busy && (setMode || !HistoryCrypto.IsUnlockLockedOutFor(lockoutScope));
        PasswordBox.IsEnabled = passwordEnabled;
        RevealPasswordButton.IsEnabled = passwordEnabled;
        ConfirmBox.IsEnabled = !busy;
        RevealConfirmButton.IsEnabled = !busy;
        SwitchProfileButton.IsEnabled = !busy;
        ResetProfileButton.IsEnabled = !busy;
        CancelButton.IsEnabled = !busy;
        if (busy) OkButton.IsEnabled = false;
        else Validate();
    }

    void Validate()
    {
        if (isChecking)
        {
            OkButton.IsEnabled = false;
            return;
        }
        if (!setMode && HistoryCrypto.IsUnlockLockedOutFor(lockoutScope))
        {
            ApplyLockoutState();
            return;
        }
        var password = PasswordBox.Text;
        var confirm = ConfirmBox.Text;
        var hasValidPassword = setMode ? !string.IsNullOrWhiteSpace(password) : password is { Length: > 0 };
        OkButton.IsEnabled = hasValidPassword
            && (!setMode || confirm == password);
        // set mode: say why OK is off instead of silently greying it out, deferring mismatch until
        // length matches or the user leaves ConfirmBox so the first keystroke doesn't flash red
        if (setMode && hasValidPassword && confirm is { Length: > 0 } && confirm != password &&
            (confirmBlurred || confirm.Length >= password!.Length))
        {
            ErrorText.Text = Loc.T("Dialog_PasswordsDoNotMatch");
            ErrorText.IsVisible = true;
        }
        else
        {
            ErrorText.IsVisible = false;
        }
    }

    async void OnOk(object? sender, RoutedEventArgs e)
    {
        if (isChecking) return;
        var password = PasswordBox.Text ?? "";
        if (setMode)
        {
            completion.TrySetResult(password);
            Close();
            return;
        }
        if (tryUnlock is not null)
        {
            SetBusy(true);
            ErrorText.IsVisible = false;
            bool ok;
            try
            {
                ok = await Task.Run(() => tryUnlock(password));
            }
            catch (Exception)
            {
                ok = false;
            }
            finally
            {
                SetBusy(false);
            }
            if (!IsVisible) return;
            if (!ok)
            {
                if (HistoryCrypto.IsUnlockLockedOutFor(lockoutScope))
                {
                    ApplyLockoutState();
                }
                else
                {
                    var remaining = HistoryCrypto.RemainingUnlockAttempts(lockoutScope);
                    ErrorText.Text = remaining > 0
                        ? Loc.T("Dialog_WrongPasswordRemaining", remaining)
                        : Loc.T("Dialog_WrongPassword");
                    ErrorText.IsVisible = true;
                    PasswordBox.Focus();
                    PasswordBox.SelectAll();
                }
                return;
            }
        }
        completion.TrySetResult(password);
        Close();
    }

    void OnSwitchProfile(object? sender, RoutedEventArgs e)
    {
        if (isChecking) return;
        switchRequested = true;
        completion.TrySetResult(null);
        Close();
    }

    async void OnResetProfile(object? sender, RoutedEventArgs e) => await SafeUi.Guard(async () =>
    {
        if (isChecking) return;
        var label = string.IsNullOrWhiteSpace(profileName) ? Loc.T("Dialog_ThisProfile") : $"'{profileName}'";
        var confirmed = await ConfirmWindow.AskAsync(
            this,
            Loc.T("Dialog_ResetProfileConfirmTitle", label),
            Loc.T("Dialog_ResetProfileConfirmMessage"),
            Loc.T("Dialog_ResetProfileButton"),
            isDanger: true);
        if (!confirmed) return;
        resetRequested = true;
        completion.TrySetResult(null);
        Close();
    });

    void OnCancel(object? sender, RoutedEventArgs e)
    {
        if (isChecking) return;
        ModalUi.Cancel(this, completion);
    }

    void PrepareStartupLocation(Window? owner)
    {
        WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
    }

    /// <summary>Unlock mode: the dialog stays open on a wrong password; null when cancelled.</summary>
    public static Task<string?> PromptUnlockAsync(
        Window? owner,
        Func<string, bool> tryUnlock,
        string? profileName = null,
        string? lockoutScope = null,
        string? titleOverride = null,
        string? hintOverride = null,
        string? okLabelOverride = null)
    {
        var window = new PasswordWindow(
            setMode: false,
            tryUnlock,
            profileName: profileName,
            lockoutScope: lockoutScope,
            titleOverride: titleOverride,
            hintOverride: hintOverride,
            okLabelOverride: okLabelOverride);
        window.PrepareStartupLocation(owner);
        return ModalUi.ShowModal(window, window.completion, owner);
    }

    /// <summary>Profile-level unlock: unwraps the profile DEK before settings and history load, and
    /// optionally lets the user switch to another profile if they forgot the password.</summary>
    public static async Task<ProfileUnlockResult> PromptProfileUnlockAsync(
        Window? owner, string profileDir, string profileName, bool allowSwitchProfile, bool allowResetProfile = false)
    {
        var dekGate = new System.Threading.Lock();
        byte[]? dek = null;
        var cancelled = false;
        var window = new PasswordWindow(setMode: false, pw =>
        {
            var unwrapped = HistoryCrypto.TryUnwrapPasswordFile(profileDir, pw);
            lock (dekGate)
            {
                if (cancelled)
                {
                    if (unwrapped is not null)
                        System.Security.Cryptography.CryptographicOperations.ZeroMemory(unwrapped);
                    return false;
                }
                if (dek is not null)
                    System.Security.Cryptography.CryptographicOperations.ZeroMemory(dek);
                dek = unwrapped;
                return dek is not null;
            }
        }, profileName, allowSwitchProfile, allowResetProfile, lockoutScope: profileDir);
        window.PrepareStartupLocation(owner);
        var password = await ModalUi.ShowModal(window, window.completion, owner);
        byte[]? resultDek;
        lock (dekGate)
        {
            if (password is null)
            {
                cancelled = true;
                if (dek is not null)
                {
                    System.Security.Cryptography.CryptographicOperations.ZeroMemory(dek);
                    dek = null;
                }
            }
            resultDek = dek;
        }
        return new ProfileUnlockResult(resultDek, window.switchRequested, window.resetRequested);
    }

    /// <summary>Set mode: returns the new password, or null when cancelled.</summary>
    public static Task<string?> PromptSetAsync(
        Window? owner,
        string? profileName = null,
        string? titleOverride = null,
        string? hintOverride = null,
        string? okLabelOverride = null)
    {
        var window = new PasswordWindow(
            setMode: true,
            tryUnlock: null,
            profileName: profileName,
            titleOverride: titleOverride,
            hintOverride: hintOverride,
            okLabelOverride: okLabelOverride);
        window.PrepareStartupLocation(owner);
        return ModalUi.ShowModal(window, window.completion, owner);
    }
}
