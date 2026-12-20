using System;
using System.Threading;
using System.Threading.Tasks;
using Hakata.Services;

namespace Hakata.Infrastructure;

public enum MacOsPermissionKind
{
    Accessibility,
    InputMonitoring,
    Microphone,
    Keychain,
}

public enum MacOsPermissionState
{
    Granted,
    Denied,
    Restricted,
    NotDetermined,
    Unavailable,
}

public sealed record MacOsPermissionStatus(
    MacOsPermissionKind Kind,
    MacOsPermissionState State,
    bool CanRequestInline,
    bool CanOpenSettings,
    string? DetailCode = null);

public sealed record MacOsPermissionSnapshot(
    MacOsPermissionStatus Accessibility,
    MacOsPermissionStatus InputMonitoring,
    MacOsPermissionStatus Microphone,
    MacOsPermissionStatus Keychain,
    bool IsPackagedBundle,
    bool HasMicUsageDescription);

public interface IMacOsPermissionProbe
{
    bool IsMacOs { get; }
    bool IsPackagedAppBundle { get; }
    bool HasMicrophoneUsageDescription { get; }
    bool IsAccessibilityTrusted();
    void RequestAccessibilityPrompt();
    bool IsInputMonitoringGranted();
    bool RequestInputMonitoringAccess();
    int GetMicrophoneAuthorizationStatus();
    Task<bool> RequestMicrophoneAccessAsync(CancellationToken ct = default);
    int ProbeKeychainAccessStatus();
    bool OpenPrivacySettings(MacOsPermissionKind kind);
}

public interface IMacOsPermissionService
{
    MacOsPermissionSnapshot GetSnapshot();
    MacOsPermissionStatus Check(MacOsPermissionKind kind);
    Task<MacOsPermissionStatus> RequestAsync(MacOsPermissionKind kind, CancellationToken ct = default);
    bool OpenSystemSettings(MacOsPermissionKind kind);
    event Action<MacOsPermissionSnapshot>? SnapshotChanged;
}

internal sealed class MacOsPermissionProbe(MacOsSession session) : IMacOsPermissionProbe
{
    public bool IsMacOs => OperatingSystem.IsMacOS();
    public bool IsPackagedAppBundle => session.IsPackagedAppBundle;
    public bool HasMicrophoneUsageDescription => session.HasMicrophoneUsageDescription;
    public bool IsAccessibilityTrusted() => MacOsInterop.IsAccessibilityTrustedSafe();
    public void RequestAccessibilityPrompt() => MacOsInterop.PromptAccessibilityTrustSafe();
    public bool IsInputMonitoringGranted() => MacOsInterop.IsInputMonitoringGrantedSafe();
    public bool RequestInputMonitoringAccess() => MacOsInterop.RequestInputMonitoringAccessSafe();
    public int GetMicrophoneAuthorizationStatus() => MacOsInterop.GetMicrophoneAuthorizationStatus();
    public Task<bool> RequestMicrophoneAccessAsync(CancellationToken ct = default) =>
        MacOsInterop.RequestMicrophoneAccessAsync(ct);
    public int ProbeKeychainAccessStatus() => NativeMacOsKeychainBackend.Instance.ProbeStatus();
    public bool OpenPrivacySettings(MacOsPermissionKind kind) => session.OpenPrivacySettings(kind);
}

public sealed class MacOsPermissionService : IMacOsPermissionService
{
    const int AvStatusNotDetermined = 0;
    const int AvStatusRestricted = 1;
    const int AvStatusDenied = 2;
    const int AvStatusAuthorized = 3;

    const int ErrSecSuccess = 0;
    const int ErrSecNotAvailable = -25291;
    const int ErrSecAuthFailed = -25293;
    const int ErrSecNoSuchKeychain = -25294;
    const int ErrSecInvalidKeychain = -25295;
    const int ErrSecItemNotFound = -25300;
    const int ErrSecInteractionNotAllowed = -25308;

    readonly IMacOsPermissionProbe probe;
    readonly SettingsService settingsService;
    readonly Action<bool>? onAccessibilityChanged;
    readonly Lock snapshotLock = new();
    MacOsPermissionSnapshot? lastSnapshot;
    bool? lastAccessibilityGranted;

    public MacOsPermissionService(IMacOsPermissionProbe probe, SettingsService settingsService)
        : this(
            probe,
            settingsService,
            OperatingSystem.IsMacOS() ? trusted => LinuxSession.SetMacOsAccessibilityTrusted(trusted) : null)
    {
    }

    internal MacOsPermissionService(
        IMacOsPermissionProbe probe,
        SettingsService settingsService,
        Action<bool>? onAccessibilityChanged)
    {
        this.probe = probe ?? throw new ArgumentNullException(nameof(probe));
        this.settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
        this.onAccessibilityChanged = onAccessibilityChanged;
    }

