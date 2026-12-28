using Egoist.Voice.Core;
using Xunit;

namespace Egoist.Voice.Tests;

public sealed class QuietSpeechNormalizerTests
{
    private static float[] Tone(double peakDb, int length = 1600)
    {
        var amplitude = (float)Math.Pow(10, peakDb / 20);
        var samples = new float[length];
        for (var index = 0; index < length; index++)
            samples[index] = amplitude * (float)Math.Sin(index * 0.3);
        samples[1] = amplitude;
        return samples;
    }

    private static double PeakDb(float[] samples) => 20 * Math.Log10(samples.Max(Math.Abs));

    [Theory]
    [InlineData(-80, false)]
    [InlineData(-38, true)]
    [InlineData(-14, false)]
    public void Early_gain_check_agrees_with_final_normalization_and_leaves_input_intact(int db, bool needed)
    {
        foreach (var length in new[] { 6399, 6400, 15999, 16000, 192000 })
        {
            var samples = Tone(db, length);
            var original = samples.ToArray();
            Assert.Equal(needed, QuietSpeechNormalizer.RequiresGain(samples, out _));
            Assert.Equal(needed, !ReferenceEquals(samples, QuietSpeechNormalizer.Apply(samples)));
            Assert.True(original.AsSpan().SequenceEqual(samples));
        }
    }

    [Fact]
    public void File_chunk_uses_only_the_requested_audio_and_does_not_copy_normal_speech()
    {
        foreach (var db in new[] { -14d, -38d, -80d })
        {
            var samples = Tone(db, 200_003);
            var backing = Enumerable.Repeat(1f, samples.Length + 40_000).ToArray();
            samples.CopyTo(backing, 20_000);
            var slice = new ReadOnlyMemory<float>(backing, 20_000, samples.Length);
            var actual = QuietSpeechNormalizer.ApplyToChunk(slice);
            Assert.Equal(db != -38, actual.Equals(slice));
            Assert.True(QuietSpeechNormalizer.Apply(samples).AsSpan().SequenceEqual(actual.Span));
            Assert.True(samples.AsSpan().SequenceEqual(slice.Span));
        }
    }

    [Fact]
    public void NormalSpeechIsReturnedUntouched()
    {
        var samples = Tone(-14);
        Assert.Same(samples, QuietSpeechNormalizer.Apply(samples));
    }

    [Fact]
    public void QuietSpeechIsRaisedToTargetPeak()
    {
        var result = QuietSpeechNormalizer.Apply(Tone(-30));
        Assert.InRange(PeakDb(result), -6.5, -5.5);
    }

    [Fact]
    public void Long_quiet_phrase_leaves_headroom_for_accents_without_clipping()
    {
        var signal = Tone(-30, 32_000);
        signal[9000] = 0.12f;
        var result = QuietSpeechNormalizer.Apply(signal);
        Assert.InRange(20 * Math.Log10(result[1]), -14.01, -13.99);
        Assert.InRange(result[9000], 0.74f, 0.77f);
        Assert.Equal(0.12f, signal[9000]);
    }

    [Fact]
    public void Quiet_level_changes_smoothly_and_never_exceeds_the_gain_limit()
    {
        var previous = -6d;
        for (var frames = 20; frames <= 51; frames++)
        {
            var peak = PeakDb(QuietSpeechNormalizer.Apply(Tone(-30, 320 * frames)));
            Assert.InRange(peak - previous, -0.3, 0.001);
            previous = peak;
        }
        Assert.InRange(PeakDb(QuietSpeechNormalizer.Apply(Tone(-62, 32_000))), -32.01, -31.99);
    }

    [Fact]
    public void GainIsCapped()
    {
        var result = QuietSpeechNormalizer.Apply(Tone(-60));
        Assert.InRange(PeakDb(result), -30.5, -29.5);
    }

    [Fact]
    public void PureNoiseAndSilenceAreNotAmplified()
    {
        var noise = Tone(-80);
        Assert.Same(noise, QuietSpeechNormalizer.Apply(noise));
        var silence = new float[800];
        Assert.Same(silence, QuietSpeechNormalizer.Apply(silence));
    }

    [Fact]
    public void InputIsNeverMutated()
    {
        var samples = Tone(-30);
        var before = (float[])samples.Clone();
        QuietSpeechNormalizer.Apply(samples);
        Assert.Equal(before, samples);
    }

    [Theory]
    [InlineData(512)]
    [InlineData(513)]
    [InlineData(1_000)]
    public void Quiet_phrase_uses_the_same_percentile_across_the_stack_limit(int frames)
    {
        const int frameSize = 320;
        var samples = new float[frames * frameSize];
        var percentile = (int)Math.Floor((frames - 1) * 0.98);
        for (var frame = 0; frame < frames; frame++)
            samples[frame * frameSize] = frame > percentile ? 0.1f : 0.01f;

        var normalized = QuietSpeechNormalizer.Apply(samples);

        Assert.InRange(20 * Math.Log10(normalized[percentile * frameSize]), -14.01, -13.99);
        samples[percentile * frameSize] = 0.1f;
        Assert.Same(samples, QuietSpeechNormalizer.Apply(samples));
    }
}
