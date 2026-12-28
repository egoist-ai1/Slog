using System.Diagnostics;
using System.Runtime;
using System.Text.RegularExpressions;
using Egoist.Voice.Core;

namespace Egoist.Voice.Services;

/// <summary>Russian lexical recognition followed by audio-derived punctuation, without replacing words.</summary>
public sealed partial class RussianSpeechQualityService : ITranscriptionService, ISampleTranscriptionService
{
    [GeneratedRegex(@"[-+]?[0-9]+(?:[.,:/-][0-9]+)*", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex NumberLiteralRegex();
    private readonly IRecognitionEngine _primary;
    private readonly ITranscriptionEngine? _formatter;
    private readonly SemaphoreSlim _operation = new(1, 1);
    private readonly Func<long> _ticks;
    private long _retryFormattingAfter;
    private volatile bool _formattingReady;
    private volatile bool _formattingParked;
    private volatile bool _primaryReady;
    private volatile bool _disposed;
    private volatile bool _formatSpeechPunctuation = true;
    private volatile bool _useContextualTerms = true;
    internal bool UseContextualTerms
    {
        get => _useContextualTerms;
        set => _useContextualTerms = value;
    }
    private const long FormattingRetryDelayMs = 30_000;

    public bool FormatSpeechPunctuation
    {
        get => _formatSpeechPunctuation;
        set => _formatSpeechPunctuation = value;
    }
    public bool FormattingAvailable => !_disposed && _formattingReady;
    public bool FormattingParked => !_disposed && _formattingParked && FormatSpeechPunctuation && !_formattingReady;
    public bool PrimaryAvailable => !_disposed && _primaryReady;
    public bool CanUnloadFormatter => _formatter is IReleasableTranscriptionEngine;
    internal bool SupportsLivePreview => _primary is TinyAsrEngine;
    // TinyASR сам делит поток с учётом границ слов, пауз и контекста предыдущей фразы.
    private int MaxChunkSeconds => _primary is TinyAsrEngine ? 60 :
        _formatter is null ? GigaAmV4Models.MaxChunkSeconds : GigaAmAudioChunker.DefaultMaxSeconds;

    internal ITinyAsrSession? OpenLiveSession() =>
        PrimaryAvailable && _primary is TinyAsrEngine tiny ? tiny.OpenLiveSession(UseContextualTerms) : null;

    internal void SetTinyVocabulary(DictationSettings settings)
    {
        if (_primary is TinyAsrEngine tiny) tiny.SetVocabulary(settings);
    }

    internal void ReplaceTinyVocabulary(TinyVocabulary snapshot)
    {
        if (UseContextualTerms && _primary is TinyAsrEngine tiny) tiny.ReplaceVocabulary(snapshot);
    }

    internal async Task<string?> TryPreviewAsync(float[] samples, CancellationToken cancellationToken)
    {
        if (!PrimaryAvailable || !await _operation.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            return null;
        try
        {
            if (_disposed) return null;
            var speech = AudioCaptureService.Analyze(samples, preRollSamples: 0);
            if (!speech.HasSpeech) return null;
            var text = await DecodeChunkAsync(QuietSpeechNormalizer.Apply(samples),
                FormatSpeechPunctuation, cancellationToken, isPreview: true).ConfigureAwait(false);
            var preview = text.Trim();
            return preview.Length == 0 ? preview : char.ToUpperInvariant(preview[0]) + preview[1..];
        }
        finally
        {
            _operation.Release();
        }
    }

    public RussianSpeechQualityService(IModelManager manager)
        : this(new GigaAmTranscriptionService(manager, inferenceThreads: 4),
            GigaAmTranscriptionService.CreateFormattingEngine(manager, 4))
    {
    }

    internal RussianSpeechQualityService(TinyAsrEngine engine)
    {
        _primary = engine;
        _ticks = () => Environment.TickCount64;
    }

    internal RussianSpeechQualityService(IRussianDualHeadEngine engine)
    {
        _primary = engine;
        _ticks = () => Environment.TickCount64;
    }

    internal RussianSpeechQualityService(
        ITranscriptionEngine primary, ITranscriptionEngine formatter, Func<long>? ticks = null)
    {
        if (primary is not ISampleTranscriptionService || formatter is not ISampleTranscriptionService)
            throw new ArgumentException("Both Russian engines must support memory transcription.");
        _primary = primary;
        _formatter = formatter;
        _ticks = ticks ?? (() => Environment.TickCount64);
    }

    public async Task WarmUpAsync(IProgress<ModelProgress>? progress, CancellationToken cancellationToken)
    {
        await _operation.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await WarmUpCoreAsync(progress, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _operation.Release();
        }
    }

    private async Task WarmUpCoreAsync(IProgress<ModelProgress>? progress, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_formatter is null)
        {
            await _primary.WarmUpAsync(progress, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
            _primaryReady = true;
            _formattingReady = true;
            return;
        }
        // Both models load at once: they use separate native contexts and the formatter's own
        // failures are absorbed by EnsureFormattingAsync, so the primary result is never delayed
        // by, or lost to, the formatter.
        var formatterWarmup = FormatSpeechPunctuation
            ? EnsureFormattingAsync(progress, cancellationToken)
            : Task.CompletedTask;
        try
        {
            await _primary.WarmUpAsync(progress, cancellationToken).ConfigureAwait(false);
            ObjectDisposedException.ThrowIf(_disposed, this);
            _primaryReady = true;
        }
        catch
        {
            await ObserveAsync(formatterWarmup).ConfigureAwait(false);
            throw;
        }
        await formatterWarmup.ConfigureAwait(false);
        if (!FormatSpeechPunctuation && _formattingReady && _formatter is IReleasableTranscriptionEngine formatter)
        {
            _formattingReady = false;
            _formattingParked = false;
            await Task.Run(() =>
            {
                formatter.ReleaseUnusedRecognizer();
                CompactLargeObjectHeap();
            }).ConfigureAwait(false);
        }
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    public async Task<bool> UnloadFormatterIfIdleAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed || !_formattingReady || _formatter is not IReleasableTranscriptionEngine formatter)
        {
            return false;
        }
        if (!await _operation.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }
        try
        {
            if (_disposed || !_formattingReady)
            {
                return false;
            }
            _formattingReady = false;
            _formattingParked = true;
            await Task.Run(formatter.ReleaseUnusedRecognizer).ConfigureAwait(false);
            CompactLargeObjectHeap();
            AppLog.Write("Russian formatter unloaded on idle to save memory");
            return true;
        }
        finally
        {
            _operation.Release();
        }
    }

    internal static void CompactLargeObjectHeap()
    {
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Optimized, blocking: false, compacting: true);
    }

    private async Task EnsureFormattingAsync(IProgress<ModelProgress>? progress, CancellationToken cancellationToken)
    {
        if (_formattingReady || _ticks() < Volatile.Read(ref _retryFormattingAfter))
            return;
        try
        {
            progress?.Report(new ModelProgress("Готовлю оформление речи", null));
            await _formatter!.WarmUpAsync(null, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            _formattingReady = true;
            _formattingParked = false;
        }
        catch (Exception exception) when (exception is not OperationCanceledException && !_disposed)
        {
            _formattingReady = false;
            _formattingParked = false;
            Volatile.Write(ref _retryFormattingAfter, _ticks() + FormattingRetryDelayMs);
            AppLog.Write("Audio punctuation unavailable; preserving the primary transcript", exception);
        }
    }

    public Task<TranscriptionResult> TranscribeSamplesAsync(
        float[] samples, int sampleRate, CancellationToken cancellationToken) =>
        TranscribeSamplesAsync(samples, sampleRate, cancellationToken, null);

    internal async Task<TranscriptionResult> TranscribeSamplesAsync(
        float[] samples, int sampleRate, CancellationToken cancellationToken, PreparedDecode? prepared)
    {
        if (sampleRate != 16_000)
            throw new ArgumentException("Ожидается 16000 Гц.", nameof(sampleRate));
        ArgumentNullException.ThrowIfNull(samples);
        var elapsed = Stopwatch.StartNew();
        await _operation.WaitAsync(cancellationToken).ConfigureAwait(false);
        var queueMs = elapsed.Elapsed.TotalMilliseconds;
        try
        {
            var warmStart = elapsed.Elapsed;
            await WarmUpCoreAsync(null, cancellationToken).ConfigureAwait(false);
            var warmMs = (elapsed.Elapsed - warmStart).TotalMilliseconds;
            ObjectDisposedException.ThrowIf(_disposed, this);
            // Even a fully warm engine must not do long-audio chunk planning on the WPF dispatcher.
            var planStart = elapsed.Elapsed;
            var chunks = await Task.Run(() => GigaAmAudioChunker.Split(QuietSpeechNormalizer.Apply(samples), sampleRate, MaxChunkSeconds), cancellationToken)
                .ConfigureAwait(false);
            var planMs = (elapsed.Elapsed - planStart).TotalMilliseconds;
            var decoded = new List<DecodedAudioChunk>(chunks.Count);
            var format = FormatSpeechPunctuation;
            // Диагностика медленного распознавания: только замеры, поведение не меняется.
            var timings = new DecodeTimings();
            var before = RecognitionDiagnostics.Capture();
            foreach (var chunk in chunks)
            {
                var text = await DecodeChunkAsync(chunk.Samples, format, cancellationToken, timings,
                        prepared: chunks.Count == 1 ? prepared : null)
                    .ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(text))
                    decoded.Add(chunk.WithText(text));
            }
            var after = RecognitionDiagnostics.Capture();
            WriteBreakdown(samples.Length / (double)sampleRate, chunks.Count, queueMs, warmMs, planMs, timings, before, after);
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
            return CreateResult(TranscriptChunkJoiner.Join(decoded), elapsed.Elapsed, format);
        }
        finally
        {
            _operation.Release();
        }
    }

    public async Task<TranscriptionResult> TranscribeAsync(
        string audioPath, IProgress<ModelProgress>? progress, CancellationToken cancellationToken)
    {
        var elapsed = Stopwatch.StartNew();
        await _operation.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await WarmUpCoreAsync(progress, cancellationToken).ConfigureAwait(false);
            ObjectDisposedException.ThrowIf(_disposed, this);
            var format = FormatSpeechPunctuation;
            var text = await Task.Run(async () =>
            {
                var decoded = new List<DecodedAudioChunk>();
                // A dual-head decode owns the slice until its awaited call finishes.
                // Independent legacy engines can have different completion lifetimes.
                var chunks = _primary is IRussianDualHeadEngine or TinyAsrEngine
                    ? AudioSampleReader.ReadBorrowedChunks(audioPath, cancellationToken, MaxChunkSeconds)
                    : AudioSampleReader.ReadChunks(audioPath, cancellationToken, MaxChunkSeconds);
                foreach (var chunk in chunks)
                {
                    progress?.Report(new ModelProgress("Распознаю и оформляю", null));
                    var value = await DecodeChunkAsync(QuietSpeechNormalizer.ApplyToChunk(chunk.Samples), format, cancellationToken)
                        .ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(value))
                        decoded.Add(chunk.WithText(value));
                }
                return TranscriptChunkJoiner.Join(decoded);
            }, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
            return CreateResult(text, elapsed.Elapsed, format);
        }
        finally
        {
            _operation.Release();
        }
    }