    public event Action<MacOsPermissionSnapshot>? SnapshotChanged;

    public MacOsPermissionSnapshot GetSnapshot()
    {
        var accessibility = EvaluateAccessibility();
        var inputMonitoring = EvaluateInputMonitoring();
        var microphone = EvaluateMicrophone();
        var keychain = EvaluateKeychain();

        var snapshot = new MacOsPermissionSnapshot(
            Accessibility: accessibility,
            InputMonitoring: inputMonitoring,
            Microphone: microphone,
            Keychain: keychain,
            IsPackagedBundle: probe.IsMacOs && probe.IsPackagedAppBundle,
            HasMicUsageDescription: probe.IsMacOs && probe.HasMicrophoneUsageDescription);

        UpdateCachedSnapshot(snapshot);
        return snapshot;
    }

    public MacOsPermissionStatus Check(MacOsPermissionKind kind)
    {
        var status = kind switch
        {
            MacOsPermissionKind.Accessibility => EvaluateAccessibility(),
            MacOsPermissionKind.InputMonitoring => EvaluateInputMonitoring(),
            MacOsPermissionKind.Microphone => EvaluateMicrophone(),
            MacOsPermissionKind.Keychain => EvaluateKeychain(),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
        };

        UpdateCachedStatus(status);
        return status;
    }

    public async Task<MacOsPermissionStatus> RequestAsync(MacOsPermissionKind kind, CancellationToken ct = default)
    {
        if (!probe.IsMacOs)
            return Check(kind);

        switch (kind)
        {
            case MacOsPermissionKind.Accessibility:
                if (!probe.IsAccessibilityTrusted())
                {
                    probe.RequestAccessibilityPrompt();
                    MarkPromptedQuietly(s => s.AccessibilityPrompted = true);
                }
                return Check(MacOsPermissionKind.Accessibility);

            case MacOsPermissionKind.InputMonitoring:
                if (!probe.IsInputMonitoringGranted())
                {
                    probe.RequestInputMonitoringAccess();
                    MarkPromptedQuietly(s => s.InputMonitoringPrompted = true);
                }
                return Check(MacOsPermissionKind.InputMonitoring);

            case MacOsPermissionKind.Microphone:
                var currentMic = Check(MacOsPermissionKind.Microphone);
                if (currentMic.State != MacOsPermissionState.NotDetermined)
                    return currentMic;

                // Never trigger TCC microphone prompt unless NSMicrophoneUsageDescription is present.
                if (!probe.HasMicrophoneUsageDescription)
                    return Check(MacOsPermissionKind.Microphone);

                _ = await probe.RequestMicrophoneAccessAsync(ct).ConfigureAwait(false);
                return Check(MacOsPermissionKind.Microphone);

            case MacOsPermissionKind.Keychain:
                return Check(MacOsPermissionKind.Keychain);

            default:
                return Check(kind);
        }
    }

    public bool OpenSystemSettings(MacOsPermissionKind kind)
    {
        if (!probe.IsMacOs)
            return false;

        return probe.OpenPrivacySettings(kind);
    }

    MacOsPermissionStatus EvaluateAccessibility()
    {
        if (!probe.IsMacOs)
            return new(MacOsPermissionKind.Accessibility, MacOsPermissionState.Unavailable, false, false, "not-macos");

        if (probe.IsAccessibilityTrusted())
            return new(MacOsPermissionKind.Accessibility, MacOsPermissionState.Granted, false, true);

        if (settingsService.Settings.AccessibilityPrompted)
            return new(MacOsPermissionKind.Accessibility, MacOsPermissionState.Denied, false, true, "accessibility-denied");

        return new(MacOsPermissionKind.Accessibility, MacOsPermissionState.NotDetermined, true, true, "accessibility-not-determined");
    }

    MacOsPermissionStatus EvaluateInputMonitoring()
    {
        if (!probe.IsMacOs)
            return new(MacOsPermissionKind.InputMonitoring, MacOsPermissionState.Unavailable, false, false, "not-macos");

        if (probe.IsInputMonitoringGranted())
            return new(MacOsPermissionKind.InputMonitoring, MacOsPermissionState.Granted, false, true);

        if (settingsService.Settings.InputMonitoringPrompted)
            return new(MacOsPermissionKind.InputMonitoring, MacOsPermissionState.Denied, false, true, "input-monitoring-denied");

        return new(MacOsPermissionKind.InputMonitoring, MacOsPermissionState.NotDetermined, true, true, "input-monitoring-not-determined");
    }

