using Egoist.Voice.Services;

namespace Egoist.Voice.Tests;

public sealed class DualHeadRussianSpeechTests
{
    [Theory]
    [InlineData(0, "нет")]
    [InlineData(320, "нет")]
    [InlineData(480, "нет нет")]
    [InlineData(680, "нет нет")]
    [InlineData(1100, "нет\r\n\r\nнет")]
    public async Task Last_repeated_word_survives_when_the_overlap_contains_only_a_pause(int pauseMs, string expected)
    {
        var engine = new FakeDualHeadEngine { Raw = "нет", Formatted = "Нет." };
        using var service = new RussianSpeechQualityService(engine) { FormatSpeechPunctuation = false };
        var samples = Enumerable.Repeat(0.12f, 21 * 16_000).ToArray();
        Array.Clear(samples, 18 * 16_000, pauseMs * 16);
        var result = await service.TranscribeSamplesAsync(samples, 16_000, CancellationToken.None);
        Assert.Equal(2, engine.DecodeCalls);
        Assert.Equal(expected, result.Text);
    }

    [Theory]
    [InlineData(true, "Проверь Docker.", AudioFormattingStatus.Completed)]
    [InlineData(false, "проверь docker", AudioFormattingStatus.NotRequested)]
    public async Task Shared_engine_decodes_once_and_respects_audio_formatting(
        bool format, string expected, AudioFormattingStatus formatting)
    {
        var engine = new FakeDualHeadEngine();
        using var service = new RussianSpeechQualityService(engine) { FormatSpeechPunctuation = format };

        var result = await service.TranscribeSamplesAsync(Samples(), 16_000, CancellationToken.None);

        Assert.Equal(expected, result.Text);
        Assert.Equal(formatting, result.AudioFormatting);
        Assert.Equal(1, engine.DecodeCalls);
        Assert.Equal(format, engine.RequestedFormatting);
        Assert.False(service.CanUnloadFormatter);
        Assert.False(await service.UnloadFormatterIfIdleAsync());
    }

    [Theory]
    [InlineData("расскажи простим и эпик геймс", "Расскажи про Стим и Эпик Геймс.", "расскажи про стим и эпик геймс")]
    [InlineData("простим ошибку", "Про Стим ошибку.", "простим ошибку")]
    [InlineData("простим эпик геймс", "Простим Эпик Геймс.", "простим эпик геймс")]
    [InlineData("мы простим эпик геймс", "Он про стим Эпик Геймс.", "мы простим эпик геймс")]
    public void Steam_split_requires_agreement_outside_the_game_name(string raw, string formatted, string expected) =>
        Assert.Equal(expected, Egoist.Voice.Core.ContextualTerms.ConfirmSteam(raw, formatted));

    [Fact]
    public async Task Server_abbreviation_needs_confirmation_and_respects_the_terms_switch()
    {
        var engine = new FakeDualHeadEngine { Raw = "подключи второй эмси сервер", Formatted = "Подключи второй MCP-сервер." };
        using var service = new RussianSpeechQualityService(engine);
        var result = await service.TranscribeSamplesAsync(Samples(), 16_000, CancellationToken.None);
        Assert.Equal("Подключи второй MCP-сервер.", result.Text);
        Assert.True(engine.RequestedTerms);
        Assert.Equal(1, engine.DecodeCalls);
        service.UseContextualTerms = false;
        var literal = await service.TranscribeSamplesAsync(Samples(), 16_000, CancellationToken.None);
        Assert.Equal("Подключи второй Эмси-сервер.", literal.Text);
        Assert.False(engine.RequestedTerms);
        Assert.Equal(2, engine.DecodeCalls);
    }

