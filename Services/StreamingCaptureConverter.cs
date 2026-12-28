using System.Buffers;
using System.Runtime.InteropServices;
using NAudio.Dsp;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Egoist.Voice.Services;

/// <summary>
/// Runs the same NAudio decoder, downmix and WDL settings as completed-take conversion.
/// WDL receives a full requested input block before processing; only Complete may flush a
/// short block. Callback boundaries therefore cannot add silence or restart the filter.
/// </summary>
internal sealed class StreamingCaptureConverter : IDisposable
{
    private const int DecodeFrames = 4096;
    private const int PooledBlockSize = 4096;
    // The first live preview still arrives before the first WDL block.
    private const int IntegerRatioBlockSamples = 4096;
    private const int FollowingBlockSamples = 1024;
    private readonly int _floatChannels;
    private readonly int _pcm16Channels;
    private readonly CaptureChunkProvider? _source;
    private readonly ISampleProvider? _decoder;
    private readonly float[] _decoded;
    private readonly float[] _output;
    private int _outputSize;
    private readonly bool _shortBlocks;
    private readonly bool _previewOnly;
    private int _discarded;
    private readonly List<(float[] Buffer, int Count)> _blocks = [];
    private float[]? _currentBlock;
    private int _currentBlockCount;
    private readonly WdlResampler? _resampler;
    private float[] _input = [];
    private int _inputOffset;
    private int _inputNeeded;
    private int _inputWritten;
    private int _sampleCount;
    private bool _finished;

    internal StreamingCaptureConverter(WaveFormat format, bool previewOnly = false)
    {
        _previewOnly = previewOnly;
        var readable = format.AsStandardWaveFormat();
        if (readable.Encoding == WaveFormatEncoding.IeeeFloat && readable.BitsPerSample == 32 &&
            readable.Channels is 1 or 2)
        {
            _floatChannels = readable.Channels;
        }
        else if (readable.Encoding == WaveFormatEncoding.Pcm && readable.BitsPerSample == 16 &&
                 readable.Channels is 1 or 2)
        {
            _pcm16Channels = readable.Channels;
        }
        else
        {
            _source = new CaptureChunkProvider(readable, DecodeFrames);
            _decoder = _source.ToSampleProvider();
            if (_decoder.WaveFormat.Channels > 1)
                _decoder = new DownmixToMonoSampleProvider(_decoder);
        }
        if (format.SampleRate != AudioCaptureService.OutputSampleRate)
        {
            // Integer downsampling has no fractional phase across blocks.
            _shortBlocks = previewOnly || format.SampleRate % AudioCaptureService.OutputSampleRate == 0;
            _outputSize = _shortBlocks ? IntegerRatioBlockSamples : AudioCaptureService.ConversionBlockSamples;
            _resampler = new WdlResampler();
            _resampler.SetMode(true, 2, false);
            _resampler.SetFilterParms();
            _resampler.SetFeedMode(false);
            _resampler.SetRates(format.SampleRate, AudioCaptureService.OutputSampleRate);
            Prepare();
        }
        _decoded = _floatChannels == 1 || (_source is null && _resampler is not null)
            ? []
            : ArrayPool<float>.Shared.Rent(DecodeFrames);
        _output = _outputSize == 0 ? [] : ArrayPool<float>.Shared.Rent(_outputSize);
    }

    internal long RetainedSampleBytes => (long)(_sampleCount - _discarded) * sizeof(float);

    internal void Append(ReadOnlySpan<byte> bytes)
    {
        ObjectDisposedException.ThrowIf(_finished, this);
        if (_floatChannels != 0)
        {
            AppendFloat(MemoryMarshal.Cast<byte, float>(bytes));
            return;
        }
        if (_pcm16Channels != 0)
        {
            AppendPcm16(MemoryMarshal.Cast<byte, short>(bytes));
            return;
        }
        while (!bytes.IsEmpty)
        {
            var consumed = _source!.Load(bytes);
            bytes = bytes[consumed..];
            int read;
            while ((read = _decoder!.Read(_decoded, 0, DecodeFrames)) > 0)
                AppendMono(_decoded.AsSpan(0, read));
        }
    }

