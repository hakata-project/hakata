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
        var prevSpeak = Interlocked.Exchange(ref speakSlot, null);
        if (prevSpeak is not null)
        {
            prevSpeak.Silent = true;
            Cts.SafeCancel(prevSpeak.Cts);
        }
        var prevExport = Interlocked.Exchange(ref exportSlot, null);
        if (prevExport is not null)
        {
            prevExport.Silent = true;
            Cts.SafeCancel(prevExport.Cts);
        }
        if (IsSpeaking)
            player.StopOwned(this);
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

    sealed class CancelSlot
    {
        public readonly CancellationTokenSource Cts = new();
        public volatile bool Silent;
    }

    [ObservableProperty] private bool isSpeaking;
    [ObservableProperty] private bool isFetching;
    [ObservableProperty] private bool isExporting;
    readonly SemaphoreSlim renderGate = new(1, 1);
    (string Key, Task Ended)? lastRender;
    CancelSlot? speakSlot;
    CancelSlot? exportSlot;
    long speakRunId;
    long exportRunId;
    long fetchId;
    bool disposed;

    internal bool? ShortcutMacOsOverride
    {
        get;
        set
        {
            field = value;
            OnPropertyChanged(nameof(SoundTip));
        }
    }

    public MaterialIconKind SoundIcon => IsSpeaking ? MaterialIconKind.Stop : MaterialIconKind.VolumeHigh;
    public string SoundLabel => IsSpeaking ? Loc.T("VM_Speak_Stop") : Loc.T("VM_Speak_Listen");
    public string SoundTip => IsSpeaking
        ? Loc.T("VM_Speak_TipStop")
        : ShortcutPlatform.FormatShortcut(Loc.T("VM_Speak_TipListen"), ShortcutMacOsOverride ?? OperatingSystem.IsMacOS());

    partial void OnIsSpeakingChanged(bool value) => Notify(nameof(SoundIcon), nameof(SoundLabel), nameof(SoundTip));

    // concurrent presses are the whole point: the second one is the Stop, so the running press
    // must not disable the button while it waits for the provider and for the clip to end
    [RelayCommand(AllowConcurrentExecutions = true)]
    Task Toggle() => disposed ? Task.CompletedTask : Run(force: false);

    /// <summary>Ctrl+click on the sound button: render again instead of replaying the cached clip.</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    Task ForceToggle() => disposed ? Task.CompletedTask : Run(force: true);

    /// <summary>The spoken translation as a plain audio file for the save dialog: the cached clip when
    /// there is one, else a fresh render billed to the current entry like any other speech.</summary>
    public async Task<(byte[] Audio, string MimeType)?> ClipForExportAsync()
    {
        if (disposed || IsExporting) return null;
        var text = textToSpeak().Trim();
        if (text.Length == 0)
        {
            status.Info(Loc.T("VM_Speak_TranslateBeforeExport"));
            return null;
        }
        if (!EnsureSoundRoute())
            return null;

        var (entry, key) = CacheKeyFor(text);
        var myExport = Interlocked.Increment(ref exportRunId);
        var mySlot = new CancelSlot();
        var prevSlot = Interlocked.Exchange(ref exportSlot, mySlot);
        if (prevSlot is not null)
        {
            prevSlot.Silent = true;
            Cts.SafeCancel(prevSlot.Cts);
        }
        var token = mySlot.Cts.Token;
        IsExporting = true;
        return await coordinator.TrackAsync<(byte[] Audio, string MimeType)?>(async () =>
        {
            try
            {
                await EnterRenderAsync(key, token);
                try
                {
                    var cached = entry is not null && settings.CacheSound
                        ? await Task.Run(() =>
                        {
                            token.ThrowIfCancellationRequested();
                            return cache.Get(entry.Id, key);
                        }, token)
                        : null;
                    if (cached is { } hit)
                        return (hit.Audio, hit.MimeType);
                    if (CheckSecretBlocked(text))
                        return null;
                    var (audio, mimeType) = await RenderAsync(text, entry, key, token);
                    if (!disposed) status.Info(Loc.T("VM_Speak_AudioReady"));
                    return (audio, mimeType);
                }
                finally
                {
                    renderGate.Release();
                }
            }
            catch (OperationCanceledException)
            {
                if (!disposed && !mySlot.Silent && Volatile.Read(ref exportRunId) == myExport)
                    status.Info(Loc.T("VM_Speak_ExportCancelled"));
                return null;
            }
            catch (Exception ex)
            {
                if (!disposed && Volatile.Read(ref exportRunId) == myExport) ReportError(ex);
                return null;
            }
            finally
            {
                Interlocked.CompareExchange(ref exportSlot, null, mySlot);
                mySlot.Cts.Dispose();
                if (Volatile.Read(ref exportRunId) == myExport && !disposed)
                    IsExporting = false;
            }
        });
    }

    /// <summary>Renders the clip, bills it to <paramref name="entry"/> and stores it when the cache is
    /// on. The sound button and the export path share it so both bill and store the same way.</summary>
    async Task<(byte[] Audio, string MimeType)> RenderAsync(string text, HistoryEntry? entry, string key, CancellationToken ct)
    {
        var model = settings.EffectiveSoundModel;
        status.Info(model.Length > 0 ? Loc.T("VM_Speak_RenderingWithModel", model) : Loc.T("VM_Speak_Rendering"));
        var myFetch = Interlocked.Increment(ref fetchId);
        IsFetching = true;
        try
        {
            // Stop ends only the wait: a clip that has already come is paid, so it is still billed and stored
            var render = coordinator.TrackAsync(async () =>
            {
                var (audio, mimeType, cost) = await provider.SpeakAsync(text, ct);
                addCost(entry, cost); // billed to the entry that was current when the render started
                // no entry means nothing owns this clip, so it is played and not stored
                if (entry is not null && settings.CacheSound && (settings.SoundCacheEntries > 0 || entry.Favorite))
                    await Task.Run(() => cache.Put(entry.Id, key, audio, mimeType));
                return (audio, mimeType);
            });
            lastRender = (key, render.ContinueWith(_ => { }, TaskScheduler.Default)); // does not hold the clip
            return await render.WaitAsync(ct);
        }
        finally
        {
            if (!disposed && Volatile.Read(ref fetchId) == myFetch)
                IsFetching = false;
        }
    }

    /// <summary>Lets one render run at a time. The same clip may have been stopped while it was billed and stored: then it is
    /// awaited too, because it will be in the cache.</summary>
    async Task EnterRenderAsync(string key, CancellationToken ct)
    {
        await renderGate.WaitAsync(ct);
        try
        {
            if (lastRender is { } last && last.Key == key) await last.Ended.WaitAsync(ct);
        }
        catch
        {
            renderGate.Release();
            throw;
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

    bool EnsureSoundRoute()
    {
        var hasRoute = !string.IsNullOrWhiteSpace(settings.SoundUrl) || !string.IsNullOrWhiteSpace(settings.SoundRoute.BaseUrl);
        if (hasRoute && RequestUrl() is not null)
            return true;
        status.Error(
            Loc.T("VM_Speak_NoProvider"),
            null,
            ProviderErrors.SpeechTab);
        return false;
    }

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
    void ReportError(Exception ex)
    {
        Log.Warn($"reading aloud failed, model {settings.EffectiveSoundModel} at {ProviderErrors.Host(RequestUrl() ?? "")}", ex);
        status.Error(
            ProviderErrors.StatusMessage(ex, Loc.T("VM_Speak_WhatSound"), RequestUrl()),
            ex.Message,
            ProviderErrors.SettingsTabForSpeech(ex, hasCustomUrl: !string.IsNullOrWhiteSpace(settings.SoundUrl)));
    }

    async Task Run(bool force)
    {
        if (disposed) return;
        if (IsSpeaking)
        {
            Cts.SafeCancel(Volatile.Read(ref speakSlot)?.Cts); // a render still in flight never reaches the player
            player.StopOwned(this);                            // a clip already playing ends here
            return;
        }

        var text = textToSpeak().Trim();
        if (text.Length == 0)
        {
            status.Info(Loc.T("VM_Speak_TranslateBeforeListen"));
            return;
        }
        if (!EnsureSoundRoute())
            return;

        var myRun = Interlocked.Increment(ref speakRunId);
        var mySlot = new CancelSlot();
        var prevSlot = Interlocked.Exchange(ref speakSlot, mySlot);
        if (prevSlot is not null)
        {
            prevSlot.Silent = true;
            Cts.SafeCancel(prevSlot.Cts);
        }
        var ct = mySlot.Cts.Token;
        IsSpeaking = true;
        status.ClearError();
        var (entry, key) = CacheKeyFor(text);
        await coordinator.TrackAsync(async () =>
        {
            try
            {
                await EnterRenderAsync(key, ct);
                (byte[] Audio, string MimeType) clip;
                bool fromCache;
                try
                {
                    var cached = await Task.Run(() =>
                    {
                        ct.ThrowIfCancellationRequested();
                        Prune(); // a lowered limit or a fresh favorite applies before the lookup
                        ct.ThrowIfCancellationRequested();
                        return entry is not null && settings.CacheSound && !force ? cache.Get(entry.Id, key) : null;
                    }, ct);
                    fromCache = cached is not null;
                    if (cached is { } hit)
                    {
                        clip = (hit.Audio, hit.MimeType);
                    }
                    else
                    {
                        if (CheckSecretBlocked(text))
                            return;
                        clip = await RenderAsync(text, entry, key, ct);
                    }
                }
                finally
                {
                    renderGate.Release();
                }

                ct.ThrowIfCancellationRequested();
                status.Info(fromCache ? Loc.T("VM_Speak_SpeakingCached") : Loc.T("VM_Speak_Speaking"));

                bool completed;
                try
                {
                    completed = await Task.Run(() =>
                        player.PlayOwned(clip.Audio, clip.MimeType, ct, this));
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    Log.Warn("playing the sound failed", ex);
                    if (!disposed)
                        status.Error(Loc.T("VM_Speak_DeviceError"), ex.Message);
                    return;
                }
                catch (Exception)
                {
                    if (!disposed && !status.HasError && !mySlot.Silent)
                        status.Info(Loc.T("VM_Speak_PlaybackStopped"));
                    return;
                }

                if (!disposed && !status.HasError)
                {
                    if (!completed || ct.IsCancellationRequested)
                    {
                        if (!mySlot.Silent)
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
                if (!disposed && !mySlot.Silent && Volatile.Read(ref speakRunId) == myRun)
                    status.Info(Loc.T("VM_Speak_PlaybackStopped"));
            }
            catch (Exception ex)
            {
                if (!disposed && Volatile.Read(ref speakRunId) == myRun) ReportError(ex);
            }
            finally
            {
                Interlocked.CompareExchange(ref speakSlot, null, mySlot);
                mySlot.Cts.Dispose();
                if (Volatile.Read(ref speakRunId) == myRun && !disposed)
                    IsSpeaking = false;
            }
        });
    }

    /// <summary>A profile swap must be able to end both a render and a playing clip.</summary>
    public void Cancel() => Cancel(silent: false);

    /// <summary>Cancels any in-flight render/export or playing clip; when <paramref name="silent"/> is true,
    /// suppresses the "Playback stopped" status update so a newer caller status stays intact.</summary>
    public void Cancel(bool silent)
    {
        var wasSpeaking = IsSpeaking;
        var s = Volatile.Read(ref speakSlot);
        if (s is not null)
        {
            s.Silent = silent;
            Cts.SafeCancel(s.Cts);
        }
        var e = Volatile.Read(ref exportSlot);
        if (e is not null)
        {
            e.Silent = silent;
            Cts.SafeCancel(e.Cts);
        }
        if (wasSpeaking)
            player.StopOwned(this);
    }
}
