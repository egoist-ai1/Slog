using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace Egoist.Voice.Tests;

[Collection("Actual capture window")]
public sealed class SettingsMotionTests(CaptureWindowDispatcher dispatcher)
{
    [Fact]
    public Task Processing_pulse_crosses_the_capsule_and_stops_without_a_residual_scale() =>
        dispatcher.RunAsync(async () =>
        {
            // Без поверхности композиции WPF не даёт такт для Remove при отдельном
            // запуске этого теста. HWND скрыт, не активируется и не содержит капсулу.
            using var source = new HwndSource(new HwndSourceParameters("Capsule motion test", 1, 1)
            {
                WindowStyle = 0,
                ExtendedWindowStyle = 0x08000080 // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
            });
            source.RootVisual = new DrawingVisual();
            await using var fixture = new WindowFixture();
            var window = fixture.Window;
            var pulse = (Storyboard)window.Resources["ProcessingStoryboard"];
            pulse.Begin(window, true);
            try
            {
                pulse.SeekAlignedToLastTick(window, TimeSpan.FromMilliseconds(280), TimeSeekOrigin.BeginTime);
                Assert.True(window.ProcessingDot1Scale.ScaleY > window.ProcessingDot2Scale.ScaleY);
                Assert.True(window.ProcessingDot2Scale.ScaleY > window.ProcessingDot3Scale.ScaleY);
                pulse.SeekAlignedToLastTick(window, TimeSpan.FromMilliseconds(520), TimeSeekOrigin.BeginTime);
                Assert.True(window.ProcessingDot1Scale.ScaleY < window.ProcessingDot2Scale.ScaleY);
                Assert.True(window.ProcessingDot2Scale.ScaleY < window.ProcessingDot3Scale.ScaleY);
            }
            finally { pulse.Remove(window); }
            // WPF applies Remove on the next timing tick.
            for (var tick = 0; tick < 50 && window.ProcessingDot3Scale.HasAnimatedProperties; tick++)
                await Task.Delay(20);
            Assert.Equal(1, window.ProcessingDot3Scale.ScaleY);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Switching_pages_and_reversing_a_switch_respect_motion_preferences(bool reduced) =>
        dispatcher.RunAsync(async () =>
        {
            await using var fixture = new WindowFixture(initialReducedMotion: reduced);
            await fixture.ReadyAsync();
            var panel = new SettingsWindow(fixture.Window, fixture.Settings)
            {
                ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -20000, Top = -20000
            };
            try
            {
                panel.Show();
                panel.UpdateLayout();
                var tabs = panel.SettingsTabs;
                var page = Assert.IsType<ContentPresenter>(tabs.Template.FindName("PART_SelectedContentHost", tabs));
                tabs.SelectedItem = panel.AppearanceTab;
                tabs.SelectedItem = panel.GeneralTab;
                panel.UpdateLayout();
                Assert.Equal(!reduced, page.HasAnimatedProperties);

                // Use a staged option. Saving a preference would reload real Windows motion settings.
                panel.ActivationEditor.Visibility = Visibility.Visible;
                panel.MouseButtonsPanel.Visibility = Visibility.Visible;
                panel.UpdateLayout();
                var toggle = panel.Mouse4Check;
                var thumb = Assert.IsAssignableFrom<FrameworkElement>(toggle.Template.FindName("Thumb", toggle));
                var initial = toggle.IsChecked;
                toggle.IsChecked = !initial;
                panel.UpdateLayout();
                Assert.Equal(!reduced, thumb.RenderTransform.HasAnimatedProperties);
                toggle.IsChecked = initial;
                await Task.Delay(300);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.Equal(1, page.Opacity);
                Assert.True(page.RenderTransform.Value.IsIdentity);
                Assert.True(thumb.RenderTransform.Value.IsIdentity);
                Assert.Equal(initial == true ? HorizontalAlignment.Right : HorizontalAlignment.Left, thumb.HorizontalAlignment);

                tabs.SelectedItem = panel.HistoryTab;
                panel.Hide();
                Assert.False(page.HasAnimatedProperties);
                Assert.True(page.RenderTransform.Value.IsIdentity);
            }
            finally { panel.CloseForExit(); }
        });
}
