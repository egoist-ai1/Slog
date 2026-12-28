using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Egoist.Voice.Controls;
using CheckBox = System.Windows.Controls.CheckBox;

namespace Egoist.Voice;

public partial class SettingsWindow
{
    private readonly HashSet<TranslateTransform> _switchSlides = [];
    private ContentPresenter? _pagePresenter;

    private bool CanAnimateSettings => _active && IsVisible && !DiagnosticPreview && !_mainWindow.ReducedMotion;

    // Only the presenter moves. Navigation, focus, layout and scroll offsets stay in place.
    private void AnimatePage(int previousIndex)
    {
        if (!CanAnimateSettings || previousIndex < 0 ||
            SettingsTabs.Template.FindName("PART_SelectedContentHost", SettingsTabs) is not ContentPresenter host)
            return;

        _pagePresenter = host;
        var shift = new TranslateTransform();
        host.RenderTransform = shift;
        var offset = SettingsTabs.SelectedIndex > previousIndex ? 6 : -6;
        shift.BeginAnimation(TranslateTransform.YProperty, Transition(offset, 0));
        host.BeginAnimation(OpacityProperty, Transition(0.76, 1));
    }

    private void Switch_OnChanged(object sender, RoutedEventArgs e)
    {
        if (_loading || !CanAnimateSettings || e.OriginalSource is not CheckBox { IsVisible: true } toggle ||
            toggle.Template.FindName("Thumb", toggle) is not FrameworkElement thumb ||
            VisualTreeHelper.GetParent(thumb) is not Border track)
            return;

        // The template owns the final alignment, including when animation is off.
        // Compensate for the layout change using the current offset on rapid reversals.
        var distance = track.ActualWidth - track.BorderThickness.Left - track.BorderThickness.Right
            - thumb.ActualWidth - thumb.Margin.Left - thumb.Margin.Right;
        if (distance <= 0) return;

        if (thumb.RenderTransform is not TranslateTransform shift)
        {
            shift = new TranslateTransform();
            thumb.RenderTransform = shift;
        }
        _switchSlides.Add(shift);
        var start = shift.X + (toggle.IsChecked == true ? -distance : distance);
        shift.BeginAnimation(TranslateTransform.XProperty, Transition(start, 0));
    }

    private DoubleAnimation Transition(double from, double to)
    {
        var animation = new DoubleAnimation(from, to, Motion.Content)
        {
            EasingFunction = Motion.EaseOut(),
            FillBehavior = FillBehavior.Stop
        };
        Timeline.SetDesiredFrameRate(animation, _mainWindow.MotionFrameRate);
        return animation;
    }

    private void StopSettingsMotion()
    {
        if (_pagePresenter is { } host)
        {
            host.BeginAnimation(OpacityProperty, null);
            host.RenderTransform = Transform.Identity;
            _pagePresenter = null;
        }
        foreach (var shift in _switchSlides)
            shift.BeginAnimation(TranslateTransform.XProperty, null);
        _switchSlides.Clear();
    }
}
