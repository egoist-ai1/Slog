using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Egoist.Voice.Core;
using Egoist.Voice.Services;

const int Frame = 1280; // 80 мс без ожидания по часам
var phase = "profile";
try
{
    if (args.Length != 4 || !int.TryParse(args[1], out var releaseMs) || releaseMs is < -1 or > 1000 ||
        !int.TryParse(args[2], out var preRollMs) || preRollMs is < 0 or > 1000 ||
        !VoiceRuntimeProfile.IsPortable || VoiceRuntimeProfile.ModelName != "TinyASR" ||
        VoiceRuntimeProfile.DataRoot != Path.Combine(Environment.CurrentDirectory, "Data") ||
        !Path.IsPathFullyQualified(Environment.GetEnvironmentVariable("EGOIST_VOICE_MODELS_ROOT") ?? ""))
        return 2;
    using var privacy = AppLog.SuppressSensitiveData();
    var assembly = typeof(VoiceRuntimeProfile).Assembly;
    var version = FileVersionInfo.GetVersionInfo(assembly.Location).FileVersion;
    var previous = version == "3.9.9.0";
    if (!previous && version is not ("3.10.0.0" or "3.10.1.0" or "3.10.2.0" or "3.11.0.0")) return 2;
    var append = previous ? null : assembly.GetType("Egoist.Voice.Services.StreamingText", true)!
        .GetMethod("Complete", BindingFlags.NonPublic | BindingFlags.Static, [typeof(string), typeof(string)])!
        .CreateDelegate<Func<string, string, string>>();
    var checkDelivery = previous ? null : assembly.GetType("Egoist.Voice.Services.StreamingText", true)!
        .GetMethod("Complete", BindingFlags.NonPublic | BindingFlags.Static,
            [typeof(string), typeof(string), typeof(bool).MakeByRefType()])?.CreateDelegate<CompleteWithStatus>();

    phase = "warmup";
    using var models = new LocalModels();
    using var speech = (RussianSpeechQualityService)VoiceRuntimeProfile.CreateTranscription(models);
    var settings = DictationSettings.Default with { PreserveSpokenWords = true, UsePersonalHints = false };
    speech.SetTinyVocabulary(settings);
    var processor = new TranscriptPostProcessor(options: settings.ToPostProcessingOptions());
    await speech.WarmUpAsync(null, default);
    if (!speech.PrimaryAvailable || !speech.FormattingAvailable) return 3;
    using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    var rows = new List<object>();
    foreach (var (folder, expected) in Sets(args[0]))
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in File.ReadLines(Path.Combine(root, "reference.jsonl")))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            phase = "input";
            using var doc = JsonDocument.Parse(line);
            var reference = doc.RootElement.GetProperty("text").GetString()!;
            var path = Path.GetFullPath(doc.RootElement.GetProperty("audio").GetString()!, root);
            if (string.IsNullOrWhiteSpace(reference) || !path.StartsWith(root, StringComparison.OrdinalIgnoreCase) ||
                !path.EndsWith(".wav", StringComparison.OrdinalIgnoreCase) || !seen.Add(path) ||
                (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException();
            var audio = AudioSampleReader.ReadMono16Khz(path);
            if (audio.Length is 0 or > 60 * 16000) throw new InvalidDataException();
            digest.AppendData(SHA256.HashData(Encoding.UTF8.GetBytes(reference)));
            using (var file = File.OpenRead(path)) digest.AppendData(SHA256.HashData(file));
            var samples = new float[preRollMs * 16 + audio.Length];
            audio.CopyTo(samples, preRollMs * 16);
            var lastVoice = Array.FindLastIndex(samples, s => Math.Abs(s) > 0.004f);
            if (lastVoice < 0) throw new InvalidDataException();
            var release = releaseMs < 0 ? samples.Length : Math.Min(samples.Length, lastVoice + 1 + releaseMs * 16);
            // Для раннего отпускания ограничиваем остаток доступными 250 мс исходного WAV.
            if (samples.Length > release + 4000) Array.Resize(ref samples, release + 4000);

            phase = "stream";
            using var session = speech.OpenLiveSession() ?? throw new InvalidOperationException();
            var visible = "";
            var current = "";
            var firstMs = -1;
            for (int i = 0; i < release; i += Frame)
            {
                var end = Math.Min(i + Frame, release);
                current = session.Push(samples[i..end]);
                if (string.IsNullOrWhiteSpace(current)) continue;
                if (!previous)
                    current = processor.ProcessBeforeCorrections(TinyVocabulary.Format(current, true),
                        EntityProfile.General, allowStructure: false);
                if (string.IsNullOrWhiteSpace(current)) continue;
                if (firstMs < 0) firstMs = end / 16;
                visible = current;
            }
            // Диагностический Finish для 3.9.9 не входит в её продуктовый результат.
            if (release < samples.Length) session.Push(samples[release..]);
            var raw = session.Finish();
            var finish = processor.Process(TinyVocabulary.Format(raw, true));
            phase = "delivery";
            var filePass = previous || string.IsNullOrWhiteSpace(current) || string.IsNullOrWhiteSpace(raw);
            var final = filePass
                ? processor.Process((await ((ISampleTranscriptionService)speech)
                    .TranscribeSamplesAsync(samples, 16000, default)).Text)
                : finish;
            bool needsRecovery = false;
            var delivered = checkDelivery?.Invoke(visible, final, out needsRecovery) ?? append?.Invoke(visible, final) ?? final;
            if (!previous && !delivered.StartsWith(visible, StringComparison.Ordinal)) throw new InvalidDataException();

            phase = "score";
            var gold = RussianNumberNormalizer.Normalize(reference);
            var words = RecognitionScorer.Tokenize(gold, ScoringOptions.Default);
            if (words.Length == 0) throw new InvalidDataException();
            // У части синтетических эталонов отсутствует разметка пунктуации.
            var marks = reference.TrimEnd()[^1] is '.' or '!' or '?' ? BoundaryScore.Measure(reference, reference) : [];
            object Score(string text)
            {
                var normalized = RussianNumberNormalizer.Normalize(text);
                var tokens = RecognitionScorer.Tokenize(normalized, ScoringOptions.Default);
                return new
                {
                    errors = RecognitionScorer.Score(gold, normalized).WordErrors,
                    firstError = tokens.FirstOrDefault() == words[0] ? 0 : 1,
                    lastError = tokens.LastOrDefault() == words[^1] ? 0 : 1,
                    empty = tokens.Length == 0 ? 1 : 0,
                    terminalError = marks.Length > 0 && text.TrimEnd().LastOrDefault() != reference.TrimEnd()[^1] ? 1 : 0,
                    marks = marks.Length > 0 ? BoundaryScore.Measure(reference, text) : []
                };
            }
            rows.Add(new
            {
                words = words.Length, marks, firstMs, filePass, needsRecovery, release, samples = samples.Length,
                draft = Score(visible), rawFinish = Score(raw), finish = Score(finish), delivered = Score(delivered)
            });
            if (args[3] == "smoke" && rows.Count == 2) break;
        }
        if (args[3] == "smoke" && rows.Count == 2) break;
        if (expected.HasValue && expected.Value != seen.Count) throw new InvalidDataException();
    }
    if (rows.Count == 0) throw new InvalidDataException();
    File.WriteAllText("rows.json", JsonSerializer.Serialize(new
    {
        version, corpus = Convert.ToHexString(digest.GetHashAndReset()), rows,
        models = models.RequiredModels.Select(m => m.Sha256)
    }));
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine($"{phase}: {error.GetBaseException().GetType().Name}");
    return 1;
}

