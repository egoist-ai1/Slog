using Egoist.Voice.Core;
using Egoist.Voice.Services;

namespace Egoist.Voice.Tests;

public sealed class SpokenRatioTests
{
    [Theory]
    [InlineData("24 на 7", "24/7")]
    [InlineData("двадцать четыре на семь", "24/7")]
    [InlineData("5 на 2", "5/2")]
    [InlineData("пять на два", "5/2")]
    [InlineData("два слэш два", "2/2")]
    [InlineData("один слэш 2", "1/2")]
    [InlineData("2 слэш один", "2/1")]
    [InlineData("один слеш один", "1/1")]
    [InlineData("2 слэш 2 5 слэш 2 3 дробь 4.", "2/2 5/2 3/4.")]
    [InlineData("Двадцать четыре СЛЕШ 7.", "24/7.")]
    [InlineData("смешай 3 дробь пять частей", "смешай 3/5 частей")]
    [InlineData("График 5-2", "График 5/2")]
    [InlineData("График два на два с понедельника.", "График 2/2 с понедельника.")]
    [InlineData("Работаем 24 на семь без выходных.", "Работаем 24/7 без выходных.")]
    [InlineData("Работаем по графику 2 на 2.", "Работаем по графику 2/2.")]
    [InlineData("Работаю 5 на 2, а поддержка доступна 24 на 7.", "Работаю 5/2, а поддержка доступна 24/7.")]
    [InlineData("Размер пять на два метра", "Размер 5 на 2 метра")]
    [InlineData("Пять на два метра", "5 на 2 метра")]
    [InlineData("Матч закончился 5 на 2.", "Матч закончился 5 на 2.")]
    [InlineData("Умножь пять на два.", "Умножь 5 на 2.")]
    [InlineData("Поменяй пять на два.", "Поменяй 5 на 2.")]
    [InlineData("5-2", "5-2")]
    [InlineData("Включи режим 5 на 2 секунды.", "Включи режим 5 на 2 секунды.")]
    [InlineData("На связи 24 на 7.", "На связи 24/7.")]
    [InlineData("Проверь `вариант 3 дробь 4 точно`.", "Проверь `вариант 3 дробь 4 точно`.")]
    [InlineData("Проверь ``пример ``` и ` вариант 3 дробь 4 точно``.", "Проверь ``пример ``` и ` вариант 3 дробь 4 точно``.")]
    [InlineData("`два `` 3 дробь 4` и график 5 на 2.", "`два `` 3 дробь 4` и график 5/2.")]
    [InlineData("«График два на два» и `пять на два`.", "«График 2/2» и `пять на два`.")]
    [InlineData("24/7, 5/2, 2/2", "24/7, 5/2, 2/2")]
    [InlineData("График 5 — 2", "График 5/2")]
    [InlineData("График пять тире два", "График 5/2")]
    [InlineData("График 24/7 и 2 слэш 2.", "График 24/7 и 2/2.")]
    [InlineData("Путь \"C:\\Work\\Команда 2 слэш 2.txt\".", "Путь \"C:\\Work\\Команда 2 слэш 2.txt\".")]
    [InlineData("График 5-2-2026; 2,5 дробь 4; 3 дробь 4,5.", "График 5-2-2026; 2,5 дробь 4; 3 дробь 4,5.")]
    [InlineData("2 слэш\n2", "2 слэш\n2")]
    [InlineData("C:\\Work\\5-2 и https://example.test/24/7", "C:\\Work\\5-2 и https://example.test/24/7")]
    public void Normalizes_spoken_ratios_with_their_context(string input, string expected)
    {
        var result = RussianNumberNormalizer.Normalize(input);
        Assert.Equal(expected, result);
        Assert.Equal(expected, RussianNumberNormalizer.Normalize(result));
    }

    [Theory]
    [InlineData(false, "работаем 24 на семь", "Работаем 24 на 7.", "работаем 24/7")]
    [InlineData(true, "работаем 24 на семь", "Работаем 24 на 7.", "Работаем 24/7.")]
    [InlineData(true, "график пять на два", "График 5-2.", "График 5/2.")]
    [InlineData(true, "два слэш два", "2/2.", "2/2.")]
    [InlineData(true, "работаю пять на два а поддержка доступна двадцать четыре на семь",
        "Работаю 5 на 2, а поддержка доступна 24 на 7.", "Работаю 5/2, а поддержка доступна 24/7.")]
    [InlineData(true, "мой график два на два", "Мой график 2 на 2.", "Мой график 2/2.")]
    [InlineData(true, "два слэш два пять слэш два три дробь четыре",
        "2 слэш 2 5 слэш 2 3 дробь 4.", "2/2 5/2 3/4.")]
    [InlineData(true, "умножь пять на два размер окна пять на два метра",
        "Умножь 5 на 2. Размер окна — 5 на 2 метра.", "Умножь 5 на 2. Размер окна — 5 на 2 метра.")]
    [InlineData(true, "мы играли пять на два а потом пошли домой",
        "Мы играли 5 на 2, а потом пошли домой.", "Мы играли 5 на 2, а потом пошли домой.")]
    public async Task Dual_head_normalizes_before_verbatim_processing(bool format, string raw, string formatted, string expected)
    {
        using var service = new RussianSpeechQualityService(new FakeRatioEngine(raw, formatted))
        {
            FormatSpeechPunctuation = format
        };

        var result = await service.TranscribeSamplesAsync(new float[16000], 16000, default);
        Assert.Equal(expected, App.CreateAsrEvalPostProcessor("verbatim").Process(result.Text));
    }

    [Theory]
    [InlineData("Поддержка доступна 24 на 7 и отвечает в дискорде.", "Поддержка доступна 24/7 и отвечает в Discord.")]
    [InlineData("Работаем 5/2 и играем в роблокс.", "Работаем 5/2 и играем в Roblox.")]
    [InlineData(@"C:\dir\24/7 и роблокс.txt", @"C:\dir\24/7 и роблокс.txt")]
    [InlineData(@"C:\dir\раздел 24/7 роблокс каталог", @"C:\dir\раздел 24/7 роблокс каталог")]
    [InlineData("Пример 24/7a и роблокс.", "Пример 24/7a и роблокс.")]
    public void Fractions_do_not_hide_the_following_terms_or_expose_paths(string input, string expected) =>
        Assert.Equal(expected, ContextualTerms.Apply(RussianNumberNormalizer.Normalize(input), false));

    private sealed class FakeRatioEngine(string raw, string formatted) : IRussianDualHeadEngine
    {
        public string EngineName => "GigaAM v4 fixture";

        public Task WarmUpAsync(IProgress<ModelProgress>? progress, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task<(string Raw, string Formatted)> DecodeAsync(
            ReadOnlyMemory<float> samples, bool format, bool contextualTerms, CancellationToken cancellationToken) =>
            Task.FromResult((raw, format ? formatted : ""));

        public Task<TranscriptionResult> TranscribeSamplesAsync(
            float[] samples, int sampleRate, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<TranscriptionResult> TranscribeAsync(string audioPath, IProgress<ModelProgress>? progress,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public void Dispose() { }
    }
}
