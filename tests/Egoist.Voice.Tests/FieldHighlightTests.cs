using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Egoist.Voice.Controls;

namespace Egoist.Voice.Tests;

[Collection("Actual capture window")]
public sealed class FieldHighlightTests(CaptureWindowDispatcher dispatcher)
{
    [Fact]
    public void Physical_bounds_round_outwards_even_on_negative_monitors()
    {
        Assert.True(FieldHighlight.TryGetPixels(new Rect(-1080.25, -30.5, 230.5, 52), out var pixels));
        Assert.Equal(new Int32Rect(-1081, -31, 232, 53), pixels);
        Assert.False(FieldHighlight.TryGetPixels(Rect.Empty, out _));
        Assert.False(FieldHighlight.TryGetPixels(new Rect(double.NaN, 0, 20, 20), out _));
        Assert.False(FieldHighlight.TryGetPixels(new Rect(0, 0, 200, double.PositiveInfinity), out _));
        Assert.False(FieldHighlight.TryGetPixels(new Rect(0, 0, 16384, 16384), out _));
    }

    [Fact]
    public Task Hidden_overlay_is_layered_nonactivating_and_click_through() => dispatcher.RunAsync(() =>
    {
        using var source = FieldHighlight.CreateHiddenSurface(new Int32Rect(-20000, -20000, 246, 48));
        Assert.False(IsWindowVisible(source.Handle));
        const int required = 0x08000000 | 0x80 | 0x20 | 0x80000;
        Assert.Equal(required, GetWindowLong(source.Handle, -20) & required);
        Assert.Equal(-1, SendMessage(source.Handle, 0x84, 0, 0));
        Assert.Equal(3, SendMessage(source.Handle, 0x21, 0, 0));
        Assert.Equal(0, SendMessage(source.Handle, 0x3D, 0, -25));
        Assert.IsType<DrawingVisual>(source.RootVisual);
        return Task.CompletedTask;
    });

    [Fact]
    public Task Obsolete_or_unavailable_targets_never_reach_show() => dispatcher.RunAsync(() =>
    {
        using var highlight = new FieldHighlight();
        var checks = 0;
        var bounds = new Rect(-20000, -20000, 120, 45);
        highlight.Show(bounds, () => ++checks == 1);
        Assert.Equal(2, checks);
        highlight.Show(bounds, () => throw new InvalidOperationException());
        highlight.Hide();
        highlight.Dispose();
        highlight.Show(bounds, () => { checks++; return false; });
        Assert.Equal(2, checks);
        return Task.CompletedTask;
    });

    [Fact]
    public Task Only_the_outline_is_painted_and_reduced_motion_is_static() => dispatcher.RunAsync(() =>
    {
        var pixels = new Int32Rect(0, 0, 240, 40);
        var outline = FieldHighlight.Outline(pixels, false, true);
        Assert.False(outline.HasAnimatedProperties);
        Assert.False(FieldHighlight.Outline(pixels, true, false).HasAnimatedProperties);
        Assert.True(FieldHighlight.Outline(pixels, false, false).HasAnimatedProperties);
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen()) dc.DrawDrawing(outline);
        var frame = new RenderTargetBitmap(240, 40, 96, 96, PixelFormats.Pbgra32);
        frame.Render(visual);
        var data = new uint[240 * 40];
        frame.CopyPixels(data, 240 * 4, 0);
        Assert.Equal(0xFFD7FF3Cu, data[120]);
        Assert.Equal(0xFFD7FF3Cu, data[39 * 240 + 120]);
        Assert.Equal(0u, data[20 * 240 + 120]);
        Assert.Equal(0u, data[0]);
        return Task.CompletedTask;
    });

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(nint hwnd, int index);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint hwnd);

    [DllImport("user32.dll")]
    private static extern nint SendMessage(nint hwnd, int message, nint wParam, nint lParam);
}
