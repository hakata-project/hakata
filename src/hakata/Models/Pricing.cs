using System.Globalization;
using Hakata.Infrastructure;

namespace Hakata.Models;

/// <summary>Token counts for one request, as reported by the provider or estimated when it stays quiet.</summary>
public sealed record TokenUsage(int PromptTokens, int CompletionTokens, bool Estimated, double? ReportedCost = null)
{
    /// <summary>The tokens <see cref="ReportedCost"/> does not cover, when only some of the summed requests reported a cost.</summary>
    public int UnreportedPromptTokens { get; init; }
    public int UnreportedCompletionTokens { get; init; }

    /// <summary>Rough count for providers that do not report usage: about four characters per token.</summary>
    public static int Estimate(string text) => Estimate(text.Length);

    public static int Estimate(int characters) => (characters + 3) / 4;

    /// <summary>Usage for providers that never reported one: character estimates for both sides.</summary>
    public static TokenUsage EstimatedFor(string source, string output) =>
        new(Estimate(source), Estimate(output), Estimated: true);

    public TokenUsage AddTokens(TokenUsage other) => this with
    {
        PromptTokens = PromptTokens + other.PromptTokens,
        CompletionTokens = CompletionTokens + other.CompletionTokens,
        Estimated = Estimated || other.Estimated,
    };

    public TokenUsage Add(TokenUsage other)
    {
        var sum = new TokenUsage(
            PromptTokens + other.PromptTokens,
            CompletionTokens + other.CompletionTokens,
            Estimated || other.Estimated);
        if (ReportedCost is null && other.ReportedCost is null) return sum;
        var (prompt, completion) = Unreported();
        var (otherPrompt, otherCompletion) = other.Unreported();
        return sum with
        {
            ReportedCost = (ReportedCost ?? 0) + (other.ReportedCost ?? 0),
            UnreportedPromptTokens = prompt + otherPrompt,
            UnreportedCompletionTokens = completion + otherCompletion,
        };
    }

    (int Prompt, int Completion) Unreported() =>
        ReportedCost is null ? (PromptTokens, CompletionTokens) : (UnreportedPromptTokens, UnreportedCompletionTokens);

    /// <summary>
    /// "↑123 ↓456 tokens · ~$0.0042" - the price part appears when a price is configured or the provider reported one.
    /// </summary>
    public string Label(AppSettings settings) => Label(settings.Route(settings.Tier));

    public string Label(ProviderRoute route) => Label(route.InputPricePerMTok, route.OutputPricePerMTok);

    public string Label(double inputPricePerMTok, double outputPricePerMTok)
    {
        var tokens = TokensText(PromptTokens, CompletionTokens, Estimated);
        var cost = Pricing.Cost(this, inputPricePerMTok, outputPricePerMTok);
        return cost is > 0 ? tokens + " · " + Pricing.CostLabel(cost.Value) : tokens;
    }

    /// <summary>"↑123 ↓456 tokens" with the approx marker - the one format the footer and the sidebar share.</summary>
    public static string TokensText(int promptTokens, int completionTokens, bool estimated) =>
        estimated
            ? Loc.T("Models_Pricing_TokensApprox", promptTokens, completionTokens)
            : Loc.T("Models_Pricing_Tokens", promptTokens, completionTokens);
}

/// <summary>What the request and the response cost: the cost the provider reported when it gave one, else the prices the user entered.</summary>
public static class Pricing
{
    /// <summary>Null when no price is configured, so the UI can stay quiet instead of showing $0.0000.</summary>
    public static double? Cost(TokenUsage usage, AppSettings settings) =>
        Cost(usage, settings.Route(settings.Tier));

    /// <summary>Cost for a specific resolved route's prices.</summary>
    public static double? Cost(TokenUsage usage, ProviderRoute route) =>
        Cost(usage, route.InputPricePerMTok, route.OutputPricePerMTok);

    public static double? Cost(TokenUsage usage, double inputPricePerMTok, double outputPricePerMTok)
    {
        // a reported 0 means the run was free - distinct from null (not reported), which falls through to token×price
        if (usage.ReportedCost is { } reported)
            return reported + ByTokens(usage.UnreportedPromptTokens, usage.UnreportedCompletionTokens);
        if (inputPricePerMTok <= 0 && outputPricePerMTok <= 0) return null;
        return ByTokens(usage.PromptTokens, usage.CompletionTokens);

        double ByTokens(int prompt, int completion) =>
            prompt / 1_000_000d * inputPricePerMTok + completion / 1_000_000d * outputPricePerMTok;
    }

    /// <summary>Characters at a price per 1M of them (speech synthesis); null when no price is known.</summary>
    public static double? PerChars(int characters, double? perMillion) =>
        perMillion is > 0 ? characters / 1_000_000d * perMillion.Value : null;

    /// <summary>Seconds at a price per minute (speech recognition); null when no price is known.</summary>
    public static double? PerMinutes(double seconds, double? perMinute) =>
        perMinute is > 0 ? seconds / 60d * perMinute.Value : null;

    /// <summary>Money for the UI, culture-stable so the decimal point never moves.</summary>
    public static string CostLabel(double cost) =>
        "~$" + cost.ToString("0.0000", CultureInfo.InvariantCulture);
}