    /// <summary>Накопитель времени основного движка и добавки форматтера по кускам одной записи.</summary>
    private sealed class DecodeTimings
    {
        internal double PrimaryMs;
        internal double FormatterExtraMs;
    }

    private static void WriteBreakdown(
        double audioSeconds, int chunks, double queueMs, double warmMs, double planMs, DecodeTimings timings,
        RecognitionDiagnostics.Snapshot before, RecognitionDiagnostics.Snapshot after)
    {
        try
        {
            var decodeMs = Stopwatch.GetElapsedTime(before.Timestamp, after.Timestamp).TotalMilliseconds;
            AppLog.Write(RecognitionDiagnostics.Format(new RecognitionBreakdown(
                audioSeconds, chunks, queueMs, warmMs, planMs, decodeMs, timings.PrimaryMs, timings.FormatterExtraMs,
                after.ProcessCpuMs - before.ProcessCpuMs,
                RecognitionDiagnostics.SystemBusyPercent(before, after),
                after.PageFaults - before.PageFaults,
                after.WorkingSetMb,
                after.GcPauseMs - before.GcPauseMs)));
        }
        catch
        {
            // Диагностика не должна ломать распознавание.
        }
    }

    private async Task<string> DecodeChunkAsync(
        ReadOnlyMemory<float> audio, bool format, CancellationToken cancellationToken, DecodeTimings? timings = null,
        bool isPreview = false, PreparedDecode? prepared = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var chunkStart = Stopwatch.GetTimestamp();
        if (_primary is TinyAsrEngine tiny)
        {
            var result = await tiny.DecodeAsync(audio, format, UseContextualTerms, cancellationToken).ConfigureAwait(false);
            if (timings is not null) timings.PrimaryMs += Stopwatch.GetElapsedTime(chunkStart).TotalMilliseconds;
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
            return result;
        }
        if (_primary is IRussianDualHeadEngine dualHead)
        {
            var terms = UseContextualTerms;
            var reuse = prepared?.Matches(audio, format, terms) == true;
            if (prepared is not null)
                AppLog.Write(FormattableString.Invariant(
                    $"Tail decode: reused={reuse} primary={prepared.InferenceMs:0.0}ms cpu={prepared.CpuMs:0.0}ms"));
            var result = reuse
                ? prepared!.Result
                : await dualHead.DecodeAsync(audio, format, terms, cancellationToken).ConfigureAwait(false);
            if (timings is not null) timings.PrimaryMs += Stopwatch.GetElapsedTime(chunkStart).TotalMilliseconds;
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
            var raw = result.Raw;
            if (format && terms)
            {
                raw = SpokenSqlEnding.Reconcile(raw, result.Formatted, audio);
                raw = ContextualTerms.ConfirmClusterObject(raw, result.Formatted);
                raw = ContextualTerms.ConfirmSteam(raw, result.Formatted);
            }
            return FormatDualHead(raw, result.Formatted, format, terms);
        }
        // The formatter decodes the same samples concurrently with the primary engine: each engine
        // serializes on its own decode lock, so only wall-clock time changes, not the result.
        var samples = GigaAmTranscriptionService.GetEngineSamples(audio);
        var primaryTask = ((ISampleTranscriptionService)_primary)
            .TranscribeSamplesAsync(samples, 16_000, cancellationToken);
        var formatterTask = format && _formattingReady
            ? ((ISampleTranscriptionService)_formatter!).TranscribeSamplesAsync(samples, 16_000, cancellationToken)
            : null;
        TranscriptionResult primary;
        try
        {
            primary = await primaryTask.ConfigureAwait(false);
            if (timings is not null) timings.PrimaryMs += Stopwatch.GetElapsedTime(chunkStart).TotalMilliseconds;
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
        }
        catch
        {
            if (formatterTask is not null) await ObserveAsync(formatterTask).ConfigureAwait(false);
            throw;
        }
        if (formatterTask is null) return primary.Text;
        if (string.IsNullOrWhiteSpace(primary.Text))
        {
            await ObserveAsync(formatterTask).ConfigureAwait(false);
            return primary.Text;
        }
        try
        {
            var formatterWaitStart = Stopwatch.GetTimestamp();
            var secondary = await formatterTask.ConfigureAwait(false);
            if (timings is not null) timings.FormatterExtraMs += Stopwatch.GetElapsedTime(formatterWaitStart).TotalMilliseconds;
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
            var composed = AudioTranscriptComposer.Compose(primary.Text, secondary.Text);
            return AudioConfirmedNameFormatter.Apply(composed, secondary.Text);
        }
        catch (Exception exception) when (exception is not OperationCanceledException && !_disposed)
        {
            // Ошибка короткого окна не должна отключать оформление итоговой записи.
            if (!isPreview)
            {
                _formattingReady = false;
                _formattingParked = false;
                Volatile.Write(ref _retryFormattingAfter, _ticks() + FormattingRetryDelayMs);
                AppLog.Write("Audio punctuation failed; preserving the primary transcript", exception);
            }
            return primary.Text;
        }
    }

