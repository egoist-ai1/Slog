using System.Reflection;
using System.Windows.Threading;

namespace Egoist.Voice.Tests;

[Collection("Actual capture window")]
public sealed class SettingsActivityTests(CaptureWindowDispatcher dispatcher)
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    private static T Field<T>(object owner, string name) =>
        (T)owner.GetType().GetField(name, Private)!.GetValue(owner)!;

    private static Action Callback(SettingsWindow panel, string name) =>
        typeof(SettingsWindow).GetMethod(name, Private)!.CreateDelegate<Action>(panel);

    [Fact]
    public Task Repeated_activation_releases_subscriptions_and_timers_without_opening_a_window() =>
        dispatcher.RunAsync(async () =>
        {
            await using var fixture = new WindowFixture();
            await fixture.ReadyAsync();
            var panel = new SettingsWindow(fixture.Window, fixture.Settings);
            var activate = Callback(panel, "ActivateSettings");
            var deactivate = Callback(panel, "DeactivateSettings");
            var timer = Field<DispatcherTimer>(panel, "_stateTimer");
            var meter = Field<DispatcherTimer>(panel, "_levelTimer");
            var history = fixture.Window.RecentRecordings;
            int Listeners(object source, string name) =>
                Field<Delegate?>(source, name)?.GetInvocationList().Count(handler => handler.Target == panel) ?? 0;

            try
            {
                panel.SettingsTabs.SelectedItem = panel.GeneralTab;
                var reads = fixture.Capture.DeviceReads;
                for (var cycle = 0; cycle < 25; cycle++)
                {
                    activate();
                    activate();
                    Assert.True(timer.IsEnabled);
                    Assert.False(meter.IsEnabled);
                    Assert.Equal(1, Listeners(fixture.Window, "AudioCaptureStateChanged"));
                    Assert.Equal(1, Listeners(history, "Changed"));
                    deactivate();
                    deactivate();
                    Assert.False(timer.IsEnabled);
                    Assert.Equal(0, Listeners(fixture.Window, "AudioCaptureStateChanged"));
                    Assert.Equal(0, Listeners(history, "Changed"));
                }
                Assert.Equal(reads, fixture.Capture.DeviceReads);
                Assert.Null(panel.MicrophoneCombo.ItemsSource);
                Assert.Null(panel.HistoryItemsControl.ItemsSource);
                Assert.Empty(panel.MemoryUsageText.Text);
                activate();
                panel.SettingsTabs.SelectedItem = panel.AudioTab;
                Assert.True(meter.IsEnabled);
                await Field<Task>(panel, "_microphoneRefreshTask");
                Assert.Equal(reads + 1, fixture.Capture.DeviceReads);
                var choices = panel.MicrophoneCombo.ItemsSource;
                var inventory = Callback(panel, "RefreshMicrophones");
                for (var i = 0; i < 100; i++) inventory();
                Assert.Same(choices, panel.MicrophoneCombo.ItemsSource);
                panel.SettingsTabs.SelectedItem = panel.HistoryTab;
                Assert.False(meter.IsEnabled);
                Assert.NotNull(panel.HistoryItemsControl.ItemsSource);
                var rows = panel.HistoryItemsControl.ItemsSource;
                Callback(panel, "RefreshHistory")();
                Assert.Same(rows, panel.HistoryItemsControl.ItemsSource);
            }
            finally { panel.CloseForExit(); }
            Assert.False(timer.IsEnabled);
            Assert.False(meter.IsEnabled);
            Assert.Equal(0, Listeners(history, "PlaybackChanged"));
            Assert.Equal(0, Listeners(fixture.Window, "ActivationBindingChanged"));
        });

    [Fact]
    public Task Slow_inventory_cannot_update_hidden_page_and_next_visit_recovers_from_failure() =>
        dispatcher.RunAsync(async () =>
        {
            await using var fixture = new WindowFixture();
            await fixture.ReadyAsync();
            var panel = new SettingsWindow(fixture.Window, fixture.Settings);
            var gate = fixture.Capture.Block("state");
            try
            {
                panel.SettingsTabs.SelectedItem = panel.AudioTab;
                Callback(panel, "ActivateSettings")();
                await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
                var pending = Field<Task>(panel, "_microphoneRefreshTask");
                panel.SettingsTabs.SelectedItem = panel.GeneralTab;
                panel.MicrophoneStatus.Text = "hidden";
                gate.Release.Set();
                await pending;
                Assert.Equal("hidden", panel.MicrophoneStatus.Text);
                fixture.Capture.FailNextState = true;
                panel.SettingsTabs.SelectedItem = panel.AudioTab;
                await Field<Task>(panel, "_microphoneRefreshTask");
                Assert.NotEqual("hidden", panel.MicrophoneStatus.Text);
                panel.SettingsTabs.SelectedItem = panel.GeneralTab;
                panel.SettingsTabs.SelectedItem = panel.AudioTab;
                await Field<Task>(panel, "_microphoneRefreshTask");
                Assert.False(fixture.Capture.FailNextState);
                Assert.Equal(1, fixture.Capture.MaximumConcurrentOperations);
                panel.LevelMeter.Value = 84;
                await fixture.Window.SetMicrophonePausedAsync(true);
                Callback(panel, "UpdateControlCenterState")();
                Assert.False(Field<DispatcherTimer>(panel, "_levelTimer").IsEnabled);
                Assert.Equal(0, panel.LevelMeter.Value);
                Assert.Equal("Микрофон на паузе", panel.LevelLabel.Text);
            }
            finally
            {
                gate.Release.Set();
                panel.CloseForExit();
            }
        });
}