    [Theory]
    [InlineData("Подключи Эмси-сервер.", "Отключи MCP-сервер.")]
    [InlineData("Подключи Эмси-сервер.", "Подключи MC-сервер.")]
    [InlineData("Подключи Эмси-сервер Minecraft.", "Подключи MCP-сервер Minecraft.")]
    [InlineData("https://host/Эмси-сервер", "https://host/MCP-сервер")]
    public void Server_correction_rejects_different_words_games_and_paths(string composed, string other) =>
        Assert.Equal(composed, Egoist.Voice.Core.ContextualTerms.ConfirmServerName(composed, other));

    [Fact]
    public void Multiple_confirmed_servers_are_checked_together_and_games_in_other_sentences_do_not_interfere()
    {
        const string composed = "Настрой Эмси-сервер и проверь Эмси-сервер. Затем открой игры.";
        const string formatted = "Настрой MCP-сервер и проверь MCP-сервер. Затем открой игры.";
        Assert.Equal(formatted, Egoist.Voice.Core.ContextualTerms.ConfirmServerName(composed, formatted));
    }

    [Fact]
    public async Task Query_ending_needs_matching_audio_words_and_enabled_terms_without_a_second_decode()
    {
        const string raw = "база данных принимает запросы на языке";
        var engine = new FakeDualHeadEngine { Raw = raw, Formatted = "База данных принимает запросы на языке SQL." };
        using var service = new RussianSpeechQualityService(engine);
        var audio = QueryEnding();
        var original = audio.ToArray();
        var recovered = await service.TranscribeSamplesAsync(audio, 16000, default);
        Assert.Equal(engine.Formatted, recovered.Text);
        Assert.Equal(1, engine.DecodeCalls);
        Assert.Equal(original, audio);
        service.UseContextualTerms = false;
        Assert.DoesNotContain("SQL", (await service.TranscribeSamplesAsync(audio, 16000, default)).Text);
        service.UseContextualTerms = true;
        service.FormatSpeechPunctuation = false;
        Assert.Equal(raw, (await service.TranscribeSamplesAsync(audio, 16000, default)).Text);
        Assert.Equal(3, engine.DecodeCalls);
    }

    [Fact]
    public void Query_ending_uses_the_same_silence_trim_as_the_decoder()
    {
        const string raw = "запросы на языке";
        var padded = QueryEnding().Concat(new float[32000]).ToArray();
        Assert.Equal(raw + " SQL", Egoist.Voice.Core.SpokenSqlEnding.Reconcile(raw, "Запросы на языке SQL.", padded));
    }

    private static float[] QueryEnding()
    {
        var audio = new float[32000];
        for (int i = 8640; i < 11840; i++) audio[i] = .09f * MathF.Sin(i * .1f);
        for (int i = 12000; i < 13600; i++) audio[i] = .04f * MathF.Sin(i * 2.3f);
        for (int i = 16000; i < 20160; i++) audio[i] = .12f * MathF.Sin(i * .08f);
        return audio;
    }

    [Theory]
    [InlineData("запрос на языке", "Запрос на языке Python.")]
    [InlineData("запрос на языке", "Запрос на языке SQL и HTML.")]
    [InlineData("запрос на языке", "Запрос на языке SQL! SQL!")]
    [InlineData("запрос на языке", "Пример на языке SQL.")]
    [InlineData("на языке", "На языке SQL.")]
    [InlineData("запрос на языке питон", "Запрос на языке SQL.")]
    [InlineData("не отправляй запрос на языке", "Отправляй запрос на языке SQL.")]
    [InlineData("C:\\путь\\запрос на языке", "C:\\путь\\запрос на языке SQL.")]
    public void Audio_alone_cannot_override_words(string raw, string formatted) =>
        Assert.Same(raw, Egoist.Voice.Core.SpokenSqlEnding.Reconcile(raw, formatted, QueryEnding()));

    [Fact]
    public void Silence_clicks_and_persistent_hiss_do_not_add_a_term()
    {
        const string raw = "запросы на языке";
        const string formatted = "Запросы на языке SQL.";
        var click = Samples();
        click[500] = .95f;
        var burst = QueryEnding();
        Array.Clear(burst, 0, 12000);
        foreach (var audio in new[] { Array.Empty<float>(), new float[32000], click, burst,
                     Enumerable.Range(0, 16000).Select(i => .12f * MathF.Sin(i * 2.3f)).ToArray() })
            Assert.Same(raw, Egoist.Voice.Core.SpokenSqlEnding.Reconcile(raw, formatted, audio));
    }

