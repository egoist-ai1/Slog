using System.Diagnostics;
using System.Runtime.InteropServices;
using Egoist.Voice.Core;

namespace Egoist.Voice.Services;

// Результат принадлежит единственной записи. До сверки полного входа GigaAM
// его нельзя передавать в оформление, историю или доставку.
internal sealed class PreparedDecode(float[] normalized, bool format, bool terms,
    (string Raw, string Formatted) result) : IDisposable
{
    internal double InferenceMs { get; init; }
    internal double CpuMs { get; init; }
    private readonly ReadOnlyMemory<float> _input = GigaAmV4Inference.TrimExcessOuterSilence(normalized);
    internal (string Raw, string Formatted) Result => result;

    internal static bool HasStableTrim(float[] samples)
    {
        // Если обрезка зависит от длины ещё не пришедшей тишины, декодер
        // может дважды обработать одну фразу. Требуем достаточный запас слева.
        var trimmed = GigaAmV4Inference.TrimExcessOuterSilence(samples);
        return MemoryMarshal.TryGetArray(trimmed, out var segment) &&
            segment.Offset >= GigaAmV4Inference.OuterSilenceMinTrimSamples;
    }

    internal bool Matches(ReadOnlyMemory<float> audio, bool punctuation, bool contextualTerms)
    {
        if (punctuation != format || contextualTerms != terms || _input.IsEmpty) return false;
        var final = GigaAmV4Inference.TrimExcessOuterSilence(audio);
        return MemoryMarshal.AsBytes(_input.Span).SequenceEqual(MemoryMarshal.AsBytes(final.Span));
    }

    public void Dispose() => Array.Clear(normalized);
}

public sealed partial class RussianSpeechQualityService
{
    private readonly TailPreparationPolicy _tailPolicy = new();
    private sealed record TailObservation(TailPreparationDecision Decision, double? BusyPercent);
    private volatile TailObservation? _lastTail;
    // Диагностика последней завершённой попытки. Решение для текущей фразы
    // не зависит от порядка завершения соседних попыток.
    internal TailPreparationDecision LastTailDecision => _lastTail?.Decision ?? TailPreparationDecision.NotReady;
    internal double? LastTailBusyPercent => _lastTail?.BusyPercent;

    // Один проход в конце паузы, без периодического опроса. У устройства
    // остаётся время отдать тихое продолжение. При занятости не встаём в очередь.
    internal async Task<PreparedDecode?> PrepareDuringTailAsync(AudioCaptureService capture,
        long release, Task stopping, CancellationToken token,
        TailPreparationMode mode = TailPreparationMode.Adaptive)
    {
        var decision = TailPreparationDecision.NotReady;
        double? busy = null;
        float[]? snapshot = null;
        try
        {
            if (mode == TailPreparationMode.Never)
            {
                decision = TailPreparationDecision.Disabled;
                return null;
            }
            if (_primary is not GigaAmV4TranscriptionService engine || _formatter is not null ||
                release <= 0 || stopping.IsCompleted || !PrimaryAvailable) return null;
            var adaptive = mode == TailPreparationMode.Adaptive;
            var start = adaptive ? RecognitionDiagnostics.CaptureSystem() : default;
            decision = TailPreparationDecision.NoPause;
            if (!await capture.WaitForSettledSpeechAsync(release, stopping, token, adaptive).ConfigureAwait(false) ||
                stopping.IsCompleted) return null;
            token.ThrowIfCancellationRequested();
            if (adaptive)
            {
                var end = RecognitionDiagnostics.CaptureSystem();
                busy = TailPreparationPolicy.Sample(start, end);
                decision = TailPreparationDecision.NoMeasurement;
                if (busy is null) return null;
                decision = TailPreparationDecision.HighLoad;
                if (_tailPolicy.Defer(busy.Value, release, end.Timestamp)) return null;
            }
            decision = TailPreparationDecision.Busy;
            if (!await _operation.WaitAsync(0, token).ConfigureAwait(false)) return null;
            try
            {
                if (!PrimaryAvailable || stopping.IsCompleted) return null;
                decision = TailPreparationDecision.UnstableInput;
                snapshot = capture.TryCopySettledSpeech(release, adaptive);
                if (snapshot is null || !PreparedDecode.HasStableTrim(snapshot)) return null;
                // Подъём тихого сигнала зависит от всей записи. Не пытаемся
                // угадать коэффициент по незаконченному фрагменту.
                if (QuietSpeechNormalizer.RequiresGain(snapshot, out _))
                {
                    decision = TailPreparationDecision.QuietGain;
                    return null;
                }
                var format = FormatSpeechPunctuation;
                var terms = UseContextualTerms;
                var before = RecognitionDiagnostics.Capture();
                if (stopping.IsCompleted) return null;
                var result = await engine.DecodeAsync(snapshot, format, terms, token).ConfigureAwait(false);
                var after = RecognitionDiagnostics.Capture();
                token.ThrowIfCancellationRequested();
                var ready = new PreparedDecode(snapshot, format, terms, result)
                {
                    InferenceMs = Stopwatch.GetElapsedTime(before.Timestamp, after.Timestamp).TotalMilliseconds,
                    CpuMs = after.ProcessCpuMs - before.ProcessCpuMs
                };
                snapshot = null;
                decision = TailPreparationDecision.Prepared;
                return ready;
            }
            finally { _operation.Release(); }
        }
        catch (OperationCanceledException)
        {
            decision = TailPreparationDecision.Cancelled;
            return null;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            decision = TailPreparationDecision.Failed;
            AppLog.Write($"Early recognition skipped: {error.GetType().Name}");
            return null;
        }
        finally
        {
            if (snapshot is not null) Array.Clear(snapshot);
            _lastTail = new TailObservation(decision, busy);
        }
    }
}
