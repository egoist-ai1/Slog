using System.Reflection;
using Egoist.Voice.Services;

namespace Egoist.Voice.Core;

internal static class TinyAsrModels
{
    // В Compact используются только заранее распакованные файлы. URI указывает на источник архива.
    private const string Source = "https://huggingface.co/TelegramMessenger/TinyASR/resolve/" +
        "7a22af6ecb5b28aab96afb92be6b528b079a4d7d/models/";

    internal static readonly ModelDescriptor Speech = new("tinyasr-en-ru-uk", "TinyASR · речь",
        ModelKind.Speech, new Uri(Source + "en-ru-uk.tzf.gz"), "en-ru-uk.tzf", 38_257_705,
        typeof(TinyAsrModels).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .SingleOrDefault(attribute => attribute.Key == "TinyAsrModelSha256")?.Value ??
            "78ab8bfdf294829dcc804ec9403283bb9ce4e69483ea59812c49ea5934b7ee69");
    internal static readonly ModelDescriptor Vad = new("tinyasr-vad", "Silero · активность речи",
        ModelKind.Speech, new Uri(Source + "silero_vad.onnx.gz"), "silero_vad.onnx", 2_204_103,
        "f6f4407b41e05e277e7f5cfd9b9ae957b1dfe763c6076a934734c0b448e09b31");
    internal static IReadOnlyList<ModelDescriptor> Create() => [Speech, Vad];
}
