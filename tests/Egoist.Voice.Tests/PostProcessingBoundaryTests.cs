using Egoist.Voice.Core;

namespace Egoist.Voice.Tests;

public sealed class PostProcessingBoundaryTests
{
    [Theory]
    [InlineData(99, false)]
    [InlineData(100, true)]
    [InlineData(101, true)]
    public void Measures_paragraph_length_before_the_spacing(int length, bool split)
    {
        var opening = new string('а', length - 1) + "!";
        const string transition = "В заключение расскажу о встрече.";
        var input = opening + "       " + transition;
        var expected = split ? opening + Environment.NewLine + Environment.NewLine + transition : input;
        Assert.Equal(expected, DictationLayout.Apply(input, cleanRepetitions: false));
    }

    [Fact]
    public void Preserves_spacing_between_requests_and_resets_the_paragraph_length()
    {
        const string commands = "Открой папку,    проверь копию, сохрани оригинал.";
        const string formatted = "Открой папку.    Проверь копию. Сохрани оригинал.";
        var opening = new string('а', 100) + ". ";
        const string middle = "Отдельно отмечу, что папка готова. В заключение продолжим. ";
        var input = opening + commands + "     " + middle + commands;
        var expected = opening + formatted + Environment.NewLine + Environment.NewLine + middle + formatted;
        Assert.Equal(expected, DictationLayout.Apply(input, cleanRepetitions: false));
    }

    [Theory]
    [InlineData("имя.файла")]
    [InlineData("данные — –")]
    [InlineData("данные\u00a0-\u2003—")]
    [InlineData("ключ\tзначение")]
    [InlineData("текст \u0060код\u0060")]
    [InlineData("путь\\файл")]
    public void Protects_literal_syntax_inside_prose(string content)
    {
        var input = "Открой папку, проверь копию. " + content;
        Assert.Same(input, DictationLayout.Apply(input, cleanRepetitions: false));
    }

    [Fact]
    public void Keeps_the_original_order_and_case_of_spelling_rules()
    {
        var index = new SpellingIndex([new("кот", "пёс", true), new("пёс", "зверь")]);
        Assert.Equal("Пёс", index.Apply("Кот"));
        Assert.Equal("ПЁС и зверь, пёс.", index.Apply("КОТ и пёс, кот."));
        Assert.Equal("пёс", index.Apply("кот"));
        Assert.Equal("пёс в \u0060кот\u0060", new SpellingIndex([new("кот", "пёс")], true).Apply("кот в \u0060кот\u0060"));
    }

    [Fact]
    public void Formats_many_requests_on_a_shared_processor()
    {
        var processor = new TranscriptPostProcessor(options: new(
            PreserveSpokenWords: true, ContextualTerms: true, StructureDictation: true));
        var input = string.Concat(Enumerable.Repeat("Открой папку, проверь копию. ", 800));
        var expected = string.Concat(Enumerable.Repeat("Открой папку. Проверь копию. ", 800)).TrimEnd();
        Parallel.For(0, 12, _ => Assert.Equal(expected, processor.Process(input)));
    }
}
