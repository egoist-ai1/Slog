using System.Buffers;
using System.IO;
using NAudio.Wave;

namespace Egoist.Voice.Services;

internal sealed class CapturedPcm(byte[] buffer, int length, int preRollBytes) : IDisposable
{
    private byte[]? _buffer = buffer;
    private StreamingCaptureConverter? _converter;

    internal CapturedPcm(StreamingCaptureConverter converter, int preRollBytes)
        : this([], 0, preRollBytes) => _converter = converter;

    internal ReadOnlyMemory<byte> Bytes =>
        (_buffer ?? throw new ObjectDisposedException(nameof(CapturedPcm))).AsMemory(0, length);
    internal int PreRollBytes { get; } = preRollBytes;

    internal float[] Convert(WaveFormat format) => _converter is { } converter
        ? converter.Complete()
        : AudioCaptureService.ConvertToMono16Khz(Bytes, format);

    public void Dispose()
    {
        Interlocked.Exchange(ref _converter, null)?.Dispose();
        var owned = Interlocked.Exchange(ref _buffer, null);
        if (owned is not null)
        {
            Array.Clear(owned, 0, length);
        }
    }
}

internal sealed class CaptureSessionBuffer
{
    private readonly PcmByteRingBuffer _preRoll;
    private readonly WaveFormat? _format;
    private readonly Queue<ChunkMark> _marks = new();
    private double _previousQuietRms = -1;
    private long _lastSoftOnset;
    private long _lastQuietRise;
    private readonly int _blockAlign;
    private readonly int _bytesPerSecond;
    private StreamingCaptureConverter? _converter;
    private MemoryStream? _session;
    private int _sessionPreRollBytes;
    // Абсолютная позиция конца последней завершённой записи: следующая не заходит раньше неё.
    private long _lastSessionEnd;
    // Конец данных, реально записанных в текущую сессию (абсолютная позиция кольца).
    private long _sessionEnd;
    private long _sessionStart;
    private long _pressTimestamp;
    // Момент нажатия следующей записи: байты после него в эту сессию не пишутся.
    private long? _tailCap;
    private bool _capReached;

    // Отметка одного колбэка: диапазон байтов кольца и момент его прихода.
    private readonly record struct ChunkMark(
        long StartOffset, long EndOffset, long StartTimestamp, long EndTimestamp, bool Silent, bool ClearSpeech);

    internal CaptureSessionBuffer(int preRollCapacity, int blockAlign, WaveFormat? format = null)
    {
        _preRoll = new PcmByteRingBuffer(preRollCapacity, blockAlign);
        _format = format;
        _blockAlign = Math.Max(1, blockAlign);
        _bytesPerSecond = format?.AverageBytesPerSecond ?? 0;
    }

    internal bool IsSessionActive => _session is not null || _converter is not null;
    internal long? TailCap => _tailCap;
    internal long RetainedSampleBytes => _converter?.RetainedSampleBytes ?? _session?.Length ?? 0;

    internal byte[]? RentLiveWindow(ref long previousOffset, out int length) =>
        RentLiveWindow(ref previousOffset, out length, out _);

    internal byte[]? RentLiveWindow(ref long previousOffset, out int length, out long windowStart)
    {
        length = 0;
        windowStart = 0;
        if (_converter is null || _capReached ||
            _sessionEnd - Math.Max(_sessionStart, previousOffset) < _bytesPerSecond / 5)
            return null;
        // Один проход с контекстом паузы помогает пунктуации. Дальнейшая тишина
        // не должна снова копировать PCM и занимать оба декодера.
        var lastSpeechEnd = 0L;
        foreach (var mark in _marks)
        {
            if (!mark.Silent && mark.StartOffset < _sessionEnd && mark.EndOffset > _sessionStart)
                lastSpeechEnd = Math.Min(mark.EndOffset, _sessionEnd);
        }
        if (lastSpeechEnd == 0 || previousOffset >= lastSpeechEnd + _bytesPerSecond / 5) return null;

        var maximum = (long)_bytesPerSecond * 8 / 5;
        maximum -= maximum % _blockAlign;
        windowStart = Math.Max(Math.Max(_sessionStart, _preRoll.OldestOffset), _sessionEnd - maximum);
        length = (int)(_sessionEnd - windowStart);
        if (length == 0) return null;
        var result = ArrayPool<byte>.Shared.Rent(length);
        _preRoll.CopyFrom(windowStart, result.AsSpan(0, length));
        previousOffset = _sessionEnd;
        return result;
    }