    private void AppendFloat(ReadOnlySpan<float> samples)
    {
        if (_floatChannels == 1)
        {
            AppendMono(samples);
            return;
        }
        while (samples.Length >= 2)
        {
            // Downmix directly into WDL's requested input block when resampling.
            var frames = Math.Min(samples.Length / 2, _resampler is null ? DecodeFrames : _inputNeeded - _inputWritten);
            var mono = _resampler is null
                ? _decoded.AsSpan(0, frames)
                : _input.AsSpan(_inputOffset + _inputWritten, frames);
            var stereo = samples[..(frames * 2)];
            for (var i = 0; i < frames; i++)
            {
                // Match DownmixToMonoSampleProvider's initial sum, including signed zero.
                var sum = 0d + stereo[i * 2] + stereo[i * 2 + 1];
                mono[i] = (float)(sum * 0.5);
            }
            if (_resampler is null) Store(mono);
            else AdvanceInput(frames);
            samples = samples[stereo.Length..];
        }
    }

    private void AppendPcm16(ReadOnlySpan<short> samples)
    {
        // Like the NAudio decoder, discard an incomplete frame at the end of each callback.
        while (samples.Length >= _pcm16Channels)
        {
            var frames = Math.Min(samples.Length / _pcm16Channels,
                _resampler is null ? DecodeFrames : _inputNeeded - _inputWritten);
            var mono = _resampler is null
                ? _decoded.AsSpan(0, frames)
                : _input.AsSpan(_inputOffset + _inputWritten, frames);
            if (_pcm16Channels == 1)
            {
                for (var i = 0; i < frames; i++)
                    mono[i] = samples[i] / 32768f;
            }
            else
            {
                for (var i = 0; i < frames; i++)
                    mono[i] = (samples[i * 2] + samples[i * 2 + 1]) / 65536f;
            }
            if (_resampler is null) Store(mono);
            else AdvanceInput(frames);
            samples = samples[(frames * _pcm16Channels)..];
        }
    }

    private void AppendMono(ReadOnlySpan<float> samples)
    {
        if (_resampler is null)
        {
            Store(samples);
            return;
        }
        while (!samples.IsEmpty)
        {
            var count = Math.Min(samples.Length, _inputNeeded - _inputWritten);
            samples[..count].CopyTo(_input.AsSpan(_inputOffset + _inputWritten));
            samples = samples[count..];
            AdvanceInput(count);
        }
    }

    private void AdvanceInput(int count)
    {
        _inputWritten += count;
        if (_inputWritten != _inputNeeded) return;
        Store(_output.AsSpan(0, _resampler!.ResampleOut(
            _output, 0, _inputWritten, _outputSize, 1)));
        Prepare();
    }

    private int _outputLimit = int.MaxValue;

    internal void LimitOutput(int samples) => _outputLimit = Math.Min(_outputLimit, samples);

    // Только уже выданные WDL сэмплы, включая начало записи из кольца.
    // Не сбрасываем фильтр, не отдаём наружу память пула и не перечитываем
    // всю фразу под блокировкой захвата. За один раз копируем не более 512 мс.
    internal float[]? ReadLiveSamples(int offset)
    {
        if (_finished || _outputLimit != int.MaxValue || (uint)offset >= (uint)_sampleCount) return null;
        if (offset < _discarded) throw new InvalidOperationException("Предпросмотр отстал от записи.");
        var result = new float[Math.Min(_sampleCount - offset, 2 * PooledBlockSize)];
        offset -= _discarded;
        var remaining = result.AsSpan();
        while (!remaining.IsEmpty)
        {
            var index = offset / PooledBlockSize;
            var start = offset % PooledBlockSize;
            var block = index < _blocks.Count ? _blocks[index].Buffer : _currentBlock!;
            var count = Math.Min(PooledBlockSize - start, remaining.Length);
            block.AsSpan(start, count).CopyTo(remaining);
            remaining = remaining[count..];
            offset += count;
        }
        return result;
    }