    MacOsPermissionStatus EvaluateMicrophone()
    {
        if (!probe.IsMacOs)
            return new(MacOsPermissionKind.Microphone, MacOsPermissionState.Unavailable, false, false, "not-macos");

        var raw = probe.GetMicrophoneAuthorizationStatus();
        return raw switch
        {
            AvStatusAuthorized => new(MacOsPermissionKind.Microphone, MacOsPermissionState.Granted, false, true),
            AvStatusRestricted => new(MacOsPermissionKind.Microphone, MacOsPermissionState.Restricted, false, true, "microphone-restricted"),
            AvStatusDenied => new(MacOsPermissionKind.Microphone, MacOsPermissionState.Denied, false, true, "microphone-denied"),
            AvStatusNotDetermined => probe.HasMicrophoneUsageDescription
                ? new(MacOsPermissionKind.Microphone, MacOsPermissionState.NotDetermined, true, true, "microphone-not-determined")
                : new(MacOsPermissionKind.Microphone, MacOsPermissionState.Unavailable, false, false, "missing-mic-usage-description"),
            _ => new(MacOsPermissionKind.Microphone, MacOsPermissionState.Unavailable, false, false, "avfoundation-unavailable"),
        };
    }

    MacOsPermissionStatus EvaluateKeychain()
    {
        if (!probe.IsMacOs)
            return new(MacOsPermissionKind.Keychain, MacOsPermissionState.Unavailable, false, false, "not-macos");

        var status = probe.ProbeKeychainAccessStatus();
        return status switch
        {
            ErrSecSuccess or ErrSecItemNotFound =>
                new(MacOsPermissionKind.Keychain, MacOsPermissionState.Granted, false, false),
            ErrSecInteractionNotAllowed or ErrSecAuthFailed =>
                new(MacOsPermissionKind.Keychain, MacOsPermissionState.Denied, false, false, "keychain-locked"),
            ErrSecNotAvailable or ErrSecNoSuchKeychain or ErrSecInvalidKeychain =>
                new(MacOsPermissionKind.Keychain, MacOsPermissionState.Unavailable, false, false, "keychain-unavailable"),
            _ =>
                new(MacOsPermissionKind.Keychain, MacOsPermissionState.Unavailable, false, false, $"keychain-status-{status}"),
        };
    }

    void UpdateCachedStatus(MacOsPermissionStatus status)
    {
        MacOsPermissionSnapshot? updatedSnapshot = null;
        var accessibilityChanged = false;
        var accessibilityGranted = false;

        lock (snapshotLock)
        {
            if (status.Kind == MacOsPermissionKind.Accessibility)
            {
                accessibilityGranted = status.State == MacOsPermissionState.Granted;
                accessibilityChanged = lastAccessibilityGranted is null || lastAccessibilityGranted.Value != accessibilityGranted;
                lastAccessibilityGranted = accessibilityGranted;
            }

            if (lastSnapshot is not null)
            {
                var candidate = status.Kind switch
                {
                    MacOsPermissionKind.Accessibility => lastSnapshot with { Accessibility = status },
                    MacOsPermissionKind.InputMonitoring => lastSnapshot with { InputMonitoring = status },
                    MacOsPermissionKind.Microphone => lastSnapshot with { Microphone = status },
                    MacOsPermissionKind.Keychain => lastSnapshot with { Keychain = status },
                    _ => lastSnapshot,
                };
                if (!Equals(lastSnapshot, candidate))
                {
                    lastSnapshot = candidate;
                    updatedSnapshot = candidate;
                }
            }
        }

        if (accessibilityChanged && probe.IsMacOs)
            onAccessibilityChanged?.Invoke(accessibilityGranted);

        if (updatedSnapshot is not null)
            SnapshotChanged?.Invoke(updatedSnapshot);
    }

    void UpdateCachedSnapshot(MacOsPermissionSnapshot snapshot)
    {
        bool changed;
        bool accessibilityChanged;
        var accessibilityGranted = snapshot.Accessibility.State == MacOsPermissionState.Granted;
        lock (snapshotLock)
        {
            changed = !Equals(lastSnapshot, snapshot);
            accessibilityChanged = lastAccessibilityGranted is null || lastAccessibilityGranted.Value != accessibilityGranted;
            lastAccessibilityGranted = accessibilityGranted;
            if (changed)
                lastSnapshot = snapshot;
        }

        if (accessibilityChanged && probe.IsMacOs)
            onAccessibilityChanged?.Invoke(accessibilityGranted);

        if (changed)
            SnapshotChanged?.Invoke(snapshot);
    }

    void MarkPromptedQuietly(Action<Models.AppSettings> update)
    {
        try
        {
            update(settingsService.Settings);
            if (!settingsService.Settings.PersistenceDisabled)
                settingsService.Save();
        }
        catch (Exception)
        {
            // Prompt-marker persistence must not disrupt permission flows when a store is transient.
        }
    }
}
