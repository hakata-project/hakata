using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Material.Icons;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;

namespace Hakata.ViewModels;

/// <summary>
/// The sound button: renders the translation through the provider's /audio/speech route and plays it.
/// One press starts the clip, a second press cuts it short.
/// </summary>
public sealed partial class SpeakViewModel : Observable, IDisposable
{
    readonly ISpeechProvider provider;
    readonly AppSettings settings;
    readonly ISpeechPlayer player;
    readonly TranslationCoordinator coordinator;
    readonly SoundCache cache;
    readonly History history;
    readonly Func<HistoryEntry?> currentEntry;
    readonly Func<string> textToSpeak;
    readonly StatusSink status;
    readonly Action<HistoryEntry?, double> addCost;
    readonly bool isQuickTranslate;

    public SpeakViewModel(ISpeechProvider provider, AppSettings settings, ISpeechPlayer player, History history,
        Func<HistoryEntry?> currentEntry, Func<string> textToSpeak, StatusSink status,
        Action<HistoryEntry?, double> addCost, TranslationCoordinator coordinator, SoundCache? cache = null,
        bool isQuickTranslate = false)
    {
        this.provider = provider;
        this.settings = settings;
        this.player = player;
        this.coordinator = coordinator;
        this.history = history;
        this.currentEntry = currentEntry;
        var soundDir = Path.Combine(AppSettings.Dir, "sound-cache");
        var profileDir = AppSettings.Dir;
        this.cache = cache ?? new SoundCache(
            soundDir,
            () => history.DataKey ?? HistoryCrypto.LoadOrCreateKey(profileDir),
            () => history.NeedsPassword && history.DataKey is null);
        this.textToSpeak = textToSpeak;
        this.status = status;
        this.addCost = addCost;
        this.isQuickTranslate = isQuickTranslate;
        // deleting, starring or clearing an entry changes which clips are allowed to stay
        history.Changed += Prune;
        Loc.Instance.LanguageChanged += OnLanguageChanged;
    }

    void OnLanguageChanged() => Notify(nameof(SoundLabel), nameof(SoundTip));

    public SpeakViewModel(ISpeechProvider provider, AppSettings settings, ISpeechPlayer player, History history,
        Func<HistoryEntry?> currentEntry, Func<string> textToSpeak, Action<string> status, Action<bool> setError,
        Action<HistoryEntry?, double> addCost, TranslationCoordinator coordinator, SoundCache? cache = null,
        Action<string?>? statusDetail = null, Action<int?>? settingsTab = null, bool isQuickTranslate = false)
        : this(provider, settings, player, history, currentEntry, textToSpeak,
            new StatusSink(status, setError, statusDetail, settingsTab), addCost, coordinator, cache, isQuickTranslate)
    {
    }