    internal void Begin(int initialCapacity)
    {
        _tailCap = null;
        BeginFrom(initialCapacity, _preRoll.OldestOffset, _preRoll.TotalWritten);
        _pressTimestamp = 0;
    }

    /// <summary>
    /// Отсечка хвоста: в текущую сессию попадают только байты, пришедшие до этого момента; остальное
    /// принадлежит следующей записи. Хвост считается законченным, как только буфер дошёл до отсечки.
    /// </summary>
    internal void CapTail(long pressTimestamp)
    {
        if (!IsSessionActive || pressTimestamp <= _pressTimestamp ||
            (_tailCap is { } earlier && earlier <= pressTimestamp)) return;
        _tailCap = pressTimestamp;
        if (_marks.Count == 0 || _marks.Last().EndTimestamp < pressTimestamp || _bytesPerSecond <= 0) return;

        // Поток ввода может получить нажатие после того, как WASAPI уже передал
        // начало следующей фразы. Сохраняем его в кольце, но не отдаём в первый результат.
        _capReached = true;
        _sessionEnd = Math.Clamp(OffsetAt(pressTimestamp), _sessionStart, _sessionEnd);
        var keptBytes = _sessionEnd - _sessionStart;
        _sessionPreRollBytes = (int)Math.Min(_sessionPreRollBytes, keptBytes);
        _converter?.LimitOutput((int)Math.Min(int.MaxValue,
            keptBytes * (double)AudioCaptureService.OutputSampleRate / _bytesPerSecond));
    }

    /// <summary>
    /// Начало записи — pressTimestamp минус preRoll, но не раньше конца предыдущей записи и не
    /// раньше самого старого байта кольца.
    /// </summary>
    internal void Begin(int initialCapacity, long pressTimestamp, TimeSpan preRoll, long? capTimestamp = null)
    {
        var from = pressTimestamp - (long)(preRoll.TotalSeconds * System.Diagnostics.Stopwatch.Frequency);
        // Отсечка от нажатия этой же записи (или более ранняя) устарела.
        _tailCap = capTimestamp > pressTimestamp ? capTimestamp : null;
        var through = _tailCap is { } cap ? OffsetAt(cap) : _preRoll.TotalWritten;
        BeginFrom(initialCapacity, Math.Max(OffsetAt(from), _lastSessionEnd), through);
        // При задержанном старте часть кольца уже содержит речь после нажатия.
        _sessionPreRollBytes = (int)Math.Clamp(OffsetAt(pressTimestamp) - _sessionStart, 0, _sessionPreRollBytes);
        _capReached = _tailCap is { } end && _marks.Count > 0 && _marks.Last().EndTimestamp >= end;
        _pressTimestamp = pressTimestamp;
    }

    // Байтовая позиция кольца, соответствующая моменту времени (с интерполяцией внутри колбэка).
    private long OffsetAt(long timestamp)
    {
        foreach (var mark in _marks)
        {
            if (timestamp >= mark.EndTimestamp) continue;
            if (timestamp <= mark.StartTimestamp || _bytesPerSecond <= 0) return mark.StartOffset;
            var bytes = (long)((timestamp - mark.StartTimestamp)
                * (double)_bytesPerSecond / System.Diagnostics.Stopwatch.Frequency);
            return Math.Min(mark.EndOffset, mark.StartOffset + (bytes - (bytes % _blockAlign)));
        }
        return _preRoll.TotalWritten;
    }

    // Даже после паузы до отпускания ждём пакет с возможным окончанием на +210 мс.
    private const double ConfirmedSpeechTailSeconds = 0.220;
    private const double ConfirmedSpeechSeconds = 0.060;
    private const double ConfirmedPauseSeconds = 0.040;
    private const double ClearSpeechSeconds = 0.120;
    private const double ClearSpeechPauseSeconds = 0.020;

