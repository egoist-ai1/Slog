using System.IO;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Egoist.Voice.Controls;
using Egoist.Voice.Core;
using Egoist.Voice.Services;
using NAudio.Wave;

namespace Egoist.Voice.Tests;

public sealed class SlogUpgradeRegressionTests
{
    [Theory]
    [InlineData("я вижу что то странное", "Я вижу что-то странное")]
    [InlineData("он сказал что нибудь полезное", "Он сказал что-нибудь полезное")]
    [InlineData("открой файл .env и проект на .NET", "Открой файл .env и проект на .NET")]
    [InlineData("это не потому что поздно", "Это не потому что поздно")]
    [InlineData("и если всё готово", "И если всё готово")]
    [InlineData("если так то ладно", "Если так то ладно")]
    public void Normalizer_avoids_false_commas_hyphens_and_dotfile_corruption(string input, string expected) =>
        Assert.Equal(expected, TranscriptNormalizer.Normalize(input));

    [Theory]
    [InlineData("Это точка невозврата для проекта.")]
    [InlineData("Это отправная точка разговора.")]
    public void Voice_commands_preserve_idiomatic_point_phrases(string input)
    {
        var processor = new VoiceCommandProcessor();
        Assert.Equal(input, processor.Apply(input));
    }

    [Theory]
    [InlineData("тысяча двести", "1200")]
    [InlineData("миллион пятьсот тысяч", "1500000")]
    [InlineData("два миллиона три миллиона", "2000000 3000000")]
    [InlineData("встреча пятого мая", "встреча 5 мая")]
    [InlineData("двадцать третьего февраля", "23 февраля")]
    [InlineData("двадцать первый век", "двадцать первый век")]
    [InlineData("двадцать третья версия", "двадцать третья версия")]
    [InlineData("к двадцать третьей минуте", "к двадцать третьей минуте")]
    [InlineData("миллион раз повторял", "миллион раз повторял")]
    [InlineData("тысяча извинений", "тысяча извинений")]
    [InlineData("в тысячу раз быстрее", "в тысячу раз быстрее")]
    public void Number_normalizer_handles_standalone_scales_genitive_dates_and_ordinals(string input, string expected) =>
        Assert.Equal(expected, RussianNumberNormalizer.Normalize(input));

    [Fact]
    public void Quiet_speech_with_single_mouse_click_is_still_amplified()
    {
        var samples = new float[16_000]; // 1 секунда тихой речи (-32 dBFS)
        var quietAmp = (float)Math.Pow(10, -32.0 / 20.0);
        for (var i = 0; i < samples.Length; i++)
            samples[i] = quietAmp * MathF.Sin(i * 0.2f);
        // Одиночный громкий 1-мс щелчок мыши (-3 dBFS).
        samples[400] = 0.7f;

        var normalized = QuietSpeechNormalizer.Apply(samples);

        Assert.NotSame(samples, normalized);
        // Усиление должно поднять тихую речь, а не остаться отключённым из-за одиночного щелчка.
        var speechSample = Math.Abs(normalized[8000]);
        Assert.True(speechSample > quietAmp * 3f);
    }

    [Theory]
    [InlineData("разверни в яндекс клауд")]
    [InlineData("перенеси в гугл клауд")]
    public void BuiltIn_vocabulary_does_not_turn_cloud_providers_into_Claude(string phrase)
    {
        var result = UserDictionary.BuiltIn.Apply(phrase, EntityProfile.Technology);
        Assert.DoesNotContain("Claude", result, StringComparison.Ordinal);
    }

    [Fact]
    public void Stereo_meter_downmixes_channels_before_treble_filter()
    {
        // Одноканальный XLR-микрофон в стерео-буфере: L = чистый низкий тон 200 Гц, R = 0.
        // Без сведения в моно чередование L/0 порождало паразитный сигнал на частоте Найквиста.
        var format = WaveFormat.CreateIeeeFloatWaveFormat(48_000, 2);
        const int frames = 960; // 20 мс
        var bytes = new byte[frames * 2 * sizeof(float)];
        for (var i = 0; i < frames; i++)
        {
            var sample = 0.25f * MathF.Sin(2 * MathF.PI * 200f * i / 48_000f);
            BitConverter.TryWriteBytes(bytes.AsSpan(i * 8, 4), sample);
            // Правый канал = 0.
        }

        Assert.True(PcmLevelMeter.TryMeasureTimbre(bytes, bytes.Length, format,
            out var rms, out _, out var bass, out _, out var treble));
        Assert.True(rms > 0.05);
        Assert.True(bass > treble * 2.0, $"Низкий тон 200 Гц не должен давать паразитный treble (bass={bass:F4}, treble={treble:F4}).");
    }

