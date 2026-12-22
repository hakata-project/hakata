using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Hakata.Infrastructure;

namespace Hakata.Services;

internal enum NoteLineKind { Blank, Paragraph, Heading, Bullet, Code, Rule }

/// <summary>A piece of one line with its style; a link has <see cref="Url"/> set and its label in <see cref="Text"/>.</summary>
internal sealed record NoteRun(string Text, bool Bold = false, string? Url = null, bool Italic = false,
    bool Strike = false, bool Code = false);

/// <param name="Level">Heading level from 1, or nesting depth of a bullet from 0.</param>
/// <param name="Marker">"•", or the number of an ordered item: "2.".</param>
internal sealed record NoteLine(NoteLineKind Kind, IReadOnlyList<NoteRun> Runs, int Level = 0,
    string Marker = "•", bool Quoted = false);

/// <summary>
/// Turns a GitHub release body (markdown) into a small document the app draws itself: headings, lists,
/// quotes, code, emphasis and links, with all other markup, HTML and images dropped.
/// Nothing in the output can fetch anything.
/// </summary>
internal static partial class ReleaseNotesFormatter
{
    internal static string NoNotes => Loc.T("Services_Updates_NoNotes");

    /// <summary>Upper bound for the notes (32 KB): long enough for real release notes, short enough to keep the window light.</summary>
    internal const int MaxBodyLength = 32 * 1024;

    internal static IReadOnlyList<NoteLine> Parse(string? markdown)
    {
        var fallback = new[] { new NoteLine(NoteLineKind.Paragraph, [new NoteRun(NoNotes)]) };
        var text = string.IsNullOrWhiteSpace(markdown) ? NoNotes : Sanitise(markdown);
        text = text.Replace("\r\n", "\n").Replace('\r', '\n');

        // a comment spans lines, so it goes before the body is split into them
        text = HtmlComment().Replace(text, string.Empty);
        text = UnclosedHtmlComment().Replace(text, string.Empty);

        var lines = new List<NoteLine>();
        // indents of the open list levels, outermost first
        var listIndents = new Stack<int>();
        List<string>? code = null;
        var codeQuoted = false;
        // starts at 1 so the first blank line cannot open the box with a gap
        var blanks = 1;
        foreach (var paragraph in text.Split('\n'))
        {
            var line = MarkdownQuote().Replace(paragraph, string.Empty);
            var quoted = line.Length != paragraph.Length;

            if (MarkdownFence().IsMatch(line))
            {
                if (code is null)
                {
                    code = [];
                    codeQuoted = quoted;
                }
                else
                {
                    AddCode(lines, code, codeQuoted);
                    code = null;
                }
                blanks = 0;
                continue;
            }
            if (code is not null)
            {
                code.Add(codeQuoted ? line : paragraph);
                continue;
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                // one blank line between blocks, never more
                if (++blanks > 1) continue;
                lines.Add(new NoteLine(NoteLineKind.Blank, [], Quoted: quoted));
                continue;
            }
            blanks = 0;

            if (MarkdownRule().IsMatch(line))
            {
                lines.Add(new NoteLine(NoteLineKind.Rule, []));
                continue;
            }

            var heading = MarkdownHeading().Match(line);
            if (heading.Success)
            {
                lines.Add(new NoteLine(NoteLineKind.Heading, Inline(heading.Groups["text"].Value),
                    Level: heading.Groups["hashes"].Value.Length, Quoted: quoted));
                continue;
            }

            var bullet = MarkdownBullet().Match(line);
            if (bullet.Success)
            {
                if (lines.Count == 0 || lines[^1].Kind is not (NoteLineKind.Bullet or NoteLineKind.Blank)) listIndents.Clear();
                var number = bullet.Groups["number"].Value;
                lines.Add(new NoteLine(NoteLineKind.Bullet, Inline(line[bullet.Length..]),
                    Level: ListDepth(listIndents, bullet.Groups["indent"].Value),
                    Marker: number.Length > 0 ? number + "." : "•", Quoted: quoted));
                continue;
            }

            // an indented line right under an item continues it
            if (lines.Count > 0 && lines[^1] is { Kind: NoteLineKind.Bullet } item && line.StartsWith("  ", StringComparison.Ordinal))
            {
                lines[^1] = item with { Runs = [.. item.Runs, new NoteRun("\n"), .. Inline(line.Trim())] };
                continue;
            }

            var callout = quoted ? MarkdownCallout().Match(line) : Match.Empty;
            lines.Add(new NoteLine(NoteLineKind.Paragraph,
                callout.Success ? [new NoteRun(CalloutTitle(callout.Groups["kind"].Value), Bold: true)] : Inline(line),
                Quoted: quoted));
        }
        // an unclosed fence runs to the end, as on GitHub
        if (code is not null) AddCode(lines, code, codeQuoted);

        while (lines.Count > 0 && lines[^1].Kind is NoteLineKind.Blank or NoteLineKind.Rule) lines.RemoveAt(lines.Count - 1);
        return lines.Count == 0 ? fallback : lines;
    }