    /// <summary>Пауза после речи сокращает ожидание. Любой звук после отпускания отменяет сокращение.</summary>
    internal bool IsTailComplete(long releaseTimestamp, TimeSpan minimum, TimeSpan silence, TimeSpan maximum)
    {
        if (_marks.Count == 0) return false;
        var lastTimestamp = _marks.Last().EndTimestamp;
        // Следующая запись уже нажата: дальше этот хвост не нужен, ждать минимум нечего.
        if (_tailCap is { } cap && lastTimestamp >= cap) return true;
        var frequency = (double)System.Diagnostics.Stopwatch.Frequency;
        var elapsed = (lastTimestamp - releaseTimestamp) / frequency;
        if (elapsed >= maximum.TotalSeconds) return true;
        var confirmedMinimum = Math.Min(minimum.TotalSeconds, ConfirmedSpeechTailSeconds);
        if (elapsed < confirmedMinimum) return false;
        var canFinishEarly = elapsed < minimum.TotalSeconds;

        long preReleaseSilent = 0;
        long postReleaseSilent = 0;
        var countedThrough = _pressTimestamp;
        long speechTicks = 0;
        long clearSpeechTicks = 0;
        var silentPackets = 0;
        var sawPreReleaseSpeech = false;
        var hadPostReleaseSpeech = false;
        foreach (var mark in _marks)
        {
            // Не засчитываем речь и тишину из прошлой сессии / pre-roll до старта текущей записи.
            if (IsSessionActive && (mark.EndOffset <= _sessionStart || mark.EndTimestamp <= _pressTimestamp)) continue;
            // Метки задержанных пакетов могут перекрываться даже на границе
            // отпускания. Каждый интервал учитываем один раз по обе стороны Up.
            var start = Math.Max(mark.StartTimestamp, countedThrough);
            countedThrough = Math.Max(countedThrough, mark.EndTimestamp);
            if (mark.EndTimestamp <= releaseTimestamp)
            {
                if (!canFinishEarly) continue;
                var duration = Math.Max(0, mark.EndTimestamp - start);
                if (mark.Silent)
                {
                    if (sawPreReleaseSpeech) preReleaseSilent += duration;
                }
                else if (mark.StartTimestamp >= _pressTimestamp)
                {
                    sawPreReleaseSpeech = true;
                    speechTicks += duration;
                    if (preReleaseSilent > 0) clearSpeechTicks = 0;
                    clearSpeechTicks = mark.ClearSpeech ? clearSpeechTicks + duration : 0;
                    preReleaseSilent = 0;
                }
                continue;
            }
            if (mark.Silent)
            {
                var afterRelease = Math.Max(start, releaseTimestamp);
                if (mark.EndTimestamp > afterRelease)
                {
                    postReleaseSilent += mark.EndTimestamp - afterRelease;
                    if (mark.StartTimestamp >= releaseTimestamp) silentPackets++;
                }
                if (sawPreReleaseSpeech && start < releaseTimestamp)
                    preReleaseSilent += releaseTimestamp - start;
            }
            else
            {
                postReleaseSilent = 0;
                hadPostReleaseSpeech = true;
            }
        }

        var quietAfterRelease = postReleaseSilent / frequency;
        if (quietAfterRelease < silence.TotalSeconds) return false;
        if (!canFinishEarly) return true;

        // Только подтверждённая речь и несколько реальных пакетов после отпускания.
        // Короткую паузу принимаем после непрерывного отчётливого сигнала.
        if (hadPostReleaseSpeech || quietAfterRelease < confirmedMinimum || silentPackets < 3) return false;
        // Даже рост на ~1 дБ в последнем тихом пакете может быть началом
        // согласного. Дождаться обычного минимума, не продлевая шум до 900 мс.
        if (_lastSoftOnset > releaseTimestamp && (lastTimestamp - _lastSoftOnset) / frequency < 0.040)
            return false;
        var quietBeforeRelease = preReleaseSilent / frequency;
        if (quietBeforeRelease >= ConfirmedPauseSeconds && speechTicks / frequency >= ConfirmedSpeechSeconds)
            return true;
        // При сокращённой паузе до отпускания не рискуем даже при малом росте
        // в последних пакетах. Иначе можно остановиться до усиления согласного.
        return quietBeforeRelease >= ClearSpeechPauseSeconds && clearSpeechTicks / frequency >= ClearSpeechSeconds &&
            (_lastQuietRise <= releaseTimestamp || (lastTimestamp - _lastQuietRise) / frequency >= 0.040);
    }

