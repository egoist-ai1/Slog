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
    // Keep the first 250 ms live preview independent of final conversion.
    private const int IntegerRatioBlockSamples = 4096;
    private readonly int _floatChannels;
    private readonly CaptureChunkProvider? _source;
    private readonly ISampleProvider? _decoder;
    private readonly float[] _decoded;
    private readonly float[] _output;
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

    internal StreamingCaptureConverter(WaveFormat format)
    {
        var readable = format.AsStandardWaveFormat();
        if (readable.Encoding == WaveFormatEncoding.IeeeFloat && readable.BitsPerSample == 32 &&
            readable.Channels is 1 or 2)
        {
            _floatChannels = readable.Channels;
        }
        else
        {
            _source = new CaptureChunkProvider(readable, DecodeFrames);
            _decoder = _source.ToSampleProvider();
            if (_decoder.WaveFormat.Channels > 1)
                _decoder = new DownmixToMonoSampleProvider(_decoder);
        }
        _decoded = _floatChannels == 1 ? [] : new float[DecodeFrames];
        _output = [];
        if (format.SampleRate != AudioCaptureService.OutputSampleRate)
        {
            // Integer downsampling has no fractional phase across blocks. Process
            // 256 ms at a time instead of reserving a second of WDL input and
            // deferring the whole conversion of short takes until release.
            var exactRatio = format.SampleRate % AudioCaptureService.OutputSampleRate == 0;
            _output = new float[exactRatio ? IntegerRatioBlockSamples : AudioCaptureService.ConversionBlockSamples];
            _resampler = new WdlResampler();
            _resampler.SetMode(true, 2, false);
            _resampler.SetFilterParms();
            _resampler.SetFeedMode(false);
            _resampler.SetRates(format.SampleRate, AudioCaptureService.OutputSampleRate);
            Prepare();
        }
    }

    internal long RetainedSampleBytes => (long)_sampleCount * sizeof(float);

    internal void Append(ReadOnlySpan<byte> bytes)
    {
        ObjectDisposedException.ThrowIf(_finished, this);
        if (_floatChannels != 0)
        {
            AppendFloat(MemoryMarshal.Cast<byte, float>(bytes));
            return;
        }
        while (!bytes.IsEmpty)
        {
            var consumed = _source!.Load(bytes);
            bytes = bytes[consumed..];
            int read;
            while ((read = _decoder!.Read(_decoded, 0, _decoded.Length)) > 0)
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
            var frames = Math.Min(samples.Length / 2, _decoded.Length);
            var stereo = samples[..(frames * 2)];
            for (var i = 0; i < frames; i++)
                _decoded[i] = (float)(((double)stereo[i * 2] + stereo[i * 2 + 1]) * 0.5);
            AppendMono(_decoded.AsSpan(0, frames));
            samples = samples[stereo.Length..];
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
            _inputWritten += count;
            samples = samples[count..];
            if (_inputWritten == _inputNeeded)
            {
                Store(_output.AsSpan(0, _resampler.ResampleOut(
                    _output, 0, _inputWritten, _output.Length, 1)));
                Prepare();
            }
        }
    }

    private int _outputLimit = int.MaxValue;

    internal void LimitOutput(int samples) => _outputLimit = Math.Min(_outputLimit, samples);

    internal float[] Complete()
    {
        ObjectDisposedException.ThrowIf(_finished, this);
        if (_resampler is not null)
        {
            int read;
            while ((read = _resampler.ResampleOut(_output, 0, _inputWritten, _output.Length, 1)) > 0)
            {
                Store(_output.AsSpan(0, read));
                // A short flush exhausted the input. Preparing another empty block makes
                // WDL resize and zero-pad its input twice just to return zero samples.
                if (read < _output.Length) break;
                Prepare();
            }
        }
        // The existing ASR contract requires a contiguous float[]. Until it consumes blocks,
        // completion briefly owns both this result and the accumulated mono blocks.
        var result = new float[Math.Min(_sampleCount, _outputLimit)];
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
            _currentBlock.AsSpan(0, result.Length - offset).CopyTo(result.AsSpan(offset));
        }
        Dispose();
        return result;
    }

    private void Prepare()
    {
        _inputNeeded = _resampler!.ResamplePrepare(_output.Length, 1, out _input, out _inputOffset);
        _inputWritten = 0;
    }

    private void Store(ReadOnlySpan<float> samples)
    {
        if (samples.IsEmpty) return;
        _sampleCount = checked(_sampleCount + samples.Length);
        while (!samples.IsEmpty)
        {
            _currentBlock ??= ArrayPool<float>.Shared.Rent(PooledBlockSize);
            var available = _currentBlock.Length - _currentBlockCount;
            var toCopy = Math.Min(available, samples.Length);
            samples[..toCopy].CopyTo(_currentBlock.AsSpan(_currentBlockCount, toCopy));
            _currentBlockCount += toCopy;
            samples = samples[toCopy..];
            if (_currentBlockCount == _currentBlock.Length)
            {
                _blocks.Add((_currentBlock, _currentBlockCount));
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
        Array.Clear(_input);
        Array.Clear(_decoded);
        Array.Clear(_output);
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
