using System.Runtime.InteropServices;
using Egoist.Voice.Services;
using NAudio.Wave;

namespace Egoist.Voice.Tests;

public sealed class StreamingConversionBoundaryTests
{
    [Theory]
    [InlineData(8000, 1)]
    [InlineData(16000, 2)]
    [InlineData(32000, 2)]
    [InlineData(44100, 1)]
    [InlineData(48000, 1)]
    [InlineData(48000, 2)]
    [InlineData(64000, 2)]
    [InlineData(88200, 2)]
    [InlineData(96000, 2)]
    [InlineData(192000, 1)]
    public void Streaming_is_bit_exact_with_file_conversion_across_block_boundaries(int rate, int channels)
    {
        var format = WaveFormat.CreateIeeeFloatWaveFormat(rate, channels);
        var random = new Random(378);
        var block = rate * 256 / 1000;
        // WDL requests a small lookahead in addition to the nominal 256 ms.
        foreach (var frames in new[] { 1, block - 1, block, block + 1, block + 3, block + 4, block + 5,
                     block * 2, block * 4 - 1,
                     block * 4, block * 4 + 1, rate * 3 + 97 })
        {
            var pcm = new float[frames * channels];
            for (var i = 0; i < pcm.Length; i++) pcm[i] = random.NextSingle() - 0.5f;
            var bytes = MemoryMarshal.AsBytes(pcm.AsSpan()).ToArray();
            var expected = AudioCaptureService.ConvertToMono16Khz(bytes, format);
            using var stream = new StreamingCaptureConverter(format);
            for (var pos = 0; pos < bytes.Length;)
            {
                var count = Math.Min(bytes.Length - pos, random.Next(1, 1019) * format.BlockAlign);
                stream.Append(bytes.AsSpan(pos, count));
                pos += count;
            }
            var actual = stream.Complete();
            Assert.True(MemoryMarshal.AsBytes(expected.AsSpan()).SequenceEqual(MemoryMarshal.AsBytes(actual.AsSpan())),
                $"Different signal for {frames} frames at {rate} Hz, expected {expected.Length}, actual {actual.Length}");
        }
    }
}
