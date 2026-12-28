namespace Egoist.Voice.Tests;

public sealed class SettingsLayoutTests
{
    [Theory]
    [InlineData(760, 560, true)]
    [InlineData(959, 760, true)]
    [InlineData(960, 729, true)]
    [InlineData(960, 730, false)]
    [InlineData(1040, 760, false)]
    public void Density_is_chosen_per_window_in_device_independent_units(int width, int height, bool compact) =>
        Assert.Equal(compact, SettingsWindow.NeedsCompactLayout(width, height));

    [Theory]
    [InlineData(84, 0, false, true, 0)]
    [InlineData(84, 30, false, true, 0)]
    [InlineData(84, 0, true, true, 57.12)]
    [InlineData(0, 60, true, true, 39)]
    [InlineData(84, 30, true, false, 30)]
    public void Paused_meter_resets_even_if_animations_are_enabled(
        double current, double target, bool monitoring, bool animate, double expected) =>
        Assert.Equal(expected, SettingsWindow.NextMeterValue(current, target, monitoring, animate), 3);
}
