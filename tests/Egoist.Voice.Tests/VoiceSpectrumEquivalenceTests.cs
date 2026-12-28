using Egoist.Voice.Services;
using NAudio.Dsp;
using NAudio.Wave;

namespace Egoist.Voice.Tests;

public sealed class VoiceSpectrumEquivalenceTests
{
    private const int Size = 1024;
    private static readonly int[] Edges = [70, 180, 350, 650, 1100, 1800, 2800, 4200, 8000];

    [Theory]
    [InlineData(8000, 16, 1)]
    [InlineData(16000, 16, 1)]
    [InlineData(22050, 24, 2)]
    [InlineData(44100, 32, 3)]
    [InlineData(48000, 0, 2)]
    [InlineData(96000, 0, 1)]
    [InlineData(192000, 0, 2)]
    public void Packed_fft_matches_full_fft(int rate, int pcmBits, int channels)
    {
        var format = pcmBits == 0
            ? WaveFormat.CreateIeeeFloatWaveFormat(rate, channels)
            : new WaveFormat(rate, pcmBits, channels);
        var analyzer = new VoiceSpectrumAnalyzer();
        var samples = new float[Size];
        var random = new Random(757);
        foreach (var frequency in new[] { 0, 70, 120, 180, 250, 350, 500, 650, 850, 1100, 1400,
                     1800, 2200, 2800, 3300, 4200, 5500, 7900, 8000, 10000, -1 })
        foreach (var amplitude in new[] { 0.0005, 0.002, 0.02, 0.1, 0.9 })
        foreach (var count in new[] { 1300, 319, 521, Size })
        {
            var bytes = new byte[count * format.BlockAlign + 1];
            var retained = Math.Min(count, Size);
            Array.Copy(samples, retained, samples, 0, Size - retained);
            for (var frame = 0; frame < count; frame++)
            {
                double mono = 0;
                for (var channel = 0; channel < channels; channel++)
                {
                    var signal = frequency < 0 ? random.NextDouble() * 2 - 1
                        : Math.Sin(2 * Math.PI * frequency * frame / rate + channel * 0.6);
                    var offset = frame * format.BlockAlign + channel * format.BitsPerSample / 8;
                    mono += WriteSample(bytes.AsSpan(offset), amplitude * signal, pcmBits);
                }
                if (frame >= count - retained)
                    samples[Size - count + frame] = (float)(mono / channels);
            }

            var actual = analyzer.Measure(bytes, bytes.Length, format);
            var expected = FullSpectrum(samples, rate);
            Assert.True(actual.IsMeasured);
            for (var band = 0; band < 8; band++)
                Assert.InRange(Math.Abs(actual[band] - expected[band]), 0, 0.002f);
        }
    }

    private static double WriteSample(Span<byte> target, double sample, int pcmBits)
    {
        if (pcmBits == 0)
        {
            BitConverter.TryWriteBytes(target, (float)sample);
            return (float)sample;
        }

        var scale = 1L << (pcmBits - 1);
        var value = (int)(sample * scale);
        for (var index = 0; index < pcmBits / 8; index++)
            target[index] = (byte)(value >> (8 * index));
        return (double)value / scale;
    }

    private static float[] FullSpectrum(float[] samples, int rate)
    {
        var fft = new Complex[Size];
        for (var index = 0; index < Size; index++)
            fft[index].X = samples[index] * (float)FastFourierTransform.HannWindow(index, Size);
        FastFourierTransform.FFT(true, 10, fft);

        var levels = new float[8];
        for (var band = 0; band < levels.Length; band++)
        {
            double energy = 0;
            for (var bin = 1; bin < Size / 2; bin++)
            {
                var frequency = (double)bin * rate / Size;
                if (frequency >= Edges[band] && frequency < Edges[band + 1])
                    energy += fft[bin].X * fft[bin].X + fft[bin].Y * fft[bin].Y;
            }
            levels[band] = AudioCaptureService.DbToLevel(Math.Sqrt(energy * (2 / 0.375)), -66, -24);
        }
        return levels;
    }
}
