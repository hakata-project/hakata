using System;
using System.Net;
using System.Net.Http;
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
/// Dictation: one button, two steps - the first press records, the second sends the recording
/// to the provider, whose text lands in the source box.
/// </summary>
public sealed partial class DictationViewModel : Observable, IDisposable
{
    readonly IAudioRecorder recorder;
    readonly ISpeechProvider provider;
    readonly TranslationCoordinator coordinator;
    readonly AppSettings settings;
    readonly StatusSink status;
    readonly Action<string> appendToInput;
    readonly Action<double> addCost;
    readonly IMacOsPermissionService? macOsPermissions;

    public DictationViewModel(IAudioRecorder recorder, ISpeechProvider provider, TranslationCoordinator coordinator,
        AppSettings settings, StatusSink status, Action<string> appendToInput, Action<double> addCost,
        IMacOsPermissionService? macOsPermissions = null)
    {
        this.recorder = recorder;
        this.provider = provider;
        this.coordinator = coordinator;
        this.settings = settings;
        this.status = status;
        this.appendToInput = appendToInput;
        this.addCost = addCost;
        this.macOsPermissions = macOsPermissions;
        recorder.RecordingStopped += OnRecorderStopped;
        Loc.Instance.LanguageChanged += OnLanguageChanged;
    }

    void OnLanguageChanged() => Notify(nameof(MicLabel), nameof(MicTip));

    public DictationViewModel(IAudioRecorder recorder, ISpeechProvider provider, TranslationCoordinator coordinator,
        AppSettings settings, Action<string> status, Action<bool> setError, Action<string> appendToInput, Action<double> addCost,
        Action<string?>? statusDetail = null, Action<int?>? settingsTab = null,
        IMacOsPermissionService? macOsPermissions = null)
        : this(recorder, provider, coordinator, settings,
            new StatusSink(status, setError, statusDetail, settingsTab), appendToInput, addCost, macOsPermissions)
    {
    }

    sealed class CancelSlot
    {
        public readonly CancellationTokenSource Cts = new();
        public volatile bool Silent;
    }

    [ObservableProperty] private bool isRecording;
    [ObservableProperty] private bool isTranscribing;
    [ObservableProperty] private bool isRequestingMicPermission;
    [ObservableProperty] private bool canOpenMicrophoneSettings;
    CancelSlot? cancelSlot;
    CancellationTokenSource? permissionCts;
    int micPermissionRequestActive;
    DateTimeOffset recordingStarted;

    public MaterialIconKind MicIcon => IsRecording ? MaterialIconKind.Stop
        : IsTranscribing ? MaterialIconKind.CloudUpload
        : MaterialIconKind.Microphone;
    public string MicLabel => IsRecording ? Loc.T("VM_Dictation_Stop") : Loc.T("VM_Dictation_Speak");
    public string MicTip => IsRecording
        ? Loc.T("VM_Dictation_TipStop")
        : IsTranscribing ? Loc.T("VM_Dictation_TipUploading")
        : Loc.T("VM_Dictation_TipStart");

    /// <summary>The button is inert while the take is uploading or waiting on an OS permission prompt.</summary>
    public bool MicEnabled => !IsTranscribing && !IsRequestingMicPermission;

    partial void OnIsRecordingChanged(bool value) => Notify(nameof(MicIcon), nameof(MicLabel), nameof(MicTip));

    partial void OnIsTranscribingChanged(bool value) =>
        Notify(nameof(MicIcon), nameof(MicLabel), nameof(MicTip), nameof(MicEnabled));

    partial void OnIsRequestingMicPermissionChanged(bool value) => Notify(nameof(MicEnabled));

    void MicUnavailable(Exception ex)
    {
        Log.Warn("the microphone is not available", ex);
        status.Error(Loc.T("VM_Dictation_MicUnavailable", ex.Message));
    }

    void LogTranscriptionFailure(Exception ex) =>
        Log.Warn($"dictation failed, model {settings.EffectiveSpeechModel} at {ProviderErrors.Host(RequestUrl() ?? "")}", ex);

    static string DescribeMicPermissionIssue(MacOsPermissionStatus micStatus) => micStatus.State switch
    {
        MacOsPermissionState.Denied => Loc.T("Settings_MacOs_Microphone_Detail_Denied"),
        MacOsPermissionState.Restricted => Loc.T("Settings_MacOs_Microphone_Detail_Restricted"),
        MacOsPermissionState.Unavailable when string.Equals(micStatus.DetailCode, "missing-mic-usage-description", StringComparison.Ordinal) =>
            Loc.T("Settings_MacOs_Microphone_Detail_MissingUsage"),
        _ => Loc.T("Settings_MacOs_Microphone_Detail_Unavailable"),
    };

    [RelayCommand]
    void OpenMicrophoneSettings() => macOsPermissions?.OpenSystemSettings(MacOsPermissionKind.Microphone);

