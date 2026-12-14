using System;
using System.Collections.Generic;
using System.Linq;
using Hakata.Infrastructure;
using Hakata.Models;

namespace Hakata.Services;

/// <summary>Pure validation rules for the settings dialog before persistence.</summary>
internal static class SettingsValidator
{
    /// <summary>True when <paramref name="url"/> is an absolute http or https URI.</summary>
    internal static bool IsHttp(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == "http" || uri.Scheme == "https");

    /// <summary>Every check Save runs before persisting, in order; null when the dialog may save.</summary>
    internal static string? Validate(
        IReadOnlyList<ProviderConfig> rawProviders,
        IReadOnlyList<(string Slot, string? ProviderName, string? Model)> tierSlots,
        string? speechUrl,
        string? soundUrl,
        string? proxyUrl,
        IReadOnlyList<(string Name, string Value)> customHeaders,
        bool globalHotkeyEnabled = false,
        string? globalHotkey = null)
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
                    return "Every provider needs an http(s) base URL.";
                continue;
            }
            if (name.Length == 0)
                return "Every provider needs a name.";
            if (!IsHttp(baseUrl))
                return $"Provider \"{name}\" needs an http(s) base URL.";
            if (providers.Any(p => ProviderConfig.SameName(p.Name, name)))
                return $"Two providers are named \"{name}\".";
            providers.Add(provider);
        }

        if (providers.Count == 0)
            return "Add a provider first: paste its API link.";

        // the two speech overrides are pasted by hand, so they need the same check the base URLs get
        foreach (var (label, url) in new[]
                 {
                     ("Speech to text", speechUrl?.Trim() ?? ""),
                     ("Text to speech", soundUrl?.Trim() ?? ""),
                 })
        {
            if (url.Length == 0 || IsHttp(url)) continue;
            return $"{label} needs an http(s) URL, or leave it empty.";
        }

        // a slot naming a provider but no model inherits that provider's default model; a name no
        // row carries has nothing to inherit, so it is always a validation error
        foreach (var (slot, providerName, model) in tierSlots)
        {
            // an unnamed slot routes to the first provider at runtime, so it is never this error
            if (string.IsNullOrWhiteSpace(providerName) || !string.IsNullOrWhiteSpace(model)) continue;
            var connection = providers.FirstOrDefault(p => ProviderConfig.SameName(p.Name, providerName));
            if (connection?.Model?.Trim() is { Length: > 0 }) continue;
            return $"Pick a model for the {slot} tier.";
        }

        if (!string.IsNullOrWhiteSpace(proxyUrl) && !ProviderHttp.TryParseProxyUri(proxyUrl, out _))
            return "HTTP proxy must be a valid http(s) or socks5 URL, or leave it empty.";

        foreach (var header in customHeaders)
        {
            var name = header.Name?.Trim() ?? "";
            var value = header.Value ?? "";
            if (name.Length == 0)
            {
                if (value.Length > 0) return "Every custom header needs a name.";
                continue;
            }
            if (!ProviderHttp.IsValidCustomHeader(name, value))
                return $"Invalid custom header \"{name}\".";
        }

        if (globalHotkeyEnabled && !GlobalHotkeyParser.TryParse(globalHotkey, out _, out var hotkeyError))
            return hotkeyError;

        return null;
    }
}
