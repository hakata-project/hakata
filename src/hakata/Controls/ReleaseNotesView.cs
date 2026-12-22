using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Hakata.Infrastructure;
using Hakata.Services;
using Hakata.Views;

namespace Hakata.Controls;

/// <summary>Draws release notes: one block per heading, paragraph, list item, quote and code sample.
/// A link names its target before anything reaches the shell, because the label hides where a click goes.</summary>
internal sealed class ReleaseNotesView : StackPanel
{
    const double TextSize = 13;
    const double MarkerWidth = 18;
    static readonly FontFamily CodeFont = new("Cascadia Mono, Consolas, Menlo, DejaVu Sans Mono, monospace");

    /// <summary>Raised when a link could not be opened.</summary>
    internal event Action? LinkFailed;

    internal void Show(IReadOnlyList<NoteLine> notes)
    {
        Children.Clear();
        StackPanel? quote = null;
        for (var i = 0; i < notes.Count; i++)
        {
            var line = notes[i];
            if (line.Kind == NoteLineKind.Blank)
            {
                if (!line.Quoted) quote = null;
                continue;
            }

            var previous = i > 0 ? notes[i - 1].Kind : (NoteLineKind?)null;
            var block = CreateBlock(line);
            block.Margin = new Thickness(0, SpaceAbove(line, previous), 0, 0);
            if (!line.Quoted)
            {
                quote = null;
                Children.Add(block);
                continue;
            }

            if (quote is null)
            {
                quote = new StackPanel();
                Children.Add(CreateQuote(quote, block.Margin));
                block.Margin = default;
            }
            quote.Children.Add(block);
        }
    }

    static double SpaceAbove(NoteLine line, NoteLineKind? previous)
    {
        if (previous is null) return 0;
        if (line.Kind == NoteLineKind.Heading) return line.Level <= 2 ? 20 : 14;
        if (line.Kind == NoteLineKind.Rule) return 14;
        return previous switch
        {
            NoteLineKind.Blank => 10,
            NoteLineKind.Heading => 8,
            _ => 5,
        };
    }

    Control CreateBlock(NoteLine line) => line.Kind switch
    {
        NoteLineKind.Heading => CreateHeading(line),
        NoteLineKind.Bullet => CreateBullet(line),
        NoteLineKind.Code => CreateCode(line),
        NoteLineKind.Rule => CreateRule(),
        _ => CreateText(line.Runs, TextSize),
    };

    Control CreateHeading(NoteLine line)
    {
        var text = CreateText(line.Runs, line.Level switch { 1 => 19, 2 => 16, 3 => 14, _ => TextSize });
        text.FontWeight = FontWeight.SemiBold;
        if (line.Level > 2) return text;
        return new StackPanel { Spacing = 6, Children = { text, CreateRule() } };
    }

    Control CreateBullet(NoteLine line)
    {
        Control marker;
        if (line.Marker == "•")
        {
            // the first level is filled, nested levels are rings
            var dot = new Ellipse { Width = 5, Height = 5, Margin = new Thickness(4, 7, 0, 0), StrokeThickness = 1 };
            dot[!Shape.StrokeProperty] = new DynamicResourceExtension("AccentForeground");
            if (line.Level == 0) dot[!Shape.FillProperty] = new DynamicResourceExtension("AccentForeground");
            marker = dot;
        }
        else
        {
            var number = new TextBlock { Text = line.Marker, FontSize = TextSize, Margin = new Thickness(0, 0, 6, 0) };
            number[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("AccentForeground");
            marker = number;
        }
        marker.HorizontalAlignment = HorizontalAlignment.Left;
        marker.VerticalAlignment = VerticalAlignment.Top;

        var text = CreateText(line.Runs, TextSize);
        Grid.SetColumn(text, 1);
        var row = new Grid
        {
            ColumnDefinitions =
            {
                new ColumnDefinition(GridLength.Auto) { MinWidth = MarkerWidth },
                new ColumnDefinition(GridLength.Star),
            },
            Children = { marker, text },
        };
        // the outer panel owns the spacing above, so the nesting indent sits on the row inside it
        row.Margin = new Thickness(line.Level * MarkerWidth, 0, 0, 0);
        return new Panel { Children = { row } };
    }

    static Border CreateCode(NoteLine line)
    {
        var border = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(12, 9),
            Child = new SelectableTextBlock
            {
                Text = string.Concat(line.Runs.Select(r => r.Text)),
                FontFamily = CodeFont,
                FontSize = TextSize - 1,
                TextWrapping = TextWrapping.Wrap,
                IsTabStop = false,
            },
        };
        border[!Border.BackgroundProperty] = new DynamicResourceExtension("ChipBg");
        return border;
    }