    [Fact]
    public void Putty_uses_ShiftInsert_paste_method() =>
        Assert.Equal(PasteMethod.ShiftInsert, PasteTargetPolicy.Resolve("putty").Method);

    [Theory]
    [InlineData("ghostty", PasteMethod.ControlShiftV, false)]
    [InlineData("rio", PasteMethod.ControlShiftV, false)]
    [InlineData("protonpass", PasteMethod.ClipboardOnly, true)]
    [InlineData("bitwarden-desktop", PasteMethod.ClipboardOnly, true)]
    public void Paste_target_policy_covers_modern_terminals_and_password_managers(
        string processName, PasteMethod expectedMethod, bool expectedSensitive)
    {
        var decision = PasteTargetPolicy.Resolve(processName);
        Assert.Equal(expectedMethod, decision.Method);
        Assert.Equal(expectedSensitive, decision.IsSensitive);
    }

    [Theory]
    [InlineData("первая строка с новой строки вторая строка", "первая строка\nвторая строка")]
    [InlineData("первая строка с новой строки, вторая строка", "первая строка\nвторая строка")]
    [InlineData("первая строка перенести строку вторая строка", "первая строка\nвторая строка")]
    [InlineData("слог длинное тире быстрая диктовка", "слог — быстрая диктовка")]
    [InlineData("проверь открыть скобку важный параметр закрыть скобку", "проверь (важный параметр)")]
    [InlineData("проверь открыть скобку, важный параметр закрыть скобку", "проверь (важный параметр)")]
    [InlineData("название открыть кавычки слог закрыть кавычки", "название «слог»")]
    public void Voice_commands_support_safe_inline_structural_phrases(string input, string expected)
    {
        var processor = new VoiceCommandProcessor();
        Assert.Equal(expected, processor.Apply(input));
    }

    [Fact]
    public void Pre_release_silence_shortens_tail_wait_to_drain_without_breaking_active_speech()
    {
        var buffer = new CaptureSessionBuffer(16_000 * 4 * 2, 4, WaveFormat.CreateIeeeFloatWaveFormat(16_000, 1));
        var freq = System.Diagnostics.Stopwatch.Frequency;
        var chunkTicks = (long)(0.020 * freq);
        var silenceBytes = new byte[320 * sizeof(float)];
        var t = 10 * freq;

        // 200 мс речи, затем 240 мс тишины ДО отпускания кнопки.
        buffer.Begin(16_000 * 4, t, TimeSpan.Zero);
        for (var i = 0; i < 10; i++) { t += chunkTicks; buffer.Append(silenceBytes, t, silent: false); }
        for (var i = 0; i < 12; i++) { t += chunkTicks; buffer.Append(silenceBytes, t, silent: true); }
        var release = t;

        // Даже длинная пауза до отпускания не разрешает закончить на 200 мс.
        for (var i = 0; i < 10; i++) { t += chunkTicks; buffer.Append(silenceBytes, t, silent: true); }
        Assert.False(buffer.IsTailComplete(release, AudioCaptureService.ReleaseTailMinimum,
            AudioCaptureService.ReleaseTailSilence, AudioCaptureService.ReleaseTailMaximum));

        // При 220 мс тишины можно закончить раньше обычного минимума в 250 мс.
        t += chunkTicks;
        buffer.Append(silenceBytes, t, silent: true);
        Assert.True(buffer.IsTailComplete(release, AudioCaptureService.ReleaseTailMinimum,
            AudioCaptureService.ReleaseTailSilence, AudioCaptureService.ReleaseTailMaximum));
    }

