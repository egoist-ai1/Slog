namespace Egoist.Voice.Services;

public enum DictationDeliveryStatus
{
    Inserted,
    ClipboardFallback,
    ClipboardFailed,

    /// <summary>The target refuses injection by policy — a password manager or a secure prompt.</summary>
    SuppressedForSensitiveTarget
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
    bool ClipboardRestoreScheduled = false);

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
        if (target.IsSensitive)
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
            return new DictationDeliveryResult(DictationDeliveryStatus.ClipboardFallback, exception.Message);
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

    internal async Task<DictationDeliveryResult> CopyWithoutInsertionAsync(
        string text, nint targetWindow, CancellationToken cancellationToken)
    {
        if (PasteTargetPolicy.ResolveForWindow(targetWindow).IsSensitive ||
            NativeLiveEditTarget.IsPasswordField(targetWindow))
            return new(DictationDeliveryStatus.SuppressedForSensitiveTarget);
        try
        {
            await clipboard.CopyAsync(text, cancellationToken).ConfigureAwait(false);
            return new(DictationDeliveryStatus.ClipboardFallback);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            AppLog.Write("Could not copy dictation after the target window changed");
            return new(DictationDeliveryStatus.ClipboardFailed);
        }
    }

    public async Task<DictationDeliveryResult> DeliverAsync(
        string text,
        nint targetWindow,
        CancellationToken cancellationToken)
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

        var restorable = RestoreClipboard ? clipboard as IRestorableClipboardService : null;
        var snapshot = ClipboardSnapshot.None;
        ClipboardSnapshot? inheritedOriginal = null;

        try
        {
            if (restorable is not null)
            {
                ClipboardSnapshot? pendingSnapshot = null;
                lock (_pendingRestoreGate)
                {
                    if (_pendingOriginalSnapshot is { Data: not null })
                    {
                        pendingSnapshot = _pendingOriginalSnapshot;
                        _pendingOriginalSnapshot = null;
                        _restoreGeneration++;
                    }
                }

                // Наследуем снимок только если в буфере всё ещё лежит наша прошлая диктовка;
                // если пользователь успел нажать Ctrl+C, снимаем его новый буфер как обычно.
                if (pendingSnapshot is not null &&
                    await restorable.IsSnapshotStillActiveAsync(pendingSnapshot, cancellationToken).ConfigureAwait(false))
                {
                    inheritedOriginal = pendingSnapshot;
                }

                var captured = await restorable
                    .CopyAsync(text, captureSnapshot: inheritedOriginal is null, cancellationToken)
                    .ConfigureAwait(false);
                snapshot = inheritedOriginal is not null
                    ? captured with { Data = inheritedOriginal.Data }
                    : captured;
            }
            else
            {
                await clipboard.CopyAsync(text, cancellationToken).ConfigureAwait(false);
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
            AppLog.Write("Clipboard copy failed", exception);
            return new DictationDeliveryResult(DictationDeliveryStatus.ClipboardFailed, exception.Message);
        }

        try
        {
            await textInsertion.InsertAsync(text, targetWindow, cancellationToken).ConfigureAwait(false);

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
            return new DictationDeliveryResult(DictationDeliveryStatus.ClipboardFallback, exception.Message);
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
                    _pendingOriginalSnapshot = null;
                }
                await restorable.TryRestoreAsync(snapshot, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                AppLog.Write("Deferred clipboard restore failed", exception);
            }
        });
    }

    private const int ClipboardSettleMilliseconds = 280;
}