static (string Folder, int? Expected)[] Sets(string root) =>
    File.Exists(Path.Combine(root, "reference.jsonl"))
        ? [(root, null)]
        : [(Path.Combine(root, "holdout"), 24), (Path.Combine(root, "irina"), 24),
            (Path.Combine(root, "pavel"), 36)];

// TinyAsrEngine.Verify сверяет SHA-256 перед открытием. Никаких загрузок и служебных файлов рядом с моделью.
delegate string CompleteWithStatus(string visible, string final, out bool needsRecovery);

sealed class LocalModels : IModelManager
{
    public event EventHandler<ModelTransferProgress>? ProgressChanged { add { } remove { } }
    public IReadOnlyList<ModelDescriptor> RequiredModels { get; } = VoiceRuntimeProfile.Models;
    public bool AreAllModelsReady => true;
    public ModelTransferProgress? CurrentProgress => null;
    public Task DownloadRequiredModelsAsync(CancellationToken token) => throw new NotSupportedException();
    public void Dispose() { }
    public Task<string> EnsureModelAsync(ModelDescriptor model, IProgress<ModelTransferProgress>? progress,
        CancellationToken token) => RequiredModels.Contains(model)
            ? Task.FromResult(ModelManager.GetModelPath(VoiceRuntimeProfile.ModelsRoot, model))
            : throw new InvalidDataException();
}
