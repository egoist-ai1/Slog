using System.IO;
using System.Numerics;
using System.Security.Cryptography;
using Microsoft.ML.OnnxRuntime;

namespace Egoist.Voice.Services;

internal sealed class OfflineTranslationModel : IDisposable
{
    private const string NativeHash = "daa77083a45bf525da0dde9e87f85d8eb146f58f9c9aa7124ca84545e1c0f148";
    private const string EncoderHash = "c10df0466540534bb70c4402d539c349b8bfa9968184cad89f51408cf13e7eb7";
    private const string DecoderHash = "25e7ff97b201bce64ab9c39749761d657b70b8602bcbc1ce01c67f713e90ffdf";
    private const string TokenizerHash = "981cd3d9fef6bb4dda8082afda716b65deb6717cb3ef35ac0b57002c09dec2bb";

    private static readonly string[] EncoderInputs = ["input_ids", "attention_mask"];
    private static readonly string[] EncoderOutputs = ["last_hidden_state"];
    private static readonly string[] CacheKeys = Enumerable.Range(0, 6)
        .SelectMany(layer => new[] { $"{layer}.decoder.key", $"{layer}.decoder.value" }).ToArray();
    private static readonly string[] CrossKeys = Enumerable.Range(0, 6)
        .SelectMany(layer => new[] { $"{layer}.encoder.key", $"{layer}.encoder.value" }).ToArray();
    private static readonly string[] DecoderInputs =
    [
        "encoder_attention_mask", "input_ids", "encoder_hidden_states", "use_cache_branch",
        .. CacheKeys.Concat(CrossKeys).Select(key => "past_key_values." + key)
    ];
    private static readonly string[] StepOutputs = ["logits", .. CacheKeys.Select(key => "present." + key)];
    private static readonly string[] FirstOutputs = [.. StepOutputs, .. CrossKeys.Select(key => "present." + key)];

    private readonly OfflineTranslationTokenizer _tokenizer;
    private readonly InferenceSession _encoder;
    private readonly InferenceSession _decoder;

    internal OfflineTranslationModel(string directory, CancellationToken token)
    {
        // Не даём CLR загрузить несовместимую системную onnxruntime.dll при неполном пакете.
        using var runtime = OpenVerified(Path.Combine(AppContext.BaseDirectory, "onnxruntime.dll"), NativeHash);
        using var vocab = OpenVerified(Path.Combine(directory, "tokenizer.json"), TokenizerHash);
        var json = new byte[vocab.Length];
        vocab.ReadExactly(json);
        _tokenizer = new OfflineTranslationTokenizer(json);
        token.ThrowIfCancellationRequested();

        using var encoder = OpenVerified(Path.Combine(directory, "encoder_model_quantized.onnx"), EncoderHash);
        using var decoder = OpenVerified(Path.Combine(directory, "decoder_model_merged_quantized.onnx"), DecoderHash);
        token.ThrowIfCancellationRequested();

        using var options = new SessionOptions
        {
            IntraOpNumThreads = 2,
            InterOpNumThreads = 1,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            EnableMemoryPattern = false,
            LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_FATAL
        };
        options.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
        _encoder = new InferenceSession(encoder.Name, options);
        try
        {
            token.ThrowIfCancellationRequested();
            _decoder = new InferenceSession(decoder.Name, options);
        }
        catch
        {
            _encoder.Dispose();
            throw;
        }
    }

    private static FileStream OpenVerified(string path, string hash)
    {
        // Блокируем запись и замену файла до окончания загрузки графа в память.
        var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (!SHA256.HashData(file).AsSpan().SequenceEqual(Convert.FromHexString(hash)))
                throw new InvalidDataException();
            file.Position = 0;
            return file;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    internal string? Translate(string text, CancellationToken token)
    {
        using var options = new RunOptions { LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_FATAL };
        using var cancel = token.UnsafeRegister(static state => ((RunOptions)state!).Terminate = true, options);
        var sentences = new List<string>();
        foreach (var ids in _tokenizer.Encode(text, token))
        {
            token.ThrowIfCancellationRequested();
            var sentence = TranslateComplete(ids, _tokenizer.StartsWord,
                part => TranslateSentence(part, options, token), token);
            if (string.IsNullOrWhiteSpace(sentence)) return null;
            sentences.Add(sentence);
        }
        return string.Join(' ', sentences);
    }

    // Иногда декодер не находит конец одного предложения. Успешные
    // предложения оставляем как есть, только это делим на границе слов.
    // Единственная повторная попытка. Половину результата не выдаём.
    internal static string? TranslateComplete(long[] ids, Func<long, bool> startsWord,
        Func<long[], string?> decode, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var full = decode(ids);
        if (!string.IsNullOrWhiteSpace(full)) return full;
        token.ThrowIfCancellationRequested();
        if (ids.Length < 3 || ids[^1] != OfflineTranslationTokenizer.End) return null;
        var boundaries = new List<int>();
        for (var i = 1; i < ids.Length - 1; i++)
            if (startsWord(ids[i])) boundaries.Add(i);
        // Короткие фразы и каждую промежуточную гипотезу не дробим.
        if (boundaries.Count < 7) return null;
        var split = boundaries[boundaries.Count / 2];
        var left = decode([.. ids.AsSpan(0, split), OfflineTranslationTokenizer.End]);
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(left)) return null;
        var right = decode(ids[split..]);
        token.ThrowIfCancellationRequested();
        return string.IsNullOrWhiteSpace(right) ? null : left + " " + right;
    }

