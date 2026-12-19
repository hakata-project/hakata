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
    public static readonly StyledProperty<string?> OldTextProperty =
        AvaloniaProperty.Register<DiffTextBlock, string?>(nameof(OldText), "");

    public static readonly StyledProperty<string?> NewTextProperty =
        AvaloniaProperty.Register<DiffTextBlock, string?>(nameof(NewText), "");

    public static readonly StyledProperty<bool> ShowDiffProperty =
        AvaloniaProperty.Register<DiffTextBlock, bool>(nameof(ShowDiff), true);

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

    static DiffTextBlock()
    {
        OldTextProperty.Changed.AddClassHandler<DiffTextBlock>((b, _) => b.RebuildInlines());
        NewTextProperty.Changed.AddClassHandler<DiffTextBlock>((b, _) => b.RebuildInlines());
        ShowDiffProperty.Changed.AddClassHandler<DiffTextBlock>((b, _) => b.RebuildInlines());
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ActualThemeVariantChanged += OnThemeChanged;
        RebuildInlines();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ActualThemeVariantChanged -= OnThemeChanged;
        base.OnDetachedFromVisualTree(e);
    }

    void OnThemeChanged(object? sender, EventArgs e) => RebuildInlines();

    void RebuildInlines()
    {
        var inlines = Inlines;
        if (inlines is null) return;
        inlines.Clear();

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

        foreach (var seg in segments)
        {
            switch (seg.Kind)
            {
                case DiffKind.Unchanged:
                    inlines.Add(new Run(seg.Text));
                    break;
                case DiffKind.Added:
                    addedBg ??= ResolveBrush("DiffAddedBg", FallbackAddedBg);
                    addedFg ??= ResolveBrush("DiffAddedFg", FallbackAddedFg);
                    inlines.Add(new Run(seg.Text)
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
                    inlines.Add(new Run(seg.Text)
                    {
                        Background = removedBg,
                        Foreground = removedFg,
                        TextDecorations = Avalonia.Media.TextDecorations.Strikethrough,
                    });
                    break;
            }
        }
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