    static void AddCode(List<NoteLine> lines, List<string> code, bool quoted)
    {
        if (code.Count > 0)
            lines.Add(new NoteLine(NoteLineKind.Code, [new NoteRun(string.Join('\n', code), Code: true)], Quoted: quoted));
    }

    static int ListDepth(Stack<int> openIndents, string indent)
    {
        const int maxDepth = 3;
        var width = indent.Replace("\t", "    ").Length;
        while (openIndents.Count > 0 && openIndents.Peek() >= width) openIndents.Pop();
        var depth = openIndents.Count;
        openIndents.Push(width);
        return Math.Min(depth, maxDepth);
    }

    /// <summary>"[!NOTE]" is shown as "Note".</summary>
    static string CalloutTitle(string kind) => char.ToUpperInvariant(kind[0]) + kind[1..].ToLowerInvariant();

    /// <summary>The same document as plain text: bullets as •, a link as "label (address)".</summary>
    internal static string ToPlainText(string? markdown)
    {
        var sb = new StringBuilder();
        foreach (var line in Parse(markdown))
        {
            if (line.Kind == NoteLineKind.Rule) continue;
            if (sb.Length > 0) sb.Append('\n');
            if (line.Kind == NoteLineKind.Bullet) sb.Append(' ', line.Level * 2).Append(line.Marker).Append(' ');
            foreach (var run in line.Runs)
                sb.Append(run.Url is null || run.Url == run.Text ? run.Text : $"{run.Text} ({run.Url})");
        }
        return sb.ToString().Trim();
    }

    static string Sanitise(string markdown)
    {
        var text = markdown.Length > MaxBodyLength ? markdown[..MaxBodyLength] : markdown;

        var clean = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (c is '\n' or '\r' or '\t' || c >= ' ')
                clean.Append(c);
        }

