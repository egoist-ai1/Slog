using System.Windows;

namespace Egoist.Voice;

public partial class SettingsWindow
{
    private ResourceDictionary? _layout;
    private bool _compactLayout;

    internal static bool NeedsCompactLayout(double width, double height) => width < 960 || height < 730;

    // Update inherited resource references once at the breakpoint. Text and hit testing
    // keep their native DPI instead of scaling an image of the whole window.
    private void Layout_OnSizeChanged(object sender, SizeChangedEventArgs args)
        => ApplyLayout(args.NewSize.Width, args.NewSize.Height);

    private void ApplyLayout(double width, double height)
    {
        var compact = NeedsCompactLayout(width, height);
        if (_layout is not null && _compactLayout == compact) return;
        _compactLayout = compact;

        // Publish all density changes in a single resource invalidation.
        var layout = new ResourceDictionary
        {
            ["LayoutRail"] = compact ? new GridLength(180) : new GridLength(216),
            ["LayoutRailSpan"] = compact ? 180d : 216d,
            ["LayoutTop"] = compact ? new GridLength(48) : new GridLength(68),
            ["LayoutHeading"] = compact ? 24d : 30d,
            ["LayoutTitle"] = compact ? 15d : 17d,
            ["LayoutProminent"] = compact ? 18d : 24d,
            ["LayoutSide"] = compact ? new Thickness(16,0,12,0) : new Thickness(32,0,28,0),
            ["LayoutPad"] = compact ? new Thickness(16,8,16,8) : new Thickness(20,16,20,16),
            ["LayoutGap"] = compact ? new Thickness(0,0,0,8) : new Thickness(0,0,0,12),
            ["LayoutSwitch"] = compact ? 30d : 36d,
            ["LayoutReadinessPad"] = compact ? new Thickness(16,4,16,4) : new Thickness(20,8,20,8),
            ["LayoutReadinessTitle"] = new GridLength(compact ? 132 : 164),
            ["LayoutRowPad"] = compact ? new Thickness(0,4,0,4) : new Thickness(0,8,0,8),
            ["LayoutSpace"] = compact ? new Thickness(0,4,0,0) : new Thickness(0,8,0,0),
            ["LayoutButtonPad"] = compact ? new Thickness(10,4,10,4) : new Thickness(16,8,16,8),
            ["LayoutCompactButtonPad"] = compact ? new Thickness(8,4,8,4) : new Thickness(12,6,12,6),
            ["LayoutButtonH"] = compact ? 32d : 36d,
            ["LayoutSmallH"] = compact ? 28d : 32d,
            ["LayoutCompactHint"] = compact ? Visibility.Collapsed : Visibility.Visible,
            ["LayoutEditorMin"] = compact ? 361d : 428d,
            ["LayoutLaunchPad"] = compact ? new Thickness(16,12,16,12) : new Thickness(20,24,20,24),
        };
        var dictionaries = Resources.MergedDictionaries;
        if (_layout is null) dictionaries.Add(layout);
        else dictionaries[dictionaries.IndexOf(_layout)] = layout;
        _layout = layout;
    }
}
