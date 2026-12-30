using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Xunit;

namespace Hakata;

/// <summary>A request about one phrase sends only the paragraph that holds it and that paragraph's translation.</summary>
public partial class SelfTest
{
    const string PairShortSource = "Give advice.\r\n\r\nTake advice now.\r\nThat is all.";
    const string PairShortOutput = "\r\n  Дай совет.\r\n\r\nПрими совет сейчас.\r\nЭто всё.";
    const string PairFiller = "The rest of this text is only here to make it a long one, 123456789 123456789 123456789 123456789 123456789, ";
    const string PairLastParagraph = "\r\n\r\n" + PairFiller + PairFiller + PairFiller + PairFiller + "end.";
    const string PairSource = PairShortSource + PairLastParagraph;
    const string PairSecondSource = "Take advice now.";
    const string PairOutput = PairShortOutput + PairLastParagraph + "\n\n";
    const string PairSecondOutput = "Прими совет сейчас.";

    static InsightFixProvider PairStub(string source = PairSource) => new() { Source = source, Translation = "Дай совет." };

    static int SecondAdvice => PairOutput.LastIndexOf("совет", System.StringComparison.Ordinal);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ParagraphPair_AiApply_SendsAndChangesOneParagraph(bool isQuick)
    {
        var stub = PairStub();
        return WithInsightActions(isQuick, stub, async ui =>
        {
            ui.Edit(PairOutput);
            var insight = NewInsight("advice", "совет", "рекомендацию");
            ui.Show([insight]);
            AnswerWith(stub, "Прими рекомендацию сейчас.");
            Assert.True(await ui.Apply(insight, "рекомендацию", SecondAdvice, SecondAdvice + "совет".Length));

            Assert.Equal(PairSecondSource, stub.LastSource);
            Assert.Equal(PairSecondOutput, stub.LastOutput);
            Assert.Null(stub.LastSpot); // the identical word of the first paragraph cannot change
            Assert.Equal(PairOutput.Replace("Прими совет", "Прими рекомендацию"), ui.Text());
            Assert.Equal(SecondAdvice, insight.OutputStart);
            Assert.True(await ui.Revert(insight));
            Assert.Equal(PairOutput, ui.Text());
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ParagraphPair_AiRevertAfterTyping_PutsTheWordBackInItsParagraph(bool isQuick)
    {
        var stub = PairStub();
        return WithInsightActions(isQuick, stub, async ui =>
        {
            ui.Edit(PairOutput);
            var insight = NewInsight("advice", "совет", "рекомендацию");
            ui.Show([insight]);
            AnswerWith(stub, "Прими рекомендацию сейчас.");
            Assert.True(await ui.Apply(insight, "рекомендацию", SecondAdvice, SecondAdvice + "совет".Length));
            var edited = ui.Text().Replace("Это всё.", "Вот и всё.");
            ui.Edit(edited); // the text before the replacement cannot be put back now
            insight.NeedsAiToRevert = true;
            AnswerWith(stub, PairSecondOutput);
            Assert.True(await ui.Revert(insight));

            Assert.Equal("Прими рекомендацию сейчас.", stub.LastOutput);
            Assert.Equal(PairOutput.Replace("Это всё.", "Вот и всё."), ui.Text());
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ParagraphPair_IdenticalWordsInTheParagraph_AreStillMarked(bool isQuick)
    {
        var stub = PairStub("Give advice.\n\nAdvice for advice.");
        return WithInsightActions(isQuick, stub, async ui =>
        {
            const string output = "Дай совет.\n\nСовет за совет.";
            ui.Edit(output);
            var insight = NewInsight("advice", "совет", "рекомендацию");
            ui.Show([insight]);
            AnswerWith(stub, "Совет за рекомендацию.");
            var start = output.LastIndexOf("совет", System.StringComparison.Ordinal);
            Assert.True(await ui.Apply(insight, "рекомендацию", start, start + "совет".Length));

            Assert.Equal("Совет за ⟦совет⟧.", stub.LastSpot);
            Assert.Equal("Дай совет.\n\nСовет за рекомендацию.", ui.Text());
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ParagraphPair_PhraseRequests_SendOneParagraph(bool isQuick)
    {
        var stub = PairStub();
        return WithInsightActions(isQuick, stub, async ui =>
        {
            ui.Edit(PairOutput);

            await ui.LookUp("совет", SecondAdvice);
            Assert.Equal((PairSecondSource, PairSecondOutput), (stub.LastSource, stub.LastOutput));

            stub.LastSource = stub.LastOutput = null;
            await ui.LookUp("сейчас", -1);
            Assert.Equal((PairSecondSource, PairSecondOutput), (stub.LastSource, stub.LastOutput));

            stub.LastSource = stub.LastOutput = null;
            await ui.LookUpSource("now");
            Assert.Equal((PairSecondSource, PairSecondOutput), (stub.LastSource, stub.LastOutput));

            stub.LastSource = stub.LastOutput = null;
            var insight = NewInsight("advice", "совет", "рекомендацию");
            insight.OutputStart = SecondAdvice;
            ui.Show([insight]);
            await ui.More(insight);
            Assert.Equal((PairSecondSource, PairSecondOutput), (stub.LastSource, stub.LastOutput));

            stub.LastSource = stub.LastOutput = null;
            var missing = NewInsight("now", "", "тотчас"); // asked by the source word
            ui.Show([missing]);
            await ui.More(missing);
            Assert.Equal((PairSecondSource, PairSecondOutput), (stub.LastSource, stub.LastOutput));

            await ui.Scan();
            Assert.Equal((PairSource, PairOutput.Trim()), (stub.LastSource, stub.LastOutput));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ParagraphPair_ShortText_IsSentWholeToAskAndByParagraphToRewrite(bool isQuick)
    {
        var stub = PairStub(PairShortSource);
        return WithInsightActions(isQuick, stub, async ui =>
        {
            ui.Edit(PairShortOutput);
            var whole = (PairShortSource, PairShortOutput.Trim());

            await ui.LookUp("совет", SecondAdvice);
            Assert.Equal(whole, (stub.LastSource, stub.LastOutput));

            stub.LastSource = stub.LastOutput = null;
            await ui.LookUpSource("now");
            Assert.Equal(whole, (stub.LastSource, stub.LastOutput));

            stub.LastSource = stub.LastOutput = null;
            var insight = NewInsight("advice", "совет", "рекомендацию");
            insight.OutputStart = SecondAdvice;
            ui.Show([insight]);
            await ui.More(insight);
            Assert.Equal(whole, (stub.LastSource, stub.LastOutput));

            AnswerWith(stub, "Прими рекомендацию сейчас.");
            Assert.True(await ui.Apply(insight, "рекомендацию", SecondAdvice, SecondAdvice + "совет".Length));
            Assert.Equal((PairSecondSource, PairSecondOutput), (stub.LastSource, stub.LastOutput));
        });
    }

    [Theory]
    [InlineData(800, true)]
    [InlineData(801, false)]
    public void ParagraphPair_ShortText_IsMeasuredOnBothSides(int length, bool isWhole)
    {
        const string source = "One.\n\nTwo here.";
        const string start = "Eins.\n\nZwei hier, ";
        var output = start + new string('x', length - source.Length - start.Length);
        var pair = ParagraphPair.ForLookup(source, output, "here", fromOutput: false, outputStart: -1);
        Assert.Equal(isWhole ? source : "Two here.", pair.Source);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ParagraphPair_UnknownPlaceOrUnpairedWord_SendsTheWholeText(bool isQuick)
    {
        var stub = PairStub();
        return WithInsightActions(isQuick, stub, async ui =>
        {
            ui.Edit(PairOutput);
            var whole = (PairSource, PairOutput.Trim());

            var unplaced = NewInsight("advice", "совет", "рекомендацию"); // two words, none pointed at
            ui.Show([unplaced]);
            await ui.More(unplaced);
            Assert.Equal(whole, (stub.LastSource, stub.LastOutput));

            stub.LastSource = stub.LastOutput = null;
            ui.Show([]); // or the insight would be taken from the list
            await ui.LookUpSource("advice"); // stands in two paragraphs
            Assert.Equal(whole, (stub.LastSource, stub.LastOutput));

            stub.LastSource = stub.LastOutput = null;
            var unpaired = NewInsight("Give", "сейчас", "немедленно"); // the source word stands in another paragraph
            ui.Show([unpaired]);
            AnswerWith(stub, PairOutput.Trim().Replace("сейчас", "немедленно"));
            var start = PairOutput.IndexOf("сейчас", System.StringComparison.Ordinal);
            Assert.True(await ui.Apply(unpaired, "немедленно", 0, 0));

            Assert.Equal(whole, (stub.LastSource, stub.LastOutput));
            Assert.Equal(PairOutput.Replace("сейчас", "немедленно"), ui.Text());
            Assert.Equal(start, unpaired.States[^1].OutputStart);
        });
    }

    [AvaloniaFact]
    public Task ParagraphPair_Main_EstimateCountsTheSentParagraph() => WithInsightMain(PairStub(), async (vm, history) =>
    {
        vm.OutputText = PairOutput;
        var before = history.SnapshotEntries()[0].Usage;
        await vm.InsightsForPhraseAsync("сейчас", fromOutput: true);
        var sent = TokenUsage.EstimatedFor(PairSecondSource, PairSecondOutput);
        Assert.Equal(before.PromptTokens + sent.PromptTokens, history.SnapshotEntries()[0].PromptTokens);
        Assert.Equal(before.CompletionTokens + sent.CompletionTokens, history.SnapshotEntries()[0].CompletionTokens);

        var insight = NewInsight("advice", "совет", "рекомендацию");
        insight.OutputStart = SecondAdvice;
        vm.Insights = [insight];
        before = history.SnapshotEntries()[0].Usage;
        Assert.True(await vm.ApplyInsightVariantAsync(insight, "рекомендацию", useAi: true));
        Assert.Equal(before.PromptTokens + sent.PromptTokens, history.SnapshotEntries()[0].PromptTokens);
    });

    [AvaloniaFact]
    public Task ParagraphPair_Quick_EstimateCountsTheSentParagraph() => WithInsightQuick(PairStub(), async (vm, history) =>
    {
        vm.OutputText = PairOutput;
        var before = history.SnapshotEntries()[0].PromptTokens;
        await vm.InsightsForPhraseAsync("сейчас", fromOutput: true);
        var sent = TokenUsage.Estimate(PairSecondSource + PairSecondOutput);
        Assert.Equal(before + sent, history.SnapshotEntries()[0].PromptTokens);

        var insight = NewInsight("advice", "совет", "рекомендацию");
        insight.OutputStart = SecondAdvice;
        vm.Insights = [insight];
        before = history.SnapshotEntries()[0].PromptTokens;
        Assert.True(await vm.ApplyInsightVariantAsync(insight, "рекомендацию", useAi: true));
        Assert.Equal(before + sent, history.SnapshotEntries()[0].PromptTokens);
    });

    [Theory]
    [InlineData(false, "Прими это сейчас.\n\nПрими совет сейчас.")] // the word is the only one
    [InlineData(true, "Прими это сейчас.\n\nПрими совет сейчас.")]
    [InlineData(false, "Дай совет.\n\nПрими совет сейчас.")] // the identical one is in another paragraph
    [InlineData(true, "Дай совет.\n\nПрими совет сейчас.")]
    public Task ParagraphPair_AnswerThatLeftTheWord_IsNotUsed(bool isQuick, string output)
    {
        var stub = PairStub("Give advice.\n\nTake advice now.");
        return WithInsightActions(isQuick, stub, async ui =>
        {
            ui.Edit(output);
            var insight = NewInsight("advice", "совет", "рекомендацию");
            ui.Show([insight]);
            AnswerWith(stub, "Прими совет сейчас"); // only the dot is gone
            var start = output.LastIndexOf("совет", System.StringComparison.Ordinal);
            Assert.False(await ui.Apply(insight, "рекомендацию", start, start + "совет".Length));

            Assert.Equal(1, stub.ApplyCalls);
            Assert.Equal(output, ui.Text());
            Assert.Equal("совет", insight.Current);
            Assert.False(insight.CanRevertWord);
            Assert.Equal(Loc.T("VM_Translate_AiChangedOtherWord"), ui.Status());
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ParagraphPair_Adjusting_MayChangeAWordFurtherFromTheVariant(bool isQuick)
    {
        var stub = PairStub("Take my advice.");
        return WithInsightActions(isQuick, stub, async ui =>
        {
            ui.Edit("Мой важный рекомендация.");
            var insight = NewInsight("advice", "совет", "рекомендация");
            (insight.Current, insight.ActiveVariant) = ("рекомендация", "рекомендация");
            ui.Show([insight]);
            AnswerWith(stub, "Моя важный рекомендация.");
            Assert.True(await ui.Apply(insight, "рекомендация", 0, 0));
            Assert.Equal("Моя важный рекомендация.", ui.Text());
        });
    }

    // a model may name the source word in the language of the translation, or in its dictionary form
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ParagraphPair_SourceWordThatIsNowhereInTheSource_DoesNotStopTheCut(bool isQuick)
    {
        var stub = PairStub();
        return WithInsightActions(isQuick, stub, async ui =>
        {
            ui.Edit(PairOutput);
            var insight = NewInsight("совет", "совет", "рекомендацию");
            insight.OutputStart = SecondAdvice;
            ui.Show([insight]);
            await ui.More(insight);
            Assert.Equal((PairSecondSource, PairSecondOutput), (stub.LastSource, stub.LastOutput));

            stub.LastSource = stub.LastOutput = null;
            AnswerWith(stub, "Прими рекомендацию сейчас.");
            Assert.True(await ui.Apply(insight, "рекомендацию", SecondAdvice, SecondAdvice + "совет".Length));
            Assert.Equal((PairSecondSource, PairSecondOutput), (stub.LastSource, stub.LastOutput));
            Assert.Equal(PairOutput.Replace("Прими совет", "Прими рекомендацию"), ui.Text());
        });
    }

    // hard-wrapped texts may have as many sentences at line ends and still not correspond
    [Fact]
    public void ParagraphPair_SentenceLinesThatDoNotCorrespond_KeepTheBlankLinePair()
    {
        const string source = "We waited for a reply.\nNobody answered the\nletter at all.";
        const string output = "Мы ждали ответа, но так\nникто и не ответил.\nСовсем никто.";
        var start = output.IndexOf("не ответил", System.StringComparison.Ordinal);
        Assert.Equal(ParagraphPair.Whole(source, output),
            ParagraphPair.ForOutputPhrase(source, output, [start], "не ответил".Length, ""));

        var pair = ParagraphPair.ForSourcePhrase("Intro.\n\n" + source + "\n\nEnd.", "Ввод.\n\n" + output + "\n\nКонец.", "letter");
        Assert.Equal((source, output), (pair.Source, pair.Output));
    }

    [Fact]
    public void ParagraphPair_HeadingWithoutADot_StaysWithItsSentenceAndStillPairs()
    {
        var pair = ParagraphPair.ForSourcePhrase(
            "Terms\nPay now.\nLeave later.", "Условия\nПлатите сейчас.\nУходите позже.", "later");
        Assert.Equal(("Leave later.", "Уходите позже."), (pair.Source, pair.Output));
    }

    [Fact]
    public void ParagraphPair_TwoSteps_KeepThePlaceInTheFullTranslation()
    {
        const string source = "One.\r\n\r\nTwo.\r\nThree here.";
        const string output = "  \r\nEins.\r\n\r\nZwei.\r\nDrei hier.\r\n ";
        var start = output.IndexOf("hier", System.StringComparison.Ordinal);

        var pair = ParagraphPair.ForOutputPhrase(source, output, [start], 4, "Three");
        Assert.Equal(("Three here.", "Drei hier.", output.IndexOf("Drei", System.StringComparison.Ordinal)),
            (pair.Source, pair.Output, pair.OutputStart));
        Assert.Equal(output.Replace("Drei hier.", "Drei da."), pair.PutBack(output, "Drei da."));

        // the word stands in the other sentence of the paragraph
        var block = ParagraphPair.ForOutputPhrase(source, output, [start], 4, "Two");
        Assert.Equal(("Two.\r\nThree here.", "Zwei.\r\nDrei hier."), (block.Source, block.Output));
    }

    // the output is the source itself: only the borders are looked at
    [Theory]
    [InlineData("One word.\n\nTwo word here.", "here", "Two word here.")]
    [InlineData("One word\r\n \t\r\n\r\nTwo here", "here", "Two here")]
    [InlineData("One word\n\u00A0\nTwo here", "here", "Two here")]
    [InlineData("One word\n\u200B\nTwo here", "here", "Two here")]
    [InlineData("One word\n\uFEFF\nTwo here", "here", "Two here")]
    [InlineData("One word.\nTwo here.", "here", "Two here.")]
    [InlineData("He said \"go.\"\r\nTwo here.", "here", "Two here.")]
    [InlineData("Is it (so?)\nTwo here.", "here", "Two here.")]
    [InlineData("これは。\nここ here", "here", "ここ here")]
    [InlineData("A long line that\nwraps here, inside a sentence.\n\nNext.", "here", "A long line that\nwraps here, inside a sentence.")]
    [InlineData("  \n\n Two here. \n \n", "here", "Two here.")]
    public void ParagraphPair_Borders(string text, string phrase, string paragraph)
    {
        var pair = ParagraphPair.ForSourcePhrase(text, text, phrase);
        Assert.Equal((paragraph, paragraph), (pair.Source, pair.Output));
    }

    [Theory]
    [InlineData("One.\n\nTwo here.", "Eins.", "here")] // the numbers of paragraphs differ
    [InlineData("Two here.\n\nMore here.", "Eins.\n\nZwei.", "here")] // in several paragraphs
    [InlineData("One end.\n\nTwo here.", "Eins.\n\nZwei.", "end.\n\nTwo")] // across a border
    [InlineData("One.\n\nTwo.", "Eins.\n\nZwei.", "here")] // not there
    public void ParagraphPair_UnclearPlace_GivesTheWholeText(string source, string output, string phrase)
    {
        var whole = ParagraphPair.Whole(source, output);
        Assert.Equal(whole, ParagraphPair.ForSourcePhrase(source, output, phrase));
    }

    [Fact]
    public void ParagraphPair_ForOutput_PairsByPlaceAndPutsBack()
    {
        const string source = "One.\n\nTwo here.";
        const string output = " Eins.\r\n\r\n\r\nZwei hier. \n";
        var start = output.IndexOf("hier", System.StringComparison.Ordinal);

        var pair = ParagraphPair.ForOutputPhrase(source, output, [start], 4, "");
        Assert.Equal(("Two here.", "Zwei hier.", output.IndexOf("Zwei", System.StringComparison.Ordinal)),
            (pair.Source, pair.Output, pair.OutputStart));
        Assert.Equal(" Eins.\r\n\r\n\r\nZwei da. \n", pair.PutBack(output, "Zwei da."));

        var whole = ParagraphPair.Whole(source, output);
        Assert.Equal(whole, ParagraphPair.ForOutputPhrase(source, output, [], 4, ""));
        Assert.Equal(whole, ParagraphPair.ForOutputPhrase(source, output, [1, start], 4, ""));
        Assert.Equal(whole, ParagraphPair.ForOutputPhrase(source, output, [start], 4, "One"));
        Assert.Equal(" Neu. \n", whole.PutBack(output, "Neu."));
    }
}
