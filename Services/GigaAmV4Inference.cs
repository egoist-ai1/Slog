using System.Globalization;
using System.IO;
using System.Text;
using Microsoft.ML.OnnxRuntime;

namespace Egoist.Voice.Services;

internal sealed class GigaAmV4Inference : IDisposable
{
    private const int WindowSamples = 320;
    private const int HopSamples = 160;
    private const int MelBands = 64;
    private const int HeadCount = 2;
    private const int HeadWidth = 320;
    private const int FormattedHead = 0;
    private const int RawHead = 1;
    private const int BlankId = 1024;
    private const int UnknownId = 0;
    private const char SpaceMarker = '\u2581';

    private static readonly string[] FrontendInputs = ["waveforms", "waveform_lengths"];
    private static readonly string[] FrontendOutputs = ["features", "feature_lengths"];
    private static readonly string[] EncoderInputs = ["audio_signal", "length"];
    private static readonly string[] EncoderOutputs = ["head_outputs", "encoded_len"];
    private static readonly string[] DecoderInputs = ["projected", "lengths"];
    private static readonly string[] DecoderOutputs = ["tokens"];

    private readonly InferenceSession _frontend;
    private readonly InferenceSession _encoder;
    private readonly InferenceSession _decoder;
    private readonly string[] _rawVocabulary;
    private readonly string[] _formattedVocabulary;

    internal GigaAmV4Inference(
        string frontendPath,
        string encoderPath,
        string decoderPath,
        string rawVocabularyPath,
        string formattedVocabularyPath,
        int threads)
    {
        _rawVocabulary = LoadVocabulary(rawVocabularyPath);
        _formattedVocabulary = LoadVocabulary(formattedVocabularyPath);

        using var encoderOptions = CreateSessionOptions(threads);
        // Лёгкий препроцессор (456 КБ) быстрее на 1 потоке без лишнего пула; энкодер и декодер
        // используют заданное число потоков и разделяют общую CPU-арену (`session.use_env_allocators`).
        using var frontendOptions = CreateSessionOptions(1);

        InferenceSession? frontend = null;
        InferenceSession? encoder = null;
        InferenceSession? decoder = null;
        try
        {
            frontend = new InferenceSession(frontendPath, frontendOptions);
            CheckPort(frontend.InputMetadata, FrontendInputs[0], typeof(float), -1, -1);
            CheckPort(frontend.InputMetadata, FrontendInputs[1], typeof(long), -1);
            CheckPort(frontend.OutputMetadata, FrontendOutputs[0], typeof(float), -1, MelBands, -1);
            CheckPort(frontend.OutputMetadata, FrontendOutputs[1], typeof(long), -1);

            encoder = new InferenceSession(encoderPath, encoderOptions);
            CheckPort(encoder.InputMetadata, EncoderInputs[0], typeof(float), -1, MelBands, -1);
            CheckPort(encoder.InputMetadata, EncoderInputs[1], typeof(long), -1);
            CheckPort(encoder.OutputMetadata, EncoderOutputs[0], typeof(float), HeadCount, -1, -1, HeadWidth);
            CheckPort(encoder.OutputMetadata, EncoderOutputs[1], typeof(long), -1);

            decoder = new InferenceSession(decoderPath, encoderOptions);
            CheckPort(decoder.InputMetadata, DecoderInputs[0], typeof(float), HeadCount, -1, -1, HeadWidth);
            CheckPort(decoder.InputMetadata, DecoderInputs[1], typeof(long), -1);
            // При экспорте ось двух голов Loop получила динамическую размерность.
            CheckPort(decoder.OutputMetadata, DecoderOutputs[0], typeof(long), -1, -1, -1);

            _frontend = frontend;
            _encoder = encoder;
            _decoder = decoder;
        }
        catch
        {
            decoder?.Dispose();
            encoder?.Dispose();
            frontend?.Dispose();
            throw;
        }
    }

    private static SessionOptions CreateSessionOptions(int intraOpThreads)
    {
        var options = new SessionOptions
        {
            IntraOpNumThreads = Math.Max(1, intraOpThreads),
            InterOpNumThreads = 1,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL
        };
        options.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
        options.AddSessionConfigEntry("session.use_env_allocators", "1");
        options.AddSessionConfigEntry("session.set_denormal_as_zero", "1");
        return options;
    }

