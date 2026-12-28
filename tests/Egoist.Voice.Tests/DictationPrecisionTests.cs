using System.Diagnostics;
using Egoist.Voice.Core;
using Egoist.Voice.Services;
using NAudio.Wave;

namespace Egoist.Voice.Tests;

public sealed class DictationPrecisionTests
{
    [Theory]
    [InlineData("Открой https://example.test?q=гитхаб и гитхаб.", "Открой https://example.test?q=гитхаб и GitHub.")]
    [InlineData("Параметры --докер и .гитхаб", "Параметры --докер и .гитхаб")]
    [InlineData("Сохрани в foo.гитхаб и проверь «докер».", "Сохрани в foo.гитхаб и проверь «Docker».")]
    [InlineData("Имена C++ и C# в пути /src/гитхаб", "Имена C++ и C# в пути /src/гитхаб")]
    [InlineData("Скопируй ?ключ=докер&файл=api", "Скопируй ?ключ=докер&файл=api")]
    [InlineData("Ссылка https://a.test?q=(докер) и (докер).", "Ссылка https://a.test?q=(докер) и (Docker).")]
    [InlineData("urn:докер и api://хост", "urn:докер и api://хост")]
    [InlineData("Выбери «гитхаб», затем докер!", "Выбери «GitHub», затем Docker!")]
    [InlineData("Ключи api?x=1 и api:443", "Ключи api?x=1 и api:443")]
    [InlineData("{ \"api\": 1 }", "{ \"api\": 1 }")]
    [InlineData("{ \"api\" : 1 }", "{ \"api\" : 1 }")]
    [InlineData("[докер]", "[докер]")]
    [InlineData("[my docker profile]", "[my docker profile]")]
    [InlineData("В [my docker profile] запусти докер.", "В [my docker profile] запусти Docker.")]
    [InlineData("{ \"my api path\": 1 }", "{ \"my api path\": 1 }")]
    [InlineData("{ \"api \": 1 }", "{ \"api \": 1 }")]
    [InlineData("{ \"my \\\"api\\\" key\": 1 } и докер", "{ \"my \\\"api\\\" key\": 1 } и Docker")]
    [InlineData("Выбери ‘докер’ или 'гитхаб'.", "Выбери ‘Docker’ или 'GitHub'.")]
    [InlineData("Перенеси гит\nхаб на новую строку.", "Перенеси гит\nхаб на новую строку.")]
    [InlineData("Открой Microsoft Excel.", "Открой Microsoft Excel.")]
    [InlineData("Открой эксель.", "Открой Excel.")]
    [InlineData("Counter Strike 2 и кс два", "Counter-Strike 2 и CS2")]
    [InlineData("Обнови VS код и Visual Studio код.", "Обнови VS Code и Visual Studio Code.")]
    [InlineData("Чат GPT и Git хаб", "ChatGPT и GitHub")]
    [InlineData("Клод Code и Claude код", "Claude Code и Claude Code")]
    [InlineData("Сравни гит-хаб и гит хаб.", "Сравни GitHub и GitHub.")]
    public void Dictionary_preserves_structured_fragments_and_paragraphs(string input, string expected) =>
        Assert.Equal(expected, UserDictionary.BuiltIn.Apply(input));