    static Border CreateRule()
    {
        var rule = new Border { Height = 1 };
        rule[!Border.BackgroundProperty] = new DynamicResourceExtension("Line");
        return rule;
    }

    static Border CreateQuote(Control content, Thickness margin)
    {
        var border = new Border
        {
            BorderThickness = new Thickness(3, 0, 0, 0),
            CornerRadius = new CornerRadius(0, 6, 6, 0),
            Padding = new Thickness(12, 8),
            Margin = margin,
            Child = content,
        };
        border[!Border.BorderBrushProperty] = new DynamicResourceExtension("Accent");
        border[!Border.BackgroundProperty] = new DynamicResourceExtension("AccentSoft");
        return border;
    }

    SelectableTextBlock CreateText(IReadOnlyList<NoteRun> runs, double size)
    {
        var text = new SelectableTextBlock
        {
            FontSize = size,
            TextWrapping = TextWrapping.Wrap,
            Inlines = [],
            // Tab goes through the links, not through every paragraph
            IsTabStop = false,
        };
        foreach (var run in runs)
            text.Inlines!.Add(run.Url is { } url && LinkGuard.IsFetchableLink(url, out var target)
                ? CreateLink(run.Text, target.AbsoluteUri, size)
                : CreateRun(run, size));
        return text;
    }

    static Run CreateRun(NoteRun note, double size)
    {
        var run = new Run(note.Text);
        if (note.Bold) run.FontWeight = FontWeight.SemiBold;
        if (note.Italic) run.FontStyle = FontStyle.Italic;
        if (note.Strike) run.TextDecorations = TextDecorations.Strikethrough;
        if (note.Code)
        {
            run.FontFamily = CodeFont;
            run.FontSize = size - 1;
            run[!TextElement.BackgroundProperty] = new DynamicResourceExtension("ChipBg");
        }
        return run;
    }

    InlineUIContainer CreateLink(string label, string url, double size)
    {
        var link = new HyperlinkButton
        {
            // a single underscore would be taken for an access key and disappear
            Content = label.Replace("_", "__"),
            FontSize = size,
            Padding = new Thickness(0),
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            MinHeight = 0,
        };
        link[!TemplatedControl.ForegroundProperty] = new DynamicResourceExtension("AccentForeground");
        // without this the button stands on the line instead of sharing its baseline
        using (var layout = new TextLayout(label, new Typeface(TextElement.GetFontFamily(this)), size, foreground: null))
            TextBlock.SetBaselineOffset(link, layout.Baseline);
        ToolTip.SetTip(link, url);
        link.Click += async (_, _) => await SafeUi.Guard(() => OpenLinkAsync(url));
        return new InlineUIContainer(link);
    }

    async Task OpenLinkAsync(string url)
    {
        if (!LinkGuard.IsFetchableLink(url, out var parsed))
        {
            LinkFailed?.Invoke();
            return;
        }
        var target = parsed.AbsoluteUri;
        if (await ConfirmWindow.AskAsync(TopLevel.GetTopLevel(this) as Window, Loc.T("Updater_OpenLinkTitle"),
                Loc.T("Updater_OpenLinkMessage", target), Loc.T("Common_Open"))
            && !LinkGuard.OpenExternal(target))
            LinkFailed?.Invoke();
    }
}