    // Initialize name lookup, normalization, and common formatting paths outside the first take.
    // Fixed text only. No microphone access, user dictionary, history, extra inference or timers.
    internal static void PrepareTextProcessing()
    {
        var text = FormatDualHead("проверь проект на гитхабе", "Проверь проект на GitHub.", format: true);
        var processor = new TranscriptPostProcessor(options: DictationSettings.Default.ToPostProcessingOptions());
        _ = processor.Process(text);
        _ = processor.Process("Проверь изменения, затем открой проект.");
    }

    private static string FormatDualHead(string raw, string formatted, bool format, bool useContextualTerms = true)
    {
        var rawWithDigits = RussianNumberNormalizer.Normalize(raw);
        if (!format || string.IsNullOrWhiteSpace(formatted)) return rawWithDigits;
        if (string.IsNullOrWhiteSpace(raw)) return RussianNumberNormalizer.Normalize(formatted);

        // Слова берём из дословной головы. Из второй берём знаки, подтверждённые имена и
        // фонетически подтверждённую латиницу (только когда обе головы услышали одно и то же слово).
        var composed = AudioTranscriptComposer.Compose(raw, formatted);
        if (useContextualTerms) composed = ContextualTerms.ConfirmServerName(composed, formatted);
        if (composed == formatted && rawWithDigits == raw && !NumberLiteralRegex().IsMatch(formatted) &&
            !formatted.AsSpan().ContainsAnyInRange('a', 'z') && !formatted.AsSpan().ContainsAnyInRange('A', 'Z'))
            return formatted;
        var named = AudioConfirmedNameFormatter.Apply(composed, formatted);
        var corroborated = AcousticLatinCorroborator.Apply(named, formatted);
        var composedWithDigits = RussianNumberNormalizer.Normalize(corroborated);
        if (SameNumberLiterals(rawWithDigits, composedWithDigits)) return composedWithDigits;

        // Запятая внутри числительного может помешать нормализации. Проверяем и границы, и значение.
        var formattedWithDigits = RussianNumberNormalizer.Normalize(formatted);
        return SameNumberLiterals(rawWithDigits, formattedWithDigits) && SameWords(rawWithDigits, formattedWithDigits)
            ? formattedWithDigits : rawWithDigits;
    }