    [Fact]
    public void Outer_silence_trimmer_keeps_160ms_padding_and_drops_excess_silence()
    {
        // 1 с тишины + 0.5 с речи + 1 с тишины = 2.5 с (40 000 сэмплов)
        var samples = new float[40_000];
        for (var i = 16_000; i < 24_000; i++) samples[i] = 0.2f * MathF.Sin(i * 0.1f);

        var trimmed = GigaAmV4Inference.TrimExcessOuterSilence(samples);

        // Должно остаться ~0,82 с (0,16 с + 0,5 с + 0,16 с).
        Assert.InRange(trimmed.Length, 13_100, 13_140);
        Assert.True(System.Runtime.InteropServices.MemoryMarshal.TryGetArray(trimmed, out var slice));
        Assert.Same(samples, slice.Array);
        Assert.Equal(13_440, slice.Offset);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Outer_silence_trimmer_keeps_very_quiet_audio_at_a_long_chunk_boundary(bool quietAtStart)
    {
        const int sampleRate = 16_000;
        var samples = new float[GigaAmV4Models.MaxChunkSeconds * sampleRate];
        // Обычная громкость в середине отключает подъём для всей записи.
        samples.AsSpan(7 * sampleRate, 6 * sampleRate).Fill(0.1f);
        // Края содержат уровень около −64 дБFS, выше порога нормализации.
        var quietStart = quietAtStart ? 2 * sampleRate : 17 * sampleRate;
        samples.AsSpan(quietStart, sampleRate).Fill(quietAtStart ? -0.0006f : 0.0006f);
        Assert.Same(samples, QuietSpeechNormalizer.Apply(samples));

        var trimmed = GigaAmV4Inference.TrimExcessOuterSilence(samples);

        Assert.True(System.Runtime.InteropServices.MemoryMarshal.TryGetArray(trimmed, out var slice));
        Assert.Same(samples, slice.Array);
        Assert.Equal((quietAtStart ? 2 : 7) * sampleRate - 2_560, slice.Offset);
        Assert.Equal((quietAtStart ? 13 : 18) * sampleRate + 2_560, slice.Offset + slice.Count);
    }

    [Fact]
    public void Indexed_built_in_dictionary_preserves_multiword_and_case_replacements()
    {
        var result = UserDictionary.BuiltIn.Apply("открой вижуал студио код и гитхаб", EntityProfile.Technology);
        Assert.Contains("Visual Studio Code", result, StringComparison.Ordinal);
        Assert.Contains("GitHub", result, StringComparison.Ordinal);
    }

    [Fact]
    public void Session_marker_decodes_utf16_memory_stream_from_win32_clipboard()
    {
        const string expected = "abc123session";
        using var stream = new MemoryStream(Encoding.Unicode.GetBytes(expected + "\0"));
        Assert.Equal(expected, ClipboardService.TryDecodeSessionMarker(stream));
    }

    [Theory]
    [InlineData(2, 2)]
    [InlineData(4, 2)]
    [InlineData(8, 4)]
    [InlineData(16, 6)]
    [InlineData(32, 6)]
    public void GigaAm_v4_default_threads_stay_in_optimal_bounds(int logicalCores, int expected) =>
        Assert.Equal(expected, GigaAmV4Models.GetDefaultThreads(logicalCores));

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(5, 2)]
    [InlineData(6, 4)]
    [InlineData(12, 4)]
    public void Decoder_stays_within_the_acoustic_thread_budget(int encoderThreads, int expected)
    {
        Assert.Equal(expected, GigaAmV4Models.GetDecoderThreads(encoderThreads));
    }

