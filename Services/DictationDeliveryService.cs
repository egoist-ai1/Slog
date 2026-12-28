using System.Diagnostics;

namespace Egoist.Voice.Services;

internal enum ManualPasteCause { Copied, FocusChanged, UserInput, ReadOnly, FieldLimit, CheckResult }

public enum DictationDeliveryStatus
{
    Inserted,
    ClipboardFallback,
    ClipboardFailed,

    /// <summary>The target refuses injection by policy — a password manager or a secure prompt.</summary>
    SuppressedForSensitiveTarget,
    UnverifiedTarget
}

public sealed record DictationDeliveryResult(
    DictationDeliveryStatus Status,
    string? Error = null,
    /// <summary>
    /// Whether a restore was queued — not whether it succeeded. The restore is deliberately
    /// detached so it cannot add its settle delay to every dictation, so by the time this result
    /// is returned the outcome is genuinely unknown. Whether the clipboard was actually put back
    /// is decided later, and recorded in the log.
    /// </summary>
    bool ClipboardRestoreScheduled = false)
{
    // Только отказ проверки до первой попытки отправки. Ошибка SendInput
    // не даёт права повторять вставку, даже если подтверждение затем сорвалось.
    internal bool MayReconfirm { get; init; }
    internal bool MayHaveWritten { get; init; }
    internal ManualPasteCause ManualCause { get; init; }
}

