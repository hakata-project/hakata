using System;
using System.Collections.Generic;
using System.Linq;
using Hakata.Infrastructure;
using Material.Icons;

namespace Hakata.Services;

/// <summary>Definition of a built-in provider preset shared by onboarding and Settings.</summary>
public sealed record ProviderPreset(
    string Id,
    string Name,
    string BaseUrl,
    string SuggestedModel,
    MaterialIconKind Icon,
    bool IsLocal = false,
    string? LabelKey = null,
    string? ApiKeyUrl = null,
    string? PricingUrl = null)
{
    public string Label => LabelKey is not null ? Loc.T(LabelKey) : Name;
}

/// <summary>Single source of truth for built-in provider presets, icons, default model picking, and label formatting.</summary>
public static class ProviderPresetCatalog
{
    public static IReadOnlyList<ProviderPreset> All { get; } =
    [
        new("openai", "OpenAI", "https://api.openai.com/v1", "gpt-6.2-sol", MaterialIconKind.CreationOutline,
            ApiKeyUrl: "https://platform.openai.com/api-keys",
            PricingUrl: "https://platform.openai.com/docs/pricing"),
        new("openrouter", "OpenRouter", "https://openrouter.ai/api/v1", "google/gemini-3.8-flash", MaterialIconKind.Routes,
            ApiKeyUrl: "https://openrouter.ai/keys"),
        new("gemini", "Gemini", "https://generativelanguage.googleapis.com/v1beta/openai", "gemini-3.8-flash", MaterialIconKind.AutoAwesome,
            ApiKeyUrl: "https://aistudio.google.com/apikey",
            PricingUrl: "https://ai.google.dev/gemini-api/docs/pricing"),
        new("deepseek", "DeepSeek", "https://api.deepseek.com/v1", "deepseek-flash", MaterialIconKind.CompassOutline,
            ApiKeyUrl: "https://platform.deepseek.com/api_keys",
            PricingUrl: "https://api-docs.deepseek.com/quick_start/pricing"),
        new("ollama", "Ollama", "http://localhost:11434/v1", "gemma4:12b", MaterialIconKind.Laptop,
            IsLocal: true, LabelKey: "Onboarding_Provider_PresetOllama"),
        new("lmstudio", "LM Studio", "http://localhost:1234/v1", "", MaterialIconKind.Laptop,
            IsLocal: true, LabelKey: "Onboarding_Provider_PresetLmStudio"),
        new("custom", "", "", "", MaterialIconKind.TuneVariant,
            IsLocal: false, LabelKey: "Onboarding_Provider_PresetCustom"),
    ];

    public static ProviderPreset? FindByBaseUrl(string? baseUrl)
    {
        var url = (baseUrl?.Trim() ?? "").TrimEnd('/');
        if (url.Length == 0) return null;
        return All.FirstOrDefault(p =>
            p.BaseUrl.Length > 0 &&
            string.Equals(p.BaseUrl.TrimEnd('/'), url, StringComparison.OrdinalIgnoreCase));
    }

    public static MaterialIconKind IconFor(string? name, string? baseUrl)
    {
        var url = baseUrl?.Trim() ?? "";
        var n = name?.Trim() ?? "";
        if (url.Contains("openai.com", StringComparison.OrdinalIgnoreCase) ||
            n.Contains("openai", StringComparison.OrdinalIgnoreCase))
            return MaterialIconKind.CreationOutline;
        if (url.Contains("openrouter.ai", StringComparison.OrdinalIgnoreCase) ||
            n.Contains("openrouter", StringComparison.OrdinalIgnoreCase))
            return MaterialIconKind.Routes;
        if (url.Contains("googleapis.com", StringComparison.OrdinalIgnoreCase) ||
            n.Contains("gemini", StringComparison.OrdinalIgnoreCase))
            return MaterialIconKind.AutoAwesome;
        if (url.Contains("deepseek.com", StringComparison.OrdinalIgnoreCase) ||
            n.Contains("deepseek", StringComparison.OrdinalIgnoreCase))
            return MaterialIconKind.CompassOutline;
        if (SecretGuard.IsLocalEndpoint(url) ||
            n.Contains("ollama", StringComparison.OrdinalIgnoreCase) ||
            n.Contains("lm studio", StringComparison.OrdinalIgnoreCase) ||
            n.Contains("lmstudio", StringComparison.OrdinalIgnoreCase))
            return MaterialIconKind.Laptop;
        return MaterialIconKind.TuneVariant;
    }

    public static string? PickDefaultModel(IReadOnlyList<ModelListing> catalog, string? suggested)
    {
        if (catalog.Count == 0) return null;
        if (!string.IsNullOrWhiteSpace(suggested))
        {
            var match = catalog.FirstOrDefault(m =>
                string.Equals(m.Id, suggested.Trim(), StringComparison.OrdinalIgnoreCase));
            if (match is not null) return match.Id;
        }
        return catalog[0].Id;
    }

    public static string FormatLabel(string? name, string? model)
    {
        var n = name?.Trim() ?? "";
        var m = model?.Trim() ?? "";
        return n.Length > 0 && m.Length > 0 ? $"{n} · {m}"
            : n.Length > 0 ? n
            : m;
    }
}
