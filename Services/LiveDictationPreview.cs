using System.Threading.Channels;
using System.Security.Cryptography;
using System.Runtime.InteropServices;

namespace Egoist.Voice.Services;

// WPF владеет текущей записью. Только один потребитель открывает, использует
// и закрывает сессии ASR. В очереди ждёт максимум одно новое нажатие, без
// копий звука. Отпускание не ждёт незавершённый Push.
internal sealed class LiveDictationPreview(
    Func<ITinyAsrSession?> open, Func<long, int, float[]?> read) : IAsyncDisposable
{
    private sealed class Recording(long press, Task? warmup)
    {
        internal readonly long Press = press;
        internal readonly Task? Warmup = warmup;
        internal readonly TaskCompletionSource Stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal volatile string? Draft = string.Empty;
        internal Func<string, string>? Format;
        internal LiveSpeechTail? Tail;
    }

    private readonly Channel<Recording> _requests = Channel.CreateBounded<Recording>(new BoundedChannelOptions(1)
    {
        SingleReader = true,
        SingleWriter = true,
        FullMode = BoundedChannelFullMode.DropOldest
    });
    private Recording? _active;
    private Task? _worker;

    internal string? Draft => _active?.Draft;

    internal void Start(long press, Task? warmup, Func<string, string>? format = null)
    {
        Stop();
        var current = new Recording(press, warmup is { IsCompleted: false } ? warmup : null) { Format = format };
        if (!_requests.Writer.TryWrite(current)) return;
        _active = current;
        _worker ??= Task.Run(ConsumeAsync);
    }

    internal LiveSpeechTail? Detach()
    {
        if (_active is not { } current || string.IsNullOrWhiteSpace(current.Draft)) return null;
        var tail = new LiveSpeechTail();
        Volatile.Write(ref current.Tail, tail);
        Stop();
        return tail;
    }

    internal void Stop()
    {
        _active?.Stopped.TrySetResult();
        _active = null;
    }

    private async Task ConsumeAsync()
    {
        await foreach (var current in _requests.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            var stop = current.Stopped.Task;
            if (stop.IsCompleted) continue;
            try
            {
                var session = open();
                if (session is null && current.Warmup is { } warmup)
                {
                    await Task.WhenAny(warmup, stop).ConfigureAwait(false);
                    if (stop.IsCompleted) continue;
                    session = open();
                }
                if (session is null) continue;
                var offset = 0;
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                try
                {
                    string? last = null;
                    while (!stop.IsCompleted)
                    {
                        if (read(current.Press, offset) is not { Length: > 0 } samples)
                        {
                            await Task.Delay(string.IsNullOrEmpty(last) ? 32 : 64).ConfigureAwait(false);
                            continue;
                        }
                        try
                        {
                            if (stop.IsCompleted) break;
                            hash.AppendData(MemoryMarshal.AsBytes(samples.AsSpan()));
                            var draft = session.Push(samples);
                            offset += samples.Length;
                            if (!stop.IsCompleted && draft != last)
                            {
                                last = draft;
                                current.Draft = current.Format?.Invoke(draft) ?? draft;
                            }
                        }
                        finally { Array.Clear(samples); }
                    }
                    if (Volatile.Read(ref current.Tail) is { } tail &&
                        tail.Offer(session, offset, hash.GetHashAndReset())) session = null;
                }
                finally { session?.Dispose(); }
            }
            catch (Exception)
            {
                // Даже сообщение нативной ошибки может содержать слова диктовки.
                // Недоступность предпросмотра не прерывает основную запись.
            }
            finally { current.Draft = null; }
        }
    }

    public ValueTask DisposeAsync()
    {
        Stop();
        _requests.Writer.TryComplete();
        return new(_worker ?? Task.CompletedTask);
    }
}