    [Theory]
    [InlineData("настрой под фгубернитеси", "Настрой под эвкубернитеси.", "настрой поды в Kubernetes")]
    [InlineData("настрой под фгубернитеси", "Настрой под в Kubernetes.", "настрой под фгубернитеси")]
    [InlineData("настрой под в кубернитесе", "Настрой под в Kubernetes.", "настрой под в кубернитесе")]
    [InlineData("проверь в кластере кубернитис", "Проверь ПДФ в кластере Kubernetes.", "проверь в кластере кубернитис")]
    [InlineData("проверь в кластере кубернитис", "Проверь ПДФ-кластере Kubernetes.", "проверь в кластере кубернитис")]
    [InlineData("проверь в кластере кубернитис", "Проверь ПДФ кластере Kubernetes.", "проверь в кластере кубернитис")]
    [InlineData("проверь в кластере кубернитис", "Проверь подфкластере Кубернитис.", "проверь поды в кластере кубернитис")]
    public void Fused_pod_pronunciations_need_both_readings(string raw, string formatted, string expected) =>
        Assert.Equal(expected, Egoist.Voice.Core.ContextualTerms.ConfirmClusterObject(raw, formatted));

    [Fact]
    public async Task An_unheard_term_cannot_be_invented_from_only_the_punctuation_head()
    {
        var engine = new FakeDualHeadEngine { Raw = "запросы на языке", Formatted = "Запросы на языке SQL." };
        using var service = new RussianSpeechQualityService(engine);
        var result = await service.TranscribeSamplesAsync(Samples(), 16_000, CancellationToken.None);
        Assert.DoesNotContain("SQL", result.Text);
        Assert.Equal(1, engine.DecodeCalls);
    }

    [Fact]
    public async Task Empty_formatted_head_preserves_raw_words()
    {
        using var service = new RussianSpeechQualityService(new FakeDualHeadEngine { Formatted = "" });

        var result = await service.TranscribeSamplesAsync(Samples(), 16_000, CancellationToken.None);

        Assert.Equal("проверь docker", result.Text);
    }

    [Fact]
    public async Task Punctuation_head_cannot_remove_a_word_from_the_raw_head()
    {
        using var service = new RussianSpeechQualityService(new FakeDualHeadEngine
        {
            Raw = "я видел новый проект",
            Formatted = "Я видел проект."
        });

        var result = await service.TranscribeSamplesAsync(Samples(), 16_000, CancellationToken.None);
        Assert.Equal("Я видел новый проект.", result.Text);
    }

    [Fact]
    public async Task An_empty_raw_head_uses_the_formatted_head()
    {
        using var service = new RussianSpeechQualityService(new FakeDualHeadEngine
        {
            Raw = "",
            Formatted = "У нас двадцать два билета."
        });

        var result = await service.TranscribeSamplesAsync(Samples(), 16_000, CancellationToken.None);
        Assert.Equal("У нас 22 билета.", result.Text);
    }

    [Theory]
    [InlineData(true, "Закажи 22 билета.")]
    [InlineData(false, "закажи 22 билета")]
    public async Task Numbers_are_written_as_digits_in_both_punctuation_modes(bool format, string expected)
    {
        using var service = new RussianSpeechQualityService(new FakeDualHeadEngine
        {
            Raw = "закажи двадцать два билета",
            Formatted = "Закажи 22 билета."
        }) { FormatSpeechPunctuation = format };

        var result = await service.TranscribeSamplesAsync(Samples(), 16_000, CancellationToken.None);

        Assert.Equal(expected, result.Text);
    }

