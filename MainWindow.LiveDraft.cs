using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using Egoist.Voice.Core;
using Egoist.Voice.Services;

namespace Egoist.Voice;

public partial class MainWindow
{
    private static readonly TimeSpan DraftInterval = TimeSpan.FromMilliseconds(280);
    private static readonly SemaphoreSlim DraftTargetInspection = new(1);

    private async Task ShowLiveDraftAsync(TakeContext take, AudioCaptureService capture,
        RussianSpeechQualityService recognition)
    {
        long offset = 0;
        try
        {
            // Автоматизация только проверяет цель. Черновик никогда не меняет чужое поле.
            if (!await CanShowDraftAsync(take) || !IsDraftCurrent(take))
                return;
            while (IsDraftCurrent(take))
            {
                await Task.Delay(DraftInterval, take.Token);
                if (!IsDraftCurrent(take)) return;
                var draft = await Task.Run(async () =>
                {
                    var samples = capture.ReadLiveWindow(take.PressTimestamp, ref offset);
                    return samples is null ? null :
                        await recognition.TryPreviewAsync(samples, take.Token).ConfigureAwait(false);
                }, take.Token);
                if (!IsDraftCurrent(take) || string.IsNullOrWhiteSpace(draft)) continue;
                var words = draft.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                var caption = string.Join(" ", words.TakeLast(6));
                if (caption == LiveDraftText.Text) continue;
                if (LiveDraftText.Visibility != Visibility.Visible)
                    AppLog.Write($"First draft displayed: pressMs={Stopwatch.GetElapsedTime(take.PressTimestamp).TotalMilliseconds:F0}");
                LiveDraftText.Text = caption;
                LiveDraftText.Visibility = Visibility.Visible;
                Waveform.Visibility = Visibility.Hidden;
                RefreshCapsuleAnimationEligibility();
            }
        }
        catch (OperationCanceledException) when (take.IsCancellationRequested) { }
        catch (Exception)
        {
            AppLog.Write("Live draft stopped");
        }
        finally
        {
            if (OwnsCapsule(take) && _lastVisualStateKind == CapsuleVisualStateKind.Listening)
            {
                LiveDraftText.Text = string.Empty;
                LiveDraftText.Visibility = Visibility.Collapsed;
                Waveform.Visibility = Visibility.Visible;
                RefreshCapsuleAnimationEligibility();
            }
        }
    }

    private bool IsDraftCurrent(TakeContext take) =>
        OwnsCapsule(take) && take.IsHeld && !take.IsCancellationRequested &&
        _currentTextSettings.ShowLiveDraft && NativeMethods.GetForegroundWindow() == take.TargetWindow;

    private static async Task<bool> CanShowDraftAsync(TakeContext take)
    {
        if (!DraftTargetInspection.Wait(0)) return false;
        // Одна проверка за раз. Проблемный провайдер UIA не задерживает диктовку или выход.
        var inspection = Task.Run(() =>
        {
            try { return CanShowDraft(take.TargetWindow); }
            catch (Exception) { return false; }
            finally { DraftTargetInspection.Release(); }
        });
        try { return await inspection.WaitAsync(TimeSpan.FromMilliseconds(250), take.Token); }
        catch (TimeoutException) { return false; }
    }

    private static bool CanShowDraft(nint window)
    {
        if (window == 0 || NativeMethods.GetForegroundWindow() != window ||
            PasteTargetPolicy.ResolveForWindow(window).IsSensitive)
            return false;
        var focused = AutomationElement.FocusedElement;
        var thread = GameForegroundPolicy.GetWindowThreadProcessId(window, out var process);
        return thread != 0 && focused is not null &&
               focused.GetCurrentPropertyValue(AutomationElement.ProcessIdProperty, true) is int owner &&
               owner == process &&
               focused.GetCurrentPropertyValue(AutomationElement.IsPasswordProperty, true) is false;
    }
}
