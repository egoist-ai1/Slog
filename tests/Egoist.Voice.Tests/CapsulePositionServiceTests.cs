using Egoist.Voice.Services;

namespace Egoist.Voice.Tests;

public sealed class CapsuleRecentreTests
{
    [Fact]
    public void A_position_saved_before_the_window_grew_keeps_its_visual_centre()
    {
        // The window went from 242 to 344 when it stopped resizing itself. Without this the capsule
        // silently jumps 51 px left on the first launch after an update.
        var saved = new CapsulePosition(1000, 500);

        var moved = CapsulePositionService.Recentre(saved, currentWindowWidth: 344, legacyWindowWidth: 242);

        Assert.Equal(949, moved.Left);
        Assert.Equal(500, moved.Top);
        Assert.Equal(344, moved.WindowWidth);
    }

    [Fact]
    public void A_position_saved_by_the_current_version_is_left_alone()
    {
        var saved = new CapsulePosition(1000, 500, 344);

        var moved = CapsulePositionService.Recentre(saved, currentWindowWidth: 344, legacyWindowWidth: 242);

        Assert.Equal(1000, moved.Left);
        Assert.Equal(344, moved.WindowWidth);
    }

    [Fact]
    public void Recentring_is_idempotent()
    {
        var once = CapsulePositionService.Recentre(new CapsulePosition(1000, 500), 344, 242);
        var twice = CapsulePositionService.Recentre(once, 344, 242);

        Assert.Equal(once, twice);
    }
}

public sealed class CapsulePositionServiceTests
{
    [Fact]
    public void Hidden_windows_follow_fullscreen_to_portrait_and_back_without_activation()
    {
        using var editor = new System.Windows.Forms.Form { FormBorderStyle = System.Windows.Forms.FormBorderStyle.None,
            StartPosition = System.Windows.Forms.FormStartPosition.Manual };
        using var capsule = new System.Windows.Forms.Form { FormBorderStyle = System.Windows.Forms.FormBorderStyle.None,
            StartPosition = System.Windows.Forms.FormStartPosition.Manual, Size = new System.Drawing.Size(280, 88) };
        var handle = capsule.Handle;
        NativeMethods.MakeWindowNonActivating(handle);
        var screens = System.Windows.Forms.Screen.AllScreens;
        foreach (var screen in screens.Concat(screens.Reverse()))
        {
            editor.Bounds = screen.Bounds;
            var target = NativeLiveEditTarget.MonitorForField(editor.Handle);
            Assert.NotEqual(0, target);
            Assert.True(NativeMethods.TryClampToMonitorWorkArea(handle, target));
            Assert.Equal(target, NativeMethods.MonitorFromWindow(handle, 0));
            Assert.True(screen.WorkingArea.Contains(capsule.Bounds));
            Assert.NotEqual(handle, NativeMethods.GetForegroundWindow());
            Assert.False(capsule.Visible);
        }
    }

    [Fact]
    public void Virtual_field_uses_physical_screen_coordinates_and_ignores_empty_rectangles()
    {
        Assert.Equal(0, NativeMethods.MonitorForBounds(System.Windows.Rect.Empty));
        Assert.Equal(0, NativeMethods.MonitorForBounds(new System.Windows.Rect(0, 0, 0, 0)));
        foreach (var screen in System.Windows.Forms.Screen.AllScreens)
        {
            var area = screen.WorkingArea;
            var monitor = NativeMethods.MonitorForBounds(new System.Windows.Rect(area.Left + 10, area.Top + 10, 20, 20));
            Assert.True(NativeMethods.HasWorkArea(monitor));
        }
        Assert.False(NativeMethods.HasWorkArea(0));
    }

    [Fact]
    public void Manual_anchor_survives_restart_on_primary_monitor_with_different_dpi()
    {
        var work = new System.Drawing.Rectangle(1920, 0, 1920, 1080);
        var rect = new System.Drawing.Rectangle(2400, 200, 560, 176);
        var saved = new CapsulePosition(1200, 100, 280, CapsuleAnchor.From(work, rect));
        var json = System.Text.Json.JsonSerializer.Serialize(saved);
        var loaded = System.Text.Json.JsonSerializer.Deserialize<CapsulePosition>(json)!;
        Assert.Equal(rect.Location, CapsuleAnchor.Place(work, rect.Size, loaded.Anchor, 2));
        var legacy = System.Text.Json.JsonSerializer.Deserialize<CapsulePosition>("""{"Left":1200,"Top":100,"WindowWidth":280}""");
        Assert.Equal(new CapsulePosition(1200, 100, 280), legacy);
    }

    [Fact]
    public void Default_tracks_actual_work_area_across_gap_and_dpi_change()
    {
        var screen = new System.Drawing.Rectangle(-2720, -320, 2560, 1380);
        Assert.Equal(new System.Drawing.Point(-1650, 898), CapsuleAnchor.Place(screen, new(420, 132), null, 1.5));
        Assert.Equal(new System.Drawing.Point(820, 932), CapsuleAnchor.Place(new(0, 0, 1920, 1040), new(280, 88), null, 1));
        Assert.Equal(new System.Drawing.Point(-50, 30), CapsuleAnchor.Place(new(-50, 30, 120, 45), new(280, 88), null, 1));
    }

    [Fact]
    public void Drag_tracks_relative_position_and_round_trips_without_drift()
    {
        var source = new System.Drawing.Rectangle(0, 0, 1920, 1040);
        var window = new System.Drawing.Rectangle(410, 476, 280, 88);
        var anchor = CapsuleAnchor.From(source, window);
        Assert.Equal(new CapsuleAnchor(0.25, 0.5), anchor);
        Assert.Equal(new System.Drawing.Point(-2185, 304),
            CapsuleAnchor.Place(new(-2720, -320, 2560, 1380), new(420, 132), anchor, 1.5));
        Assert.Equal(window.Location, CapsuleAnchor.Place(source, window.Size, anchor, 1));
    }

    [Fact]
    public void ClampKeepsSavedPositionWhenItIsVisible()
    {
        var result = CapsulePositionService.Clamp(new CapsulePosition(240, 180), 286, 72, 0, 0, 1920, 1080);

        Assert.Equal(new CapsulePosition(240, 180), result);
    }

    [Theory]
    [InlineData(-900, -100, -500, 0)]
    [InlineData(1900, 1200, 1634, 1008)]
    public void ClampMovesOffscreenPositionBackIntoVirtualDesktop(
        double left,
        double top,
        double expectedLeft,
        double expectedTop)
    {
        var result = CapsulePositionService.Clamp(
            new CapsulePosition(left, top),
            286,
            72,
            -500,
            0,
            2420,
            1080);

        Assert.Equal(new CapsulePosition(expectedLeft, expectedTop), result);
    }
}
