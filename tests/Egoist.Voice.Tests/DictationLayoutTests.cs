using Egoist.Voice.Core;

namespace Egoist.Voice.Tests;

public sealed class DictationLayoutTests
{
    [Theory]
    [InlineData("Сохрани изменения, затем перезапусти программу.", "Сохрани изменения. Затем перезапусти программу.")]
    [InlineData("Не отправляй сообщение, сохрани черновик.", "Не отправляй сообщение. Сохрани черновик.")]
    [InlineData("Проверь резервную копию, не удаляй оригинал.", "Проверь резервную копию. Не удаляй оригинал.")]
    [InlineData("Открой папку, затем проверь копию, сохрани оригинал.",
        "Открой папку. Затем проверь копию. Сохрани оригинал.")]
    public void Separates_independent_requests_without_removing_words(string input, string expected)
    {
        Assert.Equal(expected, DictationLayout.Apply(input, cleanRepetitions: false));
        Assert.Equal(expected, DictationLayout.Apply(expected, cleanRepetitions: false));
    }

    [Theory]
    [InlineData("Что проверить? Во-первых, вход в приложение. Во-вторых, восстановление пароля.",
        "Что проверить?\n\n- Во-первых, вход в приложение.\n- Во-вторых, восстановление пароля.")]
    [InlineData("Во-первых, открой заявку; во-вторых, проверь статус; в-третьих, запиши номер.",
        "- Во-первых, открой заявку;\n- Во-вторых, проверь статус;\n- В-третьих, запиши номер.")]
    public void Formats_only_a_complete_explicit_sequence(string input, string expected)
    {
        expected = expected.ReplaceLineEndings(Environment.NewLine);
        Assert.Equal(expected, DictationLayout.Apply(input, cleanRepetitions: false));
        Assert.Equal(expected, DictationLayout.Apply(expected, cleanRepetitions: false));
    }

    [Fact]
    public void Starts_a_new_paragraph_at_an_explicit_topic_transition()
    {
        const string opening = "Мы сверили все результаты испытаний и записали показания каждого прибора. " +
            "Теперь у нас есть данные за весь месяц.";
        const string transition = "Отдельно отмечу, что второй прибор нужно откалибровать.";

        var expected = opening + Environment.NewLine + Environment.NewLine + transition;
        Assert.Equal(expected, DictationLayout.Apply(opening + " " + transition, cleanRepetitions: false));
        Assert.Equal(expected, DictationLayout.Apply(expected, cleanRepetitions: false));
    }

    [Theory]
    [InlineData("Сох… сохрани копию.", "Сохрани копию.")]
    [InlineData("Я хоте... я хотел добавить замечание.", "Я хотел добавить замечание.")]
    [InlineData("Подожди. Пров… проверь адрес.", "Подожди. Проверь адрес.")]
    public void Removes_marked_interrupted_starts_only_when_enabled(string input, string expected)
    {
        Assert.Equal(input, DictationLayout.Apply(input, cleanRepetitions: false));
        Assert.Equal(expected, DictationLayout.Apply(input, cleanRepetitions: true));
        Assert.Equal(expected, DictationLayout.Apply(expected, cleanRepetitions: true));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Закончили.\r\n\r\n  Дальше вручную.\n")]
    [InlineData("Сохрани то, что мы обсуждали, затем перезапусти программу.")]
    [InlineData("Если не сохранил изменения, перезапусти программу.")]
    [InlineData("Сохрани файл или черновик, затем перезапусти программу.")]
    [InlineData("Я обещал, что сохраню черновик, когда проверю сообщение.")]
    [InlineData("Нет, нет и ещё раз нет. Очень, очень важно.")]
    [InlineData("Я хотел… я хотел ещё подумать.")]
    [InlineData("Не… не отправляй сообщение.")]
    [InlineData("Не… нет, оставь как есть.")]
    [InlineData("Я был… я была там давно.")]
    [InlineData("Нет… нет, это другая папка.")]
    [InlineData("Анд… Андрей заберёт заказ.")]
    [InlineData("Мама, мама, позвони мне.")]
    [InlineData("Во-первых, решение уже принято.")]
    [InlineData("Во-первых, решение принято. В-третьих, детали уточним.")]
    [InlineData("Во-первых, принеси папку. Во-вторых, позвони диспетчеру. Я уже дома.")]
    [InlineData("Сохрани C:\\Temp\\файл.txt, затем перезапусти программу.")]
    [InlineData("Открой https://example.org, затем проверь страницу.")]
    [InlineData("Открой «Архив», затем проверь папку.")]
    [InlineData("бэкап = сохрани файл, затем перезапусти программу.")]
    [InlineData("```\nСохрани изменения, затем перезапусти программу.\n```")]
    [InlineData("Заказ № 105, версия 3.6.1, 21:05, 12,75 км.")]
    [InlineData("git status --short")]
    public void Preserves_ambiguous_prose_and_literal_content(string input)
    {
        Assert.Equal(input, DictationLayout.Apply(input, cleanRepetitions: true));
    }

    [Fact]
    public void Preserves_line_endings_around_a_changed_line()
    {
        const string input = "Вступление.\r\nНе отправляй сообщение, сохрани черновик.\n\nПримечание.";
        const string expected = "Вступление.\r\nНе отправляй сообщение. Сохрани черновик.\n\nПримечание.";

        Assert.Equal(expected, DictationLayout.Apply(input, cleanRepetitions: true));
    }

    [Fact]
    public void Leaves_oversized_input_untouched()
    {
        var input = new string('а', 100_000) + " Сох… сохрани документ.";
        Assert.Same(input, DictationLayout.Apply(input, cleanRepetitions: true));
    }
}