        return clean.ToString();
    }

    static List<NoteRun> Inline(string text)
    {
        var runs = new List<NoteRun>();
        AddInline(runs, text, new NoteRun(""), depth: 0);
        return runs;
    }

    /// <summary>Adds the runs of <paramref name="text"/>, each carrying the emphasis it is nested in.</summary>
    static void AddInline(List<NoteRun> runs, string text, NoteRun style, int depth)
    {
        const int maxDepth = 4;
        if (depth > maxDepth)
        {
            AddText(runs, text, style);
            return;
        }

        var index = 0;
        foreach (Match match in InlineToken().Matches(text))
        {
            AddText(runs, text[index..match.Index], style);
            index = match.Index + match.Length;

            if (match.Groups["escaped"].Success)
                AddText(runs, match.Groups["escaped"].Value, style);
            else if (match.Groups["alt"].Success)
                // an image is a picture this window cannot show, so only its description survives
                AddText(runs, match.Groups["alt"].Value, style);
            else if (match.Groups["label"].Success)
                AddLink(runs, PlainLabel(match.Groups["label"].Value, depth), match.Groups["url"].Value, style);
            else if (match.Groups["auto"].Success)
                AddLink(runs, label: null, match.Groups["auto"].Value, style);
            else if (match.Groups["bare"].Success)
            {
                // punctuation after an address ends the sentence, not the address
                var url = match.Groups["bare"].Value.TrimEnd('.', ',', ';', ':', '!', '?', '*', '_', '~', '\'', '"');
                AddLink(runs, label: null, url, style);
                AddText(runs, match.Groups["bare"].Value[url.Length..], style);
            }
            else if (match.Groups["br"].Success)
                AddText(runs, "\n", style);
            else if (match.Groups["code"].Success)
                AddText(runs, match.Groups["code"].Value, style with { Code = true });
            else if (match.Groups["bold"].Success)
                AddInline(runs, match.Groups["bold"].Value, style with { Bold = true }, depth + 1);
            else if (match.Groups["strike"].Success)
                AddInline(runs, match.Groups["strike"].Value, style with { Strike = true }, depth + 1);
            else if (match.Groups["italic"].Success)
                AddInline(runs, match.Groups["italic"].Value, style with { Italic = true }, depth + 1);

            // anything else is an HTML tag: markup only, so it is dropped
        }
        AddText(runs, text[index..], style);
    }

    static void AddText(List<NoteRun> runs, string text, NoteRun style)
    {
        if (text.Length > 0) runs.Add(style with { Text = WebUtility.HtmlDecode(text) });
    }

    /// <summary>Adds a link, or only its text when the address is not safe to open.</summary>
    static void AddLink(List<NoteRun> runs, string? label, string rawUrl, NoteRun style)
    {
        var url = WebUtility.HtmlDecode(rawUrl);
        var safe = LinkGuard.IsFetchableLink(url, out _);
        runs.Add(style with { Text = label ?? (safe ? ShortLinkText(url) : url), Url = safe ? url : null });
    }

    /// <summary>A link is drawn in one style, so emphasis inside its label is dropped.</summary>
    static string PlainLabel(string label, int depth)
    {
        var runs = new List<NoteRun>();
        AddInline(runs, label, new NoteRun(""), depth + 1);
        return string.Concat(runs.Select(r => r.Text));
    }

    /// <summary>GitHub addresses the way GitHub shows them: "#12", "v1.4.2...v1.5.0", "a1b2c3d".</summary>
    static string ShortLinkText(string url)
    {
        var match = GitHubLink().Match(url);
        if (!match.Success) return url;
        if (match.Groups["issue"].Success) return "#" + match.Groups["issue"].Value;
        return match.Groups["compare"].Success ? match.Groups["compare"].Value : match.Groups["commit"].Value;
    }

    [GeneratedRegex(@"<!--.*?-->", RegexOptions.Singleline)]
    private static partial Regex HtmlComment();

    [GeneratedRegex(@"<!--.*$", RegexOptions.Singleline)]
    private static partial Regex UnclosedHtmlComment();

    [GeneratedRegex(
        @"\\(?<escaped>[\\`*_{}\[\]()#+\-.!~<>|])"
        + @"|!\[(?<alt>[^\]]*)\]\([^)]*\)"
        + @"|\[(?<label>[^\]]+)\]\((?<url>[^)\s]+)(?:\s+""[^""]*"")?\)"
        + @"|<(?<auto>(?:https?|mailto):[^>\s]+)>"
        + @"|(?<bare>\bhttps?://(?:[^\s<>()\[\]`|]|\([^\s<>()]*\))+)"
        + @"|(?<br><br\s*/?>)"
        + @"|(?<tag></?[a-zA-Z][^>\n]*>)"
        + @"|(?<ticks>`{1,3})(?<code>[^`\n]+)\k<ticks>"
        + @"|\*\*(?<bold>.+?)\*\*(?!\*)"
        + @"|(?<!\w)__(?<bold>[^_\n]+)__(?!\w)"
        + @"|~~(?<strike>[^~\n]+)~~"
        + @"|(?<![\w*])\*(?<italic>[^\s*][^*\n]*)(?<!\s)\*(?![\w*])"
        + @"|(?<!\w)_(?<italic>[^\s_][^_\n]*)(?<!\s)_(?!\w)",
        RegexOptions.IgnoreCase)]
    private static partial Regex InlineToken();

    [GeneratedRegex(@"^https://github\.com/[^/]+/[^/]+/(?:(?:pull|issues)/(?<issue>\d+)|compare/(?<compare>[^/?#]+)|commit/(?<commit>[0-9a-f]{7})[0-9a-f]*)$", RegexOptions.IgnoreCase)]
    private static partial Regex GitHubLink();

    // ```code``` on one line is inline code, not the start of a block
    [GeneratedRegex(@"^[ \t]{0,3}(?:```[^`]*$|~~~)")]
    private static partial Regex MarkdownFence();

    [GeneratedRegex(@"^[ \t]*\[!(?<kind>NOTE|TIP|IMPORTANT|WARNING|CAUTION)\][ \t]*$", RegexOptions.IgnoreCase)]
    private static partial Regex MarkdownCallout();

    [GeneratedRegex(@"^[ \t]{0,3}(?:(?:-[ \t]*){3,}|(?:\*[ \t]*){3,}|(?:_[ \t]*){3,})$")]
    private static partial Regex MarkdownRule();

    [GeneratedRegex(@"^[ \t]{0,3}(?<hashes>#{1,6})[ \t]+(?<text>.+?)(?:[ \t]+#+)?[ \t]*$")]
    private static partial Regex MarkdownHeading();

    [GeneratedRegex(@"^[ \t]{0,3}>[ \t]?")]
    private static partial Regex MarkdownQuote();

    [GeneratedRegex(@"^(?<indent>[ \t]*)(?:(?<number>\d{1,3})[.)]|[-*+])[ \t]+")]
    private static partial Regex MarkdownBullet();
}
