using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Hakata.Controls;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Hakata.ViewModels;
using Hakata.Views;
using Xunit;

namespace Hakata;

/// <summary>The word card shared by the main window and Quick Translate: preview, hover, keys and what follows a replacement.</summary>
public partial class SelfTest
{
    const string CardText = "Он дал мне совет и сразу ушёл.";

    /// <summary>The hover timers of the card run on real time: open after 260 ms, close after 400 ms.</summary>
    static async Task WaitUi(Window host, int ms = 60)
    {
        await Task.Delay(ms);
        Settle(host);
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    static InsightCard CardOf(Window host) =>
        ((Control)(host is QuickTranslateWindow ? host : host.Content!)).FindControl<InsightCard>("InsightCard")!;

    static IInsightCardModel ModelOf(TextBox box) => (IInsightCardModel)box.DataContext!;

    static InsightUnderlineLayer OutputLayer(Window host) => host.GetVisualDescendants().OfType<InsightUnderlineLayer>()
        .First(l => l.Name is "OutputInsightUnderlines" or "QuickOutputUnderlines");

    static TextBox PreviewBox(Window host) =>
        host.GetVisualDescendants().OfType<TextBox>().First(b => b.Name == "OutputPreviewBox");

    static ScrollViewer OutputScrollOf(TextBox box) => box.FindAncestorOfType<ScrollViewer>()!;

    static T InCard<T>(Window host, string name) where T : Control =>
        CardOf(host).FindControl<Border>("WordInsightPopoverBorder")!.GetVisualDescendants().OfType<T>().First(c => c.Name == name);

    static Point CenterIn(Window host, Visual control) =>
        control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), host)!.Value;

    static Point MarkPoint(Window host, WordInsight insight)
    {
        var layer = OutputLayer(host);
        return layer.TranslatePoint(layer.Marks.First(m => m.Insight == insight).LineRects[0].Center, host)!.Value;
    }

    /// <summary>A corner that is neither over a word nor over the card.</summary>
    static Point Away(Window host) => new(2, host.Bounds.Height - 2);

    static async Task HoverOpen(Window host, WordInsight insight)
    {
        await WaitUi(host);
        host.MouseMove(Away(host));
        host.MouseMove(MarkPoint(host, insight));
        await WaitUi(host, 500);
        Assert.True(CardOf(host).IsOpen, "hover did not open the card");
    }

    static async Task OpenPinned(Window host, WordInsight insight)
    {
        CardOf(host).InspectInsightInPopover(insight);
        await WaitUi(host);
        Assert.True(CardOf(host).IsPinned);
    }

    static async Task PointAtRow(Window host, Alternative variant)
    {
        host.MouseMove(CenterIn(host, CardRow(host, variant)));
        await WaitUi(host);
    }

    static async Task ClickRow(Window host, Alternative variant)
    {
        ClickOn(host, CardRow(host, variant));
        await WaitUi(host);
    }

    static void PressKey(Window host, PhysicalKey key, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        host.KeyPressQwerty(key, modifiers);
        Settle(host);
    }

    // ---- preview -----------------------------------------------------------

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InsightCard_Preview_ByMouseAndArrows_ChangesNothing(bool isQuick)
    {
        var insight = NewInsight("advice", "совет", "рекомендацию", "подсказку");
        return WithInsightWindowAsync(isQuick, CardText, insight, async (host, box, _, text) =>
        {
            box.Focus();
            box.CaretIndex = box.Text!.Length;
            host.KeyTextInput("!"); // an undo step of the user's own
            Settle(host);
            (box.DataContext as QuickTranslateViewModel)?.CommitOutputEdit(); // else the delayed save can land mid-test
            var typed = text();
            box.SelectionStart = 0;
            box.SelectionEnd = 2;
            var history = lastInsightHistory!.Entries.Select(e => e.Output).ToList();
            await OpenPinned(host, insight);
            var before = (insight.OutputStart, insight.Current, insight.States.Count);
            var preview = PreviewBox(host);

            void AssertUntouched()
            {
                Assert.Equal(typed, text());
                Assert.Equal(typed, box.Text);
                Assert.Equal((0, 2), (box.SelectionStart, box.SelectionEnd));
                Assert.Equal(history, lastInsightHistory!.Entries.Select(e => e.Output));
                Assert.Equal(before, (insight.OutputStart, insight.Current, insight.States.Count));
            }

            await PointAtRow(host, insight.Alternatives[1]);
            Assert.True(preview.IsVisible);
            Assert.Equal(typed.Replace("совет", "подсказку"), preview.Text);
            AssertUntouched();

            host.MouseMove(Away(host));
            await WaitUi(host);
            Assert.False(preview.IsVisible);
            Assert.Equal(1, box.Opacity);

            PressKey(host, PhysicalKey.ArrowDown);
            Assert.True(preview.IsVisible);
            Assert.Equal(typed.Replace("совет", "рекомендацию"), preview.Text);
            AssertUntouched();

            PressKey(host, PhysicalKey.Escape);
            await WaitUi(host);
            Assert.False(CardOf(host).IsOpen);
            Assert.False(preview.IsVisible);
            Assert.Equal(1, box.Opacity);
            AssertUntouched();
            box.Undo();
            Assert.Equal(CardText, box.Text);
        });
    }

    public static TheoryData<bool, string, string, string, string> PreviewCases()
    {
        var data = new TheoryData<bool, string, string, string, string>();
        foreach (var isQuick in new[] { false, true })
        {
            data.Add(isQuick, CardText, "совет", "очень ценную и своевременную рекомендацию на всё ближайшее будущее",
                "Он дал мне очень ценную и своевременную рекомендацию на всё ближайшее будущее и сразу ушёл.");
            data.Add(isQuick, "Всё ясно. Впрочем, как хотите.", "Впрочем", "однако", "Всё ясно. Однако, как хотите.");
            data.Add(isQuick, "Он дал «совет», и всё.", "совет", "намёк", "Он дал «намёк», и всё.");
            data.Add(isQuick, "Он просто взял и ушёл.", "взял и ушёл", "внезапно исчез", "Он просто внезапно исчез.");
        }
        return data;
    }

    [AvaloniaTheory]
    [MemberData(nameof(PreviewCases))]
    public Task InsightCard_Preview_IsTheTextOfTheClick(bool isQuick, string translation, string current, string variant, string expected)
    {
        var insight = NewInsight("w", current, variant);
        return WithInsightWindowAsync(isQuick, translation, insight, async (host, _, _, text) =>
        {
            await OpenPinned(host, insight);
            await PointAtRow(host, insight.Alternatives[0]);
            Assert.Equal(expected, PreviewBox(host).Text);
            await ClickRow(host, insight.Alternatives[0]);
            Assert.Equal(expected, text());
        });
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InsightCard_Preview_IsNotShownWhenTheWordIsAmbiguous(bool isQuick)
    {
        const string translation = "совет друга, совет врача";
        var insight = NewInsight("advice", "совет", "рекомендация");
        return WithInsightWindowAsync(isQuick, translation, insight, async (host, _, pick, text) =>
        {
            await OpenPinned(host, insight);
            await PointAtRow(host, insight.Alternatives[0]);
            Assert.False(PreviewBox(host).IsVisible);
            await ClickRow(host, insight.Alternatives[0]);
            Assert.Equal(translation, text());
            Assert.Equal(2, pick()!.Places.Count);
            Assert.False(CardOf(host).IsOpen);
        });
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InsightCard_Preview_LongerThanTheText_KeepsTheScrollOffset(bool isQuick)
    {
        var filler = string.Concat(Enumerable.Repeat("Обычная строка.\n", 30));
        var variant = string.Join(' ', Enumerable.Repeat("очень подробную рекомендацию", 40));
        var insight = NewInsight("advice", "совет", variant);
        return WithInsightWindowAsync(isQuick, filler + CardText + "\n" + filler.Trim(), insight, async (host, box, _, _) =>
        {
            OutputScrollOf(box).Offset = new Vector(0, 500); // to the word, between the two fillers
            await WaitUi(host);
            await OpenPinned(host, insight);
            var scroll = OutputScrollOf(box);
            var offset = scroll.Offset;
            Assert.True(offset.Y > 0);
            PressKey(host, PhysicalKey.ArrowDown); // a row this tall can end up outside the test window
            await WaitUi(host);
            Assert.True(PreviewBox(host).IsVisible);
            Assert.Equal(offset, scroll.Offset);
            CardOf(host).Close();
            await WaitUi(host);
            Assert.False(PreviewBox(host).IsVisible);
            Assert.Equal(offset, scroll.Offset);
        });
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InsightCard_Preview_ThatSavesALine_KeepsTheFirstLineInPlace(bool isQuick)
    {
        var phrase = string.Join(' ', Enumerable.Repeat("очень долго и подробно", 12));
        var insight = NewInsight("w", phrase, "кратко");
        return WithInsightWindowAsync(isQuick, "Он говорил " + phrase + " и ушёл.", insight, async (host, box, _, _) =>
        {
            double FirstLine(TextBox b) => b.FindDescendantOfType<TextPresenter>()!.TranslatePoint(default, host)!.Value.Y;
            await OpenPinned(host, insight);
            var y = FirstLine(box);
            var height = box.FindDescendantOfType<TextPresenter>()!.Bounds.Height;
            PressKey(host, PhysicalKey.ArrowDown);
            await WaitUi(host);
            var preview = PreviewBox(host);
            Assert.True(preview.IsVisible);
            Assert.True(preview.FindDescendantOfType<TextPresenter>()!.Bounds.Height < height);
            Assert.Equal(y, FirstLine(preview), 1);
        });
    }

    // ---- hover -------------------------------------------------------------

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InsightCard_Hover_OpensAfterADelayWithoutTakingTheFocus_AndAClickPutsTheCaret(bool isQuick)
    {
        var insight = NewInsight("advice", "совет", "рекомендацию");
        return WithInsightWindowAsync(isQuick, CardText, insight, async (host, box, _, _) =>
        {
            host.Activate();
            box.Focus();
            await WaitUi(host);
            var word = MarkPoint(host, insight);
            host.MouseMove(word);
            await WaitUi(host, 40);
            Assert.False(CardOf(host).IsOpen, "opened without a delay");
            await WaitUi(host, 500);
            Assert.True(CardOf(host).IsOpen);
            Assert.False(CardOf(host).IsPinned);
            Assert.True(box.IsFocused);

            ClickAt(host, word);
            await WaitUi(host, 500);
            Assert.False(CardOf(host).IsOpen);
            Assert.True(box.IsFocused);
            var start = CardText.IndexOf("совет", StringComparison.Ordinal);
            Assert.InRange(box.CaretIndex, start, start + "совет".Length);
        });
    }

    [AvaloniaTheory]
    [InlineData(false, "typing")]
    [InlineData(true, "typing")]
    [InlineData(false, "selecting")]
    [InlineData(true, "selecting")]
    [InlineData(false, "menu")]
    [InlineData(true, "menu")]
    [InlineData(false, "pick")]
    [InlineData(true, "pick")]
    public Task InsightCard_Hover_DoesNotOpenWhileTheUserIsBusyWithTheText(bool isQuick, string what)
    {
        var translation = what == "pick" ? "совет друга, совет врача" : CardText;
        var insight = NewInsight("advice", "совет", "рекомендация");
        return WithInsightWindowAsync(isQuick, translation, insight, async (host, box, pick, _) =>
        {
            host.Activate();
            box.Focus();
            box.CaretIndex = box.Text!.Length;
            if (what == "pick")
            {
                Assert.False(await ModelOf(box).ApplyInsightVariantAsync(insight, "рекомендация"));
                Assert.NotNull(pick());
            }
            await WaitUi(host);
            var word = MarkPoint(host, insight);
            if (what == "selecting")
            {
                host.MouseDown(new Point(word.X - 40, word.Y), MouseButton.Left);
                host.MouseMove(word, RawInputModifiers.LeftMouseButton);
                await WaitUi(host, 500);
                Assert.False(CardOf(host).IsOpen, "opened during a drag");
                host.MouseUp(word, MouseButton.Left);
            }
            else
            {
                host.MouseMove(word);
                if (what == "typing")
                {
                    PressKey(host, PhysicalKey.A);
                    host.KeyTextInput("a");
                }
                else if (what == "menu")
                    box.ContextFlyout!.ShowAt(box);
            }
            await WaitUi(host, 500);
            Assert.False(CardOf(host).IsOpen);
            box.ContextFlyout?.Hide();
        });
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InsightCard_HoverCard_StaysOverItAndItsMenu_ClosesAfterThePointerLeaves(bool isQuick)
    {
        var insight = NewInsight("advice", "совет", "рекомендацию");
        return WithInsightWindowAsync(isQuick, CardText, insight, async (host, _, _, _) =>
        {
            host.Activate();
            await HoverOpen(host, insight);
            var border = CardOf(host).FindControl<Border>("WordInsightPopoverBorder")!;
            host.MouseMove(CenterIn(host, border));
            await WaitUi(host, 700);
            Assert.True(CardOf(host).IsOpen, "closed under the pointer");
            host.MouseMove(Away(host));
            await WaitUi(host, 700);
            Assert.False(CardOf(host).IsOpen);

            await HoverOpen(host, insight);
            ClickOn(host, InCard<Button>(host, "PopoverMenuButton"));
            await WaitUi(host);
            Assert.True(CardOf(host).IsMenuOpen);
            host.MouseMove(Away(host));
            await WaitUi(host, 700);
            Assert.True(CardOf(host).IsOpen, "closed with its menu open");
            InCard<Button>(host, "PopoverMenuButton").Flyout!.Hide();
            await WaitUi(host, 700);
            Assert.False(CardOf(host).IsMenuOpen);

            Assert.False(CardOf(host).IsOpen);
        });
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InsightCard_Escape_ClosesTheMenuBeforeTheCard(bool isQuick)
    {
        var insight = NewInsight("advice", "совет", "рекомендацию");
        return WithInsightWindowAsync(isQuick, CardText, insight, async (host, _, _, _) =>
        {
            await OpenPinned(host, insight);
            ClickOn(host, InCard<Button>(host, "PopoverMenuButton"));
            await WaitUi(host);
            Assert.True(CardOf(host).IsMenuOpen);
            var shownItems = host.GetVisualDescendants().OfType<MenuFlyoutPresenter>().Single()
                .GetVisualDescendants().OfType<MenuItem>().Where(i => i.Bounds.Height > 0).Select(i => i.Header);
            Assert.Contains(Loc.T("Workspace_AdjustPhrase"), shownItems);
            PressKey(host, PhysicalKey.Escape);
            await WaitUi(host);
            Assert.False(CardOf(host).IsMenuOpen, "Escape left the menu open");
            Assert.True(CardOf(host).IsOpen);
        });
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InsightCard_OpenedByCtrlClick_StaysWhenThePointerLeaves(bool isQuick)
    {
        var insight = NewInsight("advice", "совет", "рекомендацию");
        return WithInsightWindowAsync(isQuick, CardText, insight, async (host, _, _, _) =>
        {
            host.Activate();
            await WaitUi(host);
            ClickAt(host, MarkPoint(host, insight), OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control);
            await WaitUi(host);
            Assert.True(CardOf(host).IsPinned);
            host.MouseMove(Away(host));
            await WaitUi(host, 700);
            Assert.True(CardOf(host).IsOpen);
        });
    }

    [AvaloniaTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public Task InsightCard_TypingDigitsUnderAHoverCard_NeverAppliesAVariant(bool isQuick, bool inSource)
    {
        var insight = NewInsight("advice", "совет", "рекомендацию", "подсказку");
        return WithInsightWindowAsync(isQuick, CardText, insight, async (host, box, _, text) =>
        {
            host.Activate();
            var target = inSource
                ? host.GetVisualDescendants().OfType<TextBox>().First(b => b.Name is "InputBox" or "SourceBox")
                : box;
            target.Focus();
            target.CaretIndex = target.Text!.Length;
            var typed = target.Text;
            await HoverOpen(host, insight);
            PressKey(host, PhysicalKey.Digit1);
            host.KeyTextInput("1");
            await WaitUi(host);
            Assert.False(CardOf(host).IsOpen);
            Assert.Equal(typed + "1", target.Text);
            Assert.Equal("совет", insight.Current);
            Assert.DoesNotContain("рекомендацию", text());
        });
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InsightCard_RevertButton_IsThereOnlyAfterAReplacement(bool isQuick)
    {
        var insight = NewInsight("advice", "совет", "рекомендацию");
        return WithInsightWindowAsync(isQuick, CardText, insight, async (host, _, _, text) =>
        {
            await OpenPinned(host, insight);
            var revert = InCard<Button>(host, "RevertWordButton");
            Assert.False(revert.IsVisible);
            await ClickRow(host, insight.Alternatives[0]);
            Assert.True(revert.IsVisible);
            Assert.True(revert.IsEffectivelyEnabled);
            ClickOn(host, revert);
            await WaitUi(host);
            Assert.Equal(CardText, text());
            Assert.False(revert.IsVisible);
        });
    }

    [AvaloniaFact]
    public Task InsightCard_Quick_EscapeClosesTheCardFirst_AndEnterInTheCardDoesNotPaste()
    {
        var insight = NewInsight("advice", "совет", "рекомендацию");
        return WithInsightWindowAsync(true, CardText, insight, async (host, box, _, text) =>
        {
            var vm = (QuickTranslateViewModel)box.DataContext!;
            var pasted = 0;
            vm.InsertRequested += (_, _) => pasted++;
            vm.CopyRequested += _ => pasted++;

            await OpenPinned(host, insight);
            PressKey(host, PhysicalKey.Enter);
            await WaitUi(host);
            Assert.Contains("рекомендацию", text());
            Assert.True(CardOf(host).HasKeyboardFocus);
            InCard<Button>(host, "MoreVariantsButton").Focus();
            PressKey(host, PhysicalKey.Enter);
            await WaitUi(host);
            Assert.Equal(0, pasted);

            PressKey(host, PhysicalKey.Escape);
            await WaitUi(host);
            Assert.False(CardOf(host).IsOpen);
            Assert.True(host.IsVisible);
            PressKey(host, PhysicalKey.Escape);
            await WaitUi(host);
            Assert.False(host.IsVisible);
        });
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InsightCard_Quick_AfterTheCardIsClosed_EnterPastesAgain(bool byHover)
    {
        var insight = NewInsight("advice", "совет", "рекомендацию");
        return WithInsightWindowAsync(true, CardText, insight, async (host, box, _, text) =>
        {
            var vm = (QuickTranslateViewModel)box.DataContext!;
            var pasted = 0;
            vm.InsertRequested += (_, _) => pasted++;
            vm.CopyRequested += _ => pasted++;
            host.Activate();
            host.Focus(); // as when Quick Translate opens with a text
            await WaitUi(host);

            if (byHover) await HoverOpen(host, insight);
            else await OpenPinned(host, insight);
            await ClickRow(host, insight.Alternatives[0]);
            host.MouseMove(Away(host));
            if (byHover) await WaitUi(host, 600);
            else PressKey(host, PhysicalKey.Escape);
            await WaitUi(host);
            Assert.False(CardOf(host).IsOpen);

            host.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None); // pastes and closes the window
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(1, pasted);
            Assert.Equal(CardText.Replace("совет", "рекомендацию"), text());
        });
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InsightCard_AClickInTheTextAfterAVariant_KeepsTheFocusThere(bool isQuick)
    {
        var insight = NewInsight("advice", "совет", "рекомендацию");
        return WithInsightWindowAsync(isQuick, CardText, insight, async (host, box, _, _) =>
        {
            host.Activate();
            host.Focus();
            await HoverOpen(host, insight);
            await ClickRow(host, insight.Alternatives[0]);
            ClickAt(host, MarkPoint(host, insight));
            await WaitUi(host);
            Assert.False(CardOf(host).IsOpen);
            Assert.True(box.IsFocused);
        });
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InsightCard_ArrowPreview_EndsWhenTheUserGoesToTheText(bool isQuick)
    {
        var insight = NewInsight("advice", "совет", "очень ценную рекомендацию");
        return WithInsightWindowAsync(isQuick, CardText, insight, async (host, box, _, text) =>
        {
            host.Activate();
            await OpenPinned(host, insight);
            PressKey(host, PhysicalKey.ArrowDown);
            await WaitUi(host);
            Assert.True(PreviewBox(host).IsVisible);
            box.Focus(); // by keyboard
            await WaitUi(host);
            Assert.False(PreviewBox(host).IsVisible);
            Assert.Equal(1, box.Opacity);

            InCard<Button>(host, "MoreVariantsButton").Focus();
            PressKey(host, PhysicalKey.ArrowDown);
            await WaitUi(host);
            Assert.True(PreviewBox(host).IsVisible);
            host.MouseMove(CenterIn(host, box));
            Assert.False(PreviewBox(host).IsVisible, "the text under the mouse is not the real one");
            Assert.Equal(CardText, text());
        });
    }

    [AvaloniaFact]
    public Task InsightCard_Quick_ClosesAfterThePointerLeavesTheCardOfAnInactiveWindow()
    {
        var insight = NewInsight("advice", "совет", "рекомендацию");
        return WithInsightWindowAsync(true, CardText, insight, async (host, _, _, _) =>
        {
            host.Activate();
            await OpenPinned(host, insight);
            host.MouseMove(CenterIn(host, InCard<Button>(host, "MoreVariantsButton")));
            await WaitUi(host);
            var platform = host.PlatformImpl!;
            ((Action)platform.GetType().GetProperty("Deactivated")!.GetValue(platform)!)(); // another app is in front now
            await WaitUi(host, 300);
            Assert.True(host.IsVisible);
            host.MouseMove(Away(host));
            await WaitUi(host, 300);
            Assert.False(host.IsVisible);
        });
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InsightCard_Quick_OpenedByTheBulb_EnterPastesAfterClosing(bool isLoaded)
    {
        var insight = NewInsight("advice", "совет", "рекомендацию");
        return WithInsightWindowAsync(true, CardText, insight, async (host, box, _, text) =>
        {
            var vm = (QuickTranslateViewModel)box.DataContext!;
            var pasted = 0;
            vm.InsertRequested += (_, _) => pasted++;
            vm.CopyRequested += _ => pasted++;
            insight.FromFullScan = true;
            vm.Insights = [];
            lastInsightStub!.InsightResults.Enqueue([insight]);
            host.Activate();
            host.Focus();
            if (isLoaded)
            {
                await vm.InsightsAsync();
                vm.InsightsVisible = false;
            }
            await WaitUi(host);

            ClickOn(host, host.FindControl<Button>("InsightsButton")!);
            await WaitUi(host, 200);
            Assert.True(CardOf(host).IsPinned);
            PressKey(host, PhysicalKey.Escape);
            await WaitUi(host);
            Assert.False(CardOf(host).IsOpen);
            host.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal((1, CardText), (pasted, text()));
        });
    }

    [AvaloniaFact]
    public Task InsightCard_Quick_OpenedFromTheContextMenu_ReturnsTheFocusToTheText()
    {
        var insight = NewInsight("advice", "совет", "рекомендацию");
        return WithInsightWindowAsync(true, CardText, insight, async (host, box, _, _) =>
        {
            host.Activate();
            box.Focus();
            box.SelectionStart = CardText.IndexOf("совет", StringComparison.Ordinal);
            box.SelectionEnd = box.SelectionStart + "совет".Length;
            var menu = (MenuFlyout)box.ContextFlyout!;
            menu.ShowAt(box);
            await WaitUi(host);
            ClickOn(host, menu.Items.OfType<MenuItem>().Single(i => Equals(i.Header, Loc.T("Workspace_ContextNuancesForSelection"))));
            await WaitUi(host, 200);
            Assert.True(CardOf(host).HasKeyboardFocus);
            PressKey(host, PhysicalKey.Escape);
            await WaitUi(host);
            Assert.False(CardOf(host).IsOpen);
            Assert.True(box.IsFocused);
        });
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InsightCard_AnAnswerThatArrives_DoesNotTakeTheFocusFromTheText(bool isQuick)
    {
        var insight = NewInsight("advice", "совет", "рекомендацию");
        return WithInsightWindowAsync(isQuick, CardText, insight, async (host, box, _, text) =>
        {
            host.Activate();
            await OpenPinned(host, insight);
            var gate = lastInsightStub!.InsightsGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            ClickOn(host, InCard<Button>(host, "MoreVariantsButton"));
            await WaitUi(host);
            box.Focus();
            gate.SetResult([NewInsight("advice", "совет", "подсказку")]);
            await WaitUi(host, 200);
            Assert.Equal(2, insight.Alternatives.Count);
            Assert.True(box.IsFocused);
            PressKey(host, PhysicalKey.Digit1);
            Assert.Equal(CardText, text());
        });
    }

    [AvaloniaFact]
    public Task InsightCard_Quick_AfterRetry_TheKeysWorkInTheCard()
    {
        var insight = NewInsight("advice", "совет", "рекомендацию");
        return WithInsightWindowAsync(true, CardText, insight, async (host, box, _, text) =>
        {
            var vm = (QuickTranslateViewModel)box.DataContext!;
            var stub = lastInsightStub!;
            vm.Insights = [];
            host.Activate();
            host.Focus();
            stub.InsightsError = new HttpRequestException("offline");
            PressKey(host, PhysicalKey.I, OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control);
            await WaitUi(host, 200);
            stub.InsightsError = null;
            stub.InsightResults.Enqueue([insight]);
            ClickOn(host, InCard<Button>(host, "RetryPopoverButton"));
            await WaitUi(host, 200);
            PressKey(host, PhysicalKey.Digit1);
            await WaitUi(host);
            Assert.Equal(CardText.Replace("совет", "рекомендацию"), text());
        });
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InsightCard_ArrowPreview_SurvivesAReportedMoveOfAMouseAtRest(bool isQuick)
    {
        var insight = NewInsight("advice", "совет", "рекомендацию", "подсказку");
        return WithInsightWindowAsync(isQuick, CardText, insight, async (host, box, _, text) =>
        {
            host.Activate();
            var rest = CenterIn(host, box);
            host.MouseMove(rest);
            await OpenPinned(host, insight);
            PressKey(host, PhysicalKey.ArrowDown);
            host.MouseMove(rest); // Windows reports this when a preview changes the height of the window
            Assert.True(PreviewBox(host).IsVisible);
            PressKey(host, PhysicalKey.ArrowDown);
            host.MouseMove(rest);
            PressKey(host, PhysicalKey.Enter);
            await WaitUi(host);
            Assert.Equal(CardText.Replace("совет", "подсказку"), text());
        });
    }

    [AvaloniaFact]
    public Task InsightCard_Quick_CanBeDraggedOffTheTextBelowIt()
    {
        var insight = NewInsight("advice", "совет", "рекомендацию");
        return WithInsightWindowAsync(true, CardText, insight, async (host, _, _, _) =>
        {
            host.Height = 270; // about the height Quick Translate opens with
            await OpenPinned(host, insight);
            CardOf(host).SetPopoverDraggedPosition(new Point(50, 260));
            Assert.Equal(new Point(50, 260), CardOf(host).PopoverDraggedPosition);
        });
    }

    /// <summary>"+ More" can bring more variants than the five of one request.</summary>
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InsightCard_NinthVariantHasItsDigitAndTheTenthHasNone(bool isQuick)
    {
        var insight = NewInsight("advice", "совет", [.. Enumerable.Range(1, 10).Select(i => $"вариант{i}")]);
        return WithInsightWindowAsync(isQuick, CardText, insight, async (host, _, _, text) =>
        {
            insight.SyncActiveState();
            Assert.Equal(["1", "2", "3", "4", "5", "6", "7", "8", "9", ""], insight.Alternatives.Select(a => a.ShortcutLabel));

            await OpenPinned(host, insight);
            PressKey(host, PhysicalKey.Digit9);
            Pump(10);
            Assert.Equal(CardText.Replace("совет", "вариант9"), text());
        });
    }

    // ---- stepping between words --------------------------------------------
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InsightCard_ArrowsStepToAWordOutOfSight_ScrollAndKeepTheCardOpen(bool isQuick)
    {
        var filler = string.Concat(Enumerable.Repeat("Обычная строка.\n", 60));
        var advice = NewInsight("advice", "совет", "рекомендацию");
        var plan = NewInsight("plan", "замысел", "план");
        return WithInsightWindowAsync(isQuick, "Вот совет.\n" + filler + "Вот замысел.", advice, async (host, box, _, _) =>
        {
            ShowInsights(box, advice, plan);
            await OpenPinned(host, advice);
            var scroll = OutputScrollOf(box);
            var offset = scroll.Offset.Y;

            PressKey(host, PhysicalKey.ArrowRight);
            await WaitUi(host);
            Assert.Same(plan, ModelOf(box).PopoverInsight);
            Assert.True(CardOf(host).IsOpen);
            Assert.True(scroll.Offset.Y > offset);
            Assert.True(InsightUnderlineLayer.TryGetLineRects(box, box.Text!.IndexOf("замысел", StringComparison.Ordinal), 7, scroll, out var rects));
            Assert.InRange(rects[0].Y, 0, scroll.Viewport.Height);

            PressKey(host, PhysicalKey.ArrowLeft);
            await WaitUi(host);
            Assert.Same(advice, ModelOf(box).PopoverInsight);
            Assert.True(CardOf(host).IsOpen);
        });
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InsightCard_SteppingIsRefusedWhileTheCardIsBusy(bool isQuick)
    {
        var advice = NewInsight("advice", "совет", "рекомендацию");
        var plan = NewInsight("plan", "ушёл", "исчез");
        return WithInsightWindowAsync(isQuick, CardText, advice, async (host, box, _, _) =>
        {
            ShowInsights(box, advice, plan);
            await OpenPinned(host, advice);
            void SetBusy(bool isBusy)
            {
                if (box.DataContext is QuickTranslateViewModel quick) quick.InsightsBusy = isBusy;
                else ((TranslateViewModel)box.DataContext!).PopoverBusy = isBusy;
            }

            SetBusy(true);
            Assert.False(CardOf(host).StepPopoverInsightBy(1));
            Assert.Same(advice, ModelOf(box).PopoverInsight);
            SetBusy(false);
            Assert.True(CardOf(host).StepPopoverInsightBy(1));
            Assert.Same(plan, ModelOf(box).PopoverInsight);
        });
    }

    // ---- adjusting the phrase ----------------------------------------------

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InsightCard_Adjust_SendsTheAppliedVariant_ReportsNoChange_AndCanBeReverted(bool isQuick)
    {
        const string translation = "Это важный совет.";
        var insight = NewInsight("advice", "совет", "рекомендация");
        return WithInsightWindowAsync(isQuick, translation, insight, async (host, box, _, text) =>
        {
            var stub = lastInsightStub!;
            var model = ModelOf(box);
            Assert.False(await model.AdjustPhraseAsync(insight)); // nothing has been replaced
            Assert.Equal(0, stub.ApplyCalls);

            Assert.True(await model.ApplyInsightVariantAsync(insight, "рекомендация"));
            var replaced = text();
            AnswerWith(stub, replaced);
            Assert.False(await model.AdjustPhraseAsync(insight));
            Assert.Equal(("рекомендация", "рекомендация"), (stub.LastCurrentPhrase, stub.LastChosenVariant));
            Assert.Equal(replaced, text());
            var status = box.DataContext is QuickTranslateViewModel quick ? quick.Status : ((TranslateViewModel)box.DataContext!).Status;
            Assert.Equal(Loc.T("VM_Translate_NothingToAdjust"), status);

            AnswerWith(stub, translation); // the model brings the old word back
            Assert.False(await model.AdjustPhraseAsync(insight));
            Assert.Equal(replaced, text());

            AnswerWith(stub, "Это важная рекомендация.");
            Assert.True(await model.AdjustPhraseAsync(insight));
            Assert.Equal("Это важная рекомендация.", text());
            Assert.True(await model.RevertInsightWordAsync(insight));
            Assert.Equal(translation, text());

            Assert.True(await model.ApplyInsightVariantAsync(insight, "рекомендация"));
            lastInsightSettings!.Providers.Clear();
            var calls = stub.ApplyCalls;
            await OpenPinned(host, insight);
            ClickOn(host, InCard<Button>(host, "PopoverMenuButton"));
            await WaitUi(host);
            var menu = (MenuFlyout)InCard<Button>(host, "PopoverMenuButton").Flyout!;
            Assert.False(menu.Items.OfType<MenuItem>().Single(i => Equals(i.Header, Loc.T("Workspace_AdjustPhrase"))).IsEnabled);
            Assert.Equal(calls, stub.ApplyCalls);
        });
    }

    // ---- issue 0005: an answer that rewrites other words -------------------

    [Theory]
    [InlineData("Она вылетела с совещания злая.", "злая", "сердитая", "Она вышла из зала заседаний сердитая.")]
    [InlineData("It costs 500 and the plan is good.", "plan", "idea", "It costs 900 and the idea is good.")]
    [InlineData("Она вылетела с совещания и хлопнула дверью.", "хлопнула", "стукнула",
        "Она вышла из зала заседаний и стукнула дверью.")]
    public void InsightCard_AiAnswerThatRewritesOtherWords_IsRejected(string text, string current, string variant, string answer)
    {
        var target = InsightAiTarget.For(text, NewInsight("w", current), text.IndexOf(current, StringComparison.Ordinal));
        Assert.False(target.IsChangedIn(answer, variant));
    }

    [Theory]
    [InlineData("Это важный совет.", "совет", "рекомендация", "Это важная рекомендация.")] // adjective ending
    [InlineData("It is a plan.", "plan", "idea", "It is an idea.")] // article
    [InlineData("Er hat den Plan gesehen.", "Plan", "Idee", "Er hat die Idee gesehen.")]
    [InlineData("C'est une belle bâtiment.", "bâtiment", "bâtiment", "C'est un beau bâtiment.")]
    [InlineData("These plan are good.", "plan", "plan", "This plan is good.")]
    [InlineData("Он быстро ушёл домой.", "быстро", "поспешно", "Он ушёл домой поспешно.")] // word order
    public void InsightCard_AiAnswerThatOnlyAgreesTheNeighbours_IsAccepted(string text, string current, string variant, string answer)
    {
        var target = InsightAiTarget.For(text, NewInsight("w", current), text.IndexOf(current, StringComparison.Ordinal));
        Assert.True(target.IsChangedIn(answer, variant, isAdjusting: variant == current));
    }

    [Theory]
    [InlineData("Он это сделал.", "сделал", "сделал бы", "Он бы это сделал.")] // the added part stands apart from the word
    [InlineData("I gave it.", "gave", "gave up", "I gave it up.")]
    [InlineData("Er ruft mich morgen.", "ruft", "ruft an", "Er ruft mich morgen an.")]
    [InlineData("Это совет.", "совет", "хороший совет", "Это хороший совет.")]
    [InlineData("Это, конечно так.", "конечно", "конечно,", "Это, конечно, так.")]
    [InlineData("这是建议。", "建议", "好建议", "这是好建议。")]
    [InlineData("请帮我。", "帮", "帮忙", "请帮我个忙。")]
    [InlineData("他睡了。", "睡", "睡觉", "他睡了一觉。")]
    public void InsightCard_AiAnswerThatAddsTheRestOfTheVariant_IsAccepted(string text, string current, string variant, string answer)
    {
        var target = InsightAiTarget.For(text, NewInsight("w", current), text.IndexOf(current, StringComparison.Ordinal));
        Assert.True(target.IsChangedIn(answer, variant));
    }

    [Theory]
    [InlineData("Join the meeting.", "meeting", "call", "Join meeting.")] // only the article is gone
    [InlineData("Прими совет сейчас.", "совет", "рекомендацию", "Прими совет сейчас")]
    public void InsightCard_AiAnswerWithoutTheVariant_IsRejected(string text, string current, string variant, string answer)
    {
        var target = InsightAiTarget.For(text, NewInsight("w", current), text.IndexOf(current, StringComparison.Ordinal));
        Assert.False(target.IsChangedIn(answer, variant));
    }

    [Theory]
    [InlineData("Он дал мне хороший рекомендация.", "совет", "рекомендация", "Он дал мне хороший совет.", true)]
    [InlineData("Он дал мне хороший рекомендация.", "совет", "рекомендация", "Он дал мне хорошую рекомендацию.", false)]
    [InlineData("Она всегда злой по утрам.", "ворчливая", "злой", "Она всегда злая по утрам.", false)]
    [InlineData("He take the train.", "catches", "take", "He took the train.", false)]
    [InlineData("Он дал совет, хороший рекомендация.", "совет", "рекомендация", "Он дал совет, хорошую рекомендацию.", false)] // another one stays
    [InlineData("Вчера дул сильный шторм.", "сильный ветер", "сильный шторм", "Вчера дул сильный ветер.", true)]
    [InlineData("她提出了忠告。", "建議", "忠告", "她提出了建議。", true)]    public void InsightCard_AdjustedPhrase_MustNotBringTheOldWordBack(string text, string original, string variant, string answer, bool isBack) =>
        Assert.Equal(isBack, InsightAiTarget.For(text, null, 0).BringsBack(answer, original, variant));

    // ---- the question about automatic underlining --------------------------
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InsightCard_AutoInsightsQuestion_IsAskedOnce_AndOnlyAfterTheCardIsClosed(bool fromCard)
    {
        var insight = NewInsight("advice", "совет", "рекомендацию", "подсказку");
        return WithInsightWindowAsync(false, CardText, insight, async (host, box, _, _) =>
        {
            var vm = (TranslateViewModel)box.DataContext!;
            var settings = lastInsightSettings!;
            settings.PersistenceDisabled = false;
            var question = host.GetVisualDescendants().OfType<Border>().First(b => b.Name == "AutoInsightsQuestion");

            if (fromCard)
            {
                await OpenPinned(host, insight);
                await ClickRow(host, insight.Alternatives[0]);
                Assert.False(vm.ShowAutoInsightsQuestion, "asked while the card is open");
                CardOf(host).Close();
                await WaitUi(host);
            }
            else
            {
                ClickOn(host, VariantChip(host));
                await WaitUi(host);
            }
            Assert.True(vm.ShowAutoInsightsQuestion);
            Assert.True(question.IsEffectivelyVisible);
            Assert.False(settings.AutoInsights);
            Assert.False(settings.AutoInsightsAsked, "the user has not answered yet");

            await OpenPinned(host, insight);
            await ClickRow(host, insight.Alternatives[1]);
            CardOf(host).Close();
            await WaitUi(host);
            Assert.True(vm.ShowAutoInsightsQuestion, "opening the card again must not hide it");

            vm.DeclineAutoInsightsCommand.Execute(null);
            Assert.True(await vm.ApplyInsightVariantAsync(insight, "рекомендацию"));
            Assert.False(vm.ShowAutoInsightsQuestion);
            Assert.False(settings.AutoInsights);
            Assert.True(SettingsService.Load().AutoInsightsAsked); // what a restart reads
        });
    }

    [AvaloniaFact]
    public Task InsightCard_AutoInsightsQuestion_YesTurnsItOn() =>
        WithInsightMain(new InsightFixProvider { Translation = CardText }, async (vm, _) =>
        {
            var insight = NewInsight("advice", "совет", "рекомендацию");
            vm.Insights = [insight];
            Assert.True(await vm.ApplyInsightVariantAsync(insight, "рекомендацию"));
            Assert.True(vm.ShowAutoInsightsQuestion);
            Assert.False(lastInsightSettings!.AutoInsights);
            vm.EnableAutoInsightsCommand.Execute(null);
            Assert.True(lastInsightSettings.AutoInsights);
            Assert.False(vm.ShowAutoInsightsQuestion);
        });

    [AvaloniaFact]
    public Task InsightCard_AutoInsightsQuestion_IsNotAskedAfterARevert_OrAfterAnEarlierAnswer()
    {
        var stub = new InsightFixProvider { Translation = CardText };
        return WithInsightMain(stub, async (vm, _) =>
        {
            var insight = NewInsight("advice", "рекомендацию", "совет");
            insight.Current = "совет";
            insight.ActiveVariant = "совет";
            vm.Insights = [insight];
            Assert.True(await vm.RevertInsightWordAsync(insight));
            Assert.False(vm.ShowAutoInsightsQuestion);

            lastInsightSettings!.AutoInsightsAsked = true; // as loaded after a restart
            Assert.True(await vm.ApplyInsightVariantAsync(insight, "совет"));
            Assert.False(vm.ShowAutoInsightsQuestion);
        });
    }

    // ---- data written by earlier versions ----------------------------------

    [Fact]
    public void InsightCard_SettingsWithTheRemovedApplyMode_StillLoad() => WithTempHome(home =>
    {
        File.WriteAllText(Path.Combine(home, "settings.json"), """{"AutoInsights":true,"InsightsApplyMode":"SmartAi","SettingsTab":3}""");
        var settings = SettingsService.Load();
        Assert.True(settings.AutoInsights);
        Assert.Equal(3, settings.SettingsTab);
        Assert.False(settings.AutoInsightsAsked);
    });

    [Fact]
    public void InsightCard_HistoryWithoutTheNewFields_Opens()
    {
        var entry = new HistoryEntry
        {
            InsightsJson = """[{"Word":"advice","Current":"совет","Original":"совет","Alternatives":[{"Text":"рекомендация"}]}]""",
        };
        var insight = Assert.Single(entry.Insights);
        Assert.Equal("совет", insight.AppliedVariant);
        Assert.False(insight.CanRevertWord);
        Assert.Equal("рекомендация", Assert.Single(insight.Alternatives).Text);
    }

    // ---- Quick: the button after a failed request --------------------------

    [AvaloniaFact]
    public Task InsightCard_Quick_AfterAFailedMore_TheButtonOnlyClosesTheCard()
    {
        var stub = new InsightFixProvider { Translation = CardText };
        stub.InsightResults.Enqueue([NewInsight("advice", "совет", "рекомендацию")]);
        return WithInsightQuick(stub, async vm =>
        {
            await vm.InsightsAsync();
            Assert.NotNull(vm.PopoverInsight);
            stub.InsightsError = new HttpRequestException("offline");
            await vm.MoreInsightVariantsAsync(vm.PopoverInsight, fromPopover: true);
            Assert.True(vm.InsightsFailed);
            var calls = stub.InsightsCalls;
            await vm.InsightsAsync();
            Assert.False(vm.InsightsVisible);
            Assert.Equal(calls, stub.InsightsCalls);
        });
    }
}
