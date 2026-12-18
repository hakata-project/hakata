using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Hakata.Infrastructure;

namespace Hakata.Views;

/// <summary>The profile-password dialog. Unlock mode has one field and a wrong password keeps the
/// dialog open with an error; set mode needs the password twice and confirms only when they match.</summary>
public partial class PasswordWindow : Window
{
    public sealed record ProfileUnlockResult(byte[]? Dek, bool SwitchProfile, bool ResetProfile = false);

    readonly bool setMode;
    readonly Func<string, bool>? tryUnlock;
    readonly string? profileName;
    internal readonly TaskCompletionSource<string?> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    bool switchRequested;
    bool resetRequested;

    public PasswordWindow() : this(setMode: false, tryUnlock: null) { }

    PasswordWindow(bool setMode, Func<string, bool>? tryUnlock, string? profileName = null, bool allowSwitchProfile = false, bool allowResetProfile = false)
    {
        this.setMode = setMode;
        this.tryUnlock = tryUnlock;
        this.profileName = profileName;
        InitializeComponent();
        ConfirmBox.IsVisible = setMode;
        SwitchProfileButton.IsVisible = !setMode && allowSwitchProfile;
        ResetProfileButton.IsVisible = !setMode && allowResetProfile;
        Title = setMode ? Loc.T("Dialog_SetProfilePasswordTitle") : Loc.T("Dialog_UnlockProfileTitle");
        TitleText.Text = setMode
            ? Loc.T("Dialog_SetAProfilePasswordTitle")
            : string.IsNullOrWhiteSpace(profileName)
                ? Loc.T("Dialog_UnlockProfileTitle")
                : Loc.T("Dialog_UnlockNamedProfileTitle", profileName);
        HintText.Text = setMode
            ? Loc.T("Dialog_SetPasswordHint")
            : Loc.T("Dialog_UnlockPasswordHint");
        OkButton.Content = setMode ? Loc.T("Dialog_SetPasswordButton") : Loc.T("Dialog_Unlock");
        PasswordBox.TextChanged += (_, _) => Validate();
        ConfirmBox.TextChanged += (_, _) => Validate();
        Opened += (_, _) =>
        {
            if (PasswordBox.IsEnabled) PasswordBox.Focus();
            else CancelButton.Focus();
        };
        Validate();
    }

    static string LockoutMessage => Loc.T("Dialog_PasswordLockout");

    void ApplyLockoutState()
    {
        PasswordBox.IsEnabled = false;
        OkButton.IsEnabled = false;
        ErrorText.Text = LockoutMessage;
        ErrorText.IsVisible = true;
    }

    void Validate()
    {
        if (!setMode && HistoryCrypto.IsUnlockLockedOut)
        {
            ApplyLockoutState();
            return;
        }
        var password = PasswordBox.Text;
        var confirm = ConfirmBox.Text;
        OkButton.IsEnabled = password is { Length: > 0 }
            && (!setMode || confirm == password);
        // set mode: say why OK is off instead of silently greying it out (unlock mode shows
        // "Wrong password" from OnOk; any keystroke clears the message again here)
        if (setMode && password is { Length: > 0 } && confirm is { Length: > 0 } && confirm != password)
        {
            ErrorText.Text = Loc.T("Dialog_PasswordsDoNotMatch");
            ErrorText.IsVisible = true;
        }
        else
        {
            ErrorText.IsVisible = false;
        }
    }

    void OnOk(object? sender, RoutedEventArgs e)
    {
        var password = PasswordBox.Text ?? "";
        if (setMode)
        {
            completion.TrySetResult(password);
            Close();
            return;
        }
        if (tryUnlock is not null && !tryUnlock(password))
        {
            if (HistoryCrypto.IsUnlockLockedOut)
            {
                ApplyLockoutState();
            }
            else
            {
                ErrorText.Text = Loc.T("Dialog_WrongPassword");
                ErrorText.IsVisible = true;
                PasswordBox.Focus();
                PasswordBox.SelectAll();
            }
            return;
        }
        completion.TrySetResult(password);
        Close();
    }

    void OnSwitchProfile(object? sender, RoutedEventArgs e)
    {
        switchRequested = true;
        completion.TrySetResult(null);
        Close();
    }

    async void OnResetProfile(object? sender, RoutedEventArgs e) => await SafeUi.Guard(async () =>
    {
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

    void OnCancel(object? sender, RoutedEventArgs e) => ModalUi.Cancel(this, completion);

    void PrepareStartupLocation(Window? owner)
    {
        WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
    }

    /// <summary>Unlock mode: the dialog stays open on a wrong password; null when cancelled.</summary>
    public static Task<string?> PromptUnlockAsync(Window? owner, Func<string, bool> tryUnlock)
    {
        var window = new PasswordWindow(setMode: false, tryUnlock);
        window.PrepareStartupLocation(owner);
        return ModalUi.ShowModal(window, window.completion, owner);
    }

    /// <summary>Profile-level unlock: unwraps the profile DEK before settings and history load, and
    /// optionally lets the user switch to another profile if they forgot the password.</summary>
    public static async Task<ProfileUnlockResult> PromptProfileUnlockAsync(
        Window? owner, string profileDir, string profileName, bool allowSwitchProfile, bool allowResetProfile = false)
    {
        byte[]? dek = null;
        var window = new PasswordWindow(setMode: false, pw =>
        {
            dek = HistoryCrypto.TryUnwrapPasswordFile(profileDir, pw);
            return dek is not null;
        }, profileName, allowSwitchProfile, allowResetProfile);
        window.PrepareStartupLocation(owner);
        await ModalUi.ShowModal(window, window.completion, owner);
        return new ProfileUnlockResult(dek, window.switchRequested, window.resetRequested);
    }

    /// <summary>Set mode: returns the new password, or null when cancelled.</summary>
    public static Task<string?> PromptSetAsync(Window? owner)
    {
        var window = new PasswordWindow(setMode: true, null);
        window.PrepareStartupLocation(owner);
        return ModalUi.ShowModal(window, window.completion, owner);
    }
}
