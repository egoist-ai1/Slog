using System.Diagnostics;
using Egoist.Voice.Core;

namespace Egoist.Voice.Services;

internal sealed class GigaAmV4TranscriptionService(IModelManager modelManager, int? threads = null) : IRussianDualHeadEngine
{
    private readonly int _threads = Math.Clamp(threads ?? GigaAmV4Models.GetDefaultThreads(Environment.ProcessorCount), 1, 12);
    private readonly SemaphoreSlim _initialization = new(1, 1);
    private readonly SemaphoreSlim _decodeQueue = new(1, 1);
    private readonly object _inferenceLock = new();
    private GigaAmV4Inference? _inference;
    private volatile bool _disposed;

    public string EngineName => GigaAmV4Models.EngineName;
    internal bool UsesLocalEncoder => Volatile.Read(ref _inference)?.UsesLocalEncoder == true;
    internal bool UsesAttentionGraph => Volatile.Read(ref _inference)?.UsesAttentionGraph == true;

    public async Task WarmUpAsync(IProgress<ModelProgress>? progress, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _inference) is not null) return;

        await _initialization.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (Volatile.Read(ref _inference) is not null) return;
            var paths = new Dictionary<ModelDescriptor, string>();
            foreach (var model in GigaAmV4Models.Create())
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                var modelProgress = progress is null ? null : new Progress<ModelTransferProgress>(
                    value => progress.Report(new ModelProgress(value.ModelName, value.OverallPercentage)));
                paths.Add(model, await modelManager.EnsureModelAsync(model, modelProgress, cancellationToken)
                    .ConfigureAwait(false));
            }
            await Task.Run(() => Initialize(paths, cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _initialization.Release();
        }
    }

    private void Initialize(Dictionary<ModelDescriptor, string> paths, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);
        GigaAmV4Inference Create(bool allowLocalEncoder) => new(paths[GigaAmV4Models.Frontend], paths[GigaAmV4Models.Encoder],
            paths[GigaAmV4Models.Decoder], paths[GigaAmV4Models.RawVocabulary], paths[GigaAmV4Models.FormattedVocabulary],
            _threads, RussianSpeechQualityService.PrepareTextProcessing, cancellationToken, allowLocalEncoder);
        // Негромкий синтетический сигнал прогревает все три графа без микрофона.
        var probe = new float[1600];
        for (var index = 0; index < probe.Length; index++) probe[index] = 0.03f * MathF.Sin(index * 0.16f);
        var inference = Create(true);
        try
        {
            try
            {
                _ = inference.Decode(probe, includeFormatting: true, cancellationToken);
            }
            catch (Exception error) when (inference.UsesLocalEncoder &&
                error is not (OutOfMemoryException or OperationCanceledException))
            {
                inference.Dispose();
                inference = null;
                cancellationToken.ThrowIfCancellationRequested();
                ObjectDisposedException.ThrowIf(_disposed, this);
                inference = Create(false);
                _ = inference.Decode(probe, includeFormatting: true, cancellationToken);
            }
            lock (_inferenceLock)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ObjectDisposedException.ThrowIf(_disposed, this);
                Volatile.Write(ref _inference, inference);
            }
        }
        catch
        {
            inference?.Dispose();
            throw;
        }
        if (inference.UsesLocalEncoder) AppLog.Write("Local prepacked encoder loaded.");
        if (inference.UsesAttentionGraph) AppLog.Write("Specialized attention graph loaded.");
        AppLog.Write($"Russian ASR ready: engine={EngineName}");
        AppLog.Write($"Russian formatter ready: engine={EngineName}");
    }

    public Task<(string Raw, string Formatted)> DecodeAsync(
        ReadOnlyMemory<float> samples, bool format, CancellationToken cancellationToken) =>
        DecodeAsync(samples, format, contextualTerms: false, cancellationToken);

    public async Task<(string Raw, string Formatted)> DecodeAsync(
        ReadOnlyMemory<float> samples, bool format, bool contextualTerms, CancellationToken cancellationToken)
    {
        // Очередь ждёт асинхронно. Отменённая фраза освобождает свой буфер,
        // даже если предыдущая ещё выполняется внутри ONNX Runtime.
        await _decodeQueue.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Чтение файла и подготовка PCM уже выполняются в пуле. Не ставим
            // готовый фрагмент в очередь ещё раз. Из UI уходим на обычный поток пула.
            if (!Thread.CurrentThread.IsThreadPoolThread || SynchronizationContext.Current is not null ||
                TaskScheduler.Current != TaskScheduler.Default)
                await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            lock (_inferenceLock)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ObjectDisposedException.ThrowIf(_disposed, this);
                var inference = _inference ?? throw new InvalidOperationException("Модель GigaAM v4 ещё не готова.");
                return inference.Decode(samples, format, cancellationToken, contextualTerms);
            }
        }
        finally
        {
            _decodeQueue.Release();
        }
    }

    public async Task<TranscriptionResult> TranscribeSamplesAsync(
        float[] samples, int sampleRate, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(samples);
        if (sampleRate != RussianAsrProfile.SampleRate)
            throw new ArgumentException("Ожидается 16000 Гц.", nameof(sampleRate));
        var started = Stopwatch.StartNew();
        await WarmUpAsync(null, cancellationToken).ConfigureAwait(false);
        var chunks = GigaAmAudioChunker.Split(samples, sampleRate, GigaAmV4Models.MaxChunkSeconds);
        var decoded = await DecodeRawAsync(chunks, cancellationToken).ConfigureAwait(false);
        return new TranscriptionResult(decoded, started.Elapsed);
    }

    public async Task<TranscriptionResult> TranscribeAsync(
        string audioPath, IProgress<ModelProgress>? progress, CancellationToken cancellationToken)
    {
        var started = Stopwatch.StartNew();
        await WarmUpAsync(progress, cancellationToken).ConfigureAwait(false);
        var decoded = await Task.Run(() => DecodeRawAsync(AudioSampleReader.ReadChunks(audioPath, cancellationToken, GigaAmV4Models.MaxChunkSeconds),
            cancellationToken), cancellationToken).ConfigureAwait(false);
        return new TranscriptionResult(decoded, started.Elapsed);
    }

    private async Task<string> DecodeRawAsync(IEnumerable<GigaAmAudioChunk> chunks, CancellationToken cancellationToken)
    {
        var decoded = new List<DecodedAudioChunk>();
        foreach (var chunk in chunks)
        {
            var result = await DecodeAsync(chunk.Samples,
                format: false, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(result.Raw))
                decoded.Add(chunk.WithText(result.Raw));
        }
        return TranscriptChunkJoiner.Join(decoded);
    }

    public void Dispose()
    {
        lock (_inferenceLock)
        {
            if (_disposed) return;
            _disposed = true;
            _inference?.Dispose();
            _inference = null;
        }
    }
}
