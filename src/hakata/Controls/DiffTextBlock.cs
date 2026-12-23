using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Hakata.Services;

namespace Hakata.Controls;

/// <summary>Displays <see cref="NewText"/> with optional word-level diff highlights against <see cref="OldText"/>.</summary>
public sealed class DiffTextBlock : SelectableTextBlock
{
    const int ShortenedLines = 6;
    /// <summary>How much unchanged text stays next to a change when the text is shortened.</summary>
    const int ContextChars = 40;
    /// <summary>More than the visible lines hold even in a wide window. The rest is not worth laying out.</summary>
    const int ShortenedChars = 2000;

    public static readonly StyledProperty<string?> OldTextProperty =
        AvaloniaProperty.Register<DiffTextBlock, string?>(nameof(OldText), "");

    public static readonly StyledProperty<string?> NewTextProperty =
        AvaloniaProperty.Register<DiffTextBlock, string?>(nameof(NewText), "");

    public static readonly StyledProperty<bool> ShowDiffProperty =
        AvaloniaProperty.Register<DiffTextBlock, bool>(nameof(ShowDiff), true);

    /// <summary>False marks only what is new, so that the text still reads as plain text.</summary>
    public static readonly StyledProperty<bool> ShowRemovedProperty =
        AvaloniaProperty.Register<DiffTextBlock, bool>(nameof(ShowRemoved), true);

    /// <summary>Leaves out long unchanged parts and limits the height.</summary>
    public static readonly StyledProperty<bool> IsShortenedProperty =
        AvaloniaProperty.Register<DiffTextBlock, bool>(nameof(IsShortened));

    static readonly IBrush FallbackAddedBg = new SolidColorBrush(Color.FromArgb(0x28, 0x16, 0xA3, 0x4A));
    static readonly IBrush FallbackAddedFg = new SolidColorBrush(Color.FromRgb(0x16, 0x65, 0x34));
    static readonly IBrush FallbackRemovedBg = new SolidColorBrush(Color.FromArgb(0x24, 0xDC, 0x26, 0x26));
    static readonly IBrush FallbackRemovedFg = new SolidColorBrush(Color.FromRgb(0xB9, 0x1C, 0x1C));

    public string? OldText
    {
        get => GetValue(OldTextProperty);
        set => SetValue(OldTextProperty, value);
    }

    public string? NewText
    {
        get => GetValue(NewTextProperty);
        set => SetValue(NewTextProperty, value);
    }

    public bool ShowDiff
    {
        get => GetValue(ShowDiffProperty);
        set => SetValue(ShowDiffProperty, value);
    }

    public bool ShowRemoved
    {
        get => GetValue(ShowRemovedProperty);
        set => SetValue(ShowRemovedProperty, value);
    }

    public bool IsShortened
    {
        get => GetValue(IsShortenedProperty);
        set => SetValue(IsShortenedProperty, value);
    }

    bool isAttached;

    static DiffTextBlock()
    {
        OldTextProperty.Changed.AddClassHandler<DiffTextBlock>((b, _) => b.RebuildInlines());
        NewTextProperty.Changed.AddClassHandler<DiffTextBlock>((b, _) => b.RebuildInlines());
        ShowDiffProperty.Changed.AddClassHandler<DiffTextBlock>((b, _) => b.RebuildInlines());
        ShowRemovedProperty.Changed.AddClassHandler<DiffTextBlock>((b, _) => b.RebuildInlines());
        IsShortenedProperty.Changed.AddClassHandler<DiffTextBlock>((b, _) =>
        {
            b.MaxLines = b.IsShortened ? ShortenedLines : 0;
            b.TextTrimming = b.IsShortened ? TextTrimming.CharacterEllipsis : TextTrimming.None;
            b.RebuildInlines();
        });
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ActualThemeVariantChanged += OnThemeChanged;
        isAttached = true;
        RebuildInlines();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ActualThemeVariantChanged -= OnThemeChanged;
        isAttached = false;
        base.OnDetachedFromVisualTree(e);
    }

    void OnThemeChanged(object? sender, EventArgs e) => RebuildInlines();