    [Theory]
    [InlineData("открой тайпскрипт конфиг", "Открой TypeScript конфиг.", "открой TypeScript конфиг")]
    [InlineData("запусти кубернетес кластер", "Запусти Kubernetes кластер.", "запусти Kubernetes кластер")]
    [InlineData("подними сервис в докере", "Подними сервис в Docker.", "подними сервис в Docker")]
    [InlineData("открой гит хаб проект", "Открой GitHub проект.", "открой GitHub проект")]
    [InlineData("прошу не надо", "Прошу Nando.", "прошу не надо")]
    [InlineData("это не надо делать", "Это Nenado делать.", "это не надо делать")]
    [InlineData("не надо", "Nenado", "не надо")]
    [InlineData("тут ни разу", "Тут Nirazu.", "тут ни разу")]
    [InlineData("подключи файрбейз базу", "Подключи Firebase базу.", "подключи Firebase базу")]
    [InlineData("привет, тайпскрипт", "Привет, ...TypeScript", "привет, TypeScript")]
    [InlineData("перемести курсор сюда", "Перемести Cursor сюда.", "перемести курсор сюда")]
    [InlineData("пиши на питоне скрипт", "Пиши на Python скрипт.", "пиши на питоне скрипт")]
    [InlineData("я был в опере", "Я был в Opera.", "я был в опере")]
    [InlineData("на ноде ошибка", "На Node ошибка.", "на ноде ошибка")]
    [InlineData("с ламой гуляли", "С Llama гуляли.", "с ламой гуляли")]
    [InlineData("открой /тайпскрипт/папка", "Открой /TypeScript/папка", "открой /тайпскрипт/папка")]
    [InlineData("пиши @докер", "Пиши @Docker", "пиши @докер")]
    [InlineData("тайпскрипт_модуль", "TypeScript_модуль", "тайпскрипт_модуль")]
    [InlineData("открой тайпскрипт", "Открой /TypeScript/config", "открой тайпскрипт")]
    [InlineData("открой гит хаб", "Открой user@GitHub", "открой гит хаб")]
    [InlineData("открой .тайпскрипт", "Открой .TypeScript", "открой .тайпскрипт")]
    [InlineData("докер", "Docker#", "докер")]
    [InlineData("докер", "Docker+", "докер")]
    [InlineData("докер", "Docker.io", "докер")]
    [InlineData("параметр --докер", "Параметр --Docker", "параметр --докер")]
    [InlineData("открой https://example.test?докер", "Открой https://example.test?Docker", "открой https://example.test?докер")]
    [InlineData("urn:докер", "urn:Docker", "urn:докер")]
    [InlineData("https://example.test?(докер)", "https://example.test?(Docker)", "https://example.test?(докер)")]
    [InlineData("докер?x", "Docker?x", "докер?x")]
    [InlineData("проверь «докер»!", "Проверь «Docker»!", "проверь «Docker»!")]
    [InlineData("обычная русская фраза без латиницы", "Обычная русская фраза без латиницы.", "обычная русская фраза без латиницы")]
    public void Acoustic_latin_corroborator_restores_phonetically_matched_latin_and_blocks_homophones(
        string composed, string secondary, string expected) =>
        Assert.Equal(expected, AcousticLatinCorroborator.Apply(composed, secondary));

    [Fact]
    public void Inline_long_dash_eats_trailing_comma_and_short_custom_commands_work()
    {
        var processor = new VoiceCommandProcessor();
        Assert.Equal("слог — быстрая диктовка", processor.Apply("слог длинное тире, быстрая диктовка"));

        var custom = new VoiceCommandProcessor([new VoiceCommand(["ок", "   "], ".")]);
        Assert.Equal("1.", custom.Apply("1 ок"));
    }

    [Fact]
    public void Quiet_speech_normalizer_simd_handles_nan_threshold_and_tail()
    {
        // NaN не должен затирать реальный громкий пик в SIMD-блоке.
        var withNan = new float[16_003];
        for (var i = 0; i < withNan.Length; i++) withNan[i] = 0.5f;
        withNan[8] = float.NaN;
        Assert.Same(withNan, QuietSpeechNormalizer.Apply(withNan));

        // Тихий сигнал с NaN: NaN сохраняется как NaN (без -1f щелчка), остальные масштабируются.
        var quietWithNan = new float[6_405];
        for (var i = 0; i < quietWithNan.Length; i++) quietWithNan[i] = 0.01f;
        quietWithNan[4] = float.NaN;
        var scaled = QuietSpeechNormalizer.Apply(quietWithNan);
        Assert.NotSame(quietWithNan, scaled);
        Assert.True(float.IsNaN(scaled[4]));
        Assert.InRange(scaled[^1], 0.25f, 0.55f);
    }

    [Theory]
    [InlineData("настрой ci/cd пайплайн", true, false)]
    [InlineData("открой vs code", true, false)]
    [InlineData("пошли в кс2 вечером", false, true)]
    [InlineData("кстати бокс это спорт", false, false)]
    public void Entity_profile_bigram_index_respects_word_boundaries_and_special_chars(
        string text, bool expectTech, bool expectGaming)
    {
        var profile = EntityProfilePolicy.Resolve(text, processName: null, isGame: false, technologyRequested: false);
        Assert.Equal(expectTech, profile.HasFlag(EntityProfile.Technology));
        Assert.Equal(expectGaming, profile.HasFlag(EntityProfile.Gaming));
    }

