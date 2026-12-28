using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace Egoist.Voice.Controls;

/// <summary>Короткая подсветка принятого поля. Координаты UIA уже в физических пикселях.</summary>
internal sealed class FieldHighlight : IDisposable
{
    private const int WsPopup = unchecked((int)0x80000000);
    private const int WsExNoActivate = 0x08000000, WsExToolWindow = 0x80, WsExTransparent = 0x20, WsExLayered = 0x80000;
    private const int HwndTopmost = -1, SwpNoActivate = 0x10, SwpShowWindow = 0x40;
    private const int WmNcHitTest = 0x84, WmMouseActivate = 0x21, WmGetObject = 0x3D;
    private const int HtTransparent = -1, MaNoActivate = 3;
    private static readonly TimeSpan Lifetime = TimeSpan.FromMilliseconds(650);
    private readonly DispatcherTimer _timer = new(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(50) };
    private HwndSource? _source;
    private Func<bool>? _stillCurrent;
    private long _started;
    private bool _disposed;

    internal FieldHighlight() => _timer.Tick += OnTick;

    internal void Show(Rect physicalBounds, Func<bool> stillCurrent)
    {
        Hide();
        if (_disposed || !TryGetPixels(physicalBounds, out var pixels) || !IsCurrent(stillCurrent)) return;
        try
        {
            var source = CreateHiddenSurface(pixels);
            _source = source;
            if (!IsCurrent(stillCurrent) || source != _source) return;
            if (!SetWindowPos(source.Handle, HwndTopmost, pixels.X, pixels.Y, pixels.Width, pixels.Height,
                    SwpNoActivate | SwpShowWindow)) return;
            _started = Stopwatch.GetTimestamp();
            _stillCurrent = stillCurrent;
            _timer.Start();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or ExternalException or ArgumentException)
        {
            // Недоступная поверхность не должна прерывать диктовку.
        }
        finally
        {
            if (!_timer.IsEnabled) Hide();
        }
    }

    internal void Hide()
    {
        _timer.Stop();
        _stillCurrent = null;
        var source = _source;
        _source = null;
        source?.Dispose();
    }

    public void Dispose()
    {
        _disposed = true;
        Hide();
        _timer.Tick -= OnTick;
    }

    private void OnTick(object? sender, EventArgs args)
    {
        var source = _source;
        if ((Stopwatch.GetElapsedTime(_started) >= Lifetime || !IsCurrent(_stillCurrent)) && source == _source)
            Hide();
    }

    private static bool IsCurrent(Func<bool>? check)
    {
        try { return check?.Invoke() == true; }
        catch (Exception) { return false; }
    }

    internal static bool TryGetPixels(Rect bounds, out Int32Rect pixels)
    {
        pixels = default;
        if (bounds.IsEmpty || !double.IsFinite(bounds.X) || !double.IsFinite(bounds.Y) ||
            !double.IsFinite(bounds.Width) || !double.IsFinite(bounds.Height) ||
            bounds.Left < int.MinValue || bounds.Top < int.MinValue ||
            bounds.Right > int.MaxValue || bounds.Bottom > int.MaxValue ||
            bounds.Width is < 6 or > 16384 || bounds.Height is < 6 or > 16384) return false;
        var left = (int)Math.Floor(bounds.Left);
        var top = (int)Math.Floor(bounds.Top);
        var width = (int)Math.Ceiling(bounds.Right) - left;
        var height = (int)Math.Ceiling(bounds.Bottom) - top;
        // Не выделяем огромный layered bitmap по ошибочному прямоугольнику провайдера.
        if ((long)width * height > 8 * 1024 * 1024) return false;
        pixels = new Int32Rect(left, top, width, height);
        return true;
    }

    internal static HwndSource CreateHiddenSurface(Int32Rect pixels)
    {
        var source = new HwndSource(new HwndSourceParameters("Слог", pixels.Width, pixels.Height)
        {
            WindowStyle = WsPopup,
            ExtendedWindowStyle = WsExNoActivate | WsExToolWindow | WsExTransparent | WsExLayered,
            UsesPerPixelTransparency = true,
            PositionX = pixels.X,
            PositionY = pixels.Y,
            HwndSourceHook = WindowHook
        });
        try
        {
            // DrawingVisual не создаёт доступных для фокуса элементов или UIA-потомков.
            var visual = new DrawingVisual { Transform = new MatrixTransform(source.CompositionTarget.TransformFromDevice) };
            using (var dc = visual.RenderOpen())
                dc.DrawDrawing(Outline(pixels, SystemParameters.HighContrast, !SystemParameters.ClientAreaAnimation));
            source.RootVisual = visual;
            return source;
        }
        catch
        {
            source.Dispose();
            throw;
        }
    }

    internal static DrawingGroup Outline(Int32Rect pixels, bool highContrast, bool reducedMotion)
    {
        var brush = highContrast ? System.Windows.SystemColors.HighlightBrush :
            new SolidColorBrush(System.Windows.Media.Color.FromRgb(215, 255, 60));
        var outline = new DrawingGroup();
        using (var dc = outline.Open())
            dc.DrawRoundedRectangle(null, new System.Windows.Media.Pen(brush, 2),
                new Rect(1, 1, pixels.Width - 2, pixels.Height - 2), 6, 6);
        if (!highContrast && !reducedMotion)
        {
            var hold = TimeSpan.FromMilliseconds(200);
            var fade = new DoubleAnimation(1, 0, Lifetime - hold)
            {
                BeginTime = hold,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
            };
            Timeline.SetDesiredFrameRate(fade, 30);
            outline.BeginAnimation(DrawingGroup.OpacityProperty, fade);
        }
        return outline;
    }

    private static nint WindowHook(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message is WmNcHitTest or WmMouseActivate or WmGetObject) handled = true;
        return message switch { WmNcHitTest => HtTransparent, WmMouseActivate => MaNoActivate, _ => 0 };
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, int flags);
}