    [RelayCommand]
    async Task ToggleMic()
    {
        if (disposed || IsTranscribing || Volatile.Read(ref micPermissionRequestActive) != 0) return;
        if (IsRecording)
        {
            await TranscribeRecordingAsync();
            return;
        }
        var hasRoute = !string.IsNullOrWhiteSpace(settings.SpeechUrl) || !string.IsNullOrWhiteSpace(settings.SpeechRoute.BaseUrl);
        if (!hasRoute || RequestUrl() is null)
        {
            status.Error(
                Loc.T("VM_Dictation_NoProvider"),
                null,
                ProviderErrors.SpeechTab);
            return;
        }
        if (macOsPermissions is not null)
        {
            var micStatus = macOsPermissions.Check(MacOsPermissionKind.Microphone);
            var isNonMacOsHost = micStatus.State == MacOsPermissionState.Unavailable &&
                string.Equals(micStatus.DetailCode, "not-macos", StringComparison.Ordinal);
            if (!isNonMacOsHost)
            {
                if (micStatus.State == MacOsPermissionState.NotDetermined)
                {
                    if (Interlocked.CompareExchange(ref micPermissionRequestActive, 1, 0) != 0) return;
                    var reqCts = new CancellationTokenSource();
                    var prevPermCts = Interlocked.Exchange(ref permissionCts, reqCts);
                    Cts.SafeCancel(prevPermCts);
                    IsRequestingMicPermission = true;
                    try
                    {
                        micStatus = await macOsPermissions.RequestAsync(MacOsPermissionKind.Microphone, reqCts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    finally
                    {
                        IsRequestingMicPermission = false;
                        Interlocked.Exchange(ref micPermissionRequestActive, 0);
                        Interlocked.CompareExchange(ref permissionCts, null, reqCts);
                        reqCts.Dispose();
                    }
                    if (disposed) return;
                }

                if (micStatus.State != MacOsPermissionState.Granted)
                {
                    CanOpenMicrophoneSettings = micStatus.CanOpenSettings;
                    status.Error(
                        Loc.T("VM_Dictation_MicUnavailable", DescribeMicPermissionIssue(micStatus)),
                        micStatus.DetailCode ?? micStatus.State.ToString(),
                        ProviderErrors.SpeechTab);
                    return;
                }

                CanOpenMicrophoneSettings = false;
            }
        }
        try
        {
            recorder.Start();
            status.ClearError();
            recordingStarted = DateTimeOffset.UtcNow;
            IsRecording = true;
            status.Info(Loc.T("VM_Dictation_RecordingStart"));
        }
        catch (Exception ex)
        {
            MicUnavailable(ex);
        }
    }

    void OnRecorderStopped(AudioStopReason reason, Exception? ex)
    {
        if (disposed || reason == AudioStopReason.Normal) return;
        UiThread.PostOrRun(() => HandleRecorderStopped(reason, ex));
    }

    void HandleRecorderStopped(AudioStopReason reason, Exception? ex)
    {
        if (disposed || !IsRecording) return;
        if (reason == AudioStopReason.DeviceError)
        {
            IsRecording = false;
            recordingStarted = default;
            try { recorder.Stop(); } catch (Exception) { /* the device is gone either way */ }
            Log.Warn("the recording device failed", ex);
            status.Error(Loc.T("VM_Dictation_DeviceError"), ex?.Message);
            return;
        }
        if (reason == AudioStopReason.MaxDurationReached)
            _ = TranscribeMaxDurationAsync();
    }

    async Task TranscribeMaxDurationAsync()
    {
        try
        {
            await TranscribeRecordingAsync(maxDurationReached: true);
        }
        catch (Exception ex)
        {
            Log.Warn("transcribing a full-length recording failed", ex);
            if (!disposed)
                status.Error(Loc.T("VM_Dictation_DeviceError"), ex.Message);
        }
    }

    /// <summary>The endpoint an upload goes to, or null when the settings hold an unparsable URL -
    /// naming it in an error must never throw inside the error handler.</summary>
    string? RequestUrl() => ProviderErrors.SafeUrl(() =>
        ProviderUrls.OrOverride(settings.SpeechUrl, () => ProviderUrls.AudioUrl(settings.SpeechRoute.BaseUrl)));

    async Task TranscribeRecordingAsync(bool maxDurationReached = false)
    {
        if (disposed || !IsRecording || IsTranscribing) return;
        IsRecording = false;
        recordingStarted = default;
        byte[] wav;
        try
        {
            wav = recorder.Stop();
        }
        catch (Exception ex)
        {
            MicUnavailable(ex);
            return;
        }

        if (wav.Length <= Wav.HeaderBytes)
        {
            status.Info(Loc.T("VM_Dictation_NothingRecorded"));
            return;
        }

        var myRun = Interlocked.Increment(ref runId);
        var mySlot = new CancelSlot();
        var prevSlot = Interlocked.Exchange(ref cancelSlot, mySlot);
        if (prevSlot is not null)
        {
            prevSlot.Silent = true;
            Cts.SafeCancel(prevSlot.Cts);
        }
        var ct = mySlot.Cts.Token;
        IsTranscribing = true;
        await coordinator.TrackAsync(async () =>
        {
            try
            {
                if (maxDurationReached)
                {
                    status.Info(Loc.T("VM_Dictation_MaxDurationReached"));
                }
                else
                {
                    var model = settings.EffectiveSpeechModel;
                    status.Info(model.Length > 0
                        ? Loc.T("VM_Dictation_TranscribingWithModel", model)
                        : Loc.T("VM_Dictation_Transcribing"));
                }
                // Stop ends only the wait: a recording that has already been recognised is paid, so it is still billed
                var text = await coordinator.TrackAsync(() => provider.TranscribeAsync(wav, ct, addCost)).WaitAsync(ct);
                if (disposed || ct.IsCancellationRequested || Volatile.Read(ref runId) != myRun) return;
                if (text.Length == 0)
                {
                    status.Info(Loc.T("VM_Dictation_NoSpeech"));
                    return;
                }
                // dictation extends what is already typed instead of throwing it away
                appendToInput(text);
                status.Info(Loc.T("VM_Dictation_Transcribed"));
            }
            catch (OperationCanceledException ex)
            {
                if (!disposed && !mySlot.Silent && Volatile.Read(ref runId) == myRun)
                {
                    if (ct.IsCancellationRequested)
                        status.Info(Loc.T("VM_Dictation_Cancelled"));
                    else
                    {
                        LogTranscriptionFailure(ex);
                        status.Error(Loc.T("VM_Dictation_TimedOut"));
                    }
                }
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                if (disposed || ct.IsCancellationRequested || Volatile.Read(ref runId) != myRun) return;
                LogTranscriptionFailure(ex);
                // the provider answered: it just has no transcription route there, so name it and point at the fix
                var effectiveUrl = ex.Data[ProviderErrors.RequestUrlDataKey] as string is { Length: > 0 } actualUrl
                    ? actualUrl
                    : RequestUrl();
                status.Error(
                    effectiveUrl is { Length: > 0 }
                        ? Loc.T("VM_Dictation_NoEndpoint", effectiveUrl)
                        : Loc.T("Errors_ProviderNotFound"),
                    ex.Message, ProviderErrors.SpeechTab);
            }
            catch (Exception ex)
            {
                if (disposed || ct.IsCancellationRequested || Volatile.Read(ref runId) != myRun) return;
                LogTranscriptionFailure(ex);
                // a status line that names the fix; the raw provider detail stays on the tooltip
                status.Error(
                    ProviderErrors.StatusMessage(ex, Loc.T("VM_Dictation_WhatTranscription"), RequestUrl()),
                    ex.Message,
                    ProviderErrors.SettingsTabForSpeech(ex, hasCustomUrl: !string.IsNullOrWhiteSpace(settings.SpeechUrl)));
            }
            finally
            {
                Interlocked.CompareExchange(ref cancelSlot, null, mySlot);
                mySlot.Cts.Dispose();
                if (Volatile.Read(ref runId) == myRun && !disposed)
                    IsTranscribing = false;
            }
        });
    }

    /// <summary>Called once a second by the window's timer so the status line shows how long the take has been rolling.</summary>
    public void TickRecording()
    {
        if (!IsRecording) return;
        var elapsed = DateTimeOffset.UtcNow - recordingStarted;
        status.Info(Loc.T("VM_Dictation_RecordingElapsed", $"{elapsed:m\\:ss}"));
    }

    /// <summary>Esc while recording drops the take: the user asked to stop, not to upload.</summary>
    public void DiscardRecording(bool silent = false)
    {
        if (!IsRecording) return;
        IsRecording = false;
        recordingStarted = default;
        try { recorder.Stop(); } catch (Exception) { /* the device is gone either way */ }
        if (!silent)
            status.Info(Loc.T("VM_Dictation_RecordingDiscarded"));
    }

    bool disposed;
    long runId;

    /// <summary>Drops an upload already in flight, so its transcript cannot land after the box was cleared.</summary>
    public void Cancel(bool silent = false)
    {
        var slot = Volatile.Read(ref cancelSlot);
        if (slot is null) return;
        slot.Silent = silent;
        Cts.SafeCancel(slot.Cts);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Loc.Instance.LanguageChanged -= OnLanguageChanged;
        recorder.RecordingStopped -= OnRecorderStopped;
        DiscardRecording(silent: true);
        var prevPermCts = Interlocked.Exchange(ref permissionCts, null);
        if (prevPermCts is not null)
            Cts.SafeCancel(prevPermCts);
        var prev = Interlocked.Exchange(ref cancelSlot, null);
        if (prev is not null)
        {
            prev.Silent = true;
            Cts.SafeCancel(prev.Cts);
        }
    }
}