    [Theory]
    [InlineData(true, "Через 1 минуту от 2 до 5 %.")]
    [InlineData(false, "через 1 минуту от 2 до 5 %")]
    public async Task Short_quantities_are_digits_with_or_without_punctuation(bool format, string expected)
    {
        using var service = new RussianSpeechQualityService(new FakeDualHeadEngine
        {
            Raw = "через одну минуту от двух до пяти процентов",
            Formatted = "Через одну минуту от двух до пяти процентов."
        }) { FormatSpeechPunctuation = format };
        var result = await service.TranscribeSamplesAsync(Samples(), 16_000, CancellationToken.None);
        Assert.Equal(expected, result.Text);
    }

    [Theory]
    [InlineData("myKey три целых пять десятых километра", "MYKEY 3,5 км.", "myKey 3,5 километра")]
    [InlineData("закажи двадцать два билета", "Закажи 23 билета.", "Закажи 22 билета.")]
    [InlineData("расстояние три целых пять десятых километра", "Расстояние 3,5 км.", "Расстояние 3,5 км.")]
    [InlineData("код семь семь три ноль", "Код 7730.", "Код 7730.")]
    public async Task Formatted_reading_keeps_numeric_value_from_raw_when_heads_disagree(
        string raw, string formatted, string expected)
    {
        using var service = new RussianSpeechQualityService(new FakeDualHeadEngine { Raw = raw, Formatted = formatted });

        var result = await service.TranscribeSamplesAsync(Samples(), 16_000, CancellationToken.None);

        Assert.Equal(expected, result.Text);
    }

    [Theory]
    [InlineData("не отправляй три целых пять десятых километра", "Отправляй 3,5 км.")]
    [InlineData("не списывай три целых пять десятых процента", "Спиши 3,5 %.")]
    [InlineData("не вводи код ноль один два", "Вводи код 0, 12.")]
    public async Task Matching_digits_cannot_authorize_deleting_a_negation(string raw, string formatted)
    {
        using var service = new RussianSpeechQualityService(new FakeDualHeadEngine { Raw = raw, Formatted = formatted });
        var result = await service.TranscribeSamplesAsync(Samples(), 16_000, CancellationToken.None);
        Assert.StartsWith("не ", result.Text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Shared_engine_limits_long_dictation_chunks_to_twenty_seconds()
    {
        var engine = new FakeDualHeadEngine();
        using var service = new RussianSpeechQualityService(engine);
        var samples = new float[16_000 * 41];

        await service.TranscribeSamplesAsync(samples, 16_000, CancellationToken.None);

        Assert.True(engine.DecodeCalls >= 3);
        Assert.InRange(engine.LargestChunk, 1, 16_000 * 20);
    }

    private static float[] Samples() =>
        Enumerable.Range(0, 16000).Select(index => .1f * MathF.Sin(index * .08f)).ToArray();

    private sealed class FakeDualHeadEngine : IRussianDualHeadEngine
    {
        public string EngineName => "GigaAM v4 fixture";
        public int DecodeCalls { get; private set; }
        public bool RequestedFormatting { get; private set; }
        public bool RequestedTerms { get; private set; }
        public int LargestChunk { get; private set; }
        public string Raw { get; init; } = "проверь docker";
        public string Formatted { get; init; } = "Проверь Docker.";

        public Task WarmUpAsync(IProgress<ModelProgress>? progress, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task<(string Raw, string Formatted)> DecodeAsync(
            ReadOnlyMemory<float> samples, bool format, bool contextualTerms, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            DecodeCalls++;
            RequestedFormatting = format;
            RequestedTerms = contextualTerms;
            LargestChunk = Math.Max(LargestChunk, samples.Length);
            return Task.FromResult((Raw, format ? Formatted : ""));
        }

        public Task<TranscriptionResult> TranscribeSamplesAsync(
            float[] samples, int sampleRate, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<TranscriptionResult> TranscribeAsync(
            string audioPath, IProgress<ModelProgress>? progress, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public void Dispose() { }
    }
}