    [Fact]
    public void Quoted_user_aliases_work_without_renaming_keys_or_sections()
    {
        var dictionary = UserDictionary.FromTerms([new(["моя подпись"], "X")]);
        Assert.Equal("‘X’", dictionary.Apply("‘моя подпись’"));
        Assert.Equal("[докер]", AcousticLatinCorroborator.Apply("[докер]", "[Docker]"));
        Assert.Equal("[my докер profile]", AcousticLatinCorroborator.Apply("[my докер profile]", "[my Docker profile]"));
        Assert.Equal("{ \"докер\": 1 }",
            AcousticLatinCorroborator.Apply("{ \"докер\": 1 }", "{ \"Docker\": 1 }"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(20)]
    [InlineData(100)]
    public void Late_ending_after_two_hundred_ms_is_still_captured(int pause)
    {
        var format = WaveFormat.CreateIeeeFloatWaveFormat(16_000, 1);
        var buffer = new CaptureSessionBuffer(format.AverageBytesPerSecond * 2, 4, format);
        var packet = new byte[320 * sizeof(float)];
        var now = 10 * Stopwatch.Frequency;
        void Push(bool silent) => buffer.Append(packet, now += Stopwatch.Frequency / 50, silent);
        buffer.Begin(4096, now, TimeSpan.Zero);
        for (var i = 0; i < 24; i++) Push(false);
        for (var ms = 0; ms < pause; ms += 20) Push(true);
        var release = now;
        for (var ms = 20; ms <= 420; ms += 20)
        {
            Push(ms != 220); // Последний звук попал в пакет 200–220 мс.
            Assert.Equal(ms == 420, buffer.IsTailComplete(release, AudioCaptureService.ReleaseTailMinimum,
                AudioCaptureService.ReleaseTailSilence, AudioCaptureService.ReleaseTailMaximum));
        }
    }

    [Theory]
    [InlineData("pause")]
    [InlineData("speech")]
    [InlineData("straddle")]
    public void Overlaps_before_release_do_not_establish_an_early_stop(string overlap)
    {
        var format = WaveFormat.CreateIeeeFloatWaveFormat(16_000, 1);
        var buffer = new CaptureSessionBuffer(format.AverageBytesPerSecond * 2, 4, format);
        var packet = new byte[320 * sizeof(float)];
        long At(int ms) => 10 * Stopwatch.Frequency + Stopwatch.Frequency * ms / 1000;
        buffer.Begin(4096, At(0), TimeSpan.Zero);
        buffer.Append(packet, At(20), false);
        buffer.Append(packet, At(40), false);
        buffer.Append(packet, At(overlap == "speech" ? 40 : 60), false);
        if (overlap == "speech") buffer.Append(packet, At(60), true);
        buffer.Append(packet, At(80), true);
        if (overlap == "pause") buffer.Append(packet, At(80), true);
        if (overlap == "straddle")
        {
            buffer.Append(packet, At(90), true);
            buffer.Append(packet, At(90), true);
        }
        bool Done() => buffer.IsTailComplete(At(80), AudioCaptureService.ReleaseTailMinimum,
            AudioCaptureService.ReleaseTailSilence, AudioCaptureService.ReleaseTailMaximum);
        for (int ms = 100; ms <= 300; ms += 20) buffer.Append(packet, At(ms), true);
        Assert.False(Done());
        buffer.Append(packet, At(320), false);
        for (int ms = 340; ms <= 520; ms += 20)
        {
            buffer.Append(packet, At(ms), true);
            Assert.Equal(ms == 520, Done());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Batched_callbacks_cannot_count_the_same_quiet_interval_eleven_times(bool separated)
    {
        var format = WaveFormat.CreateIeeeFloatWaveFormat(16_000, 1);
        var buffer = new CaptureSessionBuffer(format.AverageBytesPerSecond * 2, 4, format);
        var packet = new byte[320 * sizeof(float)];
        var now = 10 * Stopwatch.Frequency;
        buffer.Begin(4096, now, TimeSpan.Zero);
        for (int i = 0; i < 24; i++) buffer.Append(packet, now += Stopwatch.Frequency / 50, false);
        for (int i = 0; i < 4; i++) buffer.Append(packet, now += Stopwatch.Frequency / 50, true);
        var release = now;
        long At(int ms) => release + Stopwatch.Frequency * ms / 1000;
        bool Done() => buffer.IsTailComplete(release, AudioCaptureService.ReleaseTailMinimum,
            AudioCaptureService.ReleaseTailSilence, AudioCaptureService.ReleaseTailMaximum);
        for (int i = 0; i < 11; i++) buffer.Append(packet, At(separated && i == 0 ? 20 : 220), true);
        Assert.False(Done());
        buffer.Append(packet, At(220), false);
        for (int ms = 240; ms <= 420; ms += 20)
        {
            buffer.Append(packet, At(ms), true);
            Assert.Equal(ms == 420, Done());
        }
    }

    [Fact]
    public void Large_vocabulary_matches_sequential_order_even_after_cascading_replacements()
    {
        DictionaryTerm[] rules =
        [
            new(["длинный термин"], "бренд"),
            new(["бренд"], "pro"),
            new(["pro"], "X"),
            new(null, "Q", Pattern: @"\bXX\b")
        ];
        var small = UserDictionary.FromTerms(rules);
        var large = UserDictionary.FromTerms(rules.Concat(Enumerable.Range(0, 1800)
            .Select(i => new DictionaryTerm(["заглушка" + i], "Z"))));
        foreach (var text in new[] { "длинный термин и бренд", "это pro и XX", "бренд бренд бренд", "ничего" })
            Assert.Equal(small.Apply(text), large.Apply(text));
        Assert.Equal("Z", large.Apply("заглушка1799"));
    }

    [Fact]
    public void Idle_noise_estimate_preserves_rise_time_and_freezes_during_speech()
    {
        var first = AudioCaptureService.TrackFloor(-68, -55, false);
        var second = AudioCaptureService.TrackFloor(first, -55, false);
        Assert.Equal(AudioCaptureService.TrackFloor(second, -55, false),
            AudioCaptureService.TrackFloor(-68, -55, false, sparseIdle: true), 10);
        Assert.Equal(-68, AudioCaptureService.TrackFloor(-68, -15, true, sparseIdle: true));
        Assert.Equal(-72, AudioCaptureService.TrackFloor(-68, -72, false, sparseIdle: true));
    }

    [Theory]
    [InlineData("двадцать\nпять", "20\n5")]
    [InlineData("двадцать\r\nпервое марта", "20\r\n1 марта")]
    [InlineData("пятое\nмая", "пятое\nмая")]
    [InlineData("шесть\u2028процентов", "6\u2028процентов")]
    [InlineData("три целых\nпять десятых", "3 целых\n5 десятых")]
    [InlineData("двадцать ноль", "20 0")]
    [InlineData("ноль тысяч", "0 тысяч")]
    [InlineData("сто ноль пять", "100 0 5")]
    [InlineData("один процент", "1 %")]
    [InlineData("один из ста", "один из ста")]
    [InlineData("двадцать\tтри процента", "23 %")]
    [InlineData("код ноль ноль один", "код 001")]
    public void Numbers_preserve_boundaries_and_explicit_zeroes(string spoken, string expected) =>
        Assert.Equal(expected, RussianNumberNormalizer.Normalize(spoken));

    [Theory]
    [InlineData("Готово, запятая проверь", "Готово, проверь")]
    [InlineData("Привет, вопросительный знак как дела", "Привет? как дела")]
    [InlineData("Дальше, с новой строки текст", "Дальше\nтекст")]
    [InlineData("Привет, открыть кавычки мир закрыть кавычки", "Привет, «мир»")]
    [InlineData("Он сказал: открыть кавычки, да, закрыть кавычки.", "Он сказал: «да»")]
    [InlineData("Привет, открыть кавычки, мир, закрыть кавычки", "Привет, «мир»")]
    [InlineData("Напиши: открыть скобку, пять, закрыть скобку", "Напиши: (пять)")]
    [InlineData("Проверка. Новая строка. Результат", "Проверка\nРезультат")]
    [InlineData("На экране новая строка появилась после обновления.", "На экране новая строка появилась после обновления.")]
    [InlineData("Это новая строка в таблице.", "Это новая строка в таблице.")]
    [InlineData("Новая строка начинается здесь.", "Новая строка начинается здесь.")]
    [InlineData("Сохрани файл точка.txt и каталог /точка/тест.", "Сохрани файл точка.txt и каталог /точка/тест.")]
    public void Voice_commands_respect_existing_punctuation_and_literal_text(string spoken, string expected) =>
        Assert.Equal(expected, new VoiceCommandProcessor().Apply(spoken));

    [Theory]
    [InlineData(0, 240, false)]
    [InlineData(0, 260, true)]
    [InlineData(20, 200, false)]
    [InlineData(20, 220, false)]
    [InlineData(40, 200, false)]
    [InlineData(40, 220, true)]
    [InlineData(100, 200, false)]
    [InlineData(100, 220, true)]
    [InlineData(220, 200, false)]
    [InlineData(220, 220, true)]
    public void Tail_counts_actual_silence_on_both_sides_of_release(int before, int after, bool expected) =>
        Assert.Equal(expected, TailComplete(before, after));

    [Fact]
    public void Quiet_pre_roll_is_not_proof_of_speech_after_press()
    {
        var format = WaveFormat.CreateIeeeFloatWaveFormat(16_000, 1);
        var buffer = new CaptureSessionBuffer(format.AverageBytesPerSecond * 2, 4, format);
        var frame = new byte[320 * sizeof(float)];
        var time = 10 * Stopwatch.Frequency;
        buffer.Append(frame, time, silent: false);
        buffer.Begin(4096, time, TimeSpan.FromMilliseconds(500));
        for (var i = 0; i < 16; i++) buffer.Append(frame, time += Stopwatch.Frequency / 50, silent: true);
        Assert.False(buffer.IsTailComplete(time - Stopwatch.Frequency / 10, AudioCaptureService.ReleaseTailMinimum,
            AudioCaptureService.ReleaseTailSilence, AudioCaptureService.ReleaseTailMaximum));
        buffer.CapTail(time);
        Assert.True(buffer.IsTailComplete(time - Stopwatch.Frequency / 10, AudioCaptureService.ReleaseTailMinimum,
            AudioCaptureService.ReleaseTailSilence, AudioCaptureService.ReleaseTailMaximum));
    }

    [Fact]
    public void Speech_packet_straddling_release_cancels_credit()
    {
        var format = WaveFormat.CreateIeeeFloatWaveFormat(16_000, 1);
        var buffer = new CaptureSessionBuffer(format.AverageBytesPerSecond * 2, 4, format);
        var frame = new byte[320 * sizeof(float)];
        var time = 10 * Stopwatch.Frequency;
        buffer.Begin(4096, time, TimeSpan.Zero);
        for (var i = 0; i < 16; i++) buffer.Append(frame, time += Stopwatch.Frequency / 50, silent: i > 0);
        var release = time + Stopwatch.Frequency / 100;
        buffer.Append(frame, time += Stopwatch.Frequency / 50, silent: false);
        for (var i = 0; i < 11; i++) buffer.Append(frame, time += Stopwatch.Frequency / 50, silent: true);
        Assert.False(buffer.IsTailComplete(release, AudioCaptureService.ReleaseTailMinimum,
            AudioCaptureService.ReleaseTailSilence, AudioCaptureService.ReleaseTailMaximum));
    }

    [Fact]
    public void Tail_does_not_count_idle_audio_or_cut_a_resumed_word()
    {
        Assert.False(TailComplete(0, 240, speech: false));
        Assert.True(TailComplete(0, 260, speech: false));
        Assert.False(TailComplete(200, 100, speech: false));
        Assert.False(TailComplete(200, 100, resume: true));
        Assert.False(TailComplete(200, 240, resume: true));
        Assert.True(TailComplete(200, 260, resume: true));
        Assert.False(TailComplete(200, 260, resume: true, lastSoundMs: 100));
        Assert.False(TailComplete(200, 880, resume: true, lastSoundMs: 880));
        Assert.True(TailComplete(200, 900, resume: true, lastSoundMs: 900));
    }

    [Fact]
    public void A_single_delayed_packet_is_not_a_confirmed_end_of_speech()
    {
        var format = WaveFormat.CreateIeeeFloatWaveFormat(16_000, 1);
        var buffer = new CaptureSessionBuffer(format.AverageBytesPerSecond * 2, 4, format);
        var time = 10 * Stopwatch.Frequency;
        buffer.Begin(4096, time, TimeSpan.Zero);
        buffer.Append(new byte[320 * 4], time += Stopwatch.Frequency / 50, silent: false);
        var release = time;
        buffer.Append(new byte[3200 * 4], time += Stopwatch.Frequency / 5, silent: true);
        Assert.False(buffer.IsTailComplete(release, AudioCaptureService.ReleaseTailMinimum,
            AudioCaptureService.ReleaseTailSilence, AudioCaptureService.ReleaseTailMaximum));
    }

    private static bool TailComplete(int before, int after, bool speech = true, bool resume = false, int lastSoundMs = 20)
    {
        var format = WaveFormat.CreateIeeeFloatWaveFormat(16_000, 1);
        var buffer = new CaptureSessionBuffer(format.AverageBytesPerSecond * 2, 4, format);
        var frame = new byte[320 * sizeof(float)];
        var time = 10 * Stopwatch.Frequency;
        void Append(bool silent) => buffer.Append(frame, time += Stopwatch.Frequency / 50, silent);
        buffer.Begin(4096, time, TimeSpan.Zero);
        for (var i = 0; i < 10; i++) Append(!speech);
        for (var i = 0; i < before; i += 20) Append(true);
        var release = time;
        for (var i = 0; i < after; i += 20) Append(!resume || i >= lastSoundMs);
        return buffer.IsTailComplete(release, AudioCaptureService.ReleaseTailMinimum,
            AudioCaptureService.ReleaseTailSilence, AudioCaptureService.ReleaseTailMaximum);
    }
}
