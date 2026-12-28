using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Egoist.Voice.Controls;
using Egoist.Voice.Core;
using Egoist.Voice.Services;

namespace Egoist.Voice.Tests;

[Collection("Actual capture window")]
public sealed class CapsulePresentationTests(CaptureWindowDispatcher dispatcher)
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    [Theory]
    [InlineData(1)]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(2)]
    public Task English_take_keeps_a_readable_status_and_cancel_target_without_a_window(double scale) =>
        dispatcher.RunAsync(async () =>
        {
            await using var f = new WindowFixture(paused: true);
            var w = f.Window;
            var surface = (FrameworkElement)w.Content;
            VisualTreeHelper.SetRootDpi(surface, new DpiScale(scale, scale));
            SetField(w, "_currentTextSettings", DictationSettings.Default with { TranslateToEnglish = true });

            Layout(w, new(CapsuleVisualStateKind.Listening, CanCancel: true));
            Assert.Equal(128, w.CapsuleWidthTarget);
            Assert.Equal(Visibility.Visible, w.TranslationLanguage.Visibility);
            Assert.Equal(Visibility.Collapsed, w.MicIcon.Visibility);
            Assert.Null(w.FindName("LiveDraft"));
            Assert.Null(w.CurrentVisualLabel);
            Assert.Contains("английский", AutomationProperties.GetName(w.CapsuleShell));
            var cancel = w.CloseButton.TranslatePoint(new Point(0, 0), surface);

            foreach (var label in new[] { "Распознаю", "Перевожу", "Перевожу" })
            {
                Layout(w, new(CapsuleVisualStateKind.Recognizing, label, CanCancel: true));
                Assert.Equal(Visibility.Visible, w.CloseButton.Visibility);
                Assert.False(w.CloseButton.Focusable);
                Assert.Equal(Visibility.Visible, w.TranslationLanguage.Visibility);
                Assert.Equal(Visibility.Visible, w.ProcessingDots.Visibility);
                Assert.True(w.StatusContent.ActualWidth <= w.CenterContent.ActualWidth + 0.01);
                Assert.True(w.StatusContent.ActualHeight <= w.CenterContent.ActualHeight + 0.01);
                Assert.Equal(cancel, w.CloseButton.TranslatePoint(new Point(0, 0), surface));
            }
            Assert.Equal("Перевожу", w.StateLabel.Text);
            Assert.Equal("Перевожу на английский", AutomationProperties.GetName(w.CapsuleShell));

            Layout(w, new(CapsuleVisualStateKind.Success, "Вставлено"));
            Assert.Equal(Visibility.Collapsed, w.TranslationLanguage.Visibility);
            Assert.Equal(Visibility.Collapsed, w.CloseButton.Visibility);
            Assert.Equal(Visibility.Visible, w.CheckIcon.Visibility);
            Assert.False(w.IsVisible);
            Assert.False(w.ShowActivated);
            Assert.Equal(0, new WindowInteropHelper(w).Handle);
            Assert.Equal(0, f.ForegroundReads);
            Assert.Equal(0, f.Capture.StartCount);
        });

    [Fact]
    public Task Ordinary_dictation_retains_meter_width_when_the_timer_appears() =>
        dispatcher.RunAsync(async () =>
        {
            await using var f = new WindowFixture(paused: true);
            var w = f.Window;
            Call(w, "SetArmingState");
            Assert.Equal(Visibility.Visible, w.CloseButton.Visibility);
            Call(w, "PrepareListeningPreview");
            Arrange(w);
            var initialWidth = w.Waveform.ActualWidth;
            Assert.Equal(CapsuleWaveformProfile.PreferredWidth, initialWidth);
            Assert.Equal(Visibility.Collapsed, w.TranslationLanguage.Visibility);
            Assert.Equal(Visibility.Collapsed, w.RecordingTimerText.Visibility);
            SetField(w, "_recordingStartedUtc", DateTime.UtcNow.AddMinutes(-15));
            Call(w, "AnimateWaveformFrame", 1d / 60);
            Arrange(w);
            Assert.Equal(172, w.CapsuleWidthTarget);
            Assert.Equal(initialWidth, w.Waveform.ActualWidth);
            Assert.Equal(Visibility.Visible, w.RecordingTimerText.Visibility);
            Layout(w, new(CapsuleVisualStateKind.Recognizing, "Распознаю", CanCancel: true));
            Assert.Equal(76, w.CapsuleWidthTarget);
            Assert.Equal(Visibility.Collapsed, w.RecordingTimerText.Visibility);
            Assert.Equal(Visibility.Visible, w.CloseButton.Visibility);
            Assert.Equal(Visibility.Collapsed, w.StateGlyph.Visibility);
            Assert.Equal(0, new WindowInteropHelper(w).Handle);
        });

    [Fact]
    public Task Interrupted_width_uses_the_current_frame_and_never_overshoots() =>
        dispatcher.RunAsync(() =>
        {
            var expanding = MainWindow.CreateCapsuleWidthAnimation(76, 128).CreateClock();
            double Sample(AnimationClock clock, int milliseconds)
            {
                clock.Controller!.SeekAlignedToLastTick(TimeSpan.FromMilliseconds(milliseconds), TimeSeekOrigin.BeginTime);
                return (double)clock.GetCurrentValue(76d, 76d);
            }

            var middle = Sample(expanding, 45);
            Assert.InRange(middle, 77, 127);
            var interrupted = MainWindow.CreateCapsuleWidthAnimation(middle, 76).CreateClock();
            Assert.Equal(middle, Sample(interrupted, 0), 5);
            Assert.Equal(middle, Sample(interrupted, Motion.ContentMs), 5);
            var previous = middle;
            for (var ms = 1; ms <= Motion.DiscMs; ms++)
            {
                var width = Sample(interrupted, Motion.ContentMs + ms);
                Assert.InRange(width, 76, previous);
                previous = width;
                Assert.InRange(Sample(expanding, ms), 76, 128);
            }
            Assert.Equal(76, previous, 5);
            Assert.Equal(128, Sample(expanding, Motion.DiscMs), 5);
            return Task.CompletedTask;
        });

    [Fact]
    public Task Reduced_motion_clears_pending_width_and_finishes_without_translation_or_scaling() =>
        dispatcher.RunAsync(async () =>
        {
            await using var f = new WindowFixture(paused: true, initialReducedMotion: true);
            var w = f.Window;
            Layout(w, new(CapsuleVisualStateKind.Listening, CanCancel: true));
            w.CapsuleBody.BeginAnimation(FrameworkElement.WidthProperty,
                MainWindow.CreateCapsuleWidthAnimation(128, 76));
            Call(w, "ApplyReducedMotionImmediately");
            Assert.False(w.CapsuleBody.HasAnimatedProperties);
            Assert.Equal(w.CapsuleWidthTarget, w.CapsuleWidth);
            Assert.Equal(1, w.ShellScale.ScaleX);
            Assert.Equal(0, w.ShellTranslate.Y);
            Assert.Equal(1, w.CapsuleShell.Opacity);
            Assert.Equal(1, w.ProcessingDot1Scale.ScaleY);
            foreach (var key in new[] { "EnterReducedStoryboard", "ExitReducedStoryboard" })
            {
                var animation = Assert.Single(((Storyboard)w.Resources[key]).Children);
                Assert.Equal(TimeSpan.Zero, animation.Duration.TimeSpan);
            }
        });

    [Fact]
    public void Meter_has_a_gradual_attack_without_losing_the_first_syllable()
    {
        var level = CapsuleWaveformProfile.SmoothLevel(0, 1, 1d / 60);
        Assert.InRange(level, 0.45, 0.6);
        for (var frame = 1; frame < 4; frame++)
            level = CapsuleWaveformProfile.SmoothLevel(level, 1, 1d / 60);
        Assert.InRange(level, 0.94, 1);
    }

    private static void Layout(MainWindow w, CapsuleVisualState state)
    {
        Call(w, "ApplyVisualStateLayout", state);
        Arrange(w);
    }

    private static void Arrange(MainWindow w)
    {
        var surface = (FrameworkElement)w.Content;
        var size = new Size(w.Width, w.Height);
        surface.Measure(size);
        surface.Arrange(new Rect(size));
        surface.UpdateLayout();
    }

    private static void Call(MainWindow w, string name, params object[] args) =>
        typeof(MainWindow).GetMethod(name, Private)!.Invoke(w, args);

    private static void SetField(MainWindow w, string name, object value) =>
        typeof(MainWindow).GetField(name, Private)!.SetValue(w, value);
}