    internal float[] Complete()
    {
        if (_previewOnly) throw new InvalidOperationException("Черновой звук нельзя использовать для вставки.");
        ObjectDisposedException.ThrowIf(_finished, this);
        if (_resampler is not null)
        {
            int read;
            while ((read = _resampler.ResampleOut(_output, 0, _inputWritten, _outputSize, 1)) > 0)
            {
                Store(_output.AsSpan(0, read));
                // A short flush exhausted the input. Preparing another empty block makes
                // WDL resize and zero-pad its input twice just to return zero samples.
                if (read < _outputSize) break;
                Prepare();
            }
        }
        // The existing ASR contract requires a contiguous float[]. Until it consumes blocks,
        // completion briefly owns both this result and the accumulated mono blocks.
        var result = new float[Math.Min(_sampleCount, _outputLimit)];
        CopyOutput(result);
        Dispose();
        return result;
    }

    // Не сбрасываем фильтр WDL и не передаём наружу блоки пула. Пробуем
    // только при очень тихом окончании. Лимит копии под блокировкой — 12 с.
    internal float[]? TryCopyQuietPrefix(bool requireRecordedPadding = false)
    {
        if (!HasQuietPrefix(requireRecordedPadding, out var missingPadding)) return null;
        var result = new float[_sampleCount + missingPadding];
        CopyOutput(result);
        return result;
    }

    internal bool HasQuietPrefix(bool requireRecordedPadding = false) =>
        HasQuietPrefix(requireRecordedPadding, out _);

    private bool HasQuietPrefix(bool requireRecordedPadding, out int missingPadding)
    {
        missingPadding = 0;
        const int rate = AudioCaptureService.OutputSampleRate;
        if (_finished || _sampleCount < rate / 2 || _sampleCount > rate * 12 ||
            _outputLimit != int.MaxValue) return false;
        if (_inputWritten > 0 && !Quiet(_input.AsSpan(_inputOffset, _inputWritten))) return false;
        // Проверяем последние 60 мс до выделения копии. Если слышен даже
        // небольшой остаточный фон, прогноз тишины редко совпадает побитно.
        const int guard = rate * 60 / 1000;
        // При затухании до цифрового нуля достаточно последнего полного
        // пакета без сигнала и предшествующего фона ниже порога модели.
        if (!requireRecordedPadding && QuietEnd(guard, 0f))
        {
            // 60 мс тишины уже в записи. Дополняем только недостающую
            // часть защитного интервала. Финальная сверка остаётся побитовой.
            missingPadding = GigaAmV4Inference.OuterSilencePadSamples - guard;
            return true;
        }
        if (!QuietEnd(guard, 1f / 32768) &&
            !(QuietEnd(rate / 50, 0f) && QuietEnd(guard, 3f / 32768))) return false;

        // Даже тихое дрожание в пределах одного разряда PCM входит в
        // защитный интервал модели. При ненулевом фоне ждём реальные
        // сэмплы. На цифровой тишине сохраняем ранний старт выше.
        return QuietEnd(GigaAmV4Inference.OuterSilencePadSamples,
            float.BitDecrement(GigaAmV4Inference.OuterSilenceAmplitudeThreshold));

        bool QuietEnd(int count, float limit)
        {
            var take = Math.Min(count, _currentBlockCount);
            if (take > 0 && !Quiet(_currentBlock.AsSpan(_currentBlockCount - take, take), limit)) return false;
            if (take == count) return true;
            var (block, used) = _blocks[^1];
            return Quiet(block.AsSpan(used - (count - take), count - take), limit);
        }

        static bool Quiet(ReadOnlySpan<float> samples, float limit = 1f / 32768)
        {
            foreach (var sample in samples)
                if (!(Math.Abs(sample) <= limit)) return false;
            return true;
        }
    }

    private void CopyOutput(float[] result)
    {
        var offset = 0;
        foreach (var (block, count) in _blocks)
        {
            var take = Math.Min(count, result.Length - offset);
            block.AsSpan(0, take).CopyTo(result.AsSpan(offset));
            offset += take;
            if (offset == result.Length) break;
        }
        if (_currentBlock is not null && offset < result.Length)
        {
            _currentBlock.AsSpan(0, Math.Min(_currentBlockCount, result.Length - offset)).CopyTo(result.AsSpan(offset));
        }
    }

