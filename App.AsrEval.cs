using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Egoist.Voice.Core;
using Egoist.Voice.Services;

namespace Egoist.Voice;

/// <summary>
/// Лёгкий стенд сравнения конфигураций GigaAM: <c>--asr-eval &lt;каталог корпуса&gt; &lt;out.json&gt;</c>.
/// EGOIST_EVAL_POSTPROCESSING выбирает legacy (совместимый словарь), verbatim (настройки продукта
/// по умолчанию) или dictionary (словарь и команды). EGOIST_EVAL_OUTPUT=aggregate сохраняет только
/// счётчики качества и задержек. По умолчанию результат совместим с scripts/eval-asr.py:
/// { id: { h, ms, plain } }. Тексты в AppLog не попадают.
/// </summary>
public partial class App
{
    private static readonly JsonSerializerOptions AsrEvalJson = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private async Task RunAsrEvalAsync(string corpusDirectory, string outputPath)
    {
        var aggregateOnly = string.Equals(
            Environment.GetEnvironmentVariable("EGOIST_EVAL_OUTPUT")?.Trim(),
            "aggregate", StringComparison.OrdinalIgnoreCase);
        try
        {
            using var sensitiveLogScope = AppLog.SuppressSensitiveData();
            corpusDirectory = Path.GetFullPath(corpusDirectory);

            static string? Env(string name) =>
                Environment.GetEnvironmentVariable("EGOIST_EVAL_" + name) is { Length: > 0 } value ? value.Trim() : null;

            var gainDb = Env("GAIN_DB") is { } gain ? double.Parse(gain, CultureInfo.InvariantCulture) : 0d;
            double? normalizeTarget = Env("NORMALIZE_PEAK_DB") is { } np ? double.Parse(np, CultureInfo.InvariantCulture) : null;
            var normalizeMaxGainDb = Env("NORMALIZE_MAX_GAIN_DB") is { } ng ? double.Parse(ng, CultureInfo.InvariantCulture) : 30d;
            var normalizeOnlyBelowDb = Env("NORMALIZE_ONLY_BELOW_DB") is { } nb ? double.Parse(nb, CultureInfo.InvariantCulture) : 0d;
            var tailMs =Env("TAIL_MS") is { } tail ? int.Parse(tail, CultureInfo.InvariantCulture) : 0;
            var threads = Math.Clamp(Env("THREADS") is { } t ? int.Parse(t, CultureInfo.InvariantCulture) : 4, 1, 12);
            var plainOnly = Env("PLAIN_ONLY") is "1" or "true";
            var encoder = (Env("ENCODER") ?? "int8").ToLowerInvariant();
            var decoding = (Env("DECODING") ?? "greedy").ToLowerInvariant();
            var output = (Env("OUTPUT") ?? "transcripts").ToLowerInvariant();
            var postProcessing = (Env("POSTPROCESSING") ?? "legacy").ToLowerInvariant();
            if (encoder is not ("int8" or "fp32")) throw new ArgumentException("EGOIST_EVAL_ENCODER: int8|fp32");
            if (decoding is not ("greedy" or "beam4")) throw new ArgumentException("EGOIST_EVAL_DECODING: greedy|beam4");
            if (output is not ("transcripts" or "aggregate")) throw new ArgumentException("EGOIST_EVAL_OUTPUT: transcripts|aggregate");
            var profile = (Env("PROFILE") ?? "v3").ToLowerInvariant();
            if (profile is not ("v3" or "v4"))
                throw new ArgumentException("EGOIST_EVAL_PROFILE: v3|v4");
            if (profile == "v4" && (encoder != "int8" || decoding != "greedy"))
                throw new ArgumentException("Для GigaAM v4 доступны INT8 и greedy.");
            var postProcessor = CreateAsrEvalPostProcessor(postProcessing, !plainOnly);

            var modelsRoot = Environment.GetEnvironmentVariable("EGOIST_VOICE_MODELS_ROOT") is { Length: > 0 } fromEnv
                ? Path.GetFullPath(fromEnv)
                : FindUpwards(@"artifacts\models")
                    ?? throw new DirectoryNotFoundException("Models root not found; set EGOIST_VOICE_MODELS_ROOT.");
            Environment.SetEnvironmentVariable("EGOIST_VOICE_MODELS_ROOT", modelsRoot);

            string? encoderOverride = null;
            if (encoder == "fp32")
            {
                encoderOverride = FindUpwards(@"artifacts\models\fp32\gigaam_v3_rnnt_encoder.onnx")
                    ?? throw new FileNotFoundException("fp32 encoder not found.");
            }

            var references = LoadAsrEvalReferences(Path.Combine(corpusDirectory, "reference.jsonl"), aggregateOnly);
            if (aggregateOnly && (references.Count == 0 || references.Any(entry => string.IsNullOrWhiteSpace(entry.Text))))
                throw new InvalidDataException("Aggregate evaluation requires a non-empty, labeled corpus.");

            using var manager = new ModelManager(
                profile == "v4" ? GigaAmV4Models.Create() : ModelCatalog.CreateRussianQualityModels(),
                modelsRoot, allowDownload: false);
            ITranscriptionEngine primary = profile == "v4"
                ? new GigaAmV4TranscriptionService(manager, threads)
                : new GigaAmTranscriptionService(manager, inferenceThreads: threads)
                {
                    EncoderPathOverride = encoderOverride,
                    DecodingMethodOverride = decoding == "beam4" ? "modified_beam_search" : null
                };
            using var service = primary is IRussianDualHeadEngine dualHead
                ? new RussianSpeechQualityService(dualHead)
                : new RussianSpeechQualityService(primary, GigaAmTranscriptionService.CreateFormattingEngine(manager, 4));
            service.FormatSpeechPunctuation = !plainOnly;
            service.UseContextualTerms = postProcessor.Options.ContextualTerms;
            var warmUpStarted = Stopwatch.GetTimestamp();
            await service.WarmUpAsync(null, CancellationToken.None);
            var modelWarmUpMs = Stopwatch.GetElapsedTime(warmUpStarted).TotalMilliseconds;
            var gainFactor = Math.Pow(10, gainDb / 20d);
            var results = new SortedDictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);
            var aggregate = new AsrEvalAggregate();
            var groups = new SortedDictionary<string, AsrEvalAggregate>(StringComparer.Ordinal);
            foreach (var entry in references)
            {
                var samples = await Task.Run(() => AudioSampleReader.ReadMono16Khz(Path.Combine(corpusDirectory, entry.Audio)));
                if (gainDb != 0)
                {
                    for (var i = 0; i < samples.Length; i++)
                        samples[i] = Math.Clamp((float)(samples[i] * gainFactor), -1f, 1f);
                }
                if (normalizeTarget is { } target)
                {
                    // Статическая пиковая нормализация записи целиком (одно усиление на всё аудио).
                    var peak = 0f;
                    foreach (var sample in samples) peak = Math.Max(peak, Math.Abs(sample));
                    if (peak > 1e-6f)
                    {
                        var peakDb = 20d * Math.Log10(peak);
                        if (normalizeOnlyBelowDb == 0 || peakDb < normalizeOnlyBelowDb)
                        {
                            var appliedDb = Math.Min(target - peakDb, normalizeMaxGainDb);
                            var factor = Math.Pow(10, appliedDb / 20d);
                            for (var i = 0; i < samples.Length; i++)
                                samples[i] = Math.Clamp((float)(samples[i] * factor), -1f, 1f);
                        }
                    }
                }
                if (tailMs > 0)
                {
                    var padded = new float[samples.Length + tailMs * 16];
                    samples.CopyTo(padded, 0);
                    samples = padded;
                }

                var started = Stopwatch.GetTimestamp();
                var result = await service.TranscribeSamplesAsync(samples, 16_000, CancellationToken.None);
                var elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;

                var entityProfile = EntityProfilePolicy.Resolve(
                    result.Text, processName: null, isGame: false, technologyRequested: false);
                var text = postProcessor.Process(result.Text, entityProfile);
                var pipelineMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;

                string plain;
                if (plainOnly)
                {
                    plain = result.Text;
                }
                else
                {
                    // Чистый RNNT без оформления — отдельным вызовом, в ms не входит.
                    // В агрегатном режиме повторяем усиление производственного конвейера.
                    var primarySamples = aggregateOnly ? QuietSpeechNormalizer.Apply(samples) : samples;
                    plain = (await ((ISampleTranscriptionService)primary)
                        .TranscribeSamplesAsync(primarySamples, 16_000, CancellationToken.None)).Text;
                }

                if (aggregateOnly)
                {
                    var formattingUnavailable = result.AudioFormatting == AudioFormattingStatus.Unavailable;
                    aggregate.Add(entry.Text!, plain, result.Text, text, elapsedMs, pipelineMs, formattingUnavailable);
                    // Ключи групп взяты из фиксированного профиля, имена файлов и идентификаторы не выходят в отчёт.
                    var category = entry.Audio.Split('/', '\\')[0].ToLowerInvariant();
                    if (category is "ru-clean" or "ru-commands" or "ru-en-mixed" or "ru-fast" or "ru-numbers"
                        or "ru-noisy" or "ru-longform" or "ru-quiet-phonetics" or "boundary-start" or "boundary-end")
                    {
                        if (!groups.TryGetValue(category, out var group))
                            groups.Add(category, group = new AsrEvalAggregate());
                        group.Add(entry.Text!, plain, result.Text, text, elapsedMs, pipelineMs, formattingUnavailable);
                    }
                    continue;
                }

                results[entry.Id] = new Dictionary<string, object>
                {
                    ["h"] = text,
                    ["ms"] = Math.Round(elapsedMs, 1),
                    ["plain"] = plain
                };
            }

            var directory = Path.GetDirectoryName(Path.GetFullPath(outputPath));
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            var report = aggregateOnly
                ? JsonSerializer.Serialize(new
                {
                    schema = "slog.asr-eval.aggregate/v1",
                    modelWarmUpMs,
                    localEncoder = primary is GigaAmV4TranscriptionService { UsesLocalEncoder: true },
                    attentionGraph = primary is GigaAmV4TranscriptionService { UsesAttentionGraph: true },
                    scorer = "RecognitionScorer/v1",
                    scoring = ScoringOptions.Default,
                    settings = new
                    {
                        postProcessing,
                        options = postProcessor.Options,
                        formatSpeechPunctuation = !plainOnly,
                        encoder,
                        decoding,
                        primaryThreads = threads,
                        formattingThreads = profile == "v3" ? 4 : (int?)null,
                        profile,
                        gainDb,
                        normalizeTarget,
                        normalizeMaxGainDb,
                        normalizeOnlyBelowDb,
                        tailMs
                    },
                    summary = aggregate.Summary(),
                    groups = groups.ToDictionary(group => group.Key, group => group.Value.Summary())
                }, AsrEvalJson)
                : JsonSerializer.Serialize(results, AsrEvalJson);
            File.WriteAllText(outputPath, report, new UTF8Encoding(false));
            Environment.ExitCode = 0;
        }
        catch (Exception exception)
        {
            Environment.ExitCode = 1;
            // Ошибки парсера/ASR могут содержать путь или входной текст. Агрегатный режим
            // публикует только класс отказа, включая отдельный файл ошибки.
            var error = aggregateOnly
                ? $"asr-eval failed: {exception.GetType().Name}"
                : $"asr-eval failed: {exception.GetType().Name}: {exception.Message}";
            Console.Error.WriteLine(error);
            try
            {
                File.WriteAllText(outputPath + ".error.txt", aggregateOnly ? error : exception.ToString(), new UTF8Encoding(false));
            }
            catch
            {
                // Код возврата остаётся источником истины.
            }
        }
        finally
        {
            RequestShutdown();
        }
    }

    internal static TranscriptPostProcessor CreateAsrEvalPostProcessor(string mode, bool punctuation = true)
    {
        var options = mode switch
        {
            "legacy" => PostProcessingOptions.Default,
            "verbatim" => DictationSettings.Default.ToPostProcessingOptions(),
            "dictionary" => (DictationSettings.Default with { PreserveSpokenWords = false }).ToPostProcessingOptions(),
            _ => throw new ArgumentException("EGOIST_EVAL_POSTPROCESSING: legacy|verbatim|dictionary")
        };
        if (!punctuation) options = options with { StructureDictation = false };
        return new TranscriptPostProcessor(new Lazy<UserDictionary>(() => UserDictionary.BuiltIn), options);
    }

    private sealed record AsrEvalReference(string Id, string Audio, string? Text);

    private static List<AsrEvalReference> LoadAsrEvalReferences(string path, bool requireLabels)
    {
        var list = new List<AsrEvalReference>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in File.ReadLines(path, Encoding.UTF8))
        {
            var line = raw.TrimStart('﻿').Trim();
            if (!line.StartsWith('{')) continue;
            if (!requireLabels && !line.Contains("\"id\"", StringComparison.Ordinal)) continue;
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.TryGetProperty("kind", out var kind) && kind.GetString() == "corpus-reference") continue;
            if (!root.TryGetProperty("id", out var id) || !root.TryGetProperty("audio", out var audio))
            {
                if (requireLabels) throw new InvalidDataException("Aggregate evaluation requires id, audio and text for every entry.");
                continue;
            }
            var entryId = id.GetString();
            var entryAudio = audio.GetString();
            if (string.IsNullOrWhiteSpace(entryId) || string.IsNullOrWhiteSpace(entryAudio) || !ids.Add(entryId))
                throw new InvalidDataException("Invalid or duplicate evaluation entry.");
            var text = root.TryGetProperty("text", out var reference) ? reference.GetString() : null;
            list.Add(new AsrEvalReference(entryId, entryAudio, text));
        }
        return list;
    }

    internal sealed class AsrEvalAggregate
    {
        private RecognitionScore _plain = RecognitionScore.Empty;
        private RecognitionScore _recognized = RecognitionScore.Empty;
        private RecognitionScore _final = RecognitionScore.Empty;
        private RecognitionScore _finalNormalized = RecognitionScore.Empty;
        private readonly List<TimeSpan> _decodeLatencies = [];
        private readonly List<TimeSpan> _pipelineLatencies = [];
        private readonly List<TimeSpan> _textLatencies = [];
        private int _formattingUnavailable;
        private int _numericClips;
        private int _sameNumericGroups;
        private int _sameValuesWrittenAsDigits;
        private int _sameRawNumericGroups;
        private int _sameWrittenDigitsIgnoringSpaces;

        internal void Add(string reference, string plain, string recognized, string final,
            double decodeMs, double pipelineMs, bool formattingUnavailable)
        {
            _plain = _plain.Add(RecognitionScorer.Score(reference, plain));
            _recognized = _recognized.Add(RecognitionScorer.Score(reference, recognized));
            _final = _final.Add(RecognitionScorer.Score(reference, final));
            _finalNormalized = _finalNormalized.Add(RecognitionScorer.Score(
                RussianNumberNormalizer.Normalize(reference),
                RussianNumberNormalizer.Normalize(final)));
            _decodeLatencies.Add(TimeSpan.FromMilliseconds(decodeMs));
            _pipelineLatencies.Add(TimeSpan.FromMilliseconds(pipelineMs));
            // Decode includes dual-head reconciliation and digits. The paired difference measures
            // only entity resolution and TranscriptPostProcessor after TranscribeSamplesAsync.
            _textLatencies.Add(TimeSpan.FromMilliseconds(Math.Max(0, pipelineMs - decodeMs)));
            if (formattingUnavailable) _formattingUnavailable++;

            var expectedNumbers = DigitGroups(RussianNumberNormalizer.Normalize(reference));
            if (expectedNumbers.Length > 0)
            {
                _numericClips++;
                if (expectedNumbers.SequenceEqual(DigitGroups(RussianNumberNormalizer.Normalize(final))))
                    _sameNumericGroups++;
                var finalDigits = DigitGroups(final);
                if (expectedNumbers.SequenceEqual(finalDigits))
                    _sameValuesWrittenAsDigits++;
                if (expectedNumbers.SequenceEqual(DigitGroups(RussianNumberNormalizer.Normalize(plain))))
                    _sameRawNumericGroups++;
                if (string.Concat(expectedNumbers) == string.Concat(finalDigits))
                    _sameWrittenDigitsIgnoringSpaces++;
            }
        }

        private static string[] DigitGroups(string text) =>
            System.Text.RegularExpressions.Regex.Matches(text, "[0-9]+")
                .Select(match => match.Value)
                .ToArray();

        // В объекте отчёта отсутствуют строки записей, имена файлов и идентификаторы корпуса.
        internal object Summary() => new
        {
            clips = _decodeLatencies.Count,
            plain = _plain,
            recognized = _recognized,
            final = _final,
            finalNormalized = _finalNormalized,
            formattingUnavailableClips = _formattingUnavailable,
            numericClips = _numericClips,
            sameNumericGroups = _sameNumericGroups,
            sameValuesWrittenAsDigits = _sameValuesWrittenAsDigits,
            sameRawNumericGroups = _sameRawNumericGroups,
            sameWrittenDigitsIgnoringSpaces = _sameWrittenDigitsIgnoringSpaces,
            decodeP50Ms = LatencyStatistics.Median(_decodeLatencies).TotalMilliseconds,
            decodeP95Ms = LatencyStatistics.Percentile(_decodeLatencies, 0.95).TotalMilliseconds,
            firstPipelineMs = _pipelineLatencies.FirstOrDefault().TotalMilliseconds,
            postProcessingP50Ms = LatencyStatistics.Median(_textLatencies).TotalMilliseconds,
            postProcessingP95Ms = LatencyStatistics.Percentile(_textLatencies, 0.95).TotalMilliseconds,
            pipelineP50Ms = LatencyStatistics.Median(_pipelineLatencies).TotalMilliseconds,
            pipelineP95Ms = LatencyStatistics.Percentile(_pipelineLatencies, 0.95).TotalMilliseconds
        };
    }

    private static string? FindUpwards(string relative)
    {
        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            for (var directory = new DirectoryInfo(start); directory is not null; directory = directory.Parent)
            {
                var candidate = Path.Combine(directory.FullName, relative);
                if (File.Exists(candidate) || Directory.Exists(candidate)) return candidate;
            }
        }
        return null;
    }
}
