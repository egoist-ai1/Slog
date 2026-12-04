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

        using var options = new SessionOptions
        {
            IntraOpNumThreads = threads,
            InterOpNumThreads = 1,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL
        };
        options.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");

        InferenceSession? frontend = null;
        InferenceSession? encoder = null;
        InferenceSession? decoder = null;
        try
        {
            frontend = new InferenceSession(frontendPath, options);
            CheckPort(frontend.InputMetadata, FrontendInputs[0], typeof(float), -1, -1);
            CheckPort(frontend.InputMetadata, FrontendInputs[1], typeof(long), -1);
            CheckPort(frontend.OutputMetadata, FrontendOutputs[0], typeof(float), -1, MelBands, -1);
            CheckPort(frontend.OutputMetadata, FrontendOutputs[1], typeof(long), -1);

            encoder = new InferenceSession(encoderPath, options);
            CheckPort(encoder.InputMetadata, EncoderInputs[0], typeof(float), -1, MelBands, -1);
            CheckPort(encoder.InputMetadata, EncoderInputs[1], typeof(long), -1);
            CheckPort(encoder.OutputMetadata, EncoderOutputs[0], typeof(float), HeadCount, -1, -1, HeadWidth);
            CheckPort(encoder.OutputMetadata, EncoderOutputs[1], typeof(long), -1);

            decoder = new InferenceSession(decoderPath, options);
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

    internal (string Raw, string Formatted) Decode(
        float[] samples, bool includeFormatting, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (samples.Length < WindowSamples || Array.TrueForAll(samples, static sample => sample == 0f))
            return (string.Empty, string.Empty);

        using var runOptions = new RunOptions();
        using var waveform = OrtValue.CreateTensorValueFromMemory(samples, [1, samples.Length]);
        using var sampleCount = OrtValue.CreateTensorValueFromMemory(new long[] { samples.Length }, [1]);

        // OrtValue передаёт результаты между графами без копирования тензоров в управляемую память.
        using var features = _frontend.Run(runOptions, FrontendInputs, [waveform, sampleCount], FrontendOutputs);
        cancellationToken.ThrowIfCancellationRequested();

        var featureShape = features.First().GetTensorTypeAndShape().Shape;
        var featureLength = features.Last().GetTensorDataAsSpan<long>();
        var expectedFrames = (samples.Length - WindowSamples) / HopSamples + 1;
        if (featureShape[0] != 1 || featureShape[2] != expectedFrames
            || featureLength.Length != 1 || featureLength[0] != expectedFrames)
        {
            throw new InvalidDataException("Несовместимый результат препроцессора GigaAM v4.");
        }

        using var encoded = _encoder.Run(runOptions, EncoderInputs, features, EncoderOutputs);
        cancellationToken.ThrowIfCancellationRequested();

        using var decoded = _decoder.Run(runOptions, DecoderInputs, encoded, DecoderOutputs);
        cancellationToken.ThrowIfCancellationRequested();

        var tokens = decoded.Single();
        // Экспорт advance возвращает [шаг, голова, запись]. Здесь запись всегда одна.
        var shape = tokens.GetTensorTypeAndShape().Shape;
        if (shape[1] != HeadCount || shape[2] != 1)
            throw new InvalidDataException("Несовместимая форма токенов GigaAM v4.");

        var tokenIds = tokens.GetTensorDataAsSpan<long>();
        var raw = DecodeHead(tokenIds, RawHead, _rawVocabulary, " ");
        var formatted = includeFormatting
            ? DecodeHead(tokenIds, FormattedHead, _formattedVocabulary, " \u2047 ")
            : string.Empty;
        return (raw, formatted);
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
