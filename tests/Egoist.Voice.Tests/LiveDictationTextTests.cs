using Egoist.Voice.Core;

namespace Egoist.Voice.Tests;

public sealed class LiveDictationTextTests
{
    [Fact]
    public void Same_audio_start_revises_the_current_hypothesis()
    {
        var text = new LiveDictationText();

        Assert.Equal("привет", text.Update("привет", 0));
        Assert.Equal("Привет, мир.", text.Update("Привет, мир.", 0));
    }

    [Fact]
    public void Shifted_window_keeps_the_prefix_and_updates_overlap_punctuation()
    {
        var text = new LiveDictationText();
        text.Update("Мы читаем слова.", 0);

        Assert.Equal("Мы читаем слова, затем продолжаем.",
            text.Update("Читаем слова, затем продолжаем.", 100));
        Assert.Equal("Мы читаем слова, затем продолжаем работать.",
            text.Update("Читаем слова, затем продолжаем работать.", 100));
    }

    [Fact]
    public void Sliding_windows_keep_all_words_beyond_the_overlap_horizon()
    {
        var text = new LiveDictationText();
        text.Update("Слово0 слово1 слово2", 0);

        for (var index = 3; index <= 200; index++)
            text.Update($"слово{index - 2} слово{index - 1} слово{index}", index * 100);

        var expected = "Слово0 " + string.Join(" ", Enumerable.Range(1, 200).Select(index => $"слово{index}"));
        Assert.Equal(expected, text.Update("", 20_100));
    }

    [Fact]
    public void Unrelated_window_keeps_the_last_draft_and_allows_a_later_overlap()
    {
        var text = new LiveDictationText();
        text.Update("Слышим правильные слова", 0);

        Assert.Equal("Слышим правильные слова", text.Update("совсем другая гипотеза", 100));
        Assert.Equal("Слышим правильные слова дальше", text.Update("Правильные слова дальше", 200));
    }

    [Fact]
    public void Repeated_words_inside_the_overlap_and_new_suffix_survive()
    {
        var text = new LiveDictationText();
        text.Update("Это очень очень важно", 0);

        Assert.Equal("Это очень очень важно помнить помнить всегда.",
            text.Update("Очень важно помнить помнить всегда.", 100));
    }

    [Fact]
    public void Repetition_only_overlap_waits_for_the_final_recognition()
    {
        var text = new LiveDictationText();
        text.Update("Да да", 0);

        Assert.Equal("Да да", text.Update("Да да да", 100));
    }

    [Fact]
    public void A_unique_long_word_can_anchor_a_short_window()
    {
        var text = new LiveDictationText();
        text.Update("Сейчас микрофон", 0);

        Assert.Equal("Сейчас микрофон работает.", text.Update("Микрофон работает.", 100));
    }

    [Fact]
    public void A_single_short_word_is_not_enough_to_join_unrelated_audio()
    {
        var text = new LiveDictationText();
        text.Update("Он сказал да", 0);

        Assert.Equal("Он сказал да", text.Update("Да конечно", 100));
    }

    [Fact]
    public void A_cut_first_word_can_be_dropped_when_its_suffix_and_two_following_words_match()
    {
        var text = new LiveDictationText();
        text.Update("Сегодня проверяем микрофон.", 0);

        Assert.Equal("Сегодня проверяем микрофон, затем запись.",
            text.Update("Годня проверяем микрофон, затем запись.", 100));
    }

    [Fact]
    public void A_new_leading_word_is_not_discarded_as_a_partial_word()
    {
        var text = new LiveDictationText();
        text.Update("Сегодня проверяем микрофон", 0);

        Assert.Equal("Сегодня проверяем микрофон",
            text.Update("Завтра проверяем микрофон дальше", 100));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" \r\n\t")]
    [InlineData("...")]
    public void Empty_hypotheses_leave_the_last_text_intact(string hypothesis)
    {
        var text = new LiveDictationText();
        text.Update("Уже есть текст.", 0);

        Assert.Equal("Уже есть текст.", text.Update(hypothesis, 100));
        Assert.Equal("Уже есть текст, ещё слова.", text.Update("Уже есть текст, ещё слова.", 0));
    }

    [Fact]
    public void An_older_window_cannot_replace_a_newer_accepted_window()
    {
        var text = new LiveDictationText();
        text.Update("Один два три", 0);
        text.Update("Два три четыре", 100);

        Assert.Equal("Один два три четыре", text.Update("Старая ошибка", 0));
    }

    [Fact]
    public void Over_limit_hypotheses_leave_the_last_text_and_anchor_intact()
    {
        var text = new LiveDictationText();
        text.Update("Сохраняем исходные слова", 0);

        Assert.Equal("Сохраняем исходные слова", text.Update(new string('а', 4_097), 100));
        Assert.Equal("Сохраняем исходные слова",
            text.Update(string.Join(" ", Enumerable.Repeat("слово", 33)), 100));
        Assert.Equal("Сохраняем исходные слова дальше", text.Update("Исходные слова дальше", 200));
    }

    [Fact]
    public void Joining_preserves_internal_spaces_and_existing_sentence_case()
    {
        var text = new LiveDictationText();
        text.Update("Начало.  Здесь\tживёт слово", 0);

        Assert.Equal("Начало.  Здесь\tживёт  слово,  потом.",
            text.Update("Живёт  слово,  потом.", 100));
    }
}