    // the history outlives a profile swap's view model; an undisposed subscription would leak it
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Loc.Instance.LanguageChanged -= OnLanguageChanged;
        history.Changed -= Prune;
        Cts.CancelAndDispose(ref cts);
        Cts.CancelAndDispose(ref exportCts);
        player.Stop();
    }

    /// <summary>
    /// Favorites keep their audio at any age; besides them the newest <see cref="AppSettings.SoundCacheEntries"/>
    /// entries do. With caching switched off nothing is kept.
    /// </summary>
    void Prune()
    {
        if (!settings.CacheSound)
        {
            cache.Prune([]);
            return;
        }
        var keep = new List<string>();
        var index = 0;
        foreach (var entry in history.SnapshotEntries()) // newest first
        {
            if (index++ < settings.SoundCacheEntries || entry.Favorite) keep.Add(entry.Id);
        }
        cache.Prune(keep);
    }

    [ObservableProperty] private bool isSpeaking;
    [ObservableProperty] private bool isFetching;
    [ObservableProperty] private bool isExporting;
    CancellationTokenSource? cts;
    CancellationTokenSource? exportCts;
    bool disposed;
    bool silentCancel;

    public MaterialIconKind SoundIcon => IsSpeaking ? MaterialIconKind.Stop : MaterialIconKind.VolumeHigh;
    public string SoundLabel => IsSpeaking ? Loc.T("VM_Speak_Stop") : Loc.T("VM_Speak_Listen");
    public string SoundTip => IsSpeaking
        ? Loc.T("VM_Speak_TipStop")
        : Loc.T("VM_Speak_TipListen");

    partial void OnIsSpeakingChanged(bool value) => Notify(nameof(SoundIcon), nameof(SoundLabel), nameof(SoundTip));

    // concurrent presses are the whole point: the second one is the Stop, so the running press
    // must not disable the button while it waits for the provider and for the clip to end
    [RelayCommand(AllowConcurrentExecutions = true)]
    Task Toggle() => Run(force: false);

    /// <summary>Ctrl+click on the sound button: render again instead of replaying the cached clip.</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    Task ForceToggle() => Run(force: true);

    /// <summary>The spoken translation as a plain audio file for the save dialog: the cached clip when
    /// there is one, else a fresh render billed to the current entry like any other speech.</summary>
    public async Task<(byte[] Audio, string MimeType)?> ClipForExportAsync()
    {
        if (IsExporting) return null;
        var text = textToSpeak().Trim();
        if (text.Length == 0)
        {
            status.Info(Loc.T("VM_Speak_TranslateBeforeExport"));
            return null;
        }
        var (entry, key) = CacheKeyFor(text);
        if (entry is not null && settings.CacheSound && cache.Get(entry.Id, key) is { } hit)
            return (hit.Audio, hit.MimeType);
        if (CheckSecretBlocked(text))
            return null;
        var token = Cts.Replace(ref exportCts).Token;
        IsExporting = true;
        try
        {
            var (audio, mimeType) = await RenderAsync(text, entry, key, token);
            if (!disposed) status.Info(Loc.T("VM_Speak_AudioReady"));
            return (audio, mimeType);
        }
        catch (OperationCanceledException)
        {
            if (!disposed) status.Info(Loc.T("VM_Speak_ExportCancelled"));
            return null;
        }
        catch (Exception ex)
        {
            if (!disposed) ReportError(ex);
            return null;
        }
        finally
        {
            if (!disposed) IsExporting = false;
        }
    }

    /// <summary>Renders the clip, bills it to <paramref name="entry"/> and stores it when the cache is
    /// on. The sound button and the export path share it so both bill and store the same way.</summary>
    async Task<(byte[] Audio, string MimeType)> RenderAsync(string text, HistoryEntry? entry, string key, CancellationToken ct)
    {
        var model = settings.EffectiveSoundModel;
        status.Info(model.Length > 0 ? Loc.T("VM_Speak_RenderingWithModel", model) : Loc.T("VM_Speak_Rendering"));
        IsFetching = true;
        try
        {
            var (audio, mimeType, cost) = await coordinator.TrackAsync(() => provider.SpeakAsync(text, ct));
            addCost(entry, cost); // billed to the entry that was current when the render started
            // no entry means nothing owns this clip, so it is played and not stored
            if (entry is not null && settings.CacheSound)
                await coordinator.TrackAsync(() => Task.Run(() => cache.Put(entry.Id, key, audio, mimeType)));
            return (audio, mimeType);
        }
        finally
        {
            if (!disposed) IsFetching = false;
        }
    }

    /// <summary>The entry that would own a fresh render of <paramref name="text"/>, plus its sound-cache
    /// key (empty when there is no current entry to bill or cache against).</summary>
    (HistoryEntry? Entry, string Key) CacheKeyFor(string text)
    {
        var entry = currentEntry();
        return (entry, entry is null
            ? ""
            : SoundCache.Key(settings.SoundRoute.BaseUrl, settings.SoundUrl, settings.EffectiveSoundModel,
                settings.EffectiveSoundVoice, text));
    }

    /// <summary>The endpoint a render goes to, or null when the settings hold an unparsable URL -
    /// naming it in an error must never throw inside the error handler.</summary>
    string? RequestUrl() => ProviderErrors.SafeUrl(() =>
        ProviderUrls.OrOverride(settings.SoundUrl, () => ProviderUrls.SpeakUrl(settings.SoundRoute.BaseUrl)));

    /// <summary>Blocks cloud TTS when secrets are detected in the text to be spoken.</summary>
    bool CheckSecretBlocked(string text)
    {
        if (!settings.ShouldProtectSecrets(isQuickTranslate, RequestUrl()))
            return false;
        var detection = SecretGuard.Detect(text, settings.BuildSecretGuardOptions());
        if (detection is null)
            return false;
        status.Info(Loc.T("VM_Speak_SecretBlocked", detection.FormatSummary()));
        return true;
    }

    // a status line that names the fix; the raw provider detail stays on the tooltip
    void ReportError(Exception ex) =>
        status.ReportProviderError(ProviderErrors.StatusMessage(ex, Loc.T("VM_Speak_WhatSound"), RequestUrl()), ex);

    async Task Run(bool force)
    {
        if (IsSpeaking)
        {
            Cts.SafeCancel(cts); // a render still in flight never reaches the player
            player.Stop();   // a clip already playing ends here
            return;
        }

        var text = textToSpeak().Trim();
        if (text.Length == 0)
        {
            status.Info(Loc.T("VM_Speak_TranslateBeforeListen"));
            return;
        }

        var ct = Cts.Replace(ref cts).Token;
        silentCancel = false;
        IsSpeaking = true;
        status.ClearError();
        Prune(); // a lowered limit or a fresh favorite applies before the lookup
        var (entry, key) = CacheKeyFor(text);
        try
        {
            var cached = entry is not null && settings.CacheSound && !force ? cache.Get(entry.Id, key) : null;
            var fromCache = cached is not null;
            if (cached is { } hit)
            {
                ct.ThrowIfCancellationRequested();
                status.Info(Loc.T("VM_Speak_SpeakingCached"));
                await coordinator.TrackAsync(() => Task.Run(() => player.PlayCancellable(hit.Audio, hit.MimeType, ct)));
            }
            else
            {
                if (CheckSecretBlocked(text))
                    return;
                var (audio, mimeType) = await RenderAsync(text, entry, key, ct);
                ct.ThrowIfCancellationRequested();
                status.Info(Loc.T("VM_Speak_Speaking"));
                await coordinator.TrackAsync(() => Task.Run(() => player.PlayCancellable(audio, mimeType, ct)));
            }
            if (!disposed && !status.HasError)
            {
                if (ct.IsCancellationRequested)
                {
                    if (!silentCancel)
                        status.Info(Loc.T("VM_Speak_PlaybackStopped"));
                }
                else
                {
                    status.Info(fromCache ? Loc.T("VM_Speak_PlayedFromCache") : Loc.T("VM_Speak_PlaybackFinished"));
                }
            }
        }
        catch (OperationCanceledException)
        {
            if (!disposed && !silentCancel) status.Info(Loc.T("VM_Speak_PlaybackStopped"));
        }
        catch (Exception ex)
        {
            if (!disposed) ReportError(ex);
        }
        finally
        {
            silentCancel = false;
            if (!disposed) IsSpeaking = false;
        }
    }

    /// <summary>A profile swap must be able to end both a render and a playing clip.</summary>
    public void Cancel() => Cancel(silent: false);

    /// <summary>Cancels any in-flight render/export or playing clip; when <paramref name="silent"/> is true,
    /// suppresses the "Playback stopped" status update so a newer caller status stays intact.</summary>
    public void Cancel(bool silent)
    {
        silentCancel = silent;
        Cts.SafeCancel(cts, exportCts);
        player.Stop();
    }
}
