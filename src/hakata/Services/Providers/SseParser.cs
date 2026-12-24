using System;
using System.Globalization;
using System.Text.Json;
using Hakata.Infrastructure;
using Hakata.Models;

namespace Hakata.Services;

/// <summary>The per-line readers of the OpenAI-compatible SSE stream: deltas, billing counters,
/// finish reasons, and the rule that decides a stream ended mid-answer.</summary>
public static class SseParser
{
    internal readonly record struct SseLineResult(bool IsDone, string? Delta, string? FinishReason, TokenUsage? Usage, string? Error = null);

    /// <summary>Parses an SSE line in a single JSON pass for streaming hot paths.</summary>
    internal static SseLineResult ParseLine(string line)
    {
        ReadOnlyMemory<char> data;
        if (line.StartsWith("data:", StringComparison.Ordinal))
        {
            data = line.AsMemory(5).Trim();
            if (data.IsEmpty) return default;
            if (data.Span.SequenceEqual("[DONE]"))
                return new SseLineResult(IsDone: true, Delta: null, FinishReason: "", Usage: null);
        }
        else
        {
            // Some OpenAI-compatible gateways return a raw JSON error object with HTTP 200 instead of SSE.
            var trimmed = line.AsMemory().Trim();
            if (trimmed.IsEmpty || trimmed.Span[0] != '{' || !trimmed.Span.Contains("\"error\"", StringComparison.Ordinal))
                return default;
            data = trimmed;
        }

        try
        {
            using var doc = JsonDocument.Parse(data);
            var root = doc.RootElement;

            TokenUsage? usage = null;
            if (data.Span.Contains("\"usage\"", StringComparison.Ordinal))
            {
                try { usage = ExtractUsage(root); }
                catch (Exception) { } // a malformed usage line (string/float counters, junk) is not fatal
            }

            if (data.Span.Contains("\"error\"", StringComparison.Ordinal) &&
                Jsons.TryProp(root, "error", out var errorEl) && errorEl.ValueKind != JsonValueKind.Null)
            {
                return new SseLineResult(IsDone: false, Delta: null, FinishReason: "", Usage: usage,
                    Error: ProviderHttp.Describe(data.ToString()));
            }

            string? delta = null;
            var finish = "";
            if (TryFirstChoice(root, out var choice))
            {
                delta = ExtractDelta(choice);
                if (data.Span.Contains("\"finish_reason\"", StringComparison.Ordinal))
                    finish = Jsons.Str(choice, "finish_reason");
            }

            return new SseLineResult(IsDone: false, Delta: delta, FinishReason: finish, Usage: usage);
        }
        catch (JsonException) { return default; } // partial/keepalive lines are not fatal
    }

    /// <summary>The usage counters of a stream, or null for any line that is not one.</summary>
    public static TokenUsage? ParseSseUsage(string line) =>
        TryParseData(line, "\"usage\"", ExtractUsage, fallback: null);

    static TokenUsage? ExtractUsage(JsonElement root)
    {
        if (!Jsons.TryProp(root, "usage", out var usage) || usage.ValueKind != JsonValueKind.Object) return null;
        var prompt = Jsons.Num(usage, "prompt_tokens") is { } p ? (int)p : (int?)null;
        var completion = Jsons.Num(usage, "completion_tokens") is { } c ? (int)c : (int?)null;
        if (prompt is null && completion is null) return null;
        // some providers bill the stream themselves and say so alongside the counters
        return new TokenUsage(prompt ?? 0, completion ?? 0, Estimated: false, ReportedCost: Jsons.ReportedCost(root));
    }

    /// <summary>The finish_reason of one SSE line, or empty when the line carries none.</summary>
    public static string ParseSseFinish(string line) =>
        TryParseData(line, "\"finish_reason\"",
            root => TryFirstChoice(root, out var choice) ? Jsons.Str(choice, "finish_reason") : "", fallback: "");

    /// <summary>True when the answer was not finished: an exhausted output budget and a dropped
    /// connection look the same from here, and both leave the translation mid-sentence.</summary>
    public static bool StreamWasCut(bool sawDone, string finish) =>
        IsTokenLimit(finish) || (!sawDone && finish.Length == 0);

    /// <summary>True when the answer ended because it reached the token limit.</summary>
    internal static bool IsTokenLimit(string finish) => finish is "length" or "max_tokens";

    /// <summary>Extracts the text fragment of one SSE line, or null for anything else.</summary>
    public static string? ParseSseDelta(string line) =>
        TryParseData(line, null,
            root => TryFirstChoice(root, out var choice) ? ExtractDelta(choice) : null, fallback: null);

    static T TryParseData<T>(string line, string? requiredToken, Func<JsonElement, T> extract, T fallback)
    {
        var data = DataOf(line);
        if (data.IsEmpty) return fallback;
        if (requiredToken is not null && !data.Span.Contains(requiredToken, StringComparison.Ordinal)) return fallback;
        try
        {
            using var doc = JsonDocument.Parse(data);
            return extract(doc.RootElement);
        }
        catch (Exception) { return fallback; }
    }

    static string? ExtractDelta(JsonElement choice)
    {
        // TryProp only guards the parent: a scalar delta/message would make TryGetProperty throw (#0052)
        if (Jsons.TryProp(choice, "delta", out var delta) && Jsons.TryProp(delta, "content", out var c) && c.ValueKind == JsonValueKind.String)
            return Jsons.ReadText(c);
        if (Jsons.TryProp(choice, "message", out var msg) && Jsons.TryProp(msg, "content", out var m) && m.ValueKind == JsonValueKind.String)
            return Jsons.ReadText(m);
        return null;
    }

    /// <summary>The JSON payload of one <c>data:</c> line, or empty for a keepalive, [DONE] or any other line.</summary>
    static ReadOnlyMemory<char> DataOf(string line)
    {
        if (!line.StartsWith("data:", StringComparison.Ordinal)) return default;
        var data = line.AsMemory(5).Trim();
        return data.IsEmpty || data.Span.SequenceEqual("[DONE]") ? default : data;
    }

    /// <summary>The first choice of a parsed chunk; false when the chunk carries none.</summary>
    static bool TryFirstChoice(JsonElement root, out JsonElement choice)
    {
        choice = default;
        if (!Jsons.TryProp(root, "choices", out var choices)
            || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0) return false;
        choice = choices[0];
        return true;
    }
}