    // Совпадения чисел недостаточно: в оформленной версии может пропасть «не».
    // Разрешаем сокращение единицы измерения только непосредственно за числом.
    private static bool SameWords(string raw, string formatted)
    {
        var left = raw.AsSpan();
        var right = formatted.AsSpan();
        var afterNumber = false;
        while (true)
        {
            var word = NextWord(ref left);
            var candidate = NextWord(ref right);
            if (word.IsEmpty || candidate.IsEmpty) return word.IsEmpty && candidate.IsEmpty;
            if (!word.SequenceEqual(candidate) &&
                !(word[0] is >= 'А' and <= 'я' or 'ё' or 'Ё' &&
                  char.ToUpperInvariant(word[0]) == candidate[0] && word[1..].SequenceEqual(candidate[1..])) &&
                !(afterNumber && candidate is "км" && word is "километр" or "километра" or "километров"))
                return false;
            afterNumber = char.IsDigit(word[^1]);
        }

        static ReadOnlySpan<char> NextWord(ref ReadOnlySpan<char> text)
        {
            const string separators = " \t\r\n,.;:!?…";
            text = text.TrimStart(separators);
            var end = text.IndexOfAny(separators);
            if (end < 0) end = text.Length;
            var word = text[..end];
            text = text[end..];
            return word;
        }
    }

