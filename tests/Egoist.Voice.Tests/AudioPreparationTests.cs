using System.Runtime.InteropServices;
using Egoist.Voice.Services;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Egoist.Voice.Tests;

public sealed class AudioPreparationTests
{
    [Theory]
    [InlineData(16000, 1, 16)]
    [InlineData(16000, 2, 32)]
    [InlineData(44100, 1, 32)]
    [InlineData(44100, 2, 16)]
    [InlineData(48000, 2, 32)]
    [InlineData(96000, 1, 16)]
    public void Live_windows_and_fragmented_capture_match_independent_NAudio_reference(
        int rate, int channels, int bits)
    {
        var format = bits == 32
            ? WaveFormat.CreateIeeeFloatWaveFormat(rate, channels)
            : new WaveFormat(rate, bits, channels);
        var random = new Random(390);
        foreach (var frames in new[] { 1, 4095, 4096, 4097, rate / 4 + 3, rate * 8 / 5 + 1 })
        {
            // Include a nonzero offset and a sentinel beyond the end of the window.
            var storage = new byte[frames * format.BlockAlign + 11];
            var window = storage.AsMemory(3, frames * format.BlockAlign);
            if (bits == 32)
            {
                var samples = MemoryMarshal.Cast<byte, float>(window.Span);
                for (var i = 0; i < samples.Length; i++) samples[i] = random.NextSingle() - 0.5f;
                samples[0] = -0f;
                if (channels == 2) samples[1] = -0f;
            }
            else random.NextBytes(window.Span);

            using var stream = new RawSourceWaveStream(new MemoryStream(storage, 3, window.Length), format);
            ISampleProvider provider = stream.ToSampleProvider();
            if (channels == 2) provider = new DownmixToMonoSampleProvider(provider);
            if (rate != 16_000) provider = new WdlResamplingSampleProvider(provider, 16_000);
            var expected = new List<float>();
            var block = new float[16_384];
            int read;
            while ((read = provider.Read(block, 0, block.Length)) != 0)
                expected.AddRange(block.AsSpan(0, read));

            var reference = MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(expected));
            var preview = AudioCaptureService.ConvertToMono16Khz(window, format);
            Assert.True(reference.SequenceEqual(MemoryMarshal.AsBytes(preview.AsSpan())));
            using var capture = new StreamingCaptureConverter(format);
            for (var offset = 0; offset < window.Length;)
            {
                var count = Math.Min(random.Next(1, 1200) * format.BlockAlign, window.Length - offset);
                capture.Append(window.Span.Slice(offset, count));
                offset += count;
            }
            Assert.True(reference.SequenceEqual(MemoryMarshal.AsBytes(capture.Complete().AsSpan())));
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(4096)]
    [InlineData(8193)]
    public void Wave_header_and_every_sample_match_previous_pcm_encoding(int count)
    {
        var random = new Random(390);
        var samples = new float[count];
        for (var i = 0; i < count; i++) samples[i] = random.NextSingle() * 4 - 2;
        if (count > 0) samples[^1] = -0.75f;
        if (count > 3)
        {
            samples[0] = -1;
            samples[1] = 1;
            samples[2] = 0.5f;
            samples[3] = -0.5f;
        }
        using var reference = new MemoryStream();
        using (var writer = new WaveFileWriter(reference, new WaveFormat(16_000, 16, 1)))
        {
            var bytes = new byte[count * 2];
            for (var i = 0; i < count; i++)
            {
                var pcm = (short)Math.Round(Math.Clamp(samples[i], -1, 1) * short.MaxValue);
                bytes[i * 2] = (byte)pcm;
                bytes[i * 2 + 1] = (byte)(pcm >> 8);
            }
            writer.Write(bytes, 0, bytes.Length);
        }
        using var actual = new MemoryStream();
        AudioCaptureService.WriteWave(actual, samples, default);
        Assert.Equal(reference.ToArray(), actual.ToArray());
    }

    [Fact]
    public void Cancelled_write_stops_after_first_block_and_next_write_has_its_own_audio()
    {
        using var source = new CancellationTokenSource();
        using var stream = new CancellingStream(source);
        Assert.ThrowsAny<OperationCanceledException>(() =>
            AudioCaptureService.WriteWave(stream, new float[8193], source.Token));
        Assert.Equal(1, stream.BlocksWritten);

        using var next = new MemoryStream();
        AudioCaptureService.WriteWave(next, [1f], default);
        Assert.Equal(new byte[] { 255, 127 }, next.ToArray()[^2..]);
    }

    [Fact]
    public void Existing_take_survives_collision_and_pre_cancelled_write_creates_no_file()
    {
        var path = Path.Combine(AppContext.BaseDirectory, $"{Guid.NewGuid():N}.wav");
        var absent = path + ".cancelled";
        try
        {
            AudioCaptureService.WriteTake(path, [0.5f], default);
            var expected = File.ReadAllBytes(path);
            Assert.Throws<IOException>(() => AudioCaptureService.WriteTake(path, [-1f], default));
            Assert.Equal(expected, File.ReadAllBytes(path));
            Assert.ThrowsAny<OperationCanceledException>(() =>
                AudioCaptureService.WriteTake(absent, [0.5f], new CancellationToken(true)));
            Assert.False(File.Exists(absent));
        }
        finally
        {
            File.Delete(path);
            File.Delete(absent);
        }
    }

    private sealed class CancellingStream(CancellationTokenSource source) : MemoryStream
    {
        internal int BlocksWritten { get; private set; }

        public override void Write(byte[] buffer, int offset, int count)
        {
            base.Write(buffer, offset, count);
            if (count < 8192) return;
            BlocksWritten++;
            source.Cancel();
        }
    }
}
