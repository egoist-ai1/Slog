using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Egoist.Voice.Core;

namespace Egoist.Voice.Tests;

[Collection("Actual capture window")]
public sealed class SettingsRefreshTests(CaptureWindowDispatcher dispatcher)
{
    private static SettingsWindow Create(WindowFixture fixture) => new(fixture.Window, fixture.Settings)
    {
        ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual,
        Left = -20000, Top = -20000, DiagnosticPreview = true
    };

    private static Action Callback(SettingsWindow panel, string name)
        => typeof(SettingsWindow).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance)!
            .CreateDelegate<Action>(panel);

    [Fact]
    public Task Pending_pause_survives_inventory_refresh_and_recovers() => dispatcher.RunAsync(async () =>
    {
        await using var fixture = new WindowFixture();
        await fixture.ReadyAsync();
        var panel = Create(fixture);
        try
        {
            panel.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var render = Callback(panel, "UpdateControlCenterState");
            var inventory = Callback(panel, "RefreshMicrophones");
            var gate = fixture.Capture.Block("pause");
            var pause = fixture.Window.SetMicrophonePausedAsync(true);
            try
            {
                await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
                render();
                Assert.False(panel.GeneralPauseButton.IsEnabled);
                inventory();
                render();
                Assert.False(panel.GeneralPauseButton.IsEnabled);
                Assert.False(panel.PauseButton.IsEnabled);
            }
            finally
            {
                gate.Release.Set();
                await pause;
            }
            render();
            Assert.True(panel.GeneralPauseButton.IsEnabled);
            Assert.True(panel.PauseButton.IsEnabled);
            Assert.False(panel.StartStopButton.IsEnabled);
        }
        finally { panel.CloseForExit(); }
    });

    [Fact]
    public Task First_visit_loads_only_selected_resources_and_reopening_shows_updates() => dispatcher.RunAsync(async () =>
    {
        await using var fixture = new WindowFixture();
        await fixture.ReadyAsync();
        var panel = Create(fixture);
        try
        {
            panel.Show();
            panel.UpdateLayout();
            Assert.Empty(panel.MemoryUsageText.Text);
            Assert.Null(panel.HistoryItemsControl.ItemsSource);
            var render = Callback(panel, "UpdateControlCenterState");
            var rows = panel.ReadinessItems.ItemsSource;
            for (var i = 0; i < 100; i++) render();
            Assert.NotNull(rows);
            Assert.Same(rows, panel.ReadinessItems.ItemsSource);
            panel.SettingsTabs.SelectedItem = panel.ModelsTab;
            Assert.Contains("МиБ", panel.MemoryUsageText.Text);
            Assert.Contains("МиБ", panel.ModelSizeText.Text);
            panel.SettingsTabs.SelectedItem = panel.HistoryTab;
            var initial = panel.HistoryItemsControl.ItemsSource;
            Assert.NotNull(initial);
            panel.Hide();
            panel.HistorySummaryText.Text = "pending";
            Callback(panel, "RefreshHistory")();
            Assert.Equal("pending", panel.HistorySummaryText.Text);
            panel.Show();
            Assert.NotEqual("pending", panel.HistorySummaryText.Text);
            panel.SettingsTabs.SelectedItem = panel.RecognitionTab;
            panel.UpdateLayout();
            Assert.True(panel.RememberCorrection.IsVisible);
            Assert.Equal(VoiceRuntimeProfile.ModelName == "TinyASR", panel.TinyInputOptions.IsVisible);
            if (panel.TinyInputOptions.IsVisible)
            {
                Assert.True(panel.InlineDictationCheck.IsEnabled);
                panel.InlineDictationCheck.IsChecked = false;
                panel.PersonalHintsCheck.IsChecked = true;
                panel.FormattingModeCombo.SelectedIndex = 1;
                Assert.False(panel.InlineDictationCheck.IsEnabled);
                panel.FormattingModeCombo.SelectedIndex = 0;
                Assert.False(panel.InlineDictationCheck.IsChecked);
                Assert.True(panel.PersonalHintsCheck.IsChecked);
            }
            var point = panel.RememberCorrection.TranslatePoint(new Point(0, panel.RememberCorrection.ActualHeight), panel);
            Assert.InRange(point.Y, 0, panel.ActualHeight);
            panel.Width = panel.MinWidth;
            panel.Height = panel.MinHeight;
            panel.SettingsTabs.SelectedItem = panel.TextTab;
            panel.UpdateLayout();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.True(panel.EditorTextBox.ActualHeight >= 90);
        }
        finally { panel.CloseForExit(); }
    });
}