    // После длинного чанка (>= 5 с) сжимаем CPU-арену активаций только у энкодера,
    // где сосредоточены крупные промежуточные тензоры (frontend и decoder арену не раздувают).
    private const int ArenaShrinkThresholdSamples = 80_000;

    internal (string Raw, string Formatted) Decode(
        float[] samples, bool includeFormatting, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (samples.Length < WindowSamples || IsAllZero(samples))
            return (string.Empty, string.Empty);

        // Обрезаем только избыточную внешнюю тишину ниже -56 dBFS сверх 200-мс подушки с обоих краёв:
        // ускоряет энкодер на записях с длинной паузой до/после речи без риска срезать тихие согласные.
        samples = TrimExcessOuterSilence(samples);
        if (samples.Length < WindowSamples)
            return (string.Empty, string.Empty);

        using var runOptions = new RunOptions();
        var shrinkEncoder = samples.Length >= ArenaShrinkThresholdSamples;
        using var encoderRunOptions = shrinkEncoder ? new RunOptions() : null;
        if (encoderRunOptions is not null)
            encoderRunOptions.AddRunConfigEntry("memory.enable_memory_arena_shrinkage", "cpu:0");

        using var cancelRegistration = cancellationToken.CanBeCanceled
            ? cancellationToken.Register(static state =>
            {
                var (primary, encoder) = ((RunOptions, RunOptions?))state!;
                try { primary.Terminate = true; } catch (ObjectDisposedException) { }
                if (encoder is not null)
                {
                    try { encoder.Terminate = true; } catch (ObjectDisposedException) { }
                }
            }, (runOptions, encoderRunOptions))
            : default;

        using var waveform = OrtValue.CreateTensorValueFromMemory(samples, [1, samples.Length]);
        using var sampleCount = OrtValue.CreateTensorValueFromMemory(new long[] { samples.Length }, [1]);

        // OrtValue передаёт результаты между графами без копирования тензоров в управляемую память.
        // При отмене runOptions.Terminate = true заставляет ONNX Runtime бросить OnnxRuntimeException —
        // переводим его в OperationCanceledException, чтобы отмена не выглядела как ошибка распознавания.
        using var features = RunCancellable(
            _frontend, runOptions, FrontendInputs, [waveform, sampleCount], FrontendOutputs, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        var featureShape = features.First().GetTensorTypeAndShape().Shape;
        var featureLength = features.Last().GetTensorDataAsSpan<long>();
        var expectedFrames = (samples.Length - WindowSamples) / HopSamples + 1;
        if (featureShape[0] != 1 || featureShape[2] != expectedFrames
            || featureLength.Length != 1 || featureLength[0] != expectedFrames)
        {
            throw new InvalidDataException("Несовместимый результат препроцессора GigaAM v4.");
        }

        using var encoded = RunCancellable(
            _encoder, encoderRunOptions ?? runOptions, EncoderInputs, features, EncoderOutputs, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        using var decoded = RunCancellable(
            _decoder, runOptions, DecoderInputs, encoded, DecoderOutputs, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        var tokens = decoded.Single();
        // Экспорт advance возвращает [шаг, голова, запись]. Здесь запись всегда одна.
        var shape = tokens.GetTensorTypeAndShape().Shape;
        if (shape[1] != HeadCount || shape[2] != 1)
            throw new InvalidDataException("Несовместимая форма токенов GigaAM v4.");

        var tokenIds = tokens.GetTensorDataAsSpan<long>();
        var raw = DecodeHead(tokenIds, RawHead, _rawVocabulary, " ");
        // Не пропускаем служебный символ \u2047 (⁇) в готовый текст при редком <unk>.
        var formatted = includeFormatting
            ? DecodeHead(tokenIds, FormattedHead, _formattedVocabulary, " ")
            : string.Empty;
        return (raw, formatted);
    }

    private const int OuterSilencePadSamples = 3_200; // 200 мс при 16 кГц
    private const int OuterSilenceMinTrimSamples = 3_200; // Не копируем массив ради экономии < 200 мс.
    private const float OuterSilenceAmplitudeThreshold = 0.0015f; // ~ -56 dBFS

    internal static float[] TrimExcessOuterSilence(float[] samples)
    {
        if (samples.Length < OuterSilencePadSamples * 3)
            return samples;

        var firstActive = -1;
        for (var i = 0; i < samples.Length; i++)
        {
            if (MathF.Abs(samples[i]) >= OuterSilenceAmplitudeThreshold)
            {
                firstActive = i;
                break;
            }
        }
        if (firstActive < 0)
            return samples;

        var lastActive = samples.Length - 1;
        for (var i = samples.Length - 1; i >= firstActive; i--)
        {
            if (MathF.Abs(samples[i]) >= OuterSilenceAmplitudeThreshold)
            {
                lastActive = i;
                break;
            }
        }

        var trimStart = Math.Max(0, firstActive - OuterSilencePadSamples);
        var trimEnd = Math.Min(samples.Length, lastActive + 1 + OuterSilencePadSamples);
        var trimmedLength = trimEnd - trimStart;
        if (samples.Length - trimmedLength < OuterSilenceMinTrimSamples || trimmedLength < WindowSamples)
            return samples;

        var result = new float[trimmedLength];
        Array.Copy(samples, trimStart, result, 0, trimmedLength);
        return result;
    }

    private static bool IsAllZero(ReadOnlySpan<float> samples)
    {
        for (var i = 0; i < samples.Length; i++)
        {
            if (samples[i] != 0f) return false;
        }
        return true;
    }

    private static IDisposableReadOnlyCollection<OrtValue> RunCancellable(
        InferenceSession session,
        RunOptions runOptions,
        IReadOnlyCollection<string> inputNames,
        IReadOnlyCollection<OrtValue> inputValues,
        IReadOnlyCollection<string> outputNames,
        CancellationToken cancellationToken)
    {
        try
        {
            return session.Run(runOptions, inputNames, inputValues, outputNames);
        }
        catch (OnnxRuntimeException) when (cancellationToken.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw;
        }
    }

    public void Dispose()
    {
        _decoder.Dispose();
        _encoder.Dispose();
        _frontend.Dispose();
    }

    private static void CheckPort(
        IReadOnlyDictionary<string, NodeMetadata> metadata, string name, Type elementType, params int[] dimensions)
    {
        if (!metadata.TryGetValue(name, out var port)
            || !port.IsTensor || port.ElementType != elementType || port.Dimensions.Length != dimensions.Length)
        {
            throw new InvalidDataException($"Несовместимый порт GigaAM v4: {name}.");
        }

        for (var index = 0; index < dimensions.Length; index++)
        {
            if (dimensions[index] >= 0 && port.Dimensions[index] != dimensions[index])
                throw new InvalidDataException($"Несовместимые размерности порта GigaAM v4: {name}.");
        }
    }

    private static string[] LoadVocabulary(string path)
    {
        var vocabulary = new string[BlankId + 1];
        var count = 0;
        foreach (var line in File.ReadLines(path, new UTF8Encoding(false, true)))
        {
            var separator = line.LastIndexOf(' ');
            if (separator <= 0
                || !int.TryParse(line.AsSpan(separator + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                || id > BlankId
                || vocabulary[id] is not null)
            {
                throw new InvalidDataException("Некорректный индекс словаря GigaAM v4.");
            }

            vocabulary[id] = line[..separator];
            count++;
        }

        if (count != vocabulary.Length || vocabulary[UnknownId] != "<unk>" || vocabulary[BlankId] != "<blk>")
            throw new InvalidDataException("Неполный или несовместимый словарь GigaAM v4.");

        return vocabulary;
    }

    private static string DecodeHead(ReadOnlySpan<long> tokens, int head, string[] vocabulary, string unknownSurface)
    {
        var text = new StringBuilder();
        for (var index = head; index < tokens.Length; index += HeadCount)
        {
            var id = tokens[index];
            if (id is -1 or BlankId)
                continue;
            if (id < 0 || id > BlankId)
                throw new InvalidDataException("Токен GigaAM v4 вне диапазона словаря.");
            if (id == UnknownId)
            {
                text.Append(unknownSurface);
                continue;
            }

            var piece = vocabulary[(int)id].AsSpan();
            // SentencePiece убирает маркер начала слова, пока текст ещё пуст.
            if (text.Length == 0 && piece[0] == SpaceMarker)
                piece = piece[1..];

            foreach (var symbol in piece)
                text.Append(symbol == SpaceMarker ? ' ' : symbol);
        }

        return text.ToString();
    }
}
