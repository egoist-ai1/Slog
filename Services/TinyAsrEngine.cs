using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using Egoist.Voice.Core;

namespace Egoist.Voice.Services;

/// <summary>Одна модель, независимые состояния для гипотезы на экране и окончательного текста.</summary>
internal sealed class TinyAsrEngine(IModelManager models) : IRecognitionEngine
{
    internal const int Beam = 8;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _load = new(1, 1);
    private volatile TinyAsrNative? _native;
    private volatile bool _disposed;
    private volatile TinyVocabulary _vocabulary = TinyVocabulary.Default;

    internal void SetVocabulary(DictationSettings settings) =>
        _vocabulary = TinyVocabulary.FromSettings(settings, new DictationSettingsService().DictionaryPath);

    internal void ReplaceVocabulary(TinyVocabulary snapshot) => _vocabulary = snapshot;

    public async Task WarmUpAsync(IProgress<ModelProgress>? progress, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (_native is not null) return;
        await _load.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_native is not null) return;
            var pack = await models.EnsureModelAsync(TinyAsrModels.Speech, null, cancellationToken).ConfigureAwait(false);
            var vad = await models.EnsureModelAsync(TinyAsrModels.Vad, null, cancellationToken).ConfigureAwait(false);
            progress?.Report(new ModelProgress("TinyASR", 50));
            await Task.Run(() => Initialize(pack, vad, cancellationToken), cancellationToken).ConfigureAwait(false);
            progress?.Report(new ModelProgress("TinyASR", 100));
        }
        finally { _load.Release(); }
    }

    private void Initialize(string pack, string vad, CancellationToken token)
    {
        var hash = typeof(TinyAsrEngine).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .SingleOrDefault(attribute => attribute.Key == "TinyAsrSha256")?.Value;
        // Даже при наличии .verified.json сверяем сами байты, удерживая файлы до конца загрузки.
        using var library = Verify(Path.Combine(AppContext.BaseDirectory, "tinyasr.dll"), hash);
        using var speech = Verify(pack, TinyAsrModels.Speech.Sha256);
        using var detector = Verify(vad, TinyAsrModels.Vad.Sha256);
        token.ThrowIfCancellationRequested();
        // Включая вызывающий поток. У превью отдельный последовательный декодер.
        var native = new TinyAsrNative(pack, vad, Math.Clamp(Environment.ProcessorCount / 2, 1, 2));
        try
        {
            _ = native.Transcribe(new float[6400], null, Beam, token);
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                ObjectDisposedException.ThrowIf(_disposed, this);
                _native = native;
            }
        }
        catch
        {
            native.Dispose();
            throw;
        }
    }

    internal static FileStream Verify(string path, string? hash)
    {
        if (hash is not { Length: 64 } || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Не удалось проверить комплект TinyASR.");
        var stream = File.OpenRead(path);
        try
        {
            if (!Convert.ToHexString(SHA256.HashData(stream)).Equals(hash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Файл TinyASR повреждён. Восстановите комплект целиком.");
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    internal ITinyAsrSession? OpenLiveSession(bool contextual = true)
    {
        var context = contextual ? _vocabulary.Context : null;
        lock (_gate)
            return _native?.OpenSession(context, beam: Beam, lowCpu: false);
    }

    internal Task<string> DecodeAsync(ReadOnlyMemory<float> samples, bool format, bool contextualTerms, CancellationToken token)
    {
        var vocabulary = _vocabulary;
        return Task.Run(() =>
        {
            var context = contextualTerms ? vocabulary.Context : null;
            var native = _native ?? throw new ObjectDisposedException(nameof(TinyAsrEngine));
            string decoded;
            if (samples.Length <= 30 * 16_000)
                decoded = native.Transcribe(samples, context, Beam, token);
            else
            {
                // Один снимок словаря на всю запись. Блоки до 19 с помещаются
                // в один проход TinyASR с запасом до внутренней границы в 20 с.
                var chunks = PlanLongTake(samples);
                var parts = new List<DecodedAudioChunk>(chunks.Count);
                foreach (var chunk in chunks)
                {
                    token.ThrowIfCancellationRequested();
                    var part = native.Transcribe(chunk.Samples, context, Beam, token);
                    if (!string.IsNullOrWhiteSpace(part)) parts.Add(chunk.WithText(part));
                }
                decoded = TranscriptChunkJoiner.Join(parts);
            }
            token.ThrowIfCancellationRequested();
            return TinyVocabulary.Format(decoded, format, contextualTerms);
        }, token);
    }

    internal static IReadOnlyList<GigaAmAudioChunk> PlanLongTake(ReadOnlyMemory<float> audio) =>
        GigaAmAudioChunker.Split(audio, 16_000, 19, requirePause: true);

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _native?.Dispose();
            _native = null;
        }
    }
}
