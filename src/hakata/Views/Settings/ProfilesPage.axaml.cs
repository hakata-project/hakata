using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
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
    }

    public void Initialize(History historyStore, SettingsService? settings, Window ownerWindow)
    {
        history = historyStore;
        settingsService = settings;
        owner = ownerWindow;
    }

    public TextBox NewProfileBox => NewProfileNameBox;
    public TextBox RenameProfileBox => RenameProfileNameBox;
    public TextBox CloneProfileBox => CloneProfileNameBox;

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
            profiles.Say($"Could not clone '{row.Name}': {ex.Message}", error: true);
        }
    }

    void OnProfileDoubleTapped(object? sender, TappedEventArgs e)
    {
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
            var password = await PasswordWindow.PromptSetAsync(owner);
            if (password is null) return;
            var key = DataKeyOrLoad(row);
            if (key is null)
            {
                profiles.Say($"Could not read the history key for '{row.Name}'", error: true);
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
            profiles.Say($"Password protection enabled for '{row.Name}'");
            profiles.Refresh();
        }
        catch (Exception ex)
        {
            Program.LogCrash(ex);
            profiles.Say($"Could not set password for '{row.Name}': {ex.Message}", error: true);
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
            var dek = await UnlockKeyAsync(row);
            if (dek is null) return;
            try
            {
                var password = await PasswordWindow.PromptSetAsync(owner);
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
            profiles.Say($"Password updated for '{row.Name}'");
            profiles.Refresh();
        }
        catch (Exception ex)
        {
            Program.LogCrash(ex);
            profiles.Say($"Could not change password for '{row.Name}': {ex.Message}", error: true);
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
                profiles.Say($"Click Confirm remove again to remove password protection from '{row.Name}'");
                return;
            }
            profiles.PasswordArmed = false;
            using var guard = row.IsRunning ? null : TryAcquireNonRunningGuard(profiles, row.Dir);
            if (!row.IsRunning && guard is null) return;
            var dek = await UnlockKeyAsync(row);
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
            profiles.Say($"Password protection removed from '{row.Name}'");
            profiles.Refresh();
        }
        catch (Exception ex)
        {
            Program.LogCrash(ex);
            profiles.Say($"Could not remove password from '{row.Name}': {ex.Message}", error: true);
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
                $"Reset '{row.Name}'?",
                "This will permanently delete all settings, API keys, and encrypted translation history in this profile so it can be used again. This cannot be undone.",
                "Reset profile",
                isDanger: true);
            if (!confirmed) return;
            Profiles.Reset(Profiles.BaseDir, row.Name);
            profiles.Say($"Reset '{row.Name}' - all data cleared");
            profiles.Refresh();
        }
        catch (Exception ex)
        {
            Program.LogCrash(ex);
            profiles.Say($"Could not reset '{row.Name}': {ex.Message}", error: true);
        }
    }

    byte[]? DataKeyOrLoad(ProfilesViewModel.ProfileRow row)
    {
        if (row.IsRunning && history?.DataKey is { } activeKey) return activeKey;
        return HistoryCrypto.LoadOrCreateKey(row.Dir);
    }

    async Task<byte[]?> UnlockKeyAsync(ProfilesViewModel.ProfileRow row)
    {
        if (owner is null) return null;
        var keyPath = HistoryCrypto.KeyPath(row.Dir);
        byte[]? dek = null;
        var current = await PasswordWindow.PromptUnlockAsync(owner, pw =>
        {
            try
            {
                var header = StoreFile.ReadAllTextCapped(keyPath, StoreFile.MaxStoreBytes);
                dek = HistoryCrypto.UnwrapPassword(header, pw);
                return dek is not null;
            }
            catch (System.Exception)
            {
                return false;
            }
        });
        if (current is null && dek is not null)
        {
            CryptographicOperations.ZeroMemory(dek);
            return null;
        }
        return current is null ? null : dek;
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