    private string? TranslateSentence(long[] ids, RunOptions options, CancellationToken token)
    {
        using var source = OrtValue.CreateTensorValueFromMemory(ids, [1, ids.Length]);
        using var mask = OrtValue.CreateTensorValueFromMemory(Enumerable.Repeat(1L, ids.Length).ToArray(), [1, ids.Length]);
        using var encoded = _encoder.Run(options, EncoderInputs, [source, mask], EncoderOutputs);
        token.ThrowIfCancellationRequested();

        long[] word = [OfflineTranslationTokenizer.Start];
        bool[] cached = [false];
        using var input = OrtValue.CreateTensorValueFromMemory(word, [1, 1]);
        using var branch = OrtValue.CreateTensorValueFromMemory(cached, [1]);
        using var empty = OrtValue.CreateTensorValueFromMemory(Array.Empty<float>(), [1, 8, 0, 64]);
        OrtValue[] inputs = [mask, input, encoded[0], branch, .. Enumerable.Repeat(empty, CacheKeys.Length + CrossKeys.Length)];
        using var first = _decoder.Run(options, DecoderInputs, inputs, FirstOutputs);

        // Ключи и значения энкодера нужны до конца фразы. Последующие шаги
        // заменяют только кэш декодера и обрабатывают ровно один новый токен.
        cached[0] = true;
        for (var i = 0; i < CrossKeys.Length; i++)
            inputs[4 + CacheKeys.Length + i] = first[1 + CacheKeys.Length + i];

        var tokens = new List<int>();
        IDisposableReadOnlyCollection<OrtValue>? previous = null;
        try
        {
            var limit = Math.Min(512, 3 * ids.Length + 12);
            for (var step = 0; step < limit; step++)
            {
                token.ThrowIfCancellationRequested();
                var active = previous ?? first;
                var next = BestToken(active[0].GetTensorDataAsSpan<float>());
                if (next == OfflineTranslationTokenizer.End) return _tokenizer.Decode(tokens);
                if (next == OfflineTranslationTokenizer.Unknown) return null;

                tokens.Add(next);
                word[0] = next;
                for (var i = 0; i < CacheKeys.Length; i++) inputs[4 + i] = active[1 + i];
                var output = _decoder.Run(options, DecoderInputs, inputs, StepOutputs);
                previous?.Dispose();
                previous = output;
            }
            return null; // Нет конца фразы. Частичный результат вставлять нельзя.
        }
        finally
        {
            previous?.Dispose();
        }
    }

    internal static int BestToken(ReadOnlySpan<float> logits)
    {
        // Большинство блоков из 62 тыс. оценок не содержит нового максимума.
        // При равенстве, как и в последовательном поиске, берём первый токен.
        logits = logits[..OfflineTranslationTokenizer.Start];
        var best = 0;
        var i = 0;
        if (Vector.IsHardwareAccelerated)
        {
            var maximum = new Vector<float>(logits[0]);
            for (; i <= logits.Length - Vector<float>.Count; i += Vector<float>.Count)
            {
                if (!Vector.GreaterThanAny(new Vector<float>(logits[i..]), maximum)) continue;
                for (var j = i; j < i + Vector<float>.Count; j++)
                    if (logits[j] > logits[best]) best = j;
                maximum = new Vector<float>(logits[best]);
            }
        }
        for (; i < logits.Length; i++)
            if (logits[i] > logits[best]) best = i;
        return best;
    }

    public void Dispose()
    {
        _decoder.Dispose();
        _encoder.Dispose();
    }
}
