using Egoist.Voice.Controls;
using Egoist.Voice.Services;

namespace Egoist.Voice.Tests;

public sealed class CapsuleWaveformProfileTests
{
    [Fact]
    public void Paired_spectrum_update_matches_independent_bars_even_after_asymmetric_input()
    {
        var rng = new Random(1024);
        var levels = Enumerable.Range(0, CapsuleWaveformProfile.BarCount).Select(_ => rng.NextDouble()).ToArray();
        var expected = levels.ToArray();
        for (var frame = 0; frame < 2000; frame++)
        {
            var level = frame % 10 == 0 ? 0 : rng.NextDouble();
            var dt = rng.NextDouble() * 0.080;
            var spectrum = new VoiceSpectrum(rng.NextSingle(), rng.NextSingle(), rng.NextSingle(), rng.NextSingle(),
                rng.NextSingle(), rng.NextSingle(), rng.NextSingle(), rng.NextSingle());
            for (var i = 0; i < expected.Length; i++)
            {
                var target = CapsuleWaveformProfile.TargetScale(i, expected.Length, level, 0, false, spectrum: spectrum);
                expected[i] = CapsuleWaveformProfile.SmoothLevel(expected[i], target, dt);
            }
            CapsuleWaveformProfile.AdvanceMeasured(levels, level, dt, spectrum);
            Assert.True(expected.AsSpan().SequenceEqual(levels));
        }
    }

    [Fact]
    public void WaveformOccupiesMostOfListeningContentSlotWithoutClipping()
    {
        const double listeningBodyWidth = 128;
        const double fixedColumns = 24 + 4 + 4 + 24;
        const double contentMargins = 12;
        var availableWidth = listeningBodyWidth - fixedColumns - contentMargins;

        Assert.InRange(CapsuleWaveformProfile.TotalWidth, availableWidth * 0.90, availableWidth);
    }

    [Fact]
    public void AudioEnvelopeHasFastAttackAndSofterRelease()
    {
        var attack = CapsuleWaveformProfile.SmoothLevel(0.1, 0.9, 1d / 60d);
        var release = CapsuleWaveformProfile.SmoothLevel(0.9, 0.1, 1d / 60d);

        Assert.True(attack - 0.1 > 0.9 - release);
        Assert.InRange(attack, 0.1, 0.9);
        Assert.InRange(release, 0.1, 0.9);
    }

    [Theory]
    [InlineData(30)]
    [InlineData(60)]
    [InlineData(120)]
    [InlineData(144)]
    public void WaveformRemainsBoundedAcrossCommonRefreshRates(int refreshRate)
    {
        var level = 0d;
        var phase = 0d;
        for (var frame = 0; frame < refreshRate * 3; frame++)
        {
            var target = frame < refreshRate ? 0.82 : 0.12;
            var delta = 1d / refreshRate;
            level = CapsuleWaveformProfile.SmoothLevel(level, target, delta);
            phase += (0.09 + (level * 0.14)) * delta * 60;
            for (var index = 0; index < CapsuleWaveformProfile.BarCount; index++)
            {
                var scale = CapsuleWaveformProfile.TargetScale(
                    index,
                    CapsuleWaveformProfile.BarCount,
                    level,
                    phase,
                    reducedMotion: false);
                Assert.InRange(scale, CapsuleWaveformProfile.MinimumScale, 1);
                Assert.False(double.IsNaN(scale));
            }
        }
    }
}
