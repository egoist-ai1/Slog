using System.IO;
using Egoist.Voice.Services;

namespace Egoist.Voice.Core;

/// <summary>The portable marker is shipped with the CPU/Russian payload; installed builds are unchanged.</summary>
public static class VoiceRuntimeProfile
{
    public const string PortableMarker = "egoist-voice.portable";
    // Флаги старой установки не переписываем. Личный пакет уже подготовлен
    // со словарём, явное отключение подсказок в профиле имеет приоритет.
    public static bool PersonalTiny { get; } = typeof(VoiceRuntimeProfile).Assembly
        .GetCustomAttributes(typeof(System.Reflection.AssemblyMetadataAttribute), false)
        .OfType<System.Reflection.AssemblyMetadataAttribute>()
        .Any(a => a.Key == "TinyAsrModelSha256" && a.Value is { Length: 64 });
#if COMPACT_PORTABLE
    public static bool IsPortable => true;
#else
    public static bool IsPortable { get; } = File.Exists(Path.Combine(AppContext.BaseDirectory, PortableMarker));
#endif
    public static string DataRoot => Environment.GetEnvironmentVariable("EGOIST_VOICE_DATA_ROOT") is { Length: > 0 } diagnosticRoot
        ? Path.GetFullPath(diagnosticRoot)
        : IsPortable
        ? Path.Combine(AppContext.BaseDirectory, "Data")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EgoistVoice");
    public static string ModelsRoot => Environment.GetEnvironmentVariable("EGOIST_VOICE_MODELS_ROOT") is { Length: > 0 } diagnosticModels
        ? Path.GetFullPath(diagnosticModels)
        : IsPortable
        ? Path.Combine(AppContext.BaseDirectory, "Models")
        : Path.Combine(DataRoot, "Models");
#if TINY_ASR
    public static bool ManagesWindowsStartup => string.Equals(Environment.ProcessPath,
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs", "Egoist Voice Compact", "Egoist.Voice.exe"), StringComparison.OrdinalIgnoreCase);
    public static string ModelName => "TinyASR";
    public static IReadOnlyList<ModelDescriptor> Models => TinyAsrModels.Create();
    public static string ModelLabel => "TinyASR · русский";
    public static string Label => ModelLabel + " · офлайн";
    public static ITranscriptionService CreateTranscription(IModelManager manager) =>
        new RussianSpeechQualityService(new TinyAsrEngine(manager));
#else
    public static bool ManagesWindowsStartup => true;
    public static string ModelName => "GigaAM v4";
    public static string ModelLabel => "GigaAM v4 · русский и английский";
    public static IReadOnlyList<ModelDescriptor> Models => GigaAmV4Models.Create();
    public static string Label => IsPortable ? "Русский и английский · GigaAM v4 · офлайн" : "Полная версия · GigaAM v4";
    public static ITranscriptionService CreateTranscription(IModelManager manager) =>
        new RussianSpeechQualityService(new GigaAmV4TranscriptionService(manager));
#endif
}
