using System;
using System.Collections.Generic;
using Hakata.Infrastructure;
using Hakata.Models;

namespace Hakata.Services;

internal sealed class SameLanguageException(string iso) : Exception
{
    public string Iso { get; } = iso;
}

internal enum RouteTargetChangeKind
{
    None,
    Ruled,
    FlippedToMismatch,
    FallbackSmartTarget,
}

internal readonly record struct TargetResolution(
    string Target,
    bool ChosenByRule,
    RouteTargetChangeKind ChangeKind)
{
    public bool TargetChanged => ChangeKind != RouteTargetChangeKind.None;
}

internal readonly record struct PreflightRouteResult(
    string From,
    string To,
    string? MismatchedFrom,
    string? LocalDetectedIso,
    bool TargetChosenByRule,
    RouteTargetChangeKind ChangeKind,
    string? SameLanguageIso,
    bool WasDetectedSameLanguage)
{
    public bool TargetChanged => ChangeKind != RouteTargetChangeKind.None;
    public bool IsBlockedSameLanguage => SameLanguageIso is not null;
}

/// <summary>
/// Shared pre-flight and detected-target route resolution for main and quick-translate flows:
/// script-mismatch auto-switch, local language detection, language route rules, and same-language fallback/flip.
/// </summary>
internal static class TranslationRouteResolver
{
    public static PreflightRouteResult ResolvePreflight(
        AppSettings settings,
        string detectionText,
        string from,
        string to,
        bool isQuickTranslate,
        bool allowRouteRule,
        bool skipMismatch = false,
        bool rejectExplicitSameLanguageFirst = false,
        double minLocalConfidence = 0.80,
        Func<string, bool>? canSelectTarget = null,
        Func<string, string, string?>? resolveFallbackTarget = null,
        IReadOnlySet<string>? ownLanguages = null)
    {
        if (rejectExplicitSameLanguageFirst &&
            from != "auto" &&
            string.Equals(from, to, StringComparison.OrdinalIgnoreCase))
        {
            return new PreflightRouteResult(from, to, null, null, false, RouteTargetChangeKind.None, from, false);
        }

        string? mismatchedFrom = null;
        LanguageDetectionResult? localDet = null;
        if (!skipMismatch && from != "auto")
        {
            if (LocalLanguageDetector.CheckScriptAndDetect(detectionText, from, out localDet, ownLanguages))
            {
                mismatchedFrom = from;
                from = "auto";
            }
        }
        else if (from == "auto")
        {
            localDet = LocalLanguageDetector.Detect(detectionText, ownLanguages);
        }

        // the target is always a language of the user, so this must not decide that a text needs no translation
        if (localDet is not null && ownLanguages is not null && Languages.SameLanguageFamily(localDet.Iso, to))
            localDet = LocalLanguageDetector.Detect(detectionText);

        string? localDetectedIso = null;
        if (from == "auto" && localDet is not null && localDet.Confidence >= minLocalConfidence)
        {
            from = localDet.Iso;
            localDetectedIso = localDet.Iso;
            if (!TryResolveTargetForDetected(
                    settings,
                    localDet.Iso,
                    to,
                    mismatchedFrom,
                    isQuickTranslate,
                    allowRouteRule,
                    canSelectTarget,
                    resolveFallbackTarget,
                    out var resolved))
            {
                return new PreflightRouteResult(
                    from, to, mismatchedFrom, localDetectedIso, false, RouteTargetChangeKind.None, localDet.Iso, true);
            }

            return new PreflightRouteResult(
                from,
                resolved.Target,
                mismatchedFrom,
                localDetectedIso,
                resolved.ChosenByRule,
                resolved.ChangeKind,
                null,
                false);
        }

        if (from != "auto" && string.Equals(from, to, StringComparison.OrdinalIgnoreCase))
        {
            return new PreflightRouteResult(from, to, mismatchedFrom, localDetectedIso, false, RouteTargetChangeKind.None, from, false);
        }

        return new PreflightRouteResult(from, to, mismatchedFrom, localDetectedIso, false, RouteTargetChangeKind.None, null, false);
    }

    public static TargetResolution ResolveTargetOrThrow(
        AppSettings settings,
        string detectedIso,
        string currentTargetIso,
        string? mismatchedFrom,
        bool isQuickTranslate,
        bool allowRouteRule,
        Func<string, bool>? canSelectTarget = null,
        Func<string, string, string?>? resolveFallbackTarget = null)
    {
        if (!TryResolveTargetForDetected(
                settings,
                detectedIso,
                currentTargetIso,
                mismatchedFrom,
                isQuickTranslate,
                allowRouteRule,
                canSelectTarget,
                resolveFallbackTarget,
                out var resolved))
        {
            throw new SameLanguageException(detectedIso);
        }

        return resolved;
    }

    static bool TryResolveTargetForDetected(
        AppSettings settings,
        string detectedIso,
        string currentTargetIso,
        string? mismatchedFrom,
        bool isQuickTranslate,
        bool allowRouteRule,
        Func<string, bool>? canSelectTarget,
        Func<string, string, string?>? resolveFallbackTarget,
        out TargetResolution resolved)
    {
        if (allowRouteRule &&
            settings.ResolveLanguageRouteRule(detectedIso, isQuickTranslate) is { } ruledTarget &&
            (canSelectTarget is null || canSelectTarget(ruledTarget)))
        {
            var changed = !string.Equals(currentTargetIso, ruledTarget, StringComparison.OrdinalIgnoreCase);
            resolved = new TargetResolution(
                ruledTarget,
                ChosenByRule: true,
                changed ? RouteTargetChangeKind.Ruled : RouteTargetChangeKind.None);
            return true;
        }

        if (!Languages.SameLanguageFamily(detectedIso, currentTargetIso))
        {
            resolved = new TargetResolution(currentTargetIso, ChosenByRule: false, RouteTargetChangeKind.None);
            return true;
        }

        if (mismatchedFrom is not null && !Languages.SameLanguageFamily(mismatchedFrom, detectedIso))
        {
            resolved = new TargetResolution(mismatchedFrom, ChosenByRule: false, RouteTargetChangeKind.FlippedToMismatch);
            return true;
        }

        if (resolveFallbackTarget?.Invoke(detectedIso, currentTargetIso) is { } fallback &&
            !Languages.SameLanguageFamily(fallback, detectedIso) &&
            (canSelectTarget is null || canSelectTarget(fallback)))
        {
            resolved = new TargetResolution(fallback, ChosenByRule: false, RouteTargetChangeKind.FallbackSmartTarget);
            return true;
        }

        resolved = default;
        return false;
    }
}
