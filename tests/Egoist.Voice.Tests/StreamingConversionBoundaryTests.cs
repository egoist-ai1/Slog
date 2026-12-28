using System.Runtime.InteropServices;
using Egoist.Voice.Services;
using NAudio.Wave;

namespace Egoist.Voice.Tests;

public sealed class StreamingConversionBoundaryTests
{
    [Theory]
    [InlineData(960, 0f, 1600)]
    [InlineData(2560, 1f / 32768, 0)]
    public void Snapshot_uses_existing_padding_and_rejects_a_changed_zero_bit(int tail, float level, int added)
    {
        using var stream = new StreamingCaptureConverter(WaveFormat.CreateIeeeFloatWaveFormat(16000, 1));
        var prefix = new float[11000 + tail];
        prefix.AsSpan(6400, 4600).Fill(0.09f);
        prefix.AsSpan(11000).Fill(level);
        stream.Append(MemoryMarshal.AsBytes(prefix.AsSpan()));
        Assert.Equal(added == 0, stream.HasQuietPrefix(requireRecordedPadding: true));
        var copy = Assert.IsType<float[]>(stream.TryCopyQuietPrefix());
        Assert.Equal(prefix.Length + added, copy.Length);
        stream.Append(MemoryMarshal.AsBytes(new float[3200].AsSpan()));
        var complete = stream.Complete();
        using (var early = new PreparedDecode(copy, true, false, ("", "")))
        {
            Assert.True(early.Matches(complete, true, false));
            complete[11000 + 1200] = -0.0f;
            Assert.False(early.Matches(complete, true, false));
        }
        Assert.All(copy, sample => Assert.Equal(0f, sample));
        Assert.Equal(0.09f, complete[6400]);
    }

    [Theory]
    [InlineData(16000, 1)]
    [InlineData(16000, 2)]
    [InlineData(44100, 2)]
    [InlineData(48000, 1)]
    public void Pcm16_matches_file_conversion_with_incomplete_callback_frames(int rate, int channels)
    {
        var format = new WaveFormat(rate, 16, channels);
        var random = new Random(378);
        using var stream = new StreamingCaptureConverter(format);
        using var completeFrames = new MemoryStream();
        foreach (var size in new[] { 0, 1, 2, 3, 4, 7, 4095, 4096, 4097, 32771, 65539 })
        {
            var bytes = new byte[size];
            random.NextBytes(bytes);
            stream.Append(bytes);
            completeFrames.Write(bytes, 0, size - size % format.BlockAlign);
        }

        var expected = AudioCaptureService.ConvertToMono16Khz(completeFrames.ToArray(), format);
        var actual = stream.Complete();
        Assert.True(MemoryMarshal.AsBytes(expected.AsSpan()).SequenceEqual(MemoryMarshal.AsBytes(actual.AsSpan())));
        Assert.Throws<ObjectDisposedException>(() => stream.Append([]));
        Assert.Throws<ObjectDisposedException>(() => stream.Complete());
    }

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
