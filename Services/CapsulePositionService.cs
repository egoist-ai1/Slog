using System.IO;
using System.Text.Json;

namespace Egoist.Voice.Services;

/// <summary>
/// A saved capsule position. <see cref="WindowWidth"/> was added when the window stopped resizing
/// itself and grew to hold the widest state plus a shadow gutter; a file written before that has
/// zero here, which is what lets the old coordinate be re-centred instead of shifting the capsule
/// sideways on first launch after an update.
/// </summary>
internal sealed record CapsulePosition(double Left, double Top, double WindowWidth = 0, CapsuleAnchor? Anchor = null);

// Координаты относительно свободного пути окна внутри одного рабочего стола.
// Сохраняем доли между переносами, чтобы округления при смене DPI не накапливались.
internal readonly record struct CapsuleAnchor(double X, double Y)
{
    internal static CapsuleAnchor From(System.Drawing.Rectangle work, System.Drawing.Rectangle window) =>
        new(Math.Clamp((window.Left - work.Left) / (double)Math.Max(1, work.Width - window.Width), 0, 1),
            Math.Clamp((window.Top - work.Top) / (double)Math.Max(1, work.Height - window.Height), 0, 1));

    internal static System.Drawing.Point Place(System.Drawing.Rectangle work, System.Drawing.Size size,
        CapsuleAnchor? manual, double scale)
    {
        int dx = Math.Max(0, work.Width - size.Width), dy = Math.Max(0, work.Height - size.Height);
        return new(work.Left + (int)Math.Round(dx * (manual?.X ?? 0.5)),
            work.Top + (int)Math.Round(manual is { } anchor ? dy * anchor.Y : Math.Max(0, dy - 20 * scale)));
    }
}

internal sealed class CapsulePositionService
{
    private readonly string _settingsPath = Path.Combine(
        Egoist.Voice.Core.VoiceRuntimeProfile.DataRoot,
        "settings.json");

    internal CapsulePosition? Load()
    {
        try
        {
            if (!File.Exists(_settingsPath))
            {
                return null;
            }

            return JsonSerializer.Deserialize<CapsulePosition>(File.ReadAllText(_settingsPath));
        }
        catch (Exception exception)
        {
            AppLog.Write("Could not load capsule position", exception);
            return null;
        }
    }

    internal void Save(double left, double top, double windowWidth, CapsuleAnchor? anchor)
    {
        try
        {
            var directory = Path.GetDirectoryName(_settingsPath)!;
            Directory.CreateDirectory(directory);
            var temporaryPath = _settingsPath + ".tmp";
            File.WriteAllText(
                temporaryPath,
                JsonSerializer.Serialize(new CapsulePosition(left, top, windowWidth, anchor)));
            File.Move(temporaryPath, _settingsPath, overwrite: true);
        }
        catch (Exception exception)
        {
            AppLog.Write("Could not save capsule position", exception);
        }
    }

    /// <summary>
    /// Keeps the visual centre of the capsule where the user put it when the window size changes
    /// between versions. Without this the capsule silently jumps by half the size difference.
    /// </summary>
    internal static CapsulePosition Recentre(CapsulePosition saved, double currentWindowWidth, double legacyWindowWidth)
    {
        var previousWidth = saved.WindowWidth > 0 ? saved.WindowWidth : legacyWindowWidth;
        if (Math.Abs(previousWidth - currentWindowWidth) < 0.5)
        {
            return saved with { WindowWidth = currentWindowWidth };
        }

        return new CapsulePosition(
            saved.Left - ((currentWindowWidth - previousWidth) / 2),
            saved.Top,
            currentWindowWidth, saved.Anchor);
    }

    internal static CapsulePosition Clamp(
        CapsulePosition position,
        double width,
        double height,
        double boundsLeft,
        double boundsTop,
        double boundsWidth,
        double boundsHeight)
    {
        var maxLeft = Math.Max(boundsLeft, boundsLeft + boundsWidth - width);
        var maxTop = Math.Max(boundsTop, boundsTop + boundsHeight - height);
        return new CapsulePosition(
            Math.Clamp(position.Left, boundsLeft, maxLeft),
            Math.Clamp(position.Top, boundsTop, maxTop));
    }
}