    void RebuildInlines()
    {
        if (!isAttached) return; // it is built once, when all the properties are set
        // filled before it is shown: every run added to a shown text would lay it out again
        var inlines = new InlineCollection();
        FillInlines(inlines);
        Inlines = inlines;
    }

    void FillInlines(InlineCollection inlines)
    {

        var oldText = OldText ?? "";
        var newText = NewText ?? "";
        if (!ShowDiff || oldText.Length == 0)
        {
            if (newText.Length > 0) inlines.Add(new Run(newText));
            return;
        }

        var segments = TextDiff.Compute(oldText, newText);
        if (segments.Count == 0) return;

        IBrush? addedBg = null;
        IBrush? addedFg = null;
        IBrush? removedBg = null;
        IBrush? removedFg = null;

        var charsLeft = IsShortened ? ShortenedChars : int.MaxValue;
        for (var i = 0; i < segments.Count && charsLeft > 0; i++)
        {
            var seg = segments[i];
            if (seg.Kind == DiffKind.Removed && !ShowRemoved) continue;
            var text = IsShortened && seg.Kind == DiffKind.Unchanged
                ? ShortenUnchanged(seg.Text, isFirst: i == 0, isLast: i == segments.Count - 1)
                : seg.Text;
            if (text.Length > charsLeft) text = text[..CutBefore(text, charsLeft)];
            charsLeft -= text.Length;
            switch (seg.Kind)
            {
                case DiffKind.Unchanged:
                    inlines.Add(new Run(text));
                    break;
                case DiffKind.Added:
                    addedBg ??= ResolveBrush("DiffAddedBg", FallbackAddedBg);
                    if (!ShowRemoved)
                    {
                        inlines.Add(new Run(text) { Background = addedBg });
                        break;
                    }
                    if (i > 0 && segments[i - 1] is { Kind: DiffKind.Removed } removed && !char.IsWhiteSpace(removed.Text[^1]) && !char.IsWhiteSpace(seg.Text[0]))
                        inlines.Add(new Run(" ")); // otherwise the old and the new word read as one
                    addedFg ??= ResolveBrush("DiffAddedFg", FallbackAddedFg);
                    inlines.Add(new Run(text)
                    {
                        Background = addedBg,
                        Foreground = addedFg,
                        FontWeight = FontWeight.Bold,
                        TextDecorations = Avalonia.Media.TextDecorations.Underline,
                    });
                    break;
                case DiffKind.Removed:
                    removedBg ??= ResolveBrush("DiffRemovedBg", FallbackRemovedBg);
                    removedFg ??= ResolveBrush("DiffRemovedFg", FallbackRemovedFg);
                    inlines.Add(new Run(text)
                    {
                        Background = removedBg,
                        Foreground = removedFg,
                        TextDecorations = Avalonia.Media.TextDecorations.Strikethrough,
                    });
                    break;
            }
        }
    }

    /// <summary>Keeps the ends that adjoin a change; a text without changes keeps its beginning.</summary>
    static string ShortenUnchanged(string text, bool isFirst, bool isLast)
    {
        var isWhole = isFirst && isLast;
        var headChars = isWhole ? ContextChars * 4 : isFirst ? 0 : ContextChars;
        var tailChars = isLast ? 0 : ContextChars;
        if (text.Length <= headChars + tailChars + ContextChars) return text;

        var head = text[..CutBefore(text, headChars)];
        var tail = text[CutBefore(text, text.Length - tailChars)..];
        if (headChars == 0) return "… " + tail.TrimStart();
        if (tailChars == 0) return head + " …";
        return head + " … " + tail.TrimStart();
    }

    /// <summary>Moves the cut to the nearest space before it. Without one near, as in Chinese, only a surrogate pair is kept whole.</summary>
    static int CutBefore(string text, int position)
    {
        if (position == 0 || position == text.Length) return position;
        var space = text.LastIndexOf(' ', position, Math.Min(position, ContextChars / 2));
        if (space > 0) return space;
        return char.IsLowSurrogate(text[position]) ? position - 1 : position;
    }

    IBrush ResolveBrush(string key, IBrush fallback)
    {
        if (Application.Current is { } app &&
            app.TryFindResource(key, ActualThemeVariant, out var res) &&
            res is IBrush brush)
        {
            return brush;
        }
        return fallback;
    }
}
