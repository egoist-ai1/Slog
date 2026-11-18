using System.Diagnostics;
using Egoist.Voice.Core;
using Egoist.Voice.Services;

namespace Egoist.Voice;

public partial class MainWindow
{
    private static readonly TimeSpan DraftInterval = TimeSpan.FromMilliseconds(280);
    private static readonly SemaphoreSlim AutomationOperation = new(1);
    private static readonly TimeSpan AutomationBudget = TimeSpan.FromMilliseconds(220);

    private async Task ShowLiveDraftAsync(TakeContext take, AudioCaptureService capture,
        RussianSpeechQualityService recognition)
    {
        long offset = 0;
        var words = new LiveDictationText();
        var first = true;
        var lastText = string.Empty;
        try
        {
            var probe = await take.LiveFieldProbeTask!;
            take.LiveEdit = probe.Session;
            if (take.LiveEdit is not { } edit || !IsDraftCurrent(take))
                return;
            var initialPoll = true;
            while (IsDraftCurrent(take))
            {
                if (!initialPoll) await Task.Delay(DraftInterval, take.Token);
                initialPoll = false;
                if (!IsDraftCurrent(take)) return;
                if (take.LiveTarget is null && !TextInsertionService.CanSendLiveText) continue;
                var (draft, windowStart) = await Task.Run(async () =>
                {
                    var samples = capture.ReadLiveWindow(take.PressTimestamp, ref offset, out var start);
                    return (samples is null ? null :
                        await recognition.TryPreviewAsync(samples, take.Token).ConfigureAwait(false), start);
                }, take.Token);
                if (!IsDraftCurrent(take) || string.IsNullOrWhiteSpace(draft)) continue;
                var text = words.Update(draft, windowStart);
                if (text.Length == 0 || text == lastText) continue;
                if (!await RunLiveEditAsync(take, token => edit.Update(text, cancellationToken: token), take.Token))
                    return;
                lastText = text;
                if (first)
                {
                    first = false;
                    AppLog.Write($"First live text: pressMs={Stopwatch.GetElapsedTime(take.PressTimestamp).TotalMilliseconds:F0}");
                }
            }
        }
        catch (OperationCanceledException) when (take.IsCancellationRequested) { }
        catch (Exception)
        {
            AppLog.Write("Live draft stopped");
        }
    }

    private async Task<DictationDeliveryResult> FinishLiveDeliveryAsync(
        TakeContext take, string text, CancellationToken token)
    {
        if (take.PreviewTask is { } preview)
            await preview.WaitAsync(token);
        var pending = take.LiveFieldProbeTask;
        var probe = pending is not null ? await pending.WaitAsync(token) : default;
        if (probe.IsSensitive) return new(DictationDeliveryStatus.SuppressedForSensitiveTarget);
        take.LiveEdit ??= probe.Session;
        token.ThrowIfCancellationRequested();

        if (take.LiveEdit is { } edit && !edit.CloseIfUnwritten())
        {
            if (await RunLiveEditAsync(take, operationToken => edit.Update(text, final: true, operationToken), token))
                return new(DictationDeliveryStatus.Inserted);
            if (probe.Identity is { } writtenField &&
                await RunAutomationAsync(_ => writtenField.CheckFocus(), token) == LiveFieldFocus.Sensitive)
                return new(DictationDeliveryStatus.SuppressedForSensitiveTarget);
            return await _delivery.CopyAfterLiveConflictAsync(text, take.TargetWindow, token);
        }

        if (pending is not null)
        {
            var focus = probe.Identity is { } field
                ? await RunAutomationAsync(_ => field.CheckFocus(), token)
                : LiveFieldFocus.Unknown;
            if (focus == LiveFieldFocus.Sensitive) return new(DictationDeliveryStatus.SuppressedForSensitiveTarget);
            if (focus == LiveFieldFocus.Changed || take.LiveTarget?.HasFocus() == false ||
                _interactionHooks.CaptureForegroundTarget() != take.TargetWindow)
                return await _delivery.CopyAfterLiveConflictAsync(text, take.TargetWindow, token);
        }
        // Без отправленного черновика штатная вставка работает и без текстового провайдера.
        return await _delivery.DeliverAsync(text, take.TargetWindow, token);
    }

    private static Task DiscardLiveEditAsync(TakeContext take) =>
        take.PreviewTask is null ? Task.CompletedTask : take.LiveRollbackTask ??= RollBackLiveEditAsync(take);

    private static async Task RollBackLiveEditAsync(TakeContext take)
    {
        if (take.PreviewTask is { } preview) await preview;
        if (take.LiveEdit is { IsCommitted: false, HasEdited: true } edit)
        {
            try
            {
                await RunLiveEditAsync(take, token =>
                {
                    edit.RollBack(token);
                    return true;
                }, CancellationToken.None);
            }
            catch (Exception) { AppLog.Write("Live field rollback stopped"); }
        }
    }

    private bool IsDraftCurrent(TakeContext take) =>
        OwnsCapsule(take) && take.IsHeld && !take.IsCancellationRequested &&
        _currentTextSettings.ShowLiveDraft && NativeMethods.GetForegroundWindow() == take.TargetWindow;

    private static async Task<LiveFieldProbe> ProbeLiveFieldAsync(TakeContext take)
    {
        var inputVersion = CancelKeyWatcher.LiveInputVersion;
        try
        {
            return take.LiveTarget is { } native
                ? new(await Task.Run(native.Open, take.Token), IsSensitive: false)
                : await RunAutomationAsync(token => AutomationLiveEditTarget.OpenForGesture(take.TargetWindow, token,
                        () => CancelKeyWatcher.LiveInputVersion == inputVersion), take.Token,
                    TimeSpan.FromMilliseconds(550));
        }
        catch (OperationCanceledException) when (take.IsCancellationRequested) { return default; }
        catch (Exception) { return default; }
    }

    private static Task<bool> RunLiveEditAsync(TakeContext take, Func<CancellationToken, bool> action, CancellationToken token) =>
        take.LiveTarget is null
            ? RunAutomationAsync(action, token)
            : Task.Run(() => action(token), token);

    private static async Task<T> RunAutomationAsync<T>(Func<CancellationToken, T> action, CancellationToken token,
        TimeSpan? budget = null)
        where T : struct
    {
        if (token.IsCancellationRequested || !AutomationOperation.Wait(0)) return default;
        using var cutoff = CancellationTokenSource.CreateLinkedTokenSource(token);
        cutoff.CancelAfter(budget ?? AutomationBudget);
        var operationToken = cutoff.Token;
        // Один провайдер за раз. Запоздалый вызов проверяет токен перед изменением поля.
        // Слот освобождается самим вызовом, даже если ожидание уже завершилось.
        var operation = Task.Run(() =>
        {
            try { return action(operationToken); }
            catch (Exception) { return default; }
            finally { AutomationOperation.Release(); }
        });
        try { return await operation.WaitAsync(operationToken); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return default; }
    }
}
