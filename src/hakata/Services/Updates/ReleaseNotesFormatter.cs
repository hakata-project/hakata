using System;
using System.Collections.Generic;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Hakata.Infrastructure;

namespace Hakata.Services;

internal enum NoteLineKind { Blank, Paragraph, Heading, Bullet }

/// <summary>A piece of one line: plain, bold, or a link (<see cref="Url"/> set, label in <see cref="Text"/>).</summary>
internal sealed record NoteRun(string Text, bool Bold = false, string? Url = null);

internal sealed record NoteLine(NoteLineKind Kind, IReadOnlyList<NoteRun> Runs, int Level = 0);

/// <summary>
/// Turns a GitHub release body (markdown) into a small document the update window draws itself:
/// headings, bullets, bold and links, with all other markup, HTML and images dropped.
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
        // starts at 1 so the first blank line cannot open the box with a gap
        var blanks = 1;
        foreach (var paragraph in text.Split('\n'))
        {
            var line = MarkdownQuote().Replace(paragraph, string.Empty);

            if (string.IsNullOrWhiteSpace(line))
            {
                // one blank line between blocks, never more
                if (++blanks > 1) continue;
                lines.Add(new NoteLine(NoteLineKind.Blank, []));
                continue;
            }

            if (MarkdownRule().IsMatch(line)) continue;

            blanks = 0;

            var heading = MarkdownHeading().Match(line);
            if (heading.Success)
            {
                lines.Add(new NoteLine(NoteLineKind.Heading, Inline(heading.Groups["text"].Value),
                    Level: heading.Groups["hashes"].Value.Length));
                continue;
            }

            var bullet = MarkdownBullet().Match(line);
            if (bullet.Success)
            {
                lines.Add(new NoteLine(NoteLineKind.Bullet, Inline(line[bullet.Length..])));
                continue;
            }

            lines.Add(new NoteLine(NoteLineKind.Paragraph, Inline(line)));
        }

        while (lines.Count > 0 && lines[^1].Kind == NoteLineKind.Blank) lines.RemoveAt(lines.Count - 1);
        return lines.Count == 0 ? fallback : lines;
    }

    /// <summary>The same document as plain text: bullets as •, a link as "label (address)".</summary>
    internal static string ToPlainText(string? markdown)
    {
        var sb = new StringBuilder();
        foreach (var line in Parse(markdown))
        {
            if (sb.Length > 0) sb.Append('\n');
            if (line.Kind == NoteLineKind.Bullet) sb.Append("• ");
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
        var index = 0;

        foreach (Match match in InlineToken().Matches(text))
        {
            AddText(runs, WebUtility.HtmlDecode(text[index..match.Index]));
            index = match.Index + match.Length;

            if (match.Groups["alt"].Success)
            {
                // an image is a picture this dialog cannot show, so only its description survives
                AddText(runs, WebUtility.HtmlDecode(match.Groups["alt"].Value));
            }
            else if (match.Groups["label"].Success)
            {
                var candidateUrl = WebUtility.HtmlDecode(match.Groups["url"].Value);
                var safeUrl = LinkGuard.IsFetchableLink(candidateUrl, out _) ? candidateUrl : null;
                runs.Add(new NoteRun(WebUtility.HtmlDecode(match.Groups["label"].Value), Url: safeUrl));
            }
            else if (match.Groups["auto"].Success)
            {
                var candidateAuto = WebUtility.HtmlDecode(match.Groups["auto"].Value);
                var safeUrl = LinkGuard.IsFetchableLink(candidateAuto, out _) ? candidateAuto : null;
                runs.Add(new NoteRun(candidateAuto, Url: safeUrl));
            }
            else if (match.Groups["br"].Success)
            {
                AddText(runs, "\n");
            }
            else if (match.Groups["code"].Success)
            {
                AddText(runs, WebUtility.HtmlDecode(match.Groups["code"].Value));
            }
            else if (match.Groups["bold"].Success)
            {
                runs.Add(new NoteRun(WebUtility.HtmlDecode(match.Groups["bold"].Value), Bold: true));
            }

            // anything else is an HTML tag: markup only, so it is dropped
        }

        AddText(runs, WebUtility.HtmlDecode(text[index..]));
        return runs;
    }

    static void AddText(List<NoteRun> runs, string text)
    {
        if (text.Length > 0) runs.Add(new NoteRun(text));
    }

    [GeneratedRegex(@"<!--.*?-->", RegexOptions.Singleline)]
    private static partial Regex HtmlComment();

    [GeneratedRegex(@"<!--.*$", RegexOptions.Singleline)]
    private static partial Regex UnclosedHtmlComment();

    [GeneratedRegex(
        @"!\[(?<alt>[^\]]*)\]\([^)]*\)"
        + @"|\[(?<label>[^\]]+)\]\((?<url>[^)\s]+)(?:\s+""[^""]*"")?\)"
        + @"|<(?<auto>(?:https?|mailto):[^>\s]+)>"
        + @"|(?<br><br\s*/?>)"
        + @"|(?<tag></?[a-zA-Z][^>\n]*>)"
        + @"|`(?<code>[^`\n]+)`"
        + @"|\*\*(?<bold>.+?)\*\*",
        RegexOptions.IgnoreCase)]
    private static partial Regex InlineToken();

    [GeneratedRegex(@"^[ \t]{0,3}(?:(?:-[ \t]*){3,}|(?:\*[ \t]*){3,}|(?:_[ \t]*){3,})$")]
    private static partial Regex MarkdownRule();

    [GeneratedRegex(@"^[ \t]{0,3}(?<hashes>#{1,6})[ \t]+(?<text>.+?)(?:[ \t]+#+)?[ \t]*$")]
    private static partial Regex MarkdownHeading();

    [GeneratedRegex(@"^[ \t]{0,3}>[ \t]?")]
    private static partial Regex MarkdownQuote();

    [GeneratedRegex(@"^[ \t]*[-*+][ \t]+")]
    private static partial Regex MarkdownBullet();
}
