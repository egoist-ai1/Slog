using Egoist.Voice.Services;

namespace Egoist.Voice.Core;

internal static class GigaAmV4Models
{
    private const string Source = "https://huggingface.co/ai-babai/gigaam-v4-onnx/resolve/b383b237364db47ff2e0682cde51be5396c97b7b/";
    internal const string EngineName = "GigaAM v4 RNNT";
    internal const int MaxChunkSeconds = 20;

    /// <summary>Оптимальное число потоков энкодера: половина логических ядер, но в пределах 2..6 (по замерам p95 на 110 клипах).</summary>
    internal static int GetDefaultThreads(int processorCount) => Math.Clamp(processorCount / 2, 2, 6);

    internal static int GetDecoderThreads(int encoderThreads) => encoderThreads switch
    {
        <= 1 => 1,
        < 6 => 2,
        _ => 4
    };

    internal static readonly ModelDescriptor Frontend = Asset(
        "frontend", "признаки", "ctc-e2e/preprocessor.onnx", "gigaam_v4_preprocessor.onnx",
        456_066, "16766f24ee0b35f680854a1798e65dfc011fe818094b3e29c9fc3a86871d3a7b");

    internal static readonly ModelDescriptor Encoder = Asset(
        "int8", "ядро", "rnnt/v4_rnnt_encoder.int8.onnx", "v4_rnnt_encoder.int8.onnx",
        242_532_777, "4cc7dd3e2a5f1503239df920976d419287f67df87f1849fff0c34ce4b3d58e20");

    internal static readonly ModelDescriptor Decoder = Asset(
        "advance", "декодер слов и пунктуации", "rnnt/v4_rnnt_advance.onnx", "v4_rnnt_advance.onnx",
        12_753_376, "d992302d83f03367202d4200cbdf2f74e65cb36d1e553f5ce330e73f26949b45");

    internal static readonly ModelDescriptor RawVocabulary = Asset(
        "tokens-raw", "словарь дословного вывода", "rnnt-streaming-640ms/tokens.raw.txt", "gigaam_v4_tokens_raw.txt",
        10_789, "531ead751cc5929eb9dc5876de762c6a428139218ccd13f6eb8e2cc5be362a5e");

    internal static readonly ModelDescriptor FormattedVocabulary = Asset(
        "tokens-e2e", "словарь оформленного вывода", "rnnt-streaming-640ms/tokens.e2e.txt", "gigaam_v4_tokens_e2e.txt",
        9_982, "4af4f59269ff664ea6a55838b12fa0cb5e07bd5e019202b4d38b3fbc9275e923");

    internal static IReadOnlyList<ModelDescriptor> Create() =>
        [Frontend, Encoder, Decoder, RawVocabulary, FormattedVocabulary];

    private static ModelDescriptor Asset(string id, string label, string path, string name, int size, string hash) =>
        new($"gigaam-v4-rnnt-{id}-v1", $"GigaAM v4 · {label}", ModelKind.Speech,
            new Uri(Source + path), name, size, hash);
}
