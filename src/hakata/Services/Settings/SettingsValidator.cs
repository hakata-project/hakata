using System;
using System.Collections.Generic;
using System.Linq;
using Hakata.Infrastructure;
using Hakata.Models;

namespace Hakata.Services;

/// <summary>Validation failure paired with the Settings tab that fixes it.</summary>
internal sealed record SettingsValidationError(string Message, int TabIndex);

/// <summary>Pure validation rules for the settings dialog before persistence.</summary>
internal static class SettingsValidator
{
    internal const int TranslationTab = 3;
    internal const int QuickTranslateTab = 4;

    /// <summary>True when <paramref name="url"/> is an absolute http or https URI with a host.</summary>
    internal static bool IsHttp(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        (uri.Scheme == "http" || uri.Scheme == "https") &&
        !string.IsNullOrWhiteSpace(uri.Host);

    /// <summary>Every check Save runs before persisting, in order; null when the dialog may save.</summary>
    internal static string? Validate(
        IReadOnlyList<ProviderConfig> rawProviders,
        IReadOnlyList<(string Slot, string? ProviderName, string? Model)> tierSlots,
        string? speechUrl,
        string? soundUrl,
        string? proxyUrl,
        IReadOnlyList<(string Name, string Value)> customHeaders,
        bool globalHotkeyEnabled = false,
        string? globalHotkey = null,
        string? speechProvider = null,
        string? soundProvider = null) =>
        ValidateDetailed(
            rawProviders,
            tierSlots.Select(t => (t.Slot, t.ProviderName, t.Model, ProviderErrors.ModelsTab)).ToList(),
            speechUrl, soundUrl, proxyUrl, customHeaders, globalHotkeyEnabled, globalHotkey,
            speechProvider, soundProvider)?.Message;

    /// <summary>Like <see cref="Validate"/>, also returning the Settings tab index where the invalid field lives.</summary>
    internal static SettingsValidationError? ValidateDetailed(
        IReadOnlyList<ProviderConfig> rawProviders,
        IReadOnlyList<(string Slot, string? ProviderName, string? Model, int TabIndex)> tierSlots,
        string? speechUrl,
        string? soundUrl,
        string? proxyUrl,
        IReadOnlyList<(string Name, string Value)> customHeaders,
        bool globalHotkeyEnabled = false,
        string? globalHotkey = null,
        string? speechProvider = null,
        string? soundProvider = null,
        string? contextHotkey = null)
    {
        var providers = new List<ProviderConfig>();
        foreach (var provider in rawProviders)
        {
            var baseUrl = provider.BaseUrl?.Trim() ?? "";
            var name = provider.Name?.Trim() ?? "";
            var apiKey = provider.ApiKey?.Trim() ?? "";
            var model = provider.Model?.Trim() ?? "";
            if (baseUrl.Length == 0)
            {
                // nothing to connect to: an untouched row is dropped, a half-typed one is an error
                if (apiKey.Length > 0 || model.Length > 0)
                    return new(Loc.T("Validation_ProviderMissingBaseUrl"), ProviderErrors.ProvidersTab);
                continue;
            }
            if (name.Length == 0)
                return new(Loc.T("Validation_ProviderMissingName"), ProviderErrors.ProvidersTab);
            if (!IsHttp(baseUrl))
                return new(Loc.T("Validation_ProviderInvalidBaseUrl", name), ProviderErrors.ProvidersTab);
            if (providers.Any(p => ProviderConfig.SameName(p.Name, name)))
                return new(Loc.T("Validation_ProviderDuplicateName", name), ProviderErrors.ProvidersTab);
            providers.Add(provider);
        }

        if (providers.Count == 0)
            return new(Loc.T("Validation_NoProviders"), ProviderErrors.ProvidersTab);

        // the two speech overrides are pasted by hand, so they need the same check the base URLs get
        foreach (var (label, url) in new[]
                 {
                     (Loc.T("Validation_SpeechToTextLabel"), speechUrl?.Trim() ?? ""),
                     (Loc.T("Validation_TextToSpeechLabel"), soundUrl?.Trim() ?? ""),
                 })
        {
            if (url.Length == 0 || IsHttp(url)) continue;
            return new(Loc.T("Validation_SpeechUrlInvalid", label), ProviderErrors.SpeechTab);
        }

        foreach (var (slotLabel, providerName) in new[]
                 {
                     (Loc.T("Validation_SpeechToTextLabel"), speechProvider),
                     (Loc.T("Validation_TextToSpeechLabel"), soundProvider),
                 })
        {
            if (!string.IsNullOrWhiteSpace(providerName) &&
                providers.FirstOrDefault(p => ProviderConfig.SameName(p.Name, providerName)) is null)
                return new(Loc.T("Validation_SlotMissingProvider", providerName.Trim(), slotLabel), ProviderErrors.SpeechTab);
        }

        // a slot naming a provider (or defaulting to providers[0]) with no model inherits that
        // provider's default model; if neither carries a model, it is a validation error
        foreach (var (slot, providerName, model, tabIndex) in tierSlots)
        {
            if (tabIndex != ProviderErrors.ModelsTab && !string.IsNullOrWhiteSpace(providerName) &&
                providers.FirstOrDefault(p => ProviderConfig.SameName(p.Name, providerName)) is null)
                return new(Loc.T("Validation_SlotMissingProvider", providerName.Trim(), slot), tabIndex);
            if (!string.IsNullOrWhiteSpace(model)) continue;
            var connection = string.IsNullOrWhiteSpace(providerName)
                ? providers[0]
                : providers.FirstOrDefault(p => ProviderConfig.SameName(p.Name, providerName));
            if (connection?.Model?.Trim() is { Length: > 0 }) continue;
            if (string.IsNullOrWhiteSpace(providerName) && connection is not null && SecretGuard.IsLocalEndpoint(connection.BaseUrl)) continue;
            return new(Loc.T("Validation_TierMissingModel", slot), tabIndex);
        }

        if (!string.IsNullOrWhiteSpace(proxyUrl) && !ProviderHttp.TryParseProxyUri(proxyUrl, out _))
            return new(Loc.T("Validation_ProxyInvalid"), ProviderErrors.ProvidersTab);

        var seenHeaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in customHeaders)
        {
            var name = header.Name?.Trim() ?? "";
            var value = header.Value ?? "";
            if (name.Length == 0)
            {
                if (value.Length > 0) return new(Loc.T("Validation_CustomHeaderMissingName"), ProviderErrors.ProvidersTab);
                continue;
            }
            if (!ProviderHttp.IsValidCustomHeader(name, value) || !seenHeaders.Add(name))
                return new(Loc.T("Validation_CustomHeaderInvalid", name), ProviderErrors.ProvidersTab);
        }

        if (globalHotkeyEnabled && !GlobalHotkeyParser.TryParse(globalHotkey, out _, out var hotkeyError))
            return new(hotkeyError ?? "", QuickTranslateTab);
        if (globalHotkeyEnabled && !string.IsNullOrWhiteSpace(contextHotkey) &&
            !GlobalHotkeyParser.TryParse(contextHotkey, out _, out var contextHotkeyError))
            return new(contextHotkeyError ?? "", QuickTranslateTab);
        if (globalHotkeyEnabled && GlobalHotkeyParser.AreSame(globalHotkey, contextHotkey))
            return new(Loc.T("Hotkey_Error_SameAsContext"), QuickTranslateTab);

        return null;
    }
}