    private void BeginFrom(int initialCapacity, long fromOffset, long throughOffset)
    {
        if (IsSessionActive)
        {
            throw new InvalidOperationException("Session already active.");
        }
        var preRollLength = _preRoll.GetReadableSegments(fromOffset, throughOffset, out var first, out var second);
        if (_format is not null)
        {
            _converter = new StreamingCaptureConverter(_format);
            if (!first.IsEmpty) _converter.Append(first);
            if (!second.IsEmpty) _converter.Append(second);
        }
        else
        {
            _session = new MemoryStream(Math.Max(initialCapacity, preRollLength + 4096));
            if (!first.IsEmpty) _session.Write(first);
            if (!second.IsEmpty) _session.Write(second);
        }
        _sessionPreRollBytes = preRollLength;
        _sessionStart = Math.Clamp(fromOffset, _preRoll.OldestOffset, _preRoll.TotalWritten);
        _sessionEnd = _sessionStart + preRollLength;
        _capReached = false;
    }

    internal void Append(ReadOnlySpan<byte> bytes) =>
        Append(bytes, System.Diagnostics.Stopwatch.GetTimestamp(), silent: false);

    internal void Append(ReadOnlySpan<byte> bytes, long endTimestamp, bool silent, bool clearSpeech = false,
        double quietRms = -1)
    {
        var start = _preRoll.TotalWritten;
        var sessionBytes = SessionBytesBefore(bytes.Length, endTimestamp);
        if (sessionBytes > 0)
        {
            _session?.Write(bytes[..sessionBytes]);
            _converter?.Append(bytes[..sessionBytes]);
        }
        _preRoll.Write(bytes);
        var written = _preRoll.TotalWritten - start;
        if (IsSessionActive && sessionBytes > 0) _sessionEnd = start + Math.Min(sessionBytes, written);
        if (written > 0)
        {
            if (_previousQuietRms >= 0 && quietRms > _previousQuietRms)
            {
                _lastQuietRise = endTimestamp;
                if (quietRms > _previousQuietRms * 1.10) _lastSoftOnset = endTimestamp;
            }
            _previousQuietRms = quietRms;
            var duration = _bytesPerSecond > 0
                ? (long)(written * (double)System.Diagnostics.Stopwatch.Frequency / _bytesPerSecond) : 0;
            _marks.Enqueue(new(start, start + written, endTimestamp - duration, endTimestamp, silent, clearSpeech));
        }
        while (_marks.Count > 0 && _marks.Peek().EndOffset <= _preRoll.OldestOffset) _marks.Dequeue();
    }

    // Сколько байтов буфера, закончившегося в endTimestamp, ещё принадлежит текущей сессии.
    private int SessionBytesBefore(int length, long endTimestamp)
    {
        if (!IsSessionActive) return 0;
        if (_tailCap is not { } cap || _bytesPerSecond <= 0) return length;
        if (_capReached) return 0;
        var frequency = System.Diagnostics.Stopwatch.Frequency;
        var startTimestamp = endTimestamp - (long)(length * (double)frequency / _bytesPerSecond);
        if (cap >= endTimestamp) return length;
        _capReached = true;
        if (cap <= startTimestamp) return 0;
        var bytes = (long)((cap - startTimestamp) * (double)_bytesPerSecond / frequency);
        return (int)Math.Min(length, bytes - (bytes % _blockAlign));
    }

    internal CapturedPcm Complete()
    {
        if (_converter is { } converter)
        {
            var completed = new CapturedPcm(converter, _sessionPreRollBytes);
            _converter = null;
            _sessionPreRollBytes = 0;
            _lastSessionEnd = _sessionEnd;
            return completed;
        }
        var session = _session ?? throw new InvalidOperationException("Session is not active.");
        var result = new CapturedPcm(session.GetBuffer(), checked((int)session.Length), _sessionPreRollBytes);
        // The completed take now owns this buffer; clearing it here would erase the ASR input.
        DisposeSession(clear: false);
        _lastSessionEnd = _sessionEnd;
        return result;
    }

    internal void CancelSession()
    {
        // Конец отменённой фразы не должен попасть в pre-roll следующей записи.
        if (IsSessionActive) _lastSessionEnd = _preRoll.TotalWritten;
        DisposeSession(clear: true);
    }

