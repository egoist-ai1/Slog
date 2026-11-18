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
        var words = new LiveDictationText();
        var first = true;
        var lastCaption = string.Empty;
        try
        {
            if (take.LiveTarget is { } target)
                take.LiveEdit = await Task.Run(target.Open, take.Token);
            if ((take.LiveEdit is null && !await CanShowDraftAsync(take)) || !IsDraftCurrent(take))
                return;
            while (IsDraftCurrent(take))
            {
                await Task.Delay(DraftInterval, take.Token);
                if (!IsDraftCurrent(take)) return;
                var (draft, windowStart) = await Task.Run(async () =>
                {
                    var samples = capture.ReadLiveWindow(take.PressTimestamp, ref offset, out var start);
                    return (samples is null ? null :
                        await recognition.TryPreviewAsync(samples, take.Token).ConfigureAwait(false), start);
                }, take.Token);
                if (!IsDraftCurrent(take) || string.IsNullOrWhiteSpace(draft)) continue;
                var text = words.Update(draft, windowStart);
                if (text.Length == 0 || text == lastCaption) continue;
                var inField = take.LiveEdit is { } live &&
                    await Task.Run(() => live.Update(text), take.Token);
                if (!IsDraftCurrent(take)) return;
                lastCaption = text;
                if (!inField)
                {
                    LiveDraftText.Text = draft;
                    LiveDraftText.Visibility = Visibility.Visible;
                    Waveform.Margin = new Thickness(0, 14, 0, 0);
                }
                if (first)
                {
                    first = false;
                    AppLog.Write($"First live text: field={inField} pressMs={Stopwatch.GetElapsedTime(take.PressTimestamp).TotalMilliseconds:F0}");
                }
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
                ClearLiveCaption();
            }
        }
    }

    private void ClearLiveCaption()
    {
        LiveDraftText.Text = string.Empty;
        LiveDraftText.Visibility = Visibility.Collapsed;
        Waveform.Margin = new Thickness(0);
    }

    private async Task<DictationDeliveryResult> FinishLiveDeliveryAsync(
        TakeContext take, string text, CancellationToken token)
    {
        if (take.LiveTarget is not null && take.PreviewTask is { } preview)
            await preview.WaitAsync(token);
        if (take.LiveEdit is not { } edit)
            return await _delivery.DeliverAsync(text, take.TargetWindow, token);
        token.ThrowIfCancellationRequested();
        if (await Task.Run(() => edit.Update(text, final: true), token))
            return new(DictationDeliveryStatus.Inserted);
        // Старый вариант вставки мог бы вернуть фокус и повторить запись целиком.
        return await _delivery.CopyAfterLiveConflictAsync(text, take.TargetWindow, token);
    }

    private static Task DiscardLiveEditAsync(TakeContext take) =>
        take.LiveTarget is null ? Task.CompletedTask : take.LiveRollbackTask ??= RollBackLiveEditAsync(take);

    private static async Task RollBackLiveEditAsync(TakeContext take)
    {
        if (take.PreviewTask is { } preview) await preview;
        if (take.LiveEdit is { IsCommitted: false, HasEdited: true } edit)
        {
            try { await Task.Run(edit.RollBack); }
            catch (Exception) { AppLog.Write("Live field rollback stopped"); }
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