    [Fact]
    public void Arming_and_expansion_widths_rasterize_capsule_chrome_once() => RunSta(() =>
    {
        var border = new PixelPerfectCapsuleBorder
        {
            Background = Brushes.Black,
            BorderBrush = Brushes.DimGray,
            CornerRadius = 24,
            PhysicalStroke = 1,
            Height = 48
        };

        foreach (var width in new double[] { 48, 48, 96, 160, 256 })
        {
            border.Width = width;
            border.Measure(new Size(300, 80));
            border.Arrange(new Rect(0, 0, width, 48));
            var bitmap = new RenderTargetBitmap(260, 52, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(border);
        }

        Assert.Equal(1, border.RasterizationCount);
    });

    [Fact]
    public void Capsule_waveform_keeps_updating_bars_while_peaks_are_falling() => RunSta(() =>
    {
        var waveform = new CapsuleWaveform { Width = 156, Height = 34 };
        waveform.Measure(new Size(156, 34));
        waveform.Arrange(new Rect(0, 0, 156, 34));

        // Громкий импульс поднимает пики.
        for (var i = 0; i < 4; i++)
            waveform.Advance(0.95, 1.0 + i * 0.1, 1d / 60d, reducedMotion: false);
        var bmp1 = new RenderTargetBitmap(156, 34, 96, 96, PixelFormats.Pbgra32);
        bmp1.Render(waveform);
        var peakCenter = waveform.DrawnLevels[CapsuleWaveformProfile.BarCount / 2];

        // Резкий спад: пики ещё падают, но _drawnLevels обязаны обновляться на каждом кадре.
        for (var frame = 0; frame < 12; frame++)
        {
            waveform.Advance(0.05, 1.5 + frame * 0.1, 1d / 60d, reducedMotion: false);
            var bmp = new RenderTargetBitmap(156, 34, 96, 96, PixelFormats.Pbgra32);
            bmp.Render(waveform);
        }

        var settledCenter = waveform.DrawnLevels[CapsuleWaveformProfile.BarCount / 2];
        Assert.True(settledCenter < peakCenter * 0.7,
            $"Столбики не должны замерзать во время падения пиков (peak={peakCenter:F3}, after={settledCenter:F3}).");
    });

    [Fact]
    public async Task Rapid_dictation_inherits_snapshot_only_when_marker_still_active_and_recovers_on_copy_failure()
    {
        var clipboard = new MarkerAwareClipboard();
        var service = new DictationDeliveryService(clipboard, new NoOpInsertion());

        // 1-я диктовка: снимает исходный буфер ("user-1").
        var r1 = await service.DeliverAsync("первая", 0, CancellationToken.None);
        Assert.Equal(DictationDeliveryStatus.Inserted, r1.Status);
        Assert.Equal(1, clipboard.SnapshotCaptures);

        // 2-я диктовка сразу следом, пока в буфере всё ещё наша 1-я диктовка: наследует "user-1".
        clipboard.MarkerStillActive = true;
        var r2 = await service.DeliverAsync("вторая", 0, CancellationToken.None);
        Assert.Equal(DictationDeliveryStatus.Inserted, r2.Status);
        Assert.Equal(1, clipboard.SnapshotCaptures);

        // 3-я диктовка: пользователь успел нажать Ctrl+C (маркер больше не наш) → обязаны снять новый буфер!
        clipboard.MarkerStillActive = false;
        var r3 = await service.DeliverAsync("третья", 0, CancellationToken.None);
        Assert.Equal(DictationDeliveryStatus.Inserted, r3.Status);
        Assert.Equal(2, clipboard.SnapshotCaptures);

        // 4-я диктовка: CopyAsync падает → не должно залипнуть, а 3-я диктовка должна восстановить буфер.
        clipboard.MarkerStillActive = true;
        clipboard.FailNextCopy = true;
        var r4 = await service.DeliverAsync("четвёртая", 0, CancellationToken.None);
        Assert.Equal(DictationDeliveryStatus.ClipboardFailed, r4.Status);

        var restored = await clipboard.WaitForRestoreAsync();
        Assert.Equal("user-2", restored);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task New_phrase_inherits_original_during_a_slow_restore(bool restored)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clipboard = new MarkerAwareClipboard
        {
            MarkerStillActive = true, RestoreEntered = started, Resume = resume, SlowRestoreSucceeds = restored
        };
        var service = new DictationDeliveryService(clipboard, new NoOpInsertion());
        await service.DeliverAsync("первая", 0, CancellationToken.None);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var second = service.DeliverAsync("вторая", 0, CancellationToken.None);
        try { Assert.False(second.IsCompleted); }
        finally { resume.TrySetResult(); }
        Assert.Equal(DictationDeliveryStatus.Inserted, (await second.WaitAsync(TimeSpan.FromSeconds(3))).Status);
        var expectedCaptures = restored ? 2 : 1;
        Assert.Equal($"user-{expectedCaptures}", await clipboard.WaitForRestoreAsync());
        Assert.Equal(expectedCaptures, clipboard.SnapshotCaptures);
    }

    [Fact]
    public async Task User_copy_during_a_retry_supersedes_the_inherited_snapshot()
    {
        var clipboard = new MarkerAwareClipboard { MarkerStillActive = true };
        var service = new DictationDeliveryService(clipboard, new NoOpInsertion());
        var field = new DictationField(FieldAccess.Writable, 17);
        await service.DeliverAsync("тест", 0, CancellationToken.None);
        clipboard.UserCopyOnRetry = true;
        var result = await service.DeliverToFieldAsync("ещё", 0, field, () => true, CancellationToken.None,
            _ => Task.FromResult(field));
        Assert.Equal(DictationDeliveryStatus.Inserted, result.Status);
        Assert.Equal("user-2", await clipboard.WaitForRestoreAsync());
    }

    [Fact]
    public async Task Cancelled_marker_check_does_not_lose_a_previous_restore()
    {
        using var cancel = new CancellationTokenSource();
        var clipboard = new MarkerAwareClipboard { CheckingMarker = cancel.Cancel };
        var service = new DictationDeliveryService(clipboard, new NoOpInsertion());
        await service.DeliverAsync("тест", 0, CancellationToken.None);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.DeliverAsync("отмена", 0, cancel.Token));
        Assert.Equal("user-1", await clipboard.WaitForRestoreAsync());
    }

