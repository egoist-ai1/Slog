using System.Windows.Media;
using Egoist.Voice.Services;

namespace Egoist.Voice.Controls;

internal static class CapsuleWaveformProfile
{
    internal const int BarCount = 15;
    internal const double BarWidth = 2.5;
    internal const double BarMargin = 0.75;
    internal const double BarHeight = 22;
    internal const double MinimumScale = 0.06;
    internal const double AmplitudeGamma = 0.55;
    // При 60 Гц фронт занимает несколько кадров. Один отсчёт не выбрасывает
    // столбик сразу на всю высоту, а затухание остаётся медленнее атаки.
    private const double AttackSeconds = 0.022;
    private const double ReleaseSeconds = 0.105;
    private const int Centre = BarCount / 2;
    private static readonly double[] Envelopes = Enumerable.Range(0, Centre + 1)
        .Select(index => EdgeEnvelope(index, BarCount)).ToArray();
    internal static double TotalWidth => BarCount * (BarWidth + BarMargin * 2);
    internal static double PreferredWidth => TotalWidth;

    internal static double SmoothLevel(double current, double target, double deltaSeconds)
    {
        var timeConstant = target > current ? AttackSeconds : ReleaseSeconds;
        var alpha = 1 - Math.Exp(-Math.Clamp(deltaSeconds, 1d / 240d, 0.05) / timeConstant);
        return current + (target - current) * alpha;
    }

    internal static double EdgeEnvelope(int index, int count)
    {
        var distance = count <= 1 ? 0 : Math.Abs(index - (count - 1) / 2d) / ((count - 1) / 2d);
        return 0.04 + 0.96 * Math.Pow(Math.Max(0, Math.Cos(distance * Math.PI / 2)), 1.15);
    }

    internal static void AdvanceMeasured(Span<double> levels, double level, double frameTime, VoiceSpectrum spectrum)
    {
        // Each frequency band has two bars with the same target. Their current
        // levels can still differ after showing a non-symmetric level-only source.
        var dt = Math.Clamp(frameTime, 1d / 240d, 0.05);
        var attack = 1 - Math.Exp(-dt / AttackSeconds);
        var release = 1 - Math.Exp(-dt / ReleaseSeconds);
        var activity = Math.Pow(Math.Clamp(level, 0, 1), AmplitudeGamma);
        for (var left = 0; left <= Centre; left++)
        {
            var target = MeasuredScale(activity, Envelopes[left], spectrum[Centre - left]);
            var right = BarCount - 1 - left;
            levels[left] = Smooth(levels[left], target, attack, release);
            if (right != left) levels[right] = Smooth(levels[right], target, attack, release);
        }

        static double Smooth(double current, double target, double attack, double release) =>
            current + (target - current) * (target > current ? attack : release);
    }

    private static double MeasuredScale(double activity, double envelope, float sample)
    {
        var detail = 0.18 + Math.Pow(Math.Clamp(sample, 0, 1), 0.65) * 1.15;
        return Math.Clamp(MinimumScale + activity * envelope * detail, MinimumScale, 1);
    }

    internal static double TargetScale(int index, int count, double level, double phase, bool reducedMotion,
        double bass = 0, double mid = 0, double treble = 0, VoiceSpectrum spectrum = default)
    {
        var envelope = EdgeEnvelope(index, count);
        var activity = Math.Pow(Math.Clamp(level, 0, 1), AmplitudeGamma);
        if (spectrum.IsMeasured)
        {
            // Eight independent bands fan out from the centre into fifteen mirrored bars.
            var band = count <= 1 ? 0 : (int)Math.Round(Math.Abs(index - (count - 1) / 2d) * 14 / (count - 1));
            return MeasuredScale(activity, envelope, spectrum[Math.Clamp(band, 0, 7)]);
        }
        // Level-only sources and diagnostics retain a bounded non-flat speech silhouette.
        var detail = reducedMotion ? 0.8 : 0.25 + 0.75 * Math.Abs(Math.Sin(phase * 1.3 + index * 1.12));
        detail += Math.Clamp(bass, 0, 1) * envelope * 0.25;
        return Math.Clamp(MinimumScale + activity * envelope * detail, MinimumScale, 1);
    }

    internal static double OpacityForLevel(double level) =>
        0.62 + Math.Min(1, Math.Pow(Math.Clamp(level, 0, 1), AmplitudeGamma) + 0.08) * 0.38;

    internal static SolidColorBrush CreateBarBrush(int index, int count)
    {
        var brush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(245, 245, 242))
        {
            Opacity = 0.5 + 0.5 * EdgeEnvelope(index, count)
        };
        brush.Freeze();
        return brush;
    }
}