    private static bool SameNumberLiterals(string expected, string candidate)
    {
        var regex = NumberLiteralRegex();
        var left = regex.EnumerateMatches(expected.AsSpan());
        var right = regex.EnumerateMatches(candidate.AsSpan());
        while (left.MoveNext())
        {
            if (!right.MoveNext() || !expected.AsSpan(left.Current.Index, left.Current.Length)
                    .SequenceEqual(candidate.AsSpan(right.Current.Index, right.Current.Length)))
                return false;
        }
        return !right.MoveNext();
    }

    /// <summary>Waits for a result that will not be used so its exception is never left unobserved.</summary>
    private static async Task ObserveAsync(Task task)
    {
        try { await task.ConfigureAwait(false); }
        catch { }
    }

    private TranscriptionResult CreateResult(string text, TimeSpan elapsed, bool format) =>
        new(text, elapsed)
        {
            AudioFormatting = !format ? AudioFormattingStatus.NotRequested :
                _formattingReady ? AudioFormattingStatus.Completed : AudioFormattingStatus.Unavailable
        };

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _formattingReady = false;
        _primaryReady = false;
        // Each engine guards its own native context against an in-flight decode and warm-up.
        _primary.Dispose();
        _formatter?.Dispose();
        // Waiters may still release this semaphore after cancellation during native decoding.
        // It has no native wait handle, so leave it alive until the service is collected.
    }
}
