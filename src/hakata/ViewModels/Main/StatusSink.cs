using System;
using Hakata.Services;

namespace Hakata.ViewModels;

/// <summary>Shared status-line sink wired into child view models so informational updates, errors,
/// raw tooltip details, and Settings fix tabs all flow through one path.</summary>
public sealed class StatusSink(
    Action<string> setStatus,
    Action<bool> setError,
    Action<string?>? setDetail = null,
    Action<int?>? setSettingsTab = null,
    Func<bool>? isError = null)
{
    public bool HasError => isError?.Invoke() == true;

    public void Info(string message) => setStatus(message);

    public void ClearError() => setError(false);

    public void ClearDetail()
    {
        setDetail?.Invoke(null);
        setSettingsTab?.Invoke(null);
    }

    public void Error(string message, string? detail = null, int? settingsTab = null)
    {
        // Status must be set first: TranslateViewModel.OnStatusChanged clears IsError, StatusDetail, and StatusSettingsTab.
        setStatus(message);
        setError(true);
        setDetail?.Invoke(detail);
        setSettingsTab?.Invoke(settingsTab);
    }

    public void ReportProviderError(string message, Exception ex, int? defaultTab = null) =>
        Error(message, ex.Message, ProviderErrors.SettingsTabFor(ex) ?? defaultTab);
}
