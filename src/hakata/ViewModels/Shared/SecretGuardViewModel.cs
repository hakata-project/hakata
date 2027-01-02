using System;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;

namespace Hakata.ViewModels;

/// <summary>
/// Shared secret-detection state machine for translation view models: caches scans across UI updates,
/// manages one-time bypass and round-trip masking state, and exposes bindable warning properties.
/// </summary>
public sealed partial class SecretGuardViewModel(AppSettings settings) : Observable
{
    string? allowedSecretText;
    string? safeMaskedSource;
    SecretDetection? currentDetection;
    string? lastScannedSource;
    SecretProtectionLevel lastScannedLevel;
    bool lastScannedProtected;
    SecretDetection? lastScannedDetection;

    [ObservableProperty] private bool hasSecretWarning;
    [ObservableProperty] private string secretWarningText = "";
    [ObservableProperty] private bool isSecretBlocked;
    [ObservableProperty] private bool canMaskSecret;

    public SecretDetection? CurrentDetection => currentDetection;

    public bool IsAllowed(string? text) =>
        !string.IsNullOrEmpty(allowedSecretText) &&
        string.Equals(allowedSecretText, text?.Trim(), StringComparison.Ordinal);

    public bool MatchesSafeMask(string? text) =>
        !string.IsNullOrEmpty(safeMaskedSource) &&
        string.Equals(safeMaskedSource, text?.Trim(), StringComparison.Ordinal);

    public void ClearSafeMaskIfChanged(string? text)
    {
        if (safeMaskedSource is not null && !string.Equals(text?.Trim() ?? "", safeMaskedSource, StringComparison.Ordinal))
            safeMaskedSource = null;
    }

    public bool ClearSafeMask()
    {
        if (safeMaskedSource is null) return false;
        safeMaskedSource = null;
        return true;
    }

    public void MarkSafeMasked(string? source)
    {
        safeMaskedSource = source?.Trim();
        currentDetection = null;
        ClearWarningState();
    }

    public void AllowOnce(string? text)
    {
        safeMaskedSource = null;
        allowedSecretText = text?.Trim() ?? "";
    }

    public void ClearCurrent()
    {
        allowedSecretText = null;
        safeMaskedSource = null;
        currentDetection = null;
    }

    public string MaskInPlace(string source)
    {
        var masked = SecretGuard.Mask(source, currentDetection, settings.BuildSecretGuardOptions());
        allowedSecretText = null;
        safeMaskedSource = null;
        return masked;
    }

    public SecretMaskSession? CreateRoundTripSession(string source) =>
        currentDetection is { CanMask: true }
            ? SecretGuard.MaskForRoundTrip(source, currentDetection, settings.BuildSecretGuardOptions())
            : null;

    public bool TryPrepareForDraft(string source, out string safeText, out bool wasMasked)
    {
        safeText = source;
        wasMasked = false;
        if (string.IsNullOrWhiteSpace(source))
            return true;
        if (!HasSecretWarning && !MatchesSafeMask(source))
            return true;

        var options = settings.BuildSecretGuardOptions();
        var detection = HasSecretWarning &&
                        currentDetection is not null &&
                        string.Equals(lastScannedSource, source, StringComparison.Ordinal)
            ? currentDetection
            : SecretGuard.Detect(source, options);
        return TryMaskDetectionForDraft(source, detection, options, out safeText, out wasMasked);
    }

    public bool TryPrepareBackgroundForDraft(
        string source,
        string? routeUrl,
        string? activeRouteUrl,
        bool mayUseBasic,
        out string safeText,
        out bool wasMasked)
    {
        safeText = source;
        wasMasked = false;
        if (string.IsNullOrWhiteSpace(source))
            return true;

        var protect = mayUseBasic
            ? settings.ShouldProtectSecrets(isQuickTranslate: false, routeUrl, activeRouteUrl, settings.Route(QualityTier.Basic).BaseUrl)
            : settings.ShouldProtectSecrets(isQuickTranslate: false, routeUrl, activeRouteUrl);
        if (!protect)
            return true;

        var options = settings.BuildSecretGuardOptions();
        var detection = SecretGuard.Detect(source, options);
        return TryMaskDetectionForDraft(source, detection, options, out safeText, out wasMasked);
    }

