using Egoist.Voice.Services;
using NAudio.Wave;

namespace Egoist.Voice.Tests;

public sealed class GigaAmFileStreamingTests
{
    [Fact]
    public void Stereo_polarity_change_is_smooth_even_across_small_reads()
    {
        using var input = new MemoryStream();
        using var writer = new BinaryWriter(input);
        for (int i = 0; i < 1280; i++)
        {
            writer.Write(1f);
            writer.Write(i < 640 ? -0.8f : -0.85f);
        }
        input.Position = 0;
        using var stream = new RawSourceWaveStream(input, WaveFormat.CreateIeeeFloatWaveFormat(16000, 2));
        var reader = new StereoSpeechReader(stream.ToSampleProvider());
        var output = new float[1280];
        for (int i = 0; i < output.Length; i += 10) Assert.Equal(10, reader.Read(output, i, 10));
        Assert.Equal(0.1f, output[639], 5);
        Assert.Equal(0.925f, output[719], 5);
        for (int i = 640; i < 720; i++) Assert.InRange(Math.Abs(output[i] - output[i - 1]), 0, 0.03f);
        Assert.Equal(0, reader.Read(output, 0, 10));
    }

    [Theory]
    [InlineData(1f, 1f)]
    [InlineData(0f, 0.5f)]
    [InlineData(-1f, 1f)]
    [InlineData(-0.95f, 0.975f)]
    [InlineData(-0.5f, 0.25f)]
    public void Stereo_stream_and_contiguous_reader_preserve_voice_across_partial_blocks(float right, float expected)
    {
        var path = Path.Combine(Path.GetTempPath(), $"slog-stereo-{Guid.NewGuid():N}.wav");
        try
        {
            var tone = Enumerable.Range(0, 1503).Select(i => 0.5f * MathF.Sin(0.13f * i)).ToArray();
            using (var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(16_000, 2)))
            {
                foreach (var value in tone)
                {
                    writer.WriteSample(value);
                    writer.WriteSample(value * right);
                }
            }
            var mono = AudioSampleReader.ReadMono16Khz(path);
            var streamed = Assert.Single(AudioSampleReader.ReadChunks(path)).Samples;
            Assert.Equal(tone.Length, mono.Length);
            Assert.True(streamed.Span.SequenceEqual(mono));
            for (var i = 0; i < tone.Length; i++) Assert.InRange(Math.Abs(tone[i] * expected - mono[i]), 0, 1e-7f);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3500)]
    [InlineData(3501)]
    [InlineData(3700)]
    [InlineData(31 * 60 * 100)]
    public void Streaming_preserves_every_sample_and_final_tail_without_duration_limit(int count)
    {
        var provider = new GeneratedProvider(count);
        var offset = 0;
        var covered = 0;
        foreach (var chunk in AudioSampleReader.ReadChunks(provider))
        {
            Assert.InRange(chunk.Samples.Length, 1, 3500);
            Assert.False(chunk.ParagraphBreakBefore);
            for (var index = 0; index < chunk.Samples.Length; index++)
                Assert.Equal(GeneratedProvider.Sample(offset + index), chunk.Samples.Span[index]);
            covered = offset + chunk.Samples.Length;
            offset = covered - 24;
        }
        Assert.Equal(count, covered);
        Assert.Equal(count, provider.Position);
        Assert.InRange(provider.LargestRead, 1, 3501);
    }

    [Fact]
    public void Short_file_size_hint_avoids_the_full_window_but_never_truncates_longer_recordings()
    {
        var shortFile = new GeneratedProvider(125);
        var shortChunk = Assert.Single(AudioSampleReader.ReadChunks(shortFile, estimatedSamples: 125));
        Assert.Equal(125, shortChunk.Samples.Length);
        Assert.Equal(126, shortFile.LargestRead);

        var actual = AudioSampleReader.ReadChunks(new GeneratedProvider(8200), estimatedSamples: 125).ToArray();
        var expected = AudioSampleReader.ReadChunks(new GeneratedProvider(8200)).ToArray();
        Assert.Equal(expected.Length, actual.Length);
        for (var i = 0; i < actual.Length; i++)
            Assert.True(expected[i].Samples.Span.SequenceEqual(actual[i].Samples.Span));
    }

    [Fact]
    public void Streaming_reads_only_one_window_before_first_chunk()
    {
        var provider = new GeneratedProvider(100 * 60 * 60);
        using var chunks = AudioSampleReader.ReadChunks(provider).GetEnumerator();
        Assert.True(chunks.MoveNext());
        Assert.Equal(3501, provider.Position);
        Assert.Equal(3500, chunks.Current.Samples.Length);
    }

    [Fact]
    public void Streaming_preserves_pause_boundaries_and_overlap()
    {
        var samples = Enumerable.Repeat(0.2f, 5000).ToArray();
        Array.Clear(samples, 3200, 150);
        var expected = GigaAmAudioChunker.Split(samples, 100);
        var actual = AudioSampleReader.ReadChunks(new ArrayProvider(samples)).ToArray();
        Assert.Equal(expected.Count, actual.Length);
        for (var index = 0; index < actual.Length; index++)
        {
            Assert.Equal(expected[index].ParagraphBreakBefore, actual[index].ParagraphBreakBefore);
            Assert.Equal(expected[index].Samples.ToArray(), actual[index].Samples.ToArray());
        }
        Assert.True(actual[1].ParagraphBreakBefore);
    }

    [Fact]
    public void Cancellation_stops_before_reading_another_window()
    {
        var provider = new GeneratedProvider(10000);
        using var cancellation = new CancellationTokenSource();
        using var chunks = AudioSampleReader.ReadChunks(provider, cancellation.Token).GetEnumerator();
        Assert.True(chunks.MoveNext());
        var read = provider.Position;
        cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => chunks.MoveNext());
        Assert.Equal(read, provider.Position);
    }

    private sealed class GeneratedProvider(int count) : ISampleProvider
    {
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(100, 1);
        public int Position { get; private set; }
        public int LargestRead { get; private set; }
        public static float Sample(int index) => 0.2f + index % 97 * 0.0001f;
        public int Read(float[] buffer, int offset, int requested)
        {
            LargestRead = Math.Max(LargestRead, requested);
            var size = Math.Min(Math.Min(requested, 137), count - Position);
            for (var index = 0; index < size; index++) buffer[offset + index] = Sample(Position++);
            return size;
        }
    }

    private sealed class ArrayProvider(float[] samples) : ISampleProvider
    {
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(100, 1);
        private int _position;
        public int Read(float[] buffer, int offset, int count)
        {
            var size = Math.Min(count, samples.Length - _position);
            Array.Copy(samples, _position, buffer, offset, size);
            _position += size;
            return size;
        }
    }
}