public sealed class DictationDeliveryService(
    IClipboardService clipboard,
    ITextInsertionService textInsertion)
{
    /// <summary>
    /// Restoring the previous clipboard contents. On by default: silently keeping whatever the user
    /// last copied is the behaviour every competitor converged on, and losing it is the complaint
    /// they all still get.
    /// </summary>
    public bool RestoreClipboard { get; set; } = true;
    internal Func<uint?> ReadInputTick { get; init; } = NativeMethods.LastInputTick;

    /// <summary>
    /// Во время записи заранее снимает буфер обмена в фоне, чтобы тяжёлые форматы (Bitmap)
    /// не тормозили вставку после отпускания кнопки.
    /// </summary>
    public Task PrepareClipboardSnapshotAsync(CancellationToken cancellationToken)
    {
        if (!RestoreClipboard || clipboard is not IRestorableClipboardService restorable)
            return Task.CompletedTask;
        lock (_pendingRestoreGate)
        {
            if (_pendingOriginalSnapshot is { Data: not null })
                return Task.CompletedTask;
        }
        return restorable.PreCaptureSnapshotAsync(cancellationToken);
    }

    public void ClearPreparedClipboardSnapshot()
    {
        if (clipboard is IRestorableClipboardService restorable)
            restorable.ClearPreCapturedSnapshot();
    }

    // Если новая диктовка стартует, пока отложенное восстановление предыдущей ещё не сработало,
    // наследуем исходный снимок пользователя вместо снимка собственной прошлой диктовки.
    private readonly object _pendingRestoreGate = new();
    private ClipboardSnapshot? _pendingOriginalSnapshot;
    private Task<bool>? _restoreInProgress;
    private long _restoreGeneration;

    /// <summary>
    /// Inserts one phrase of a live dictation without disturbing the clipboard afterwards.
    /// </summary>
    /// <remarks>
    /// Restoring between phrases would mean a snapshot-write-restore cycle several times a
    /// sentence, each with its own settle delay — the clipboard would spend the whole dictation in
    /// flux and the user would lose whatever they had copied anyway. The clipboard is put back once,
    /// at the end, by <see cref="RestoreAfterLiveDictationAsync"/>.
    /// </remarks>
    public async Task<DictationDeliveryResult> DeliverPhraseAsync(
        string text,
        nint targetWindow,
        CancellationToken cancellationToken)
    {
        var target = PasteTargetPolicy.ResolveForWindow(targetWindow);
        if (target.IsSensitive || NativeLiveEditTarget.IsPasswordField(targetWindow))
        {
            AppLog.Write($"Live phrase suppressed for sensitive target: {target.ProcessName}");
            return new DictationDeliveryResult(
                DictationDeliveryStatus.SuppressedForSensitiveTarget,
                target.ProcessName);
        }

        try
        {
            await clipboard.CopyAsync(text, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            AppLog.Write("Live phrase could not reach the clipboard", exception);
            return new DictationDeliveryResult(DictationDeliveryStatus.ClipboardFailed, exception.Message);
        }

        try
        {
            await textInsertion.InsertAsync(text, targetWindow, cancellationToken).ConfigureAwait(false);
            return new DictationDeliveryResult(DictationDeliveryStatus.Inserted);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            AppLog.Write("Live phrase insertion failed", exception);
            return new DictationDeliveryResult(DictationDeliveryStatus.ClipboardFallback, exception.Message)
                { MayHaveWritten = true };
        }
    }

    /// <summary>Puts the clipboard back once a live dictation has finished.</summary>
    public async Task RestoreAfterLiveDictationAsync(ClipboardSnapshot snapshot)
    {
        if (!RestoreClipboard || clipboard is not IRestorableClipboardService restorable)
        {
            return;
        }

        ScheduleRestore(restorable, snapshot);
        await Task.CompletedTask;
    }

    /// <summary>Takes the clipboard snapshot that a live dictation will restore when it ends.</summary>
    public async Task<ClipboardSnapshot> CaptureClipboardAsync(CancellationToken cancellationToken)
    {
        if (!RestoreClipboard || clipboard is not IRestorableClipboardService restorable)
        {
            return ClipboardSnapshot.None;
        }

        try
        {
            // An empty write purely to capture what was there: the snapshot is taken by the same
            // call that overwrites, so there is no window in which another application can slip in.
            return await restorable
                .CopyAsync(string.Empty, captureSnapshot: true, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            AppLog.Write("Could not snapshot the clipboard before live dictation", exception);
            return ClipboardSnapshot.None;
        }
    }

    public Task<DictationDeliveryResult> DeliverAsync(
        string text,
        nint targetWindow,
        CancellationToken cancellationToken) =>
        DeliverCoreAsync(text, targetWindow, null, null, null, cancellationToken);

    internal Task<DictationDeliveryResult> DeliverToFieldAsync(string text, nint targetWindow,
        DictationField initial, Func<bool> stillFocused, CancellationToken token,
        Func<CancellationToken, Task<DictationField>> confirm, Func<bool>? publicationStillSafe = null,
        FieldFocusWatch? pointer = null)
    {
        token.ThrowIfCancellationRequested();
        if (initial.Access == FieldAccess.Sensitive)
            return Task.FromResult(new DictationDeliveryResult(DictationDeliveryStatus.SuppressedForSensitiveTarget));
        if (initial.Access == FieldAccess.Unknown)
            return Task.FromResult(new DictationDeliveryResult(DictationDeliveryStatus.UnverifiedTarget));
        return DeliverCoreAsync(text, targetWindow, initial, stillFocused, confirm, token, publicationStillSafe, pointer);
    }

    private async Task<DictationDeliveryResult> DeliverCoreAsync(string originalText, nint targetWindow,
        DictationField? expected, Func<bool>? stillFocused, Func<CancellationToken, Task<DictationField>>? confirm,
        CancellationToken cancellationToken, Func<bool>? publicationStillSafe = null, FieldFocusWatch? pointer = null)
    {
        var target = PasteTargetPolicy.ResolveForWindow(targetWindow);
        if (target.IsSensitive || NativeLiveEditTarget.IsPasswordField(targetWindow))
        {
            // Not even copied: the point is that this transcript should not travel anywhere near a
            // credential field, and the clipboard is the widest travel route there is.
            AppLog.Write($"Delivery suppressed for sensitive target: {target.ProcessName}");
            return new DictationDeliveryResult(
                DictationDeliveryStatus.SuppressedForSensitiveTarget,
                target.ProcessName);
        }

        var restore = RestoreClipboard;
        var restorable = restore || expected is not null ? clipboard as IRestorableClipboardService : null;
        var snapshot = ClipboardSnapshot.None;
        ClipboardSnapshot? inheritedOriginal = null;
        var text = originalText;
        string? manualReason = expected?.Access == FieldAccess.ReadOnly ? "initial-readonly" : null;
        var preparedFor = default(DictationField);
        DictationDeliveryStatus? blocked = null;
        nint approvedWindow = 0;
        uint? approvedInput = null;
        int? approvedActions = null;
        var retriedTimeout = false;

        async Task<DictationField> ConfirmAsync(CancellationToken checkToken)
        {
            approvedWindow = NativeMethods.GetForegroundWindow();
            approvedActions = pointer?.ActionVersion;
            approvedInput = ReadInputTick();
            try { return await confirm!(checkToken).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                AppLog.Write("Field verification failed");
                return default;
            }
        }

        async Task<DictationField> ConfirmEditorAsync(DictationField origin)
        {
            var started = Stopwatch.GetTimestamp();
            var current = await ConfirmAsync(cancellationToken).ConfigureAwait(false);
            // Только до отправки и только для исходного MSAA-редактора.
            // В ManualAsync после частичной вставки этот путь недоступен.
            if (!retriedTimeout && manualReason is null && current.ProbeTimedOut &&
                origin.AccessibleEditor is not null && origin.Access == FieldAccess.Writable &&
                stillFocused?.Invoke() == true && InputStillSafe())
            {
                retriedTimeout = true;
                current = await ConfirmAsync(cancellationToken).ConfigureAwait(false);
                if (current.Access != FieldAccess.Sensitive && (!stillFocused() || !InputStillSafe()))
                    return default;
            }
            var transientContainer = current.IsTransientContainerFor(origin);
            // У нативного поля под нагрузкой может истечь первый тайм-аут
            // чтения лимита. Повторяем только проверку, никогда саму вставку.
            var missingCapacity = current.Access == FieldAccess.Writable && origin.RuntimeId is null &&
                current.RemainingCharacters == DictationField.CapacityUnavailable && origin.IsSameField(current);
            if ((!transientContainer && !missingCapacity) || manualReason is not null ||
                origin.Access != FieldAccess.Writable || origin.ProviderProcess == 0 ||
                current.ProviderProcess != origin.ProviderProcess || origin.Focus == 0 ||
                current.Focus != origin.Focus || stillFocused?.Invoke() != true)
                return current;

            // Повтор делит с первым запросом один бюджет подтверждения.
            var remaining = FieldProbeLimiter.NormalBudget - Stopwatch.GetElapsedTime(started);
            if (remaining <= TimeSpan.FromMilliseconds(16)) return current;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(remaining);
            try
            {
                for (var attempt = 0; ; attempt++)
                {
                    await Task.Delay(attempt == 0 ? 16 : 32, deadline.Token).ConfigureAwait(false);
                    if (!stillFocused() || !InputStillSafe()) return default;
                    var fresh = await ConfirmAsync(deadline.Token).WaitAsync(deadline.Token).ConfigureAwait(false);
                    if (fresh.Access == FieldAccess.Sensitive) return fresh;
                    if (Stopwatch.GetElapsedTime(started) > FieldProbeLimiter.NormalBudget) return default;
                    if (!transientContainer || attempt != 0 || !fresh.IsTransientContainerFor(origin) ||
                        !current.IsSameField(fresh)) return fresh;
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
            {
                return default;
            }
        }

        async Task<string?> PrepareWriteAsync()
        {
            if (expected is not { } field) return originalText;
            var current = await ConfirmEditorAsync(field).ConfigureAwait(false);
            if (current.Access is FieldAccess.Sensitive or FieldAccess.Unknown)
            {
                blocked = current.Access == FieldAccess.Sensitive
                    ? DictationDeliveryStatus.SuppressedForSensitiveTarget : DictationDeliveryStatus.UnverifiedTarget;
                return null;
            }
            if (current.Access == FieldAccess.ReadOnly) manualReason ??= "readonly";
            else if (!field.IsSameField(current)) manualReason ??= "identity";
            else if (stillFocused?.Invoke() == false)
                manualReason ??= pointer?.InterveningInput == true ? "input" : "focus";
            preparedFor = current;
            text = manualReason is not null ? originalText : current.PrepareText(originalText);
            if (manualReason is null && !current.Accepts(text))
            {
                manualReason = "capacity";
                text = originalText;
            }
            return text;
        }

        bool InputStillSafe()
        {
            var input = ReadInputTick();
            return approvedInput.HasValue && (approvedInput == input || pointer?.IsMovement(input) == true) &&
                   approvedActions == pointer?.ActionVersion;
        }

        bool CanPublish()
        {
            if (publicationStillSafe?.Invoke() != false &&
                approvedWindow != 0 && approvedWindow == NativeMethods.GetForegroundWindow() &&
                preparedFor.Focus == NativeLiveEditTarget.FocusForWindow(approvedWindow) &&
                (preparedFor.RuntimeId is not { Length: > 0 } || InputStillSafe()))
                return true;
            blocked = DictationDeliveryStatus.UnverifiedTarget;
            return false;
        }

        async Task<DictationDeliveryResult> RollbackAsync(FieldAccess access, bool beforeInsert = false)
        {
            var restored = false;
            if (restorable is not null && snapshot.SessionId.Length > 0 && snapshot.IsCurrent)
            {
                // В отсутствие снимка очищаем только собственную помеченную диктовку.
                var original = snapshot.Data is not null ? snapshot : snapshot with { Data = new System.Windows.DataObject() };
                restored = await restorable.TryRestoreAsync(original, CancellationToken.None).ConfigureAwait(false);
                if (!restored)
                    AppLog.Write("Clipboard rollback after a field change was not confirmed");
            }
            return new(access == FieldAccess.Sensitive
                ? DictationDeliveryStatus.SuppressedForSensitiveTarget : DictationDeliveryStatus.UnverifiedTarget)
                { MayReconfirm = beforeInsert && restored && access == FieldAccess.Unknown && pointer is not null };
        }

        async Task<DictationDeliveryResult> ManualAsync(string reason, string? error = null)
        {
            async Task<DictationDeliveryResult> TryManualAsync()
            {
                // Отказ SendInput может означать переход в парольное поле. Повторная запись
                // требует свежей проверки даже при сохранении идентификатора нашей сессии.
                if (confirm is not null)
                {
                    var active = await ConfirmAsync(cancellationToken).ConfigureAwait(false);
                    if (active.Access is FieldAccess.Sensitive or FieldAccess.Unknown)
                        return await RollbackAsync(active.Access).ConfigureAwait(false);
                    preparedFor = active;
                }
                if (!snapshot.IsCurrent) return new(DictationDeliveryStatus.ClipboardFailed);
                if (expected is not null && restorable is ClipboardService && !CanPublish())
                    return await RollbackAsync(FieldAccess.Unknown).ConfigureAwait(false);
                if (text != originalText)
                {
                    var replaced = restorable is ClipboardService native
                        ? await native.TryReplaceCheckedAsync(snapshot, originalText, cancellationToken, CanPublish).ConfigureAwait(false)
                        : restorable is not null &&
                          await restorable.TryReplaceAsync(snapshot, originalText, cancellationToken).ConfigureAwait(false);
                    if (blocked.HasValue) return await RollbackAsync(FieldAccess.Unknown).ConfigureAwait(false);
                    if (!replaced) return new(DictationDeliveryStatus.ClipboardFailed);
                }
                AppLog.Write($"Manual paste: reason={reason} input={pointer?.FirstAction ?? FieldInputAction.None}");
                return new(DictationDeliveryStatus.ClipboardFallback, error)
                {
                    ManualCause = reason switch
                    {
                        "input" => ManualPasteCause.UserInput,
                        "focus" or "identity" or "final-focus" or "final-identity" => ManualPasteCause.FocusChanged,
                        "initial-readonly" or "readonly" or "final-readonly" => ManualPasteCause.ReadOnly,
                        "capacity" or "final-field" => ManualPasteCause.FieldLimit,
                        "partial" => ManualPasteCause.CheckResult,
                        _ => ManualPasteCause.Copied
                    }
                };
            }
            try
            {
                return await ClipboardService.WithRetriesAsync(TryManualAsync, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                AppLog.Write("Could not prepare manual clipboard fallback");
                return new(DictationDeliveryStatus.ClipboardFailed);
            }
        }

        try
        {
            if (restorable is not null)
            {
                Task<bool>? restoring;
                lock (_pendingRestoreGate)
                {
                    restoring = _restoreInProgress;
                    if (_pendingOriginalSnapshot is { Data: not null })
                    {
                        // При отмене самой проверки метки восстановление тоже должно продолжиться.
                        inheritedOriginal = _pendingOriginalSnapshot;
                        _pendingOriginalSnapshot = null;
                        _restoreGeneration++;
                    }
                }

                // Не ждём 280 мс отсрочки. Только если старая запись уже возвращается
                // в буфер, читаем его номер после окончания этой операции.
                if (restoring is not null && await restoring.WaitAsync(cancellationToken).ConfigureAwait(false))
                    inheritedOriginal = null;
                Task<ClipboardSnapshot> CopyAttemptAsync()
                {
                    var previous = restore ? inheritedOriginal : null;
                    if (expected is not null && restorable is ClipboardService native)
                        return native.CopyCoreAsync(PrepareWriteAsync, restore, previous, cancellationToken, CanPublish);
                    return previous is not null
                        ? restorable.CopyReplacingAsync(PrepareWriteAsync, previous, cancellationToken)
                        : restorable.CopyOnceAsync(PrepareWriteAsync, restore, cancellationToken);
                }
                snapshot = await ClipboardService.WithRetriesAsync(CopyAttemptAsync, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                if (await PrepareWriteAsync().ConfigureAwait(false) is not null)
                    await clipboard.CopyAsync(text, cancellationToken).ConfigureAwait(false);
            }
            if (blocked is { } status)
            {
                if (inheritedOriginal is not null) ScheduleRestore(restorable, inheritedOriginal);
                return new(status) { MayReconfirm = status == DictationDeliveryStatus.UnverifiedTarget && pointer is not null };
            }
        }
        catch (OperationCanceledException)
        {
            // Копирование новой диктовки отменено, но предыдущая диктовка всё ещё в буфере —
            // возвращаем её отложенное восстановление, чтобы не оставить буфер пользователя потерянным.
            if (inheritedOriginal is not null)
            {
                ScheduleRestore(restorable, inheritedOriginal);
            }
            throw;
        }
        catch (Exception exception)
        {
            if (inheritedOriginal is not null)
            {
                ScheduleRestore(restorable, inheritedOriginal);
            }
            // CanPublish отклоняет запись до EmptyClipboard. Ввод не отправлялся.
            if (blocked is { } denied)
                return new(denied) { MayReconfirm = denied == DictationDeliveryStatus.UnverifiedTarget && pointer is not null };
            AppLog.Write("Clipboard copy failed", exception);
            return new DictationDeliveryResult(DictationDeliveryStatus.ClipboardFailed, exception.Message);
        }

        try
        {
            // Запись в буфер может ждать другое приложение. За это время фокус мог смениться.
            cancellationToken.ThrowIfCancellationRequested();
            if (expected is { } field && confirm is not null)
            {
                var final = await ConfirmEditorAsync(field).ConfigureAwait(false);
                if (final.Access is FieldAccess.Sensitive or FieldAccess.Unknown)
                    return await RollbackAsync(final.Access, beforeInsert: true).ConfigureAwait(false);
                if (!snapshot.IsCurrent)
                {
                    AppLog.Write("Clipboard sequence changed before paste; input skipped");
                    return new(DictationDeliveryStatus.ClipboardFailed);
                }
                if (final.Access == FieldAccess.ReadOnly)
                    return await ManualAsync(final.ControlTypeId == System.Windows.Automation.ControlType.Group.Id
                        ? "final-container" : "final-readonly").ConfigureAwait(false);
                if (!field.IsSameField(final))
                    return await ManualAsync("final-identity").ConfigureAwait(false);
                if (!final.Accepts(text) ||
                    final.SingleLine != preparedFor.SingleLine || final.NativeMultiline != preparedFor.NativeMultiline ||
                    final.DigitsOnly != preparedFor.DigitsOnly)
                    return await ManualAsync("final-field").ConfigureAwait(false);
            }
            if (manualReason is not null || stillFocused?.Invoke() == false)
                return await ManualAsync(manualReason ?? "final-focus").ConfigureAwait(false);
            await textInsertion.InsertCheckedAsync(text, targetWindow,
                expected is null ? stillFocused : () => snapshot.IsCurrent && stillFocused?.Invoke() != false,
                cancellationToken).ConfigureAwait(false);

            // Restore runs detached. Waiting for it would add the settle delay to every dictation,
            // and at a p95 budget of 180 ms that is most of the budget spent doing nothing.
            ScheduleRestore(restorable, snapshot);
            return new DictationDeliveryResult(DictationDeliveryStatus.Inserted, null, snapshot.Data is not null);
        }
        catch (OperationCanceledException)
        {
            // Cancelled mid-insert: the clipboard has already been overwritten, so it still has to
            // be put back. Previously this path skipped restore entirely and the transcript stayed
            // in the user's clipboard for good.
            ScheduleRestore(restorable, snapshot);
            throw;
        }
        catch (Exception exception)
        {
            // The transcript stays on the clipboard on purpose: the user is about to press Ctrl+V
            // themselves, so restoring the previous contents now would take it away from them.
            lock (_pendingRestoreGate)
            {
                _pendingOriginalSnapshot = null;
                _restoreGeneration++;
            }
            AppLog.Write("Direct insertion failed; clipboard fallback is ready", exception);
            var manual = await ManualAsync(exception is PartialPasteException ? "partial" : "send", exception.Message)
                .ConfigureAwait(false);
            return manual with { MayHaveWritten = true };
        }
    }

    private void ScheduleRestore(IRestorableClipboardService? restorable, ClipboardSnapshot snapshot)
    {
        if (restorable is null || snapshot.Data is null)
        {
            return;
        }

        long generation;
        lock (_pendingRestoreGate)
        {
            _pendingOriginalSnapshot = snapshot;
            generation = ++_restoreGeneration;
        }

        _ = Task.Run(async () =>
        {
            TaskCompletionSource<bool>? restoring = null;
            var restored = false;
            try
            {
                // Settle first: Electron/Chromium/IDE/RDP под нагрузкой могут обрабатывать Ctrl+V
                // 150–250 мс. Задержка идёт в фоне и не влияет на время отклика диктовки.
                await Task.Delay(ClipboardSettleMilliseconds).ConfigureAwait(false);
                lock (_pendingRestoreGate)
                {
                    if (_restoreGeneration != generation)
                    {
                        // Более новая диктовка уже перехватила исходный снимок пользователя.
                        return;
                    }
                    restoring = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    _restoreInProgress = restoring.Task;
                }
                restored = await restorable.TryRestoreAsync(snapshot, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                AppLog.Write("Deferred clipboard restore failed", exception);
            }
            finally
            {
                // Пока STA занят, следующая фраза всё ещё может застать наш текст.
                // Ей нужен исходный снимок, даже если восстановление уже началось.
                lock (_pendingRestoreGate)
                {
                    if (_restoreInProgress == restoring?.Task) _restoreInProgress = null;
                    if (_restoreGeneration == generation) _pendingOriginalSnapshot = null;
                }
                restoring?.TrySetResult(restored);
            }
        });
    }

    private const int ClipboardSettleMilliseconds = 280;
}
