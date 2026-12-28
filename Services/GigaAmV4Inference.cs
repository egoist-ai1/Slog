using System.Globalization;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using Egoist.Voice.Core;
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
    internal bool UsesLocalEncoder { get; }
    internal bool UsesAttentionGraph { get; }

    internal GigaAmV4Inference(
        string frontendPath,
        string encoderPath,
        string decoderPath,
        string rawVocabularyPath,
        string formattedVocabularyPath,
        int threads,
        Action? prepareText = null,
        CancellationToken cancellationToken = default,
        bool allowLocalEncoder = true)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _rawVocabulary = LoadVocabulary(rawVocabularyPath);
        _formattedVocabulary = LoadVocabulary(formattedVocabularyPath);

        // По замерам на 110 записях (Ryzen 7 9800X3D):
        // - frontend (456 КБ) быстрее на 1 потоке без спиннинга;
        // - encoder и decoder используют отдельные ограниченные пулы.
        // Графы идут последовательно.
        var decoderThreads = GigaAmV4Models.GetDecoderThreads(threads);

        InferenceSession? frontend = null;
        InferenceSession? encoder = null;
        InferenceSession? decoder = null;
        Task<(InferenceSession Frontend, InferenceSession Decoder)>? auxTask = null;
        try
        {
            // Загружаем лёгкие frontend (456 КБ) и decoder (12.7 МБ) параллельно с тяжёлым encoder (242 МБ)
            // для сокращения холодного старта без увеличения пиковой RAM.
            auxTask = Task.Run(() =>
            {
                InferenceSession? localFrontend = null;
                InferenceSession? localDecoder = null;
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    localFrontend = CreateSession(frontendPath, 1);
                    CheckPort(localFrontend.InputMetadata, FrontendInputs[0], typeof(float), -1, -1);
                    CheckPort(localFrontend.InputMetadata, FrontendInputs[1], typeof(long), -1);
                    CheckPort(localFrontend.OutputMetadata, FrontendOutputs[0], typeof(float), -1, MelBands, -1);
                    CheckPort(localFrontend.OutputMetadata, FrontendOutputs[1], typeof(long), -1);

                    cancellationToken.ThrowIfCancellationRequested();
                    localDecoder = CreateSession(decoderPath, decoderThreads);
                    CheckPort(localDecoder.InputMetadata, DecoderInputs[0], typeof(float), HeadCount, -1, -1, HeadWidth);
                    CheckPort(localDecoder.InputMetadata, DecoderInputs[1], typeof(long), -1);
                    // При экспорте ось двух голов Loop получила динамическую размерность.
                    CheckPort(localDecoder.OutputMetadata, DecoderOutputs[0], typeof(long), -1, -1, -1);

                    cancellationToken.ThrowIfCancellationRequested();
                    // Share the existing startup task while the much larger encoder is loading.
                    try { prepareText?.Invoke(); }
                    catch (Exception error) when (error is not (OutOfMemoryException or OperationCanceledException))
                    {
                        // An optional formatting warm-up must not block plain recognition.
                        // Never log text or exception contents from the formatting pipeline.
                    }
                    return (localFrontend, localDecoder);
                }
                catch
                {
                    localDecoder?.Dispose();
                    localFrontend?.Dispose();
                    throw;
                }
            }, cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();
            // Для каждой длины входа энкодер иначе сохраняет отдельный план размещения тензоров.
            var attention = false;
            encoder = allowLocalEncoder ? GigaAmV4EncoderCache.TryLoad(threads, cancellationToken, out attention) : null;
            UsesAttentionGraph = attention;
            UsesLocalEncoder = encoder is not null;
            encoder ??= CreateEncoder(encoderPath, threads);

            (frontend, decoder) = auxTask.GetAwaiter().GetResult();
            cancellationToken.ThrowIfCancellationRequested();

            _frontend = frontend;
            _encoder = encoder;
            _decoder = decoder;
        }
        catch
        {
            // Гарантируем, что фоновая задача завершена и все созданные ею сессии освобождены
            // до выхода из конструктора.
            if (auxTask is not null)
            {
                try
                {
                    var (f, d) = auxTask.GetAwaiter().GetResult();
                    if (frontend is null) frontend = f;
                    if (decoder is null) decoder = d;
                }
                catch { }
            }
            decoder?.Dispose();
            encoder?.Dispose();
            frontend?.Dispose();
            throw;
        }
    }

    internal static InferenceSession CreateEncoder(string path, int threads, bool optimized = false, string? saveTo = null)
    {
        var encoder = CreateSession(path, threads, enableMemoryPattern: false, optimized, saveTo);
        try
        {
            CheckPort(encoder.InputMetadata, EncoderInputs[0], typeof(float), -1, MelBands, -1);
            CheckPort(encoder.InputMetadata, EncoderInputs[1], typeof(long), -1);
            CheckPort(encoder.OutputMetadata, EncoderOutputs[0], typeof(float), HeadCount, -1, -1, HeadWidth);
            CheckPort(encoder.OutputMetadata, EncoderOutputs[1], typeof(long), -1);
            return encoder;
        }
        catch
        {
            encoder.Dispose();
            throw;
        }
    }

    private static InferenceSession CreateSession(string path, int intraOpThreads, bool enableMemoryPattern = true,
        bool optimized = false, string? saveTo = null)
    {
        // Сессия копирует настройки при создании. Освобождаем их сразу,
        // в том числе при ошибке установки параметров или загрузки графа.
        using var options = new SessionOptions();
        options.IntraOpNumThreads = Math.Max(1, intraOpThreads);
        options.InterOpNumThreads = 1;
        options.ExecutionMode = ExecutionMode.ORT_SEQUENTIAL;
        options.GraphOptimizationLevel = optimized
            ? GraphOptimizationLevel.ORT_DISABLE_ALL : GraphOptimizationLevel.ORT_ENABLE_ALL;
        if (saveTo is not null)
        {
            options.OptimizedModelFilePath = saveTo;
            options.AddSessionConfigEntry("session.optimized_model_external_initializers_file_name", GigaAmV4EncoderCache.Weights);
            options.AddSessionConfigEntry("session.optimized_model_external_initializers_min_size_in_bytes", "131072");
            options.AddSessionConfigEntry("session.save_external_prepacked_constant_initializers", "1");
        }
        options.EnableMemoryPattern = enableMemoryPattern;
        if (intraOpThreads > 1)
        {
            // Увеличиваем интервал между проверками готовности потока, сохраняя бюджет ожидания.
            options.AddSessionConfigEntry("session.intra_op.spin_backoff_max", "8");
            options.AddSessionConfigEntry("session.intra_op.allow_spinning", "1");
            // 60 мкс сокращают активное ожидание между операциями. При 15 мкс растёт задержка фразы.
            options.AddSessionConfigEntry("session.intra_op.spin_duration_us", "60");
        }
        else
        {
            options.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
        }
        options.AddSessionConfigEntry("session.use_env_allocators", "1");
        options.AddSessionConfigEntry("session.set_denormal_as_zero", "1");
        return new InferenceSession(path, options);
    }

    // На длинных фрагментах (>= 5 с) возвращаем свободные блоки препроцессора
    // до запуска энкодера, затем освобождаем временные блоки самого энкодера.
    private const int ArenaShrinkThresholdSamples = 80_000;

    internal (string Raw, string Formatted) Decode(
        ReadOnlyMemory<float> samples, bool includeFormatting, CancellationToken cancellationToken,
        bool contextualTerms = false)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (samples.Length < WindowSamples || IsAllZero(samples.Span))
            return (string.Empty, string.Empty);

        // Сохраняем 160 мс по краям. Уровень, пригодный для подъёма громкости, сохраняем
        // и в смешанной записи, где обычная громкость в середине отключает общий подъём.
        samples = TrimExcessOuterSilence(samples);
        if (samples.Length < WindowSamples)
            return (string.Empty, string.Empty);

        using var runOptions = new RunOptions();
        using var compactOptions = samples.Length >= ArenaShrinkThresholdSamples ? new RunOptions() : null;
        compactOptions?.AddRunConfigEntry("memory.enable_memory_arena_shrinkage", "cpu:0");
        var acousticOptions = compactOptions ?? runOptions;

        // У короткой записи один RunOptions для всех графов. На длинной
        // регистрируем второй только для акустических сессий. Dispose каждой
        // регистрации дожидается завершения callback до освобождения RunOptions.
        using var cancelRegistration = RegisterCancellation(runOptions, cancellationToken);
        using var compactRegistration = RegisterCancellation(compactOptions, cancellationToken);

        using var encoded = Encode(samples, acousticOptions, cancellationToken);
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
        if (contextualTerms && includeFormatting)
        {
            var candidate = SpokenGameEnding.FindCandidate(raw, formatted);
            if (candidate.Length > 0 && SpokenGameEnding.Confirmed(encoded.First().GetTensorDataAsSpan<float>(),
                    encoded.Last().GetTensorDataAsSpan<long>()[0], samples.Span, candidate.CheckEarlierWindow))
            {
                raw = string.Concat(raw.AsSpan(0, raw.Length - candidate.Length), candidate.Replacement);
                formatted = candidate.CorrectFormatted(formatted);
            }
        }
        return (raw, formatted);
    }

    private static CancellationTokenRegistration RegisterCancellation(RunOptions? options, CancellationToken token)
    {
        if (options is null || !token.CanBeCanceled) return default;
        return token.UnsafeRegister(static state => ((RunOptions)state!).Terminate = true, options);
    }

    private IDisposableReadOnlyCollection<OrtValue> Encode(
        ReadOnlyMemory<float> samples, RunOptions options, CancellationToken cancellationToken)
    {
        // Закрепляем PCM только на время препроцессора. Признаки передаём
        // энкодеру без копирования и освобождаем до запуска декодера.
        IDisposableReadOnlyCollection<OrtValue> features;
        using (var waveform = OrtValue.CreateTensorValueFromMemory(
                   OrtMemoryInfo.DefaultInstance, MemoryMarshal.AsMemory(samples), [1, samples.Length]))
        using (var sampleCount = OrtValue.CreateTensorValueFromMemory(new long[] { samples.Length }, [1]))
        {
            features = RunCancellable(
                _frontend, options, FrontendInputs, [waveform, sampleCount], FrontendOutputs, cancellationToken);
        }

        using (features)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var featureShape = features.First().GetTensorTypeAndShape().Shape;
            var featureLength = features.Last().GetTensorDataAsSpan<long>();
            var expectedFrames = (samples.Length - WindowSamples) / HopSamples + 1;
            if (featureShape[0] != 1 || featureShape[2] != expectedFrames
                || featureLength.Length != 1 || featureLength[0] != expectedFrames)
            {
                throw new InvalidDataException("Несовместимый результат препроцессора GigaAM v4.");
            }

            return RunCancellable(_encoder, options, EncoderInputs, features, EncoderOutputs, cancellationToken);
        }
    }

    internal const int OuterSilencePadSamples = 2_560; // 160 мс при 16 кГц
    internal const int OuterSilenceMinTrimSamples = 3_200; // Сохраняем проверенную границу в 200 мс.
    internal static readonly float OuterSilenceAmplitudeThreshold =
        (float)Math.Pow(10, Core.QuietSpeechNormalizer.NoisePeakDb / 20); // −70 dBFS

    internal static ReadOnlyMemory<float> TrimExcessOuterSilence(ReadOnlyMemory<float> samples)
    {
        if (samples.Length < OuterSilencePadSamples * 3)
            return samples;

        var firstActive = FindFirstActive(samples.Span);
        if (firstActive < 0)
            return samples;

        var lastActive = FindLastActive(samples.Span, firstActive);

        var trimStart = Math.Max(0, firstActive - OuterSilencePadSamples);
        // Отбрасываем только целые шаги признаков, чтобы не сдвигать границы окон речи.
        trimStart -= trimStart % HopSamples;
        var trimEnd = Math.Min(samples.Length, lastActive + 1 + OuterSilencePadSamples);
        var trimmedLength = trimEnd - trimStart;
        if (samples.Length - trimmedLength < OuterSilenceMinTrimSamples || trimmedLength < WindowSamples)
            return samples;

        return samples.Slice(trimStart, trimmedLength);
    }

    private static int FindFirstActive(ReadOnlySpan<float> samples)
    {
        var i = 0;
        if (Vector.IsHardwareAccelerated && samples.Length >= Vector<float>.Count)
        {
            var threshold = new Vector<float>(OuterSilenceAmplitudeThreshold);
            var limit = samples.Length - Vector<float>.Count;
            for (; i <= limit; i += Vector<float>.Count)
            {
                if (Vector.GreaterThanOrEqualAny(Vector.Abs(new Vector<float>(samples[i..])), threshold))
                {
                    for (var lane = 0; lane < Vector<float>.Count; lane++)
                    {
                        if (MathF.Abs(samples[i + lane]) >= OuterSilenceAmplitudeThreshold)
                            return i + lane;
                    }
                }
            }
        }
        for (; i < samples.Length; i++)
        {
            if (MathF.Abs(samples[i]) >= OuterSilenceAmplitudeThreshold)
                return i;
        }
        return -1;
    }

    private static int FindLastActive(ReadOnlySpan<float> samples, int firstActive)
    {
        var i = samples.Length - 1;
        if (Vector.IsHardwareAccelerated && samples.Length - firstActive >= Vector<float>.Count)
        {
            var threshold = new Vector<float>(OuterSilenceAmplitudeThreshold);
            var stride = Vector<float>.Count;
            var blockStart = samples.Length - stride;
            for (; blockStart >= firstActive; blockStart -= stride)
            {
                if (Vector.GreaterThanOrEqualAny(Vector.Abs(new Vector<float>(samples[blockStart..])), threshold))
                {
                    for (var lane = stride - 1; lane >= 0; lane--)
                    {
                        if (MathF.Abs(samples[blockStart + lane]) >= OuterSilenceAmplitudeThreshold)
                            return blockStart + lane;
                    }
                }
            }
            i = blockStart + stride - 1;
        }
        for (; i >= firstActive; i--)
        {
            if (MathF.Abs(samples[i]) >= OuterSilenceAmplitudeThreshold)
                return i;
        }
        return firstActive;
    }

    private static bool IsAllZero(ReadOnlySpan<float> samples)
    {
        var i = 0;
        if (Vector.IsHardwareAccelerated && samples.Length >= Vector<float>.Count)
        {
            var zero = Vector<float>.Zero;
            var limit = samples.Length - Vector<float>.Count;
            for (; i <= limit; i += Vector<float>.Count)
            {
                if (!Vector.EqualsAll(new Vector<float>(samples.Slice(i, Vector<float>.Count)), zero))
                    return false;
            }
        }
        for (; i < samples.Length; i++)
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

    internal static string DecodeHead(ReadOnlySpan<long> tokens, int head, string[] vocabulary, string unknownSurface)
    {
        // Короткая диктовка помещается в один блок. Для длинной сохраняем
        // заполненные блоки до конца фразы без ограничения длины результата.
        Span<char> buffer = stackalloc char[256];
        int count = 0;
        StringBuilder? overflow = null;
        for (var index = head; index < tokens.Length; index += HeadCount)
        {
            var id = tokens[index];
            if (id is -1 or BlankId)
                continue;
            if (id < 0 || id > BlankId)
                throw new InvalidDataException("Токен GigaAM v4 вне диапазона словаря.");
            var piece = (id == UnknownId ? unknownSurface : vocabulary[(int)id]).AsSpan();
            // SentencePiece убирает маркер начала слова, пока текст ещё пуст.
            if (count == 0 && overflow is null && id != UnknownId && piece[0] == SpaceMarker)
                piece = piece[1..];

            foreach (var symbol in piece)
            {
                if (count == buffer.Length)
                {
                    (overflow ??= new StringBuilder(buffer.Length * 2)).Append(buffer);
                    count = 0;
                }
                buffer[count++] = symbol == SpaceMarker ? ' ' : symbol;
            }
        }

        return overflow is null ? new string(buffer[..count]) : overflow.Append(buffer[..count]).ToString();
    }
}
