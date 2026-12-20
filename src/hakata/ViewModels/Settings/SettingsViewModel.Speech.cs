using System;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;

namespace Hakata.ViewModels;

public sealed partial class SettingsViewModel
{
    // ---- voices -----------------------------------------------------------

    /// <summary>
    /// Offers the voices the sound provider publishes for the selected speech model, fills an empty voice
    /// from its published default, and selects the new model's default (or first) voice when the TTS
    /// model or provider is changed.
    /// </summary>
    internal void RefreshSoundVoices()
    {
        var provider = Slots.SoundProvider?.Trim() ?? "";
        var row = Providers.Row(provider);
        var catalog = row?.SoundCatalog ?? Array.Empty<ModelListing>();
        var id = Slots.SoundModel?.Trim() ?? "";
        var rowChanged = lastSoundModel is not null && !ReferenceEquals(row, lastSoundRow);
        var modelChanged = lastSoundModel is not null &&
                           !(rowChanged && id.Length == 0) &&
                           (rowChanged ||
                            !string.Equals(id, lastSoundModel, StringComparison.OrdinalIgnoreCase) ||
                            (row is null && !ProviderConfig.SameName(provider, lastSoundProvider)));
        lastSoundModel = id;
        lastSoundProvider = provider;
        lastSoundRow = row;

        var resolution = SpeechVoiceResolver.Resolve(catalog, id, SoundVoice, modelChanged, loading, FallbackVoices,
            providerChanged: rowChanged);
        CollectionSync.ReplaceIfChanged(SoundVoices, resolution.Voices);

        if (resolution.NextVoice is null)
            return;

        if (resolution.IsAuto)
            SetAutoSoundVoice(resolution.NextVoice);
        else
            SoundVoice = resolution.NextVoice;
    }

    void SetAutoSoundVoice(string value)
    {
        var wasLoading = loading;
        loading = true; // an auto-detected voice on load is not a user edit
        try { SoundVoice = value; }
        finally { loading = wasLoading; }
    }

    // ---- speech URL hints -------------------------------------------------

    /// <summary>Names the endpoint the mic button will actually post to, so the derived guess is never invisible.</summary>
    public string SpeechUrlHint => AudioUrlHint(SpeechUrl, Slots.SpeechProvider, ProviderUrls.AudioUrl, "/audio/transcriptions");

    partial void OnSpeechUrlChanged(string? value) => OnPropertyChanged(nameof(SpeechUrlHint));

    /// <summary>Same service for the sound button: names the endpoint the speech request will hit.</summary>
    public string SoundUrlHint => AudioUrlHint(SoundUrl, Slots.SoundProvider, ProviderUrls.SpeakUrl, "/audio/speech");

    partial void OnSoundUrlChanged(string? value) => OnPropertyChanged(nameof(SoundUrlHint));

    string AudioUrlHint(string? overrideUrl, string? providerName, Func<string, string> derive, string defaultPath) =>
        SpeechVoiceResolver.FormatAudioUrlHint(
            overrideUrl, ProvidersViewModel.Url(Providers.Row(providerName)), derive, defaultPath);
}
