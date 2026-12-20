using System;
using System.Collections.Generic;
using System.Linq;
using Hakata.Infrastructure;

namespace Hakata.Services;

/// <summary>
/// Resolves the selectable voice list and next voice selection for a speech model, and formats
/// audio endpoint hint strings for the Settings UI.
/// </summary>
internal static class SpeechVoiceResolver
{
    internal readonly record struct VoiceResolution(List<string> Voices, string? NextVoice, bool IsAuto);

    /// <summary>
    /// Builds the voice list for <paramref name="modelId"/> from <paramref name="catalog"/> (falling back
    /// to <paramref name="fallbackVoices"/> only when the catalog is empty) and determines whether the
    /// active voice should be updated.
    /// </summary>
    internal static VoiceResolution Resolve(
        IReadOnlyList<ModelListing> catalog,
        string? modelId,
        string? currentVoice,
        bool modelChanged,
        bool loading,
        IReadOnlyList<string> fallbackVoices,
        bool providerChanged = false)
    {
        var id = modelId?.Trim() ?? "";
        var listing = id.Length > 0
            ? catalog.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase))
            : null;

        var declared = listing?.Voices is { Count: > 0 } v ? v : null;
        var detected = listing?.DefaultVoice?.Trim();
        if (declared is not null && detected is { Length: > 0 } &&
            !declared.Contains(detected, StringComparer.OrdinalIgnoreCase))
            detected = null;
        // Only fall back to OpenAI voices when the provider has no TTS catalog.
        var useOpenAiFallback = catalog.Count == 0;
        List<string> wanted = declared is not null ? declared.ToList()
            : detected is { Length: > 0 } ? [detected]
            : useOpenAiFallback ? fallbackVoices.ToList()
            : [];

        var fallback = detected is { Length: > 0 } ? detected : wanted.FirstOrDefault() ?? "";

        if (modelChanged && !loading)
            return new VoiceResolution(wanted, fallback, IsAuto: false);

        // Initial load / catalog answer: fill an empty voice from the published default, or replace one
        // that is invalid for the loaded model. When no TTS catalog exists (catalog.Count == 0) or the
        // selected model has no published voice list (wanted.Count == 0), never wipe a saved custom voice
        // unless the active sound provider actually changed.
        var current = currentVoice?.Trim() ?? "";
        if (current.Length == 0 && detected is { Length: > 0 })
            return new VoiceResolution(wanted, detected, IsAuto: true);
        var hasPublishedVoices = catalog.Count > 0 && wanted.Count > 0;
        if (current.Length > 0 && (hasPublishedVoices || providerChanged) &&
            !wanted.Contains(current, StringComparer.OrdinalIgnoreCase))
        {
            var replacement = detected is { Length: > 0 } ? detected
                : declared is { Count: > 0 } ? declared[0]
                : "";
            return new VoiceResolution(wanted, replacement, IsAuto: true);
        }

        return new VoiceResolution(wanted, null, IsAuto: false);
    }

    /// <summary>
    /// Formats the endpoint hint shown beneath an audio URL override box, warning on plain HTTP
    /// or naming the URL derived from the provider's base URL when the override is empty.
    /// </summary>
    internal static string FormatAudioUrlHint(
        string? overrideUrl,
        string? providerBaseUrl,
        Func<string, string> derive,
        string defaultPath)
    {
        var typed = overrideUrl?.Trim() ?? "";
        if (typed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !SecretGuard.IsLocalEndpoint(typed))
            return Loc.T("Services_Speech_PlainHttpWarning");
        var baseUrl = providerBaseUrl?.Trim() ?? "";
        var derived = baseUrl.Length == 0 ? null : ProviderErrors.SafeUrl(() => derive(baseUrl));
        return derived is null
            ? Loc.T("Services_Speech_EmptyUrlHintSimple", defaultPath)
            : Loc.T("Services_Speech_EmptyUrlHintDerived", derived);
    }
}
