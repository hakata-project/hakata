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

    [ObservableProperty] private bool isRecording;
    [ObservableProperty] private bool isTranscribing;
    CancellationTokenSource? cts;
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
        if (IsTranscribing) return;
        if (IsRecording)
        {
            await TranscribeRecordingAsync();
            return;
        }
        if (!settings.HasProvider && string.IsNullOrWhiteSpace(settings.SpeechUrl))
        {
            status.Error(Loc.T("VM_Dictation_NoProvider"), null, ProviderErrors.SpeechTab);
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

    /// <summary>The endpoint an upload goes to, or null when the settings hold an unparsable URL -
    /// naming it in an error must never throw inside the error handler.</summary>
    string? RequestUrl() => ProviderErrors.SafeUrl(() =>
        ProviderUrls.OrOverride(settings.SpeechUrl, () => ProviderUrls.AudioUrl(settings.SpeechRoute.BaseUrl)));

    async Task TranscribeRecordingAsync()
    {
        IsRecording = false;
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

        var ct = Cts.Replace(ref cts).Token;
        silentCancel = false;
        try
        {
            IsTranscribing = true;
            var model = settings.EffectiveSpeechModel;
            status.Info(model.Length > 0
                ? Loc.T("VM_Dictation_TranscribingWithModel", model)
                : Loc.T("VM_Dictation_Transcribing"));
            var text = await coordinator.TrackAsync(() => provider.TranscribeAsync(wav, ct, addCost));
            if (disposed || ct.IsCancellationRequested) return;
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
            if (!disposed && !silentCancel)
            {
                if (ct.IsCancellationRequested)
                    status.Info(Loc.T("VM_Dictation_Cancelled"));
                else
                    status.Error(Loc.T("VM_Dictation_TimedOut"));
            }
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            if (disposed || ct.IsCancellationRequested) return;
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
            if (disposed || ct.IsCancellationRequested) return;
            // a status line that names the fix; the raw provider detail stays on the tooltip
            status.ReportProviderError(ProviderErrors.StatusMessage(ex, Loc.T("VM_Dictation_WhatTranscription"), RequestUrl()), ex);
        }
        finally
        {
            if (!disposed) IsTranscribing = false;
        }
    }

    /// <summary>Called once a second by the window's timer so the status line shows how long the take has been rolling.</summary>
    public void TickRecording()
    {
        if (!IsRecording) return;
        var elapsed = DateTimeOffset.UtcNow - recordingStarted;
        status.Info(Loc.T("VM_Dictation_RecordingElapsed", $"{elapsed:m\\:ss}"));
    }

    /// <summary>Esc while recording drops the take: the user asked to stop, not to upload.</summary>
    public void DiscardRecording()
    {
        IsRecording = false;
        try { recorder.Stop(); } catch (Exception) { /* the device is gone either way */ }
        status.Info(Loc.T("VM_Dictation_RecordingDiscarded"));
    }

    bool disposed;
    bool silentCancel;

    /// <summary>Drops an upload already in flight, so its transcript cannot land after the box was cleared.</summary>
    public void Cancel(bool silent = false)
    {
        if (silent) silentCancel = true;
        Cts.SafeCancel(cts);
    }

    public void Dispose()
    {
        disposed = true;
        silentCancel = true;
        Loc.Instance.LanguageChanged -= OnLanguageChanged;
        Cts.CancelAndDispose(ref cts);
    }
}
