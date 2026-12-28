using System.Windows;
using System.Windows.Media;
using Egoist.Voice.Services;
using Size = System.Windows.Size;

namespace Egoist.Voice.Controls;

/// <summary>Сглаженные уровни без дополнительной интерполяции и анимации пиков.</summary>
public sealed class CapsuleWaveform : FrameworkElement
{
    private readonly double[] _levels = new double[CapsuleWaveformProfile.BarCount];
    private readonly double[] _drawnLevels = new double[CapsuleWaveformProfile.BarCount];
    private bool _highContrast;
    internal int RedrawRequestCount { get; private set; }
    internal ReadOnlySpan<double> DrawnLevels => _drawnLevels;
    private static readonly SolidColorBrush[] BarBrushes = Enumerable.Range(0, CapsuleWaveformProfile.BarCount)
        .Select(index => CapsuleWaveformProfile.CreateBarBrush(index, CapsuleWaveformProfile.BarCount)).ToArray();

    public CapsuleWaveform()
    {
        Array.Fill(_levels, CapsuleWaveformProfile.MinimumScale);
        Array.Fill(_drawnLevels, CapsuleWaveformProfile.MinimumScale);
        Height = CapsuleWaveformProfile.BarHeight;
        IsHitTestVisible = false;
    }

    public bool HighContrast
    {
        get => _highContrast;
        set
        {
            if (_highContrast == value) return;
            _highContrast = value;
            InvalidateVisual();
        }
    }

    public void SetUniformScale(double scale)
    {
        Array.Fill(_levels, Math.Clamp(scale, CapsuleWaveformProfile.MinimumScale, 1));
        RequestRedrawIfChanged();
    }

    public void Advance(double level, double phase, double deltaSeconds, bool reducedMotion,
        double bass = 0, double mid = 0, double treble = 0, VoiceSpectrum spectrum = default)
    {
        var frameTime = reducedMotion ? deltaSeconds * 0.35 : deltaSeconds;
        if (spectrum.IsMeasured)
        {
            CapsuleWaveformProfile.AdvanceMeasured(_levels, level, frameTime, spectrum);
            RequestRedrawIfChanged();
            return;
        }
        for (var index = 0; index < _levels.Length; index++)
        {
            var target = CapsuleWaveformProfile.TargetScale(
                index, _levels.Length, level, phase, reducedMotion, bass, mid, treble, spectrum);
            _levels[index] = CapsuleWaveformProfile.SmoothLevel(_levels[index], target, frameTime);
        }
        RequestRedrawIfChanged();
    }

    private void RequestRedrawIfChanged()
    {
        // Sub-pixel settling and silence do not need a new retained drawing on every tick.
        var height = ActualHeight > 0 ? ActualHeight : CapsuleWaveformProfile.BarHeight;
        for (var index = 0; index < _levels.Length; index++)
        {
            if (Math.Abs(_levels[index] - _drawnLevels[index]) * height < 0.15) continue;
            Array.Copy(_levels, _drawnLevels, _levels.Length);
            RedrawRequestCount++;
            InvalidateVisual();
            return;
        }
    }

    protected override Size MeasureOverride(Size availableSize) => new(
        double.IsInfinity(availableSize.Width) ? CapsuleWaveformProfile.PreferredWidth : availableSize.Width,
        CapsuleWaveformProfile.BarHeight);

    protected override void OnRender(DrawingContext drawingContext)
    {
        if (ActualWidth <= 0 || ActualHeight <= 0) return;
        var cell = ActualWidth / _drawnLevels.Length;
        var centre = ActualHeight / 2;
        var width = Math.Min(CapsuleWaveformProfile.BarWidth, cell * 0.7);
        var radius = width / 2;
        for (var bar = 0; bar < _drawnLevels.Length; bar++)
        {
            var brush = _highContrast ? System.Windows.SystemColors.WindowTextBrush : BarBrushes[bar];
            var half = Math.Max(radius, _drawnLevels[bar] * centre);
            drawingContext.DrawRoundedRectangle(brush, null,
                new Rect(cell * (bar + 0.5) - radius, centre - half, width, half * 2), radius, radius);
        }
    }
}
