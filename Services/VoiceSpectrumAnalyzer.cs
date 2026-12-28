using System.Runtime.InteropServices;
using NAudio.Dsp;
using NAudio.Wave;

namespace Egoist.Voice.Services;

/// <summary>Bounded display-only FFT. Never changes the samples passed to speech recognition.</summary>
internal sealed class VoiceSpectrumAnalyzer
{
    private const int Size = 1024;
    private readonly object _gate = new();
    private readonly float[] _samples = new float[Size];
    private readonly Complex[] _fft = new Complex[Size / 2];
    private static readonly float[] Window = Enumerable.Range(0, Size)
        .Select(index => (float)FastFourierTransform.HannWindow(index, Size)).ToArray();
    private static readonly Complex[] Rotations = Enumerable.Range(0, Size / 2)
        .Select(bin => new Complex
        {
            X = (float)Math.Cos(2 * Math.PI * bin / Size),
            Y = (float)Math.Sin(2 * Math.PI * bin / Size)
        }).ToArray();
    private static readonly int[] Edges = [70, 180, 350, 650, 1100, 1800, 2800, 4200, 8000];
    private readonly int[] _binToBand = new int[Size / 2];
    private int _position;
    private int _sampleRate;

    internal VoiceSpectrum Measure(byte[] bytes, int byteCount, WaveFormat format)
    {
        var readable = format.AsStandardWaveFormat();
        var width = readable.BitsPerSample / 8;
        if (readable.SampleRate <= 0 || readable.Channels <= 0 || width is not (2 or 3 or 4) ||
            !(readable.Encoding == WaveFormatEncoding.Pcm ||
              readable.Encoding == WaveFormatEncoding.IeeeFloat && width == 4)) return default;
        lock (_gate)
        {
            if (_sampleRate != readable.SampleRate)
            {
                Array.Clear(_samples);
                _position = 0;
                _sampleRate = readable.SampleRate;
                RebuildBinMap(_sampleRate);
            }
            var stride = width * readable.Channels;
            var length = Math.Clamp(byteCount, 0, bytes.Length);
            // Only the latest transform window is needed, even for an unusually large callback.
            var first = Math.Max(0, length / stride - Size) * stride;
            if (readable.Encoding == WaveFormatEncoding.IeeeFloat && readable.Channels == 2)
            {
                var stereo = MemoryMarshal.Cast<byte, float>(bytes.AsSpan(first, length - first));
                for (var index = 0; index + 1 < stereo.Length; index += 2)
                {
                    var left = stereo[index];
                    var right = stereo[index + 1];
                    double mono = float.IsFinite(left) ? Math.Clamp(left, -1f, 1f) : 0;
                    if (float.IsFinite(right)) mono += Math.Clamp(right, -1f, 1f);
                    _samples[_position] = (float)(mono * 0.5);
                    _position = (_position + 1) % Size;
                }
            }
            else
            {
                for (var offset = first; offset + stride <= length; offset += stride)
                {
                    double mono = 0;
                    for (var channel = 0; channel < readable.Channels; channel++)
                    {
                        var at = offset + channel * width;
                        var sample = ReadSample(bytes, at, width, readable.Encoding);
                        if (double.IsFinite(sample)) mono += Math.Clamp(sample, -1, 1);
                    }
                    _samples[_position] = (float)(mono / readable.Channels);
                    _position = (_position + 1) % Size;
                }
            }
            // Pack even and odd samples into the real and imaginary parts of one half-size FFT.
            for (var index = 0; index < _fft.Length; index++)
            {
                var even = 2 * index;
                _fft[index] = new Complex
                {
                    X = _samples[(_position + even) % Size] * Window[even],
                    Y = _samples[(_position + even + 1) % Size] * Window[even + 1]
                };
            }
            FastFourierTransform.FFT(true, 9, _fft);
            Span<double> energy = stackalloc double[8];
            for (var bin = 1; bin < Size / 2; bin++)
            {
                var band = _binToBand[bin];
                if (band < 0) continue;

                // Separate the even and odd spectra using the conjugate of the mirrored bin.
                // Both the separation and NAudio's forward FFT normalization contribute a factor of 1/2.
                var value = _fft[bin];
                var mirror = _fft[_fft.Length - bin];
                var rotation = Rotations[bin];
                var evenReal = value.X + mirror.X;
                var evenImaginary = value.Y - mirror.Y;
                var oddReal = value.Y + mirror.Y;
                var oddImaginary = mirror.X - value.X;
                var real = (evenReal + rotation.X * oddReal + rotation.Y * oddImaginary) * 0.25f;
                var imaginary = (evenImaginary + rotation.X * oddImaginary - rotation.Y * oddReal) * 0.25f;
                energy[band] += real * real + imaginary * imaginary;
            }
            Span<float> levels = stackalloc float[8];
            for (var band = 0; band < 8; band++)
                levels[band] = AudioCaptureService.DbToLevel(Math.Sqrt(energy[band] * (2 / 0.375)), -66, -24);
            return new(levels[0], levels[1], levels[2], levels[3], levels[4], levels[5], levels[6], levels[7]);
        }
    }

    private void RebuildBinMap(int sampleRate)
    {
        for (var bin = 0; bin < _binToBand.Length; bin++)
        {
            var frequency = (double)bin * sampleRate / Size;
            var matched = -1;
            for (var band = 0; band < 8; band++)
            {
                if (frequency >= Edges[band] && frequency < Edges[band + 1])
                {
                    matched = band;
                    break;
                }
            }
            _binToBand[bin] = matched;
        }
    }

    internal void Reset()
    {
        lock (_gate)
        {
            Array.Clear(_samples);
            Array.Clear(_fft);
            _position = 0;
        }
    }

    private static double ReadSample(byte[] bytes, int offset, int width, WaveFormatEncoding encoding)
    {
        if (encoding == WaveFormatEncoding.IeeeFloat) return BitConverter.ToSingle(bytes, offset);
        if (width == 2) return BitConverter.ToInt16(bytes, offset) / 32768d;
        if (width == 4) return BitConverter.ToInt32(bytes, offset) / 2147483648d;
        var value = bytes[offset] | bytes[offset + 1] << 8 | bytes[offset + 2] << 16;
        if ((value & 0x800000) != 0) value |= unchecked((int)0xFF000000);
        return value / 8388608d;
    }
}