    static bool TryMaskDetectionForDraft(
        string source,
        SecretDetection? detection,
        SecretGuardOptions options,
        out string safeText,
        out bool wasMasked)
    {
        safeText = source;
        wasMasked = false;
        if (detection is null)
            return true;
        if (detection.IsIncomplete || !detection.CanMask || !SecretGuard.HasTranslatableTextOutsideSpans(source, detection))
            return false;

        safeText = SecretGuard.Mask(source, detection, options);
        wasMasked = true;
        return true;
    }

    public void RefreshSecretDetection(
        string? text,
        bool isQuickTranslate,
        string? routeUrl,
        bool mayUseBasic,
        bool resetAllowed = false,
        bool ignoreSafeMask = false)
    {
        if (resetAllowed)
            allowedSecretText = null;

        var source = text ?? "";
        var trimmed = source.Trim();
        if (!ignoreSafeMask && !string.IsNullOrEmpty(safeMaskedSource) &&
            string.Equals(trimmed, safeMaskedSource, StringComparison.Ordinal))
        {
            allowedSecretText = null;
            currentDetection = null;
            ClearWarningState();
            return;
        }

        var protect = mayUseBasic
            ? settings.ShouldProtectSecrets(isQuickTranslate, routeUrl, settings.Route(QualityTier.Basic).BaseUrl)
            : settings.ShouldProtectSecrets(isQuickTranslate, routeUrl);

        if (!protect || trimmed.Length == 0)
        {
            allowedSecretText = null;
            currentDetection = null;
            lastScannedSource = source;
            lastScannedProtected = protect;
            lastScannedLevel = settings.SecretProtectionLevel;
            lastScannedDetection = null;
            ClearWarningState();
            return;
        }

        var options = settings.BuildSecretGuardOptions();
        SecretDetection? detection;
        if (lastScannedProtected &&
            lastScannedLevel == options.Level &&
            string.Equals(lastScannedSource, source, StringComparison.Ordinal))
        {
            detection = lastScannedDetection;
        }
        else
        {
            detection = SecretGuard.Detect(source, options);
            lastScannedSource = source;
            lastScannedProtected = true;
            lastScannedLevel = options.Level;
            lastScannedDetection = detection;
        }

        if (detection is null)
        {
            allowedSecretText = null;
            currentDetection = null;
            ClearWarningState();
            return;
        }

        var allowed = string.Equals(allowedSecretText, trimmed, StringComparison.Ordinal);
        if (!allowed)
            allowedSecretText = null;

        var hasSurroundingText = SecretGuard.HasTranslatableTextOutsideSpans(source, detection);
        currentDetection = detection;
        HasSecretWarning = true;
        IsSecretBlocked = !allowed;
        CanMaskSecret = !allowed && detection.CanMask && hasSurroundingText;

        if (detection.IsIncomplete && detection.Spans is not { Count: > 0 })
        {
            SecretWarningText = allowed
                ? Loc.T("VM_Translate_SecretIncompleteAllowed")
                : Loc.T("VM_Translate_SecretIncompleteBlocked");
            return;
        }

        var label = detection.FormatSummary();
        SecretWarningText = allowed
            ? Loc.T("VM_Translate_SecretDetectedAllowed", label)
            : hasSurroundingText
                ? Loc.T("VM_Translate_SecretDetectedBlocked", label)
                : Loc.T("VM_Translate_SecretDetectedOnly", label);
    }

    public static string StripSecretPlaceholders(string maskedText)
    {
        var start = maskedText.IndexOf("⟪SECRET_", StringComparison.Ordinal);
        if (start < 0) return maskedText.Trim();
        var sb = new StringBuilder(maskedText.Length);
        var cursor = 0;
        while (cursor < maskedText.Length)
        {
            var tokenStart = maskedText.IndexOf("⟪SECRET_", cursor, StringComparison.Ordinal);
            if (tokenStart < 0)
            {
                sb.Append(maskedText, cursor, maskedText.Length - cursor);
                break;
            }
            var tokenEnd = maskedText.IndexOf('⟫', tokenStart);
            if (tokenEnd < 0)
            {
                sb.Append(maskedText, cursor, maskedText.Length - cursor);
                break;
            }
            sb.Append(maskedText, cursor, tokenStart - cursor);
            sb.Append(' ');
            cursor = tokenEnd + 1;
        }
        return sb.ToString().Trim();
    }

    void ClearWarningState()
    {
        HasSecretWarning = false;
        SecretWarningText = "";
        IsSecretBlocked = false;
        CanMaskSecret = false;
    }
}