    private sealed class NoOpInsertion : ITextInsertionService
    {
        public Task InsertAsync(string text, nint targetWindow, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class MarkerAwareClipboard : IRestorableClipboardService
    {
        private readonly TaskCompletionSource<string> _restored = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _captureIndex;
        public int SnapshotCaptures => _captureIndex;
        public bool MarkerStillActive { get; set; }
        public Action? CheckingMarker { get; init; }
        public bool UserCopyOnRetry { get; set; }
        public TaskCompletionSource? RestoreEntered { get; init; }
        public TaskCompletionSource? Resume { get; init; }
        public bool SlowRestoreSucceeds { get; init; }
        public bool FailNextCopy { get; set; }

        public Task<string> WaitForRestoreAsync() => _restored.Task.WaitAsync(TimeSpan.FromSeconds(2));

        public Task CopyAsync(string text, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<bool> IsSnapshotStillActiveAsync(ClipboardSnapshot snapshot, CancellationToken cancellationToken)
        {
            CheckingMarker?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(MarkerStillActive);
        }

        public Task<ClipboardSnapshot> CopyAsync(string text, bool captureSnapshot, CancellationToken cancellationToken)
        {
            if (UserCopyOnRetry)
            {
                UserCopyOnRetry = false;
                MarkerStillActive = false;
                throw new System.Runtime.InteropServices.ExternalException("busy");
            }
            if (FailNextCopy)
            {
                FailNextCopy = false;
                throw new InvalidOperationException("clipboard busy");
            }
            System.Windows.DataObject? data = null;
            if (captureSnapshot)
            {
                var idx = Interlocked.Increment(ref _captureIndex);
                data = new System.Windows.DataObject();
                data.SetData(System.Windows.DataFormats.UnicodeText, $"user-{idx}");
            }
            return Task.FromResult(new ClipboardSnapshot(data, Guid.NewGuid().ToString("N"), text));
        }

        public async Task<bool> TryRestoreAsync(ClipboardSnapshot snapshot, CancellationToken cancellationToken)
        {
            if (RestoreEntered?.TrySetResult() == true)
            {
                await Resume!.Task;
                return SlowRestoreSucceeds;
            }
            var text = snapshot.Data?.GetData(System.Windows.DataFormats.UnicodeText) as string ?? "";
            _restored.TrySetResult(text);
            return true;
        }
    }

    private static void RunSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception exception) { failure = exception; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(10)), "WPF test dispatcher timed out.");
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
