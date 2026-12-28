using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Egoist.Voice.Core;

namespace Egoist.Voice.Services;

// Передаём уже открытый декодер от потока к завершению этой же записи.
// Для другого преобразователя и обрезанного буфера остаётся обычный путь.
internal sealed class LiveSpeechTail : IDisposable
{
    private readonly object _gate = new();
    private ITinyAsrSession? _session;
    private int _offset;
    private byte[]? _digest;
    private bool _closed;
    private readonly TaskCompletionSource _offered = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal bool Offer(ITinyAsrSession session, int offset, byte[] digest)
    {
        lock (_gate)
        {
            if (_closed || _session is not null) return false;
            _session = session;
            _offset = offset;
            _digest = digest;
            _offered.TrySetResult();
            return true;
        }
    }

    internal async Task<TranscriptionResult?> CompleteAsync(float[] audio, int rate, bool punctuation,
        bool contextual, CancellationToken token)
    {
        try { await _offered.Task.WaitAsync(TimeSpan.FromMilliseconds(100), token).ConfigureAwait(false); }
        catch (TimeoutException) { Dispose(); return null; }
        ITinyAsrSession? session;
        lock (_gate)
        {
            session = _session;
            _session = null;
            _closed = true;
        }
        if (session is null) return null;
        // Всегда освобождаем декодер, даже при отмене до старта потока.
        return await Task.Run<TranscriptionResult?>(() =>
        {
            using (session)
            {
                var started = Stopwatch.GetTimestamp();
                try
                {
                    token.ThrowIfCancellationRequested();
                    if (rate != 16000 || _offset <= 0 || _offset > audio.Length || audio.Length - _offset > rate * 2 ||
                        _digest is null || !SHA256.HashData(MemoryMarshal.AsBytes(audio.AsSpan(0, _offset)))
                            .AsSpan().SequenceEqual(_digest)) return null;
                    if (_offset != audio.Length)
                    {
                        var tail = audio[_offset..];
                        try { session.Push(tail); }
                        finally { Array.Clear(tail); }
                    }
                    token.ThrowIfCancellationRequested();
                    var result = session.Finish();
                    token.ThrowIfCancellationRequested();
                    if (string.IsNullOrWhiteSpace(result)) return null;
                    var formatted = TinyVocabulary.Format(result, punctuation, contextual);
                    return new TranscriptionResult(formatted, Stopwatch.GetElapsedTime(started))
                    {
                        AudioFormatting = punctuation ? AudioFormattingStatus.Completed : AudioFormattingStatus.NotRequested
                    };
                }
                catch (Exception e) when (e is not OperationCanceledException and not OutOfMemoryException)
                {
                    token.ThrowIfCancellationRequested();
                    return null;
                }
                finally { if (_digest is not null) Array.Clear(_digest); }
            }
        }).ConfigureAwait(false);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            _session?.Dispose();
            _session = null;
            if (_digest is not null) Array.Clear(_digest);
        }
    }
}