    internal void Clear()
    {
        DisposeSession(clear: true);
        _preRoll.Clear();
        _marks.Clear();
    }

    internal void DiscardAudioPreservingSession()
    {
        var wasActive = IsSessionActive;
        DisposeSession(clear: true);
        _preRoll.Clear();
        _marks.Clear();
        if (wasActive)
        {
            Begin(4096);
        }
    }

    private void DisposeSession(bool clear)
    {
        _converter?.Dispose();
        _converter = null;
        if (_session is not null)
        {
            if (clear && _session.TryGetBuffer(out var buffer))
            {
                buffer.AsSpan(0, (int)_session.Length).Clear();
            }
            _session.Dispose();
        }
        _session = null;
        _sessionPreRollBytes = 0;
    }
}

internal sealed class PcmByteRingBuffer
{
    private readonly byte[] _buffer;
    private readonly int _blockAlign;
    private int _writeOffset;
    private int _count;
    private long _totalWritten;

    internal PcmByteRingBuffer(int capacity, int blockAlign)
    {
        _blockAlign = Math.Max(1, blockAlign);
        capacity -= capacity % _blockAlign;
        _buffer = new byte[Math.Max(_blockAlign, capacity)];
    }

    internal int Count => _count;
    // Абсолютное число записанных байт (монотонно, не обнуляется Clear) и позиция старейшего в кольце.
    internal long TotalWritten => _totalWritten;
    internal long OldestOffset => _totalWritten - _count;

    internal void Write(ReadOnlySpan<byte> bytes)
    {
        var alignedLength = bytes.Length - (bytes.Length % _blockAlign);
        if (alignedLength <= 0)
        {
            return;
        }
        bytes = bytes[..alignedLength];
        _totalWritten += bytes.Length;
        if (bytes.Length >= _buffer.Length)
        {
            bytes[^_buffer.Length..].CopyTo(_buffer);
            _writeOffset = 0;
            _count = _buffer.Length;
            return;
        }

        var first = Math.Min(bytes.Length, _buffer.Length - _writeOffset);
        bytes[..first].CopyTo(_buffer.AsSpan(_writeOffset));
        bytes[first..].CopyTo(_buffer);
        _writeOffset = (_writeOffset + bytes.Length) % _buffer.Length;
        _count = Math.Min(_buffer.Length, _count + bytes.Length);
    }

    internal byte[] Snapshot() => Snapshot(OldestOffset);

    // Содержимое от абсолютной позиции fromOffset (ограничено старейшим и последним байтом).
    internal byte[] Snapshot(long fromOffset)
    {
        var skip = (int)Math.Clamp(fromOffset - OldestOffset, 0, _count);
        skip -= skip % _blockAlign;
        var length = _count - skip;
        var result = new byte[length];
        CopyFrom(OldestOffset + skip, result);
        return result;
    }

    internal int GetReadableSegments(
        long fromOffset, long throughOffset, out ReadOnlySpan<byte> first, out ReadOnlySpan<byte> second)
    {
        var skip = (int)Math.Clamp(fromOffset - OldestOffset, 0, _count);
        skip -= skip % _blockAlign;
        var length = (int)Math.Clamp(throughOffset - (OldestOffset + skip), 0, _count - skip);
        if (length <= 0)
        {
            first = default;
            second = default;
            return 0;
        }
        var offset = OldestOffset + skip;
        var back = checked((int)(_totalWritten - offset));
        var start = (_writeOffset - back + _buffer.Length) % _buffer.Length;
        var firstLen = Math.Min(length, _buffer.Length - start);
        first = _buffer.AsSpan(start, firstLen);
        second = length > firstLen ? _buffer.AsSpan(0, length - firstLen) : default;
        return length;
    }

    internal void CopyFrom(long offset, Span<byte> destination)
    {
        var back = checked((int)(_totalWritten - offset));
        var start = (_writeOffset - back + _buffer.Length) % _buffer.Length;
        var first = Math.Min(destination.Length, _buffer.Length - start);
        _buffer.AsSpan(start, first).CopyTo(destination);
        _buffer.AsSpan(0, destination.Length - first).CopyTo(destination[first..]);
    }

    internal void Clear()
    {
        Array.Clear(_buffer);
        _writeOffset = 0;
        _count = 0;
    }
}
