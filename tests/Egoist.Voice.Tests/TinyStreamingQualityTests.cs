using Egoist.Voice.Core;
using Egoist.Voice.Services;

namespace Egoist.Voice.Tests;

public sealed class TinyStreamingQualityTests
{
    [Fact]
    public void DraftWaitsForEvidenceOnlyOnTheLastPartialWord()
    {
        var events = new TinyAsrEvents();
        events.Apply("""[{"type":"partial","open":[{"text":"Проверь"}],"tail":[]}]""");
        Assert.Equal("Проверь", events.Draft);
        events.Apply("""[{"type":"partial","open":[{"text":"Проверь"},{"text":"нов"}],"tail":[]}]""");
        Assert.Equal("Проверь нов", events.Text);
        Assert.Equal("Проверь", events.Draft);
        var same = events.Draft;
        events.Apply("[]");
        Assert.Same(same, events.Draft);
        events.Apply("""[{"type":"partial","open":[{"text":"Проверь"},{"text":"новый"}],"tail":[{"text":"фай"}]}]""");
        Assert.Equal("Проверь новый", events.Draft);
        events.Apply("""[{"type":"eou"}]""");
        Assert.Equal("Проверь новый", events.Draft);
        events.Apply("""[{"type":"commit","words":[{"text":"Проверь"},{"text":"новый"},{"text":"файл."}]}]""");
        Assert.Equal("Проверь новый файл.", events.Draft);
        events.Apply("""[{"type":"partial","open":[],"tail":[{"text":"Ст"}]}]""");
        Assert.Equal("Проверь новый файл.", events.Draft);
        Assert.Equal(events.Draft, events.Apply("[]", final: true));
    }

    [Fact]
    public void JoinedFragmentsAndPunctuationStayTogetherWithoutHidingTheFirstWord()
    {
        var events = new TinyAsrEvents();
        events.Apply("""
            [{"type":"partial","open":[{"text":"«"},{"text":"Санкт","join":true}],
              "tail":[{"text":"-Петербург","join":true},{"text":"».","join":true}]}]
            """);
        Assert.Equal("«Санкт-Петербург».", events.Draft);
        events.Apply("""
            [{"type":"partial","open":[{"text":"Версия"},{"text":"3"}],
              "tail":[{"text":".10","join":true},{"text":".0.","join":true}]}]
            """);
        Assert.Equal("Версия", events.Draft);
        events.Apply("""
            [{"type":"replace","words":[{"text":"Версия"},{"text":"3.10.0."},{"text":"\n\n","join":true}]},
             {"type":"partial","open":[{"text":"Далее."}],"tail":[]}]
            """);
        Assert.Equal("Версия 3.10.0.\n\n", events.Draft);
        events.Apply("""[{"type":"replace","words":[]}]""");
        Assert.Empty(events.Draft);
    }

    [Fact]
    public void ExhaustiveSpokenAliasesDoNotCrowdOutLaterWrittenNames()
    {
        var variants = Enumerable.Range(0, 32).Select(i => "Форма" + (char)('а' + i)).ToArray();
        var terms = new DictionaryTerm[] { new(variants, "Альфа"), new(["Бета"], "Beta") };
        var hints = TinyVocabulary.CreateContext(terms).Split(' ');
        Assert.Equal(32, hints.Length);
        Assert.Contains("Beta", hints);
        Assert.Contains("Альфа", hints);
        Assert.Contains(variants[0], hints);
    }

    [Theory]
    [InlineData("Пожалуйста сохраните отчёт.", "Пожалуйста, сохраните отчёт.")]
    [InlineData("Пришли пожалуйста реквизиты.", "Пришли, пожалуйста, реквизиты.")]
    [InlineData("Открой, пожалуйста окно.", "Открой, пожалуйста, окно.")]
    [InlineData("Скажи пожалуйста, где вокзал.", "Скажи, пожалуйста, где вокзал.")]
    [InlineData("Проверь пожалуйста", "Проверь, пожалуйста")]
    [InlineData("Я считаю что это ошибка.", "Я считаю, что это ошибка.")]
    [InlineData("Мы знаем что вы готовы.", "Мы знаем, что вы готовы.")]
    [InlineData("Можно ли перенести встречу.", "Можно ли перенести встречу?")]
    [InlineData("Есть ли свободные места.", "Есть ли свободные места?")]
    public void RepairsClearGrammaticalCuesWithoutSubstitutingWords(string input, string expected)
    {
        var formatted = TinyVocabulary.Format(input, punctuation: true, contextualTerms: false);
        Assert.Equal(expected, formatted);
        Assert.Equal(expected, TinyVocabulary.Format(formatted, punctuation: true));
        Assert.Equal(TinyVocabulary.Format(input, false), TinyVocabulary.Format(formatted, false));
    }

    [Theory]
    [InlineData("Пожалуйста и спасибо — вежливые слова.")]
    [InlineData("Слово пожалуйста часто употребляют.")]
    [InlineData("Вряд ли это сработает.")]
    [InlineData("Он уточнил, можно ли войти.")]
    [InlineData("Можно ли войти, я не знаю.")]
    [InlineData("Можно ли войти...")]
    [InlineData("Можно ли войти!")]
    [InlineData("Можно ли открыть example.org.")]
    [InlineData("Я думаю что-нибудь купить.")]
    [InlineData("Я знаю что-то важное.")]
    [InlineData("~~~ Пожалуйста проверь окно. ~~~")]
    [InlineData("Открой пожалуйста C:\\Temp\\file.txt.")]
    [InlineData("Пожалуйста открой https://example.org.")]
    [InlineData("Пожалуйста открой\nстраницу.")]
    public void LeavesIndirectQuestionsLiteralsAndAmbiguousUsesAlone(string input) =>
        Assert.Equal(input, TinyVocabulary.Format(input, punctuation: true));
}
