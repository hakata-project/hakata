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

    public DictationViewModel(IAudioRecorder recorder, ISpeechProvider provider, TranslationCoordinator coordinator,
        AppSettings settings, StatusSink status, Action<string> appendToInput, Action<double> addCost)
    {
        this.recorder = recorder;
        this.provider = provider;
        this.coordinator = coordinator;
        this.settings = settings;
        this.status = status;
        this.appendToInput = appendToInput;
        this.addCost = addCost;
        recorder.RecordingStopped += OnRecorderStopped;
        Loc.Instance.LanguageChanged += OnLanguageChanged;
    }

    void OnLanguageChanged() => Notify(nameof(MicLabel), nameof(MicTip));

    public DictationViewModel(IAudioRecorder recorder, ISpeechProvider provider, TranslationCoordinator coordinator,
        AppSettings settings, Action<string> status, Action<bool> setError, Action<string> appendToInput, Action<double> addCost,
        Action<string?>? statusDetail = null, Action<int?>? settingsTab = null)
        : this(recorder, provider, coordinator, settings,
            new StatusSink(status, setError, statusDetail, settingsTab), appendToInput, addCost)
    {
    }

    sealed class CancelSlot
    {
        public readonly CancellationTokenSource Cts = new();
        public volatile bool Silent;
    }

    [ObservableProperty] private bool isRecording;
    [ObservableProperty] private bool isTranscribing;
    CancelSlot? cancelSlot;
    DateTimeOffset recordingStarted;

    public MaterialIconKind MicIcon => IsRecording ? MaterialIconKind.Stop
        : IsTranscribing ? MaterialIconKind.CloudUpload
        : MaterialIconKind.Microphone;
    public string MicLabel => IsRecording ? Loc.T("VM_Dictation_Stop") : Loc.T("VM_Dictation_Speak");
    public string MicTip => IsRecording
        ? Loc.T("VM_Dictation_TipStop")
        : IsTranscribing ? Loc.T("VM_Dictation_TipUploading")
        : Loc.T("VM_Dictation_TipStart");

    /// <summary>The button is inert while the take is uploading, so it must not look pressable.</summary>
    public bool MicEnabled => !IsTranscribing;

    partial void OnIsRecordingChanged(bool value) => Notify(nameof(MicIcon), nameof(MicLabel), nameof(MicTip));

    partial void OnIsTranscribingChanged(bool value) =>
        Notify(nameof(MicIcon), nameof(MicLabel), nameof(MicTip), nameof(MicEnabled));

    void MicUnavailable(Exception ex) => status.Error(Loc.T("VM_Dictation_MicUnavailable", ex.Message));

    [RelayCommand]
    async Task ToggleMic()
    {
        if (disposed || IsTranscribing) return;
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
                var text = await provider.TranscribeAsync(wav, ct, addCost);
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
            catch (OperationCanceledException)
            {
                if (!disposed && !mySlot.Silent && Volatile.Read(ref runId) == myRun)
                {
                    if (ct.IsCancellationRequested)
                        status.Info(Loc.T("VM_Dictation_Cancelled"));
                    else
                        status.Error(Loc.T("VM_Dictation_TimedOut"));
                }
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                if (disposed || ct.IsCancellationRequested || Volatile.Read(ref runId) != myRun) return;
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
        var prev = Interlocked.Exchange(ref cancelSlot, null);
        if (prev is not null)
        {
            prev.Silent = true;
            Cts.SafeCancel(prev.Cts);
        }
    }
}
