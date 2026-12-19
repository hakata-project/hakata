using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Hakata.Infrastructure;
using Hakata.Services;
using Hakata.ViewModels;

namespace Hakata.Views.Settings;

public partial class ProfilesPage : UserControl
{
    History? history;
    SettingsService? settingsService;
    Window? owner;

    public ProfilesPage()
    {
        InitializeComponent();
        OnEnterKey(NewProfileNameBox, () =>
        {
            if (DataContext is ProfilesViewModel profiles && profiles.CreateCommand.CanExecute(null))
                profiles.CreateCommand.Execute(null);
        });
        OnEnterKey(RenameProfileNameBox, () =>
        {
            if (DataContext is ProfilesViewModel profiles && profiles.RenameCommand.CanExecute(null))
                profiles.RenameCommand.Execute(null);
        });
        OnEnterKey(CloneProfileNameBox, () => _ = ExecuteCloneAsync());
    }

    internal TextBox RenameProfileBox => RenameProfileNameBox;

    public void Initialize(History historyStore, SettingsService? settings, Window ownerWindow)
    {
        history = historyStore;
        settingsService = settings;
        owner = ownerWindow;
    }

    internal void Clear()
    {
        history = null;
        settingsService = null;
        owner = null;
    }

    static void OnEnterKey(TextBox box, Action action) =>
        box.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            action();
        };

    void OnStartCloneClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not ProfilesViewModel profiles) return;
        if (profiles.StartCloneCommand.CanExecute(null))
        {
            profiles.StartCloneCommand.Execute(null);
            CloneProfileNameBox.Focus();
            CloneProfileNameBox.SelectAll();
        }
    }

    internal async void OnCloneConfirmClick(object? sender, RoutedEventArgs e) => await ExecuteCloneAsync();

    internal async Task ExecuteCloneAsync()
    {
        if (DataContext is not ProfilesViewModel profiles || owner is null) return;
        if (profiles.Selected is not { } row || row.Running) return;
        try
        {
            byte[]? sourceDek = null;
            var ownsSourceDek = false;
            try
            {
                using var guard = row.IsRunning ? null : TryAcquireNonRunningGuard(profiles, row.Dir);
                if (!row.IsRunning && guard is null) return;
                if (row.IsProtected)
                {
                    sourceDek = await UnlockKeyAsync(row);
                    if (sourceDek is null) return;
                    ownsSourceDek = true;
                }
                else if (row.IsRunning)
                {
                    sourceDek = history?.DataKey ?? HistoryCrypto.LoadKey(row.Dir);
                }
                var fallback = row.IsRunning ? settingsService?.Settings : null;
                profiles.CloneSelectedWithKey(sourceDek, fallback);
            }
            finally
            {
                if (ownsSourceDek && sourceDek is not null)
                    CryptographicOperations.ZeroMemory(sourceDek);
            }
        }
        catch (Exception ex)
        {
            Program.LogCrash(ex);
            profiles.Say(Loc.T("Settings_Profiles_Clone_Error", row.Name, ex.Message), error: true);
        }
    }

    void OnProfileSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (DataContext is not ProfilesViewModel profiles || sender is not ListBox list) return;
        profiles.SetSelection(list.SelectedItems?.OfType<ProfilesViewModel.ProfileRow>() ?? []);
    }

    void OnProfileDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is not Visual visual ||
            visual.FindAncestorOfType<ListBoxItem>(includeSelf: true) is null)
            return;
        if (DataContext is not ProfilesViewModel profiles) return;
        if (profiles.Selected is { IsRunning: false } && profiles.SwitchToCommand.CanExecute(profiles.Selected))
            profiles.SwitchToCommand.Execute(profiles.Selected);
    }

    void OnRowSwitchClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not ProfilesViewModel profiles) return;
        if (sender is Control { DataContext: ProfilesViewModel.ProfileRow row } &&
            profiles.SwitchToCommand.CanExecute(row))
        {
            profiles.SwitchToCommand.Execute(row);
        }
    }

    void OnRowFocusClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not ProfilesViewModel profiles) return;
        if (sender is Control { DataContext: ProfilesViewModel.ProfileRow row })
        {
            profiles.Selected = row;
            if (profiles.FocusSelectedCommand.CanExecute(null))
                profiles.FocusSelectedCommand.Execute(null);
        }
    }

    void OnOpenFolderClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not ProfilesViewModel profiles) return;
        var dir = profiles.Selected?.Dir;
        if (string.IsNullOrWhiteSpace(dir)) return;
        try
        {
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
        }
        catch
        {
            // ignore OS shell launch failures (e.g. headless test runs)
        }
    }

    async void OnSetPasswordClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not ProfilesViewModel profiles || owner is null) return;
        if (profiles.Selected is not { } row || row.Running) return;
        try
        {
            using var guard = row.IsRunning ? null : TryAcquireNonRunningGuard(profiles, row.Dir);
            if (!row.IsRunning && guard is null) return;
            if (HistoryCrypto.IsPasswordKeyFile(row.Dir)) return;
            var password = await PasswordWindow.PromptSetAsync(owner, profileName: row.Name);
            if (password is null) return;
            var key = DataKeyOrLoad(row);
            if (key is null)
            {
                profiles.Say(Loc.T("Settings_Profiles_Password_ReadKeyError", row.Name), error: true);
                return;
            }
            try
            {
                WriteKeyFile(HistoryCrypto.KeyPath(row.Dir), Encoding.UTF8.GetBytes(HistoryCrypto.WrapPassword(key, password)));
                SettingsService.EncryptPlaintextIfPresent(row.Dir, key);
                if (row.IsRunning)
                {
                    history?.AdoptKey(key);
                    settingsService?.AdoptKey(key);
                }
            }
            finally
            {
                if (!row.IsRunning) CryptographicOperations.ZeroMemory(key);
            }
            profiles.Say(Loc.T("Settings_Profiles_Password_Enabled", row.Name));
            profiles.Refresh();
        }
        catch (Exception ex)
        {
            Program.LogCrash(ex);
            profiles.Say(Loc.T("Settings_Profiles_Password_SetError", row.Name, ex.Message), error: true);
        }
    }

    async void OnChangePasswordClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not ProfilesViewModel profiles || owner is null) return;
        if (profiles.Selected is not { } row || row.Running) return;
        try
        {
            using var guard = row.IsRunning ? null : TryAcquireNonRunningGuard(profiles, row.Dir);
            if (!row.IsRunning && guard is null) return;
            if (!HistoryCrypto.IsPasswordKeyFile(row.Dir)) return;
            var dek = await UnlockKeyAsync(row,
                titleOverride: Loc.T("Dialog_ChangePasswordVerifyTitle", row.Name),
                hintOverride: Loc.T("Dialog_ChangePasswordVerifyHint", row.Name),
                okLabelOverride: Loc.T("Onboarding_Action_Continue"));
            if (dek is null) return;
            try
            {
                var password = await PasswordWindow.PromptSetAsync(owner,
                    profileName: row.Name,
                    titleOverride: Loc.T("Dialog_ChangePasswordNewTitle", row.Name),
                    okLabelOverride: Loc.T("Settings_Profiles_Password_Change"));
                if (password is null) return;
                WriteKeyFile(HistoryCrypto.KeyPath(row.Dir), Encoding.UTF8.GetBytes(HistoryCrypto.WrapPassword(dek, password)));
                if (row.IsRunning)
                {
                    history?.AdoptKey(dek);
                    settingsService?.AdoptKey(dek);
                }
            }
            finally
            {
                if (!row.IsRunning) CryptographicOperations.ZeroMemory(dek);
            }
            profiles.PasswordArmed = false;
            profiles.Say(Loc.T("Settings_Profiles_Password_Updated", row.Name));
            profiles.Refresh();
        }
        catch (Exception ex)
        {
            Program.LogCrash(ex);
            profiles.Say(Loc.T("Settings_Profiles_Password_ChangeError", row.Name, ex.Message), error: true);
        }
    }

    async void OnRemovePasswordClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not ProfilesViewModel profiles || owner is null) return;
        if (profiles.Selected is not { } row || row.Running) return;
        try
        {
            if (!HistoryCrypto.IsPasswordKeyFile(row.Dir)) return;
            if (!profiles.PasswordArmed)
            {
                profiles.PasswordArmed = true;
                profiles.Say(Loc.T("Settings_Profiles_Password_ConfirmRemove", row.Name));
                return;
            }
            profiles.PasswordArmed = false;
            using var guard = row.IsRunning ? null : TryAcquireNonRunningGuard(profiles, row.Dir);
            if (!row.IsRunning && guard is null) return;
            var dek = await UnlockKeyAsync(row,
                titleOverride: Loc.T("Dialog_RemovePasswordVerifyTitle", row.Name),
                hintOverride: Loc.T("Dialog_RemovePasswordVerifyHint", row.Name),
                okLabelOverride: Loc.T("Settings_Profiles_Password_Remove"));
            if (dek is null) return;
            try
            {
                WriteKeyFile(HistoryCrypto.KeyPath(row.Dir), HistoryCrypto.MachineKeyFileBytes(dek));
                if (row.IsRunning)
                {
                    history?.AdoptKey(dek);
                    settingsService?.AdoptKey(dek);
                }
            }
            finally
            {
                if (!row.IsRunning) CryptographicOperations.ZeroMemory(dek);
            }
            profiles.Say(Loc.T("Settings_Profiles_Password_Removed", row.Name));
            profiles.Refresh();
        }
        catch (Exception ex)
        {
            Program.LogCrash(ex);
            profiles.Say(Loc.T("Settings_Profiles_Password_RemoveError", row.Name, ex.Message), error: true);
        }
    }

    async void OnResetProfileClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not ProfilesViewModel profiles || owner is null) return;
        if (profiles.Selected is not { IsRunning: false, Running: false } row) return;
        try
        {
            var confirmed = await ConfirmWindow.AskAsync(
                owner,
                Loc.T("Settings_Profiles_Reset_ConfirmTitle", row.Name),
                Loc.T("Settings_Profiles_Reset_ConfirmMessage"),
                Loc.T("Settings_Profiles_Reset_ConfirmButton"),
                isDanger: true);
            if (!confirmed) return;
            Profiles.Reset(Profiles.BaseDir, row.Name);
            profiles.Say(Loc.T("Settings_Profiles_Reset_Done", row.Name));
            profiles.Refresh();
        }
        catch (Exception ex)
        {
            Program.LogCrash(ex);
            profiles.Say(Loc.T("Settings_Profiles_Reset_Error", row.Name, ex.Message), error: true);
        }
    }

    byte[]? DataKeyOrLoad(ProfilesViewModel.ProfileRow row)
    {
        if (row.IsRunning && history?.DataKey is { } activeKey) return activeKey;
        return HistoryCrypto.LoadOrCreateKey(row.Dir);
    }

    async Task<byte[]?> UnlockKeyAsync(
        ProfilesViewModel.ProfileRow row,
        string? titleOverride = null,
        string? hintOverride = null,
        string? okLabelOverride = null)
    {
        if (owner is null) return null;
        var keyPath = HistoryCrypto.KeyPath(row.Dir);
        var dekGate = new System.Threading.Lock();
        byte[]? dek = null;
        var cancelled = false;
        var current = await PasswordWindow.PromptUnlockAsync(owner, pw =>
        {
            try
            {
                var header = StoreFile.ReadAllTextCapped(keyPath, StoreFile.MaxStoreBytes);
                var unwrapped = HistoryCrypto.UnwrapPassword(header, pw, scope: row.Dir);
                lock (dekGate)
                {
                    if (cancelled)
                    {
                        if (unwrapped is not null) CryptographicOperations.ZeroMemory(unwrapped);
                        return false;
                    }
                    if (dek is not null) CryptographicOperations.ZeroMemory(dek);
                    dek = unwrapped;
                    return dek is not null;
                }
            }
            catch (System.Exception)
            {
                return false;
            }
        },
        profileName: row.Name,
        lockoutScope: row.Dir,
        titleOverride: titleOverride,
        hintOverride: hintOverride,
        okLabelOverride: okLabelOverride);
        lock (dekGate)
        {
            if (current is null)
            {
                cancelled = true;
                if (dek is not null)
                {
                    CryptographicOperations.ZeroMemory(dek);
                    dek = null;
                }
                return null;
            }
            return dek;
        }
    }

    static InstanceGuard? TryAcquireNonRunningGuard(ProfilesViewModel profiles, string dir)
    {
        try
        {
            return Profiles.AcquireProfileGuard(dir);
        }
        catch (InvalidOperationException ex)
        {
            profiles.Say(ex.Message, error: true);
            return null;
        }
    }

    static void WriteKeyFile(string keyPath, byte[] bytes)
    {
        StoreFile.WriteAtomic(keyPath, tmp => StoreFile.WriteRestrictedBytes(tmp, bytes));
        StoreFile.RestrictFile(keyPath);
    }
}