    private void Prepare()
    {
        // После первого блока не держим более 64 мс на входе WDL у микрофонов
        // 48 кГц. Для дробной частоты сохраняем исходные границы конвертации.
        if (_shortBlocks && _sampleCount > 0) _outputSize = FollowingBlockSamples;
        _inputNeeded = _resampler!.ResamplePrepare(_outputSize, 1, out _input, out _inputOffset);
        _inputWritten = 0;
    }

    private void Store(ReadOnlySpan<float> samples)
    {
        if (samples.IsEmpty) return;
        _sampleCount = checked(_sampleCount + samples.Length);
        while (!samples.IsEmpty)
        {
            _currentBlock ??= ArrayPool<float>.Shared.Rent(PooledBlockSize);
            // Rent может вернуть массив длиннее запрошенного блока.
            var available = PooledBlockSize - _currentBlockCount;
            var toCopy = Math.Min(available, samples.Length);
            samples[..toCopy].CopyTo(_currentBlock.AsSpan(_currentBlockCount, toCopy));
            _currentBlockCount += toCopy;
            samples = samples[toCopy..];
            if (_currentBlockCount == PooledBlockSize)
            {
                _blocks.Add((_currentBlock, _currentBlockCount));
                // Черновик хранит только ~4 с, в том числе если поле не разрешает показ.
                if (_previewOnly && _blocks.Count > 16)
                {
                    var (old, used) = _blocks[0];
                    _blocks.RemoveAt(0);
                    _discarded += used;
                    ArrayPool<float>.Shared.Return(old, clearArray: true);
                }
                _currentBlock = null;
                _currentBlockCount = 0;
            }
        }
    }

    public void Dispose()
    {
        if (_finished) return;
        _finished = true;
        foreach (var (block, count) in _blocks)
        {
            Array.Clear(block, 0, count);
            ArrayPool<float>.Shared.Return(block);
        }
        _blocks.Clear();
        if (_currentBlock is not null)
        {
            Array.Clear(_currentBlock, 0, _currentBlockCount);
            ArrayPool<float>.Shared.Return(_currentBlock);
            _currentBlock = null;
            _currentBlockCount = 0;
        }
        _sampleCount = 0;
        _discarded = 0;
        Array.Clear(_input);
        if (_decoded.Length != 0) ArrayPool<float>.Shared.Return(_decoded, clearArray: true);
        if (_output.Length != 0) ArrayPool<float>.Shared.Return(_output, clearArray: true);
        _source?.Clear();
        _resampler?.Reset();
    }

    private sealed class CaptureChunkProvider(WaveFormat format, int capacityFrames) : IWaveProvider
    {
        private readonly byte[] _bytes = new byte[checked(capacityFrames * format.BlockAlign)];
        private int _count;
        private int _position;
        public WaveFormat WaveFormat { get; } = format;

        internal int Load(ReadOnlySpan<byte> bytes)
        {
            _count = Math.Min(bytes.Length, _bytes.Length);
            bytes[.._count].CopyTo(_bytes);
            _position = 0;
            return _count;
        }

        public int Read(byte[] buffer, int offset, int count)
        {
            var read = Math.Min(count, _count - _position);
            _bytes.AsSpan(_position, read).CopyTo(buffer.AsSpan(offset));
            _position += read;
            return read;
        }

        internal void Clear() => Array.Clear(_bytes);
    }
}

internal sealed class DownmixToMonoSampleProvider : ISampleProvider
{
    private readonly ISampleProvider _source;
    private readonly int _channels;
    private float[] _sourceBuffer = [];

    internal DownmixToMonoSampleProvider(ISampleProvider source)
    {
        _source = source;
        _channels = source.WaveFormat.Channels;
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 1);
    }

    public WaveFormat WaveFormat { get; }

    public int Read(float[] buffer, int offset, int count)
    {
        var required = checked(count * _channels);
        if (_sourceBuffer.Length < required)
        {
            _sourceBuffer = new float[required];
        }
        var read = _source.Read(_sourceBuffer, 0, required);
        var frames = read / _channels;
        for (var frame = 0; frame < frames; frame++)
        {
            double sum = 0;
            var sourceOffset = frame * _channels;
            for (var channel = 0; channel < _channels; channel++)
            {
                sum += _sourceBuffer[sourceOffset + channel];
            }
            buffer[offset + frame] = (float)(sum / _channels);
        }
        return frames;
    }
}
