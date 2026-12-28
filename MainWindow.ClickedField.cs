using System.Diagnostics;
using System.Windows.Automation;
using Egoist.Voice.Core;
using Egoist.Voice.Services;

namespace Egoist.Voice;

// Только идентификаторы. Текст редактора и позиция выделения живут
// исключительно в LiveEditSession в течение одной диктовки.
internal sealed record ClickedField(nint Window, DictationField Field, PinnedField? Native)
{
    internal static readonly ClickedField Blocked = new(0, default, null);
    internal static readonly ClickedField Protected = new(0, new(FieldAccess.Sensitive), null);
    internal bool GameChat { get; init; }
    internal bool LateConfirmation { get; private init; }

    internal bool MatchesGameChat(PressTarget press) => GameChat && Native is not null &&
        Field.Access == FieldAccess.Writable && !Field.DigitsOnly &&
        Window != 0 && press.Window == Window && Field.Focus != 0 && press.Focus == Field.Focus &&
        press.Process != 0 && press.Process == Field.ProviderProcess;
    // Если UIA успел назвать редактор под указателем, но не вернул
    // подтверждение фокуса, разрешено ещё раз проверить только этот адрес.
    internal bool AwaitingConfirmation => Window != 0 && Native is null &&
        Field is { Access: FieldAccess.Unknown, Focus: not 0, ProviderProcess: not 0,
            RuntimeId.Length: > 0, ClickConfirmed: true };

    internal ClickedField Confirm(DictationField current, long observedAt)
    {
        if (Field.Access == FieldAccess.Sensitive || current.Access == FieldAccess.Sensitive) return Protected;
        if (!AwaitingConfirmation || current.DigitsOnly)
            return Blocked;
        return current.Access == FieldAccess.Writable && Field.IsSameField(current)
            ? new(Window, current with { ObservedAt = observedAt, ClickConfirmed = true }, null) : this;
    }

    internal async Task<ClickedField> ConfirmWhileHeldAsync(Func<bool> canProbe,
        Func<Task<DictationField>> inspect, CancellationToken token)
    {
        if (!AwaitingConfirmation) return this;
        // На быстром Mouse 4 первый снимок фокуса нередко отстаёт от клика.
        // Уже известны и HWND, и RuntimeId. Ищем только этот редактор.
        var started = Stopwatch.GetTimestamp();
        for (var attempt = 0; attempt < 5 && canProbe(); attempt++)
        {
            if (attempt > 0)
            {
                await Task.Delay(32, token);
                if (!canProbe() || Stopwatch.GetElapsedTime(started) >= FieldProbeLimiter.ClickBudget) break;
            }
            var current = await inspect();
            var next = Confirm(current, Stopwatch.GetTimestamp());
            if (!next.AwaitingConfirmation || current.Access == FieldAccess.Writable) return next;
        }
        return this;
    }

    internal bool KnownAtRelease(long release) =>
        release == 0 || Field.ObservedAt > 0 && Field.ObservedAt <= release;

    // Обработка WM_LBUTTONUP и ответ UIA могут закончиться после Mouse 4 Up.
    // Отличаем время физического клика от времени наблюдения. Выделение
    // мышью, старая цель и клик после отпускания не получают эту льготу.
    internal ClickedField ForFinalClick(long press, long click, long release)
    {
        if (KnownAtRelease(release) || click <= 0 || click < press || click > release ||
            Field.ObservedAt <= release || Stopwatch.GetElapsedTime(click, Field.ObservedAt) > FieldProbeLimiter.ClickBudget ||
            Window == 0 || Field.Access != FieldAccess.Writable || Field.DigitsOnly || Field.Focus == 0 ||
            Field.ProviderProcess == 0 || Field.AccessibleEditor is not null ||
            Native is null && (!Field.ClickConfirmed || Field.RuntimeId is not { Length: > 0 })) return this;
        return this with { LateConfirmation = true };
    }

    internal bool CanTransfer(long release, bool previousEdited = false) =>
        Window != 0 && Field.Access == FieldAccess.Writable && (KnownAtRelease(release) || LateConfirmation) &&
        (release == 0 || !previousEdited);

    internal static ClickedField? Selection(ClickedField? start, ClickedField? end)
    {
        if (start is null && end is null) return null;
        if (start?.Field.Access == FieldAccess.Sensitive || end?.Field.Access == FieldAccess.Sensitive)
            return Protected;
        if (start is null || end is null || !start.CanTransfer(0) || !end.CanTransfer(0) ||
            start.Window != end.Window || !start.Field.IsSameField(end.Field)) return Blocked;
        // Оба запроса идут параллельно. Первый может закончиться позже второго.
        return start.Field.ObservedAt > end.Field.ObservedAt ? start : end;
    }

    internal bool SameSelection(ClickedField next, int previousInput, int currentInput) =>
        previousInput == currentInput && Window == next.Window && Field.Access == next.Field.Access &&
        Field.IsSameField(next.Field);

    internal static async Task<FieldAccess> WaitForFocusAsync(Func<bool> unchanged, Func<bool> focused,
        Func<Task<DictationField>> confirm, Func<bool> canWait, Action prompt, CancellationToken token)
    {
        var started = Stopwatch.GetTimestamp();
        long? away = null;
        var prompted = false;
        while (unchanged())
        {
            token.ThrowIfCancellationRequested();
            if (focused())
            {
                // Сбой UIA при прежнем HWND не означает, что пользователь ушёл.
                away = null;
                var field = await confirm();
                if (field.Access == FieldAccess.Sensitive) return field.Access;
                if (!unchanged()) return FieldAccess.Unknown;
                if (field.Access == FieldAccess.Writable && focused()) return field.Access;
            }
            else away ??= Stopwatch.GetTimestamp();
            if (!canWait() || Stopwatch.GetElapsedTime(started).TotalSeconds >= 2.5) break;
            if (!prompted && away.HasValue && Stopwatch.GetElapsedTime(away.Value).TotalMilliseconds >= 500)
            {
                prompt();
                prompted = true;
            }
            await Task.Delay(Stopwatch.GetElapsedTime(started).TotalMilliseconds < 160 ? 32 : 90, token);
        }
        return FieldAccess.Unknown;
    }

    internal bool Usable => Window != 0 && Field.Access == FieldAccess.Writable &&
        (!LateConfirmation || NativeMethods.GetForegroundWindow() == Window &&
            NativeLiveEditTarget.ActiveFocusForWindow(Window) == Field.Focus) &&
        (!GameChat || Native is not null && NativeMethods.GetForegroundWindow() == Window &&
            NativeLiveEditTarget.ActiveFocusForWindow(Window) == Field.Focus) &&
        (Native?.IsValid ?? (NativeMethods.GetForegroundWindow() == Window &&
            NativeLiveEditTarget.FocusForWindow(Window) == Field.Focus));

    internal LiveFieldProbe Open(nint window, DictationField field, Func<bool> unchanged,
        HotkeyModifiers modifiers, CancellationToken token) => Native is null
        ? InlineDictation.Open(window, field, unchanged, modifiers, token)
        : new(Native.Open(unchanged), false);

    internal InlineDictation.OpenField WithMark(DictationMark? mark, InlineDictation.OpenField open) =>
        Native is { } native && mark is not null
            ? (_, _, unchanged, _, _) => new(native.Open(unchanged, mark), false) : open;
}

public partial class MainWindow
{
#if TINY_ASR
    private OfflineTranslation _offlineTranslation => _translator.Offline;
#else
    private readonly OfflineTranslation _offlineTranslation = new();
#endif
    private readonly FieldProbeLimiter _clickChecks = new();
    private readonly Controls.FieldHighlight _fieldHighlight = new();
    private volatile ClickedField? _clickedField;
    private volatile Task<ClickedField?>? _clickProbe;
    private bool CanStartGameChat(PressTarget press) => _clickProbe is { IsCompletedSuccessfully: true } &&
        LatestClick()?.MatchesGameChat(press) == true;
    private bool RememberClicks => !_disposed && _livePreview is not null && !_captureState.IsUserPaused &&
        !_activationCaptureActive && _currentTextSettings is { RememberClickedField: true, InlineDictation: true } &&
        (_currentTextSettings.PreserveSpokenWords || _currentTextSettings.TranslateToEnglish);

    private void ForgetClickedField()
    {
        _recoveryClick = null;
        _unsent.StopAutomatic();
        _fieldHighlight.Hide();
        _clickProbe = null;
        _clickedField = null;
    }

    private ClickedField? LatestClick() =>
        _clickProbe is { IsCompletedSuccessfully: true } ready ? ready.Result ?? _clickedField : _clickedField;

    private static void AttachClickWatch(TakeContext take, ClickedField clicked, int inputVersion = 0)
    {
        take.ClickWatch?.Dispose();
        take.ClickWatch = null;
        if (clicked.Window == 0) return;
        GameForegroundPolicy.GetWindowThreadProcessId(clicked.Window, out var pid);
        take.ClickWatch = new FieldFocusWatch(pid, clicked.Window, childProcess: clicked.Field.ProviderProcess,
            trackForeground: true, pointer: take.QueueFocus);
        take.RecordingFocus ??= new FieldFocusWatch(pid, clicked.Window, childProcess: clicked.Field.ProviderProcess,
            trackForeground: true, pointer: take.QueueFocus);
        take.ClickInputVersion = inputVersion;
    }

    private void OnFieldClicked(int x, int y, nint root, long at)
    {
        if (!RememberClicks) return;
        TrackFieldProbe(ResolveClickAsync(x, y, root, _lifetimeCancellation.Token, _clickChecks), at);
    }

    private void OnFieldDragged(int x1, int y1, int x2, int y2, nint root)
    {
        if (!RememberClicks) return;
        TrackFieldProbe(ResolveSelectionAsync());

        async Task<ClickedField?> ResolveSelectionAsync()
        {
            if (root == 0) return ClickedField.Blocked;
            var token = _lifetimeCancellation.Token;
            var start = ResolveClickAsync(x1, y1, root, token, _clickChecks);
            var end = ResolveClickAsync(x2, y2, root, token, _clickChecks);
            return ClickedField.Selection(await start, await end);
        }
    }

    private async void TrackFieldProbe(Task<ClickedField?> probe, long clickedAt = 0)
    {
        _recoveryClick = null;
        _fieldHighlight.Hide();
        _clickProbe = probe;
        if (_latestTake is { } take && (take is { IsHeld: true, RoutingCutoff: 0 } ||
            clickedAt > 0 && clickedAt >= take.PressTimestamp && clickedAt <= take.RoutingCutoff &&
            take.Phase != TakePhase.Done && OwnsCapsule(take)))
        {
            take.Inline?.DiscardPendingDraft();
            take.Routing = FollowClickAsync(take, probe, take.Routing, take.InputWatch?.ActionVersion ?? 0, clickedAt);
        }
        var field = await probe;
        if (ReferenceEquals(_clickProbe, probe) && RememberClicks && field is not null)
        {
            _clickedField = field;
            HighlightClickedField(field);
            if (clickedAt != 0 && field.Field.Access == FieldAccess.Writable && field.Usable &&
                (_latestTake is not { IsHeld: true } active || active.RoutingCutoff != 0))
            {
                _recoveryClick = new(field, clickedAt, probe);
                TryRecoverClick();
            }
        }
    }

    private void HighlightClickedField(ClickedField field)
    {
        if (!field.Usable) return;
        var bounds = field.Native is null ? field.Field.HighlightBounds : NativeMethods.PhysicalBounds(field.Field.Focus);
        _fieldHighlight.Show(bounds, () => ReferenceEquals(field, _clickedField) && RememberClicks &&
            NativeMethods.GetForegroundWindow() == field.Window && field.Usable);
    }

    internal static async Task<ClickedField?> ResolveClickAsync(int x, int y, nint window, CancellationToken token,
        FieldProbeLimiter checks)
    {
        try
        {
            GameForegroundPolicy.GetWindowThreadProcessId(window, out var pid);
            if (pid == Environment.ProcessId) return null;
            if (window == 0 || pid == 0) return ClickedField.Blocked;
            // Клик приходит из WH_MOUSE_LL раньше обработки WM_LBUTTONUP приложением.
            var started = Stopwatch.GetTimestamp();
            await Task.Delay(42, token).ConfigureAwait(false);
            ClickedField? firstEditor = null;
            nint nativeHandle = 0;
            bool SamePoint() => !token.IsCancellationRequested && PinnedField.RootAt(x, y) == window &&
                GameForegroundPolicy.GetWindowThreadProcessId(window, out var owner) != 0 && owner == pid;
            bool SameWindow() => window == NativeMethods.GetForegroundWindow() && SamePoint();
            // Первый запрос после клика может застать перестройку дерева.
            // Повторяем только чтение по исходным координатам в том же окне.
            const int attempts = 5;
            var active = false;
            for (var attempt = 0; attempt < attempts; attempt++)
            {
                if (attempt > 0) await Task.Delay(32, token).ConfigureAwait(false);
                if (Stopwatch.GetElapsedTime(started) >= FieldProbeLimiter.ClickBudget) break;
                if (!SamePoint()) return ClickedField.Blocked;
                if (window != NativeMethods.GetForegroundWindow())
                {
                    // WM_LBUTTONUP может опередить активацию окна. После неё
                    // потеря переднего плана уже запрещает продолжение поиска.
                    if (active) return ClickedField.Blocked;
                    continue;
                }
                active = true;
                var focus = GetFocusedChildWindow(window);
                if (focus == 0 || firstEditor is not null && firstEditor.Field.Focus != focus) continue;
                bool Stable() => SameWindow() && focus == GetFocusedChildWindow(window);
                PinnedField? native = null;
                var result = await checks.RunAsync(pid, InspectClick, token, FieldProbeStage.Click).ConfigureAwait(false);
                if (result.Access == FieldAccess.Sensitive) return ClickedField.Protected;
                if (!SameWindow()) return ClickedField.Blocked;
                if (result.ProbeTimedOut) break;
                if (!Stable())
                {
                    if (native is not null) return ClickedField.Blocked;
                    continue;
                }
                if (result.Access == FieldAccess.ReadOnly)
                    return firstEditor is null ? null : ClickedField.Blocked;
                if (result.Access == FieldAccess.Unknown) continue;
                if (result.Access != FieldAccess.Writable || result.ProviderProcess == 0 ||
                    (native is not null && native.Window != window)) return ClickedField.Blocked;
                var game = GameForegroundPolicy.Describe(pid).IsGame;
                if (game && native is null) return ClickedField.Blocked;
                return new(window, result with { ObservedAt = Stopwatch.GetTimestamp() }, native) { GameChat = game };

                DictationField InspectClick()
                {
                    if (!Stable()) return default;
                    var control = PinnedField.EditableWindowAt(x, y);
                    if (nativeHandle != 0 && control != nativeHandle) return default;
                    if (control != 0)
                    {
                        if (firstEditor is not null) return default;
                        nativeHandle = control;
                        if (focus != control) return default;
                        native = PinnedField.Capture(x, y);
                        if (native?.Field.Focus == control) return native.Field;
                        return NativeLiveEditTarget.InspectNativeField(control, checkCapacity: false).Access ==
                            FieldAccess.Sensitive || PasteTargetPolicy.ResolveForWindow(window).IsSensitive
                            ? new(FieldAccess.Sensitive) : default;
                    }

                    // Кнопка, заголовок или фон не меняют адрес. Запрашиваем лишь
                    // тип и идентификатор в точке, без Value, Name и текста документа.
                    var request = FieldRequest(locate: true);
                    using var scope = request.Activate();
                    var point = new System.Windows.Point(x, y);
                    var at = AutomationElement.FromPoint(point);
                    if (at is null) return default;
                    for (var depth = 0; depth < ClickAncestorLimit && at is not null; depth++)
                    {
                        var password = at.GetCachedPropertyValue(AutomationElement.IsPasswordProperty, true);
                        if (password is true) return new(FieldAccess.Sensitive);
                        var kind = at.Cached.ControlType;
                        if (IsEditorType(kind))
                        {
                            var policy = PasteTargetPolicy.ResolveForWindow(window);
                            if (policy.IsSensitive || policy.Method != PasteMethod.ControlV || password is not false)
                                return new(FieldAccess.Sensitive);
                            var tick = unchecked((uint)Environment.TickCount);
                            DictationField InspectFocused() => InspectAutomationField(() => AutomationElement.FocusedElement,
                                focus, policy.Method, locate: true, click: new(x, y, tick, tick), stable: Stable);
                            // Сам документ не является адресом. Если дерево так и не
                            // появилось, проверяем точку и фокус штатным способом MSAA.
                            if (kind == ControlType.Document && !at.Cached.HasKeyboardFocus)
                            {
                                if (attempt < attempts - 1 || firstEditor is not null) return default;
                                if (at.Cached.ProcessId != pid || ReadFieldId(at) is { Length: > 0 } ||
                                    !IsMessageHost(focus, out var host) || host != pid) return new(FieldAccess.ReadOnly);
                                var recovered = InspectFocused();
                                if (recovered.Access == FieldAccess.Sensitive) return recovered;
                                return Stable() && recovered.Access == FieldAccess.Writable &&
                                    recovered.ClickConfirmed && recovered.ProviderProcess == host &&
                                    recovered.Focus == focus && recovered.AccessibleEditor is not null ? recovered : default;
                            }
                            var atId = ReadFieldId(at);
                            if (atId is not { Length: > 0 }) return default;
                            var reported = at.Cached.ProcessId;
                            var owner = ResolveFieldProcess(at, reported, focus);
                            if (owner == 0 || focus == 0 || !Stable()) return default;
                            var address = new DictationField(FieldAccess.Unknown, focus, atId)
                            {
                                ProviderProcess = owner, ProcessFromWindow = reported == 0, ControlTypeId = kind.Id,
                                ClickConfirmed = at.Cached.HasKeyboardFocus && at.Cached.IsEnabled &&
                                    at.GetCachedPropertyValue(ValuePattern.IsReadOnlyProperty, true) is not true &&
                                    at.Cached.BoundingRectangle is { Width: > 0, Height: > 0 } bounds && bounds.Contains(point)
                            };
                            if (firstEditor is not null && !firstEditor.Field.IsSameField(address)) return default;
                            if (firstEditor is null || address.ClickConfirmed)
                                Volatile.Write(ref firstEditor, new(window, address, null));
                            var field = InspectFocused();
                            if (field.Access == FieldAccess.Sensitive) return new(FieldAccess.Sensitive);
                            if (field.DigitsOnly) return default;
                            return Stable() && field.Access == FieldAccess.Writable &&
                                field.ClickConfirmed && address.IsSameField(field)
                                ? field : default;
                        }
                        if (IsClickBoundary(kind)) break;
                        at = TreeWalker.RawViewWalker.GetParent(at, request);
                    }
                    return new(FieldAccess.ReadOnly);
                }
            }
            var candidate = Volatile.Read(ref firstEditor);
            return candidate is { AwaitingConfirmation: true } && SameWindow() &&
                GetFocusedChildWindow(window) == candidate.Field.Focus ? candidate : ClickedField.Blocked;
        }
        catch (OperationCanceledException) { return null; }
        catch (Exception) { return ClickedField.Blocked; }
    }

    private async Task FollowClickAsync(TakeContext take, Task<ClickedField?> probe, Task previous,
        int atClick = 0, long clickedAt = 0)
    {
        await previous;
        var next = await probe;
        if (take.PrivateOrigin || take.IsCancellationRequested) return;
        // Не затираем исходную проверку последующим кликом между тиками WPF.
        // Дожидаемся уже запущенной проверки, новых обращений к полю здесь нет.
        var initial = take.InitialFieldCheck;
        if (initial is { IsCompleted: false })
        {
            try { await initial.WaitAsync(take.Token); }
            catch (OperationCanceledException) { }
        }
        if (take.IsCancellationRequested) return;
        if (initial is { IsCompletedSuccessfully: true, Result.Access: FieldAccess.Sensitive } ||
            next?.Field.Access == FieldAccess.Sensitive || take.Inline?.SensitiveRejected == true)
        {
            take.PrivateOrigin = true;
            take.Inline?.Reject(sensitive: true);
            return;
        }
        if (!ReferenceEquals(probe, _clickProbe) && take.IsHeld) return;
        if (next is null && take.Clicked is { AwaitingConfirmation: true } remembered) next = remembered;
        if (next is null) return;
        if (next.AwaitingConfirmation && take.IsHeld && take.RoutingCutoff == 0)
        {
            var inspect = _interactionHooks.InspectField ?? InspectFieldAsync;
            var address = next;
            bool CanProbe() => take.IsHeld && take.RoutingCutoff == 0 &&
                ReferenceEquals(probe, _clickProbe) && (take.InputWatch?.ActionVersion ?? 0) == atClick;
            Task<DictationField> Inspect() => NativeMethods.GetForegroundWindow() == address.Window &&
                GetFocusedChildWindow(address.Window) == address.Field.Focus
                ? RecheckFieldAsync(address.Field, inspect, address.Window, address.Field.Focus,
                    take.Token, FieldProbeStage.Confirmation)
                : Task.FromResult(default(DictationField));
            try
            {
                next = await address.ConfirmWhileHeldAsync(CanProbe, Inspect, take.Token);
            }
            catch (OperationCanceledException) when (take.IsCancellationRequested) { return; }
            catch (Exception)
            {
                AppLog.Write("Field route refused: reason=provider");
            }
            if (take.IsCancellationRequested || next.Field.Access != FieldAccess.Sensitive &&
                !ReferenceEquals(probe, _clickProbe) && take.IsHeld) return;
            if (!next.AwaitingConfirmation && ReferenceEquals(probe, _clickProbe) && RememberClicks)
            {
                // Переиспользуем один результат только для всё ещё актуального клика.
                // Право на позднее завершение остаётся в пределах текущей записи.
                _clickedField = next;
                probe = _clickProbe = Task.FromResult<ClickedField?>(next);
                HighlightClickedField(next);
            }
        }
        if (next.Field.Access == FieldAccess.Sensitive)
        {
            take.PrivateOrigin = true;
            take.Inline?.Reject(sensitive: true);
            return;
        }
        if (ReferenceEquals(probe, _clickProbe) && OwnsCapsule(take))
            next = next.ForFinalClick(take.PressTimestamp, clickedAt, take.RoutingCutoff);
        if (!next.CanTransfer(take.RoutingCutoff) ||
            !next.Usable || (take.InputWatch?.ActionVersion ?? 0) != atClick)
        {
            // Промах не завершает запись и не блокирует второй или третий клик.
            take.WaitingForClick = true;
            take.Inline?.DiscardPendingDraft();
            return;
        }
        take.WaitingForClick = false;
        if (clickedAt == 0 && take.Clicked?.SameSelection(next, take.ClickInputVersion, atClick) == true) return;
        if (take.Inline is { } earlier)
        {
            // Первое поле больше не принадлежит нам. Сохраняем подтверждённый
            // участок даже при отпускании в момент перехода или отказе нового поля.
            await earlier.PreserveAsync();
            if (take.IsCancellationRequested) return;
            if (earlier.SensitiveRejected)
            {
                take.PrivateOrigin = true;
                return;
            }
            if (!earlier.Worker.IsCompleted ||
                !next.CanTransfer(take.RoutingCutoff) || (take.InputWatch?.ActionVersion ?? 0) != atClick)
            {
                take.WaitingForClick = true;
                AppLog.Write("Field route refused: reason=previous-draft");
                return;
            }
            take.Trail.Remember(take.Address, earlier.Mark);
            take.Inline = null;
            take.OpenRetries = 0;
        }
        // При Mouse 4 сразу после клика начальная проверка могла ещё видеть
        // предыдущее поле. Оба источника теперь указывают на один адрес.
        take.InitialFieldCheck = Task.FromResult(next.Field);
        take.Clicked = next;
        var untracked = take.InputWatch is null;
        AttachClickWatch(take, next, atClick);
        if (untracked && take.IsHeld && OwnsCapsule(take))
        {
            _cancelKey?.TrackPointer(take.InputWatch, watchClicks: _mouseHotkey is null);
            _mouseHotkey?.TrackKeyboardTake(take.RecordingFocus);
        }
        _lastOfferedDraft = string.Empty;
        _lastVerifiedDraft = 0;
        if (OwnsCapsule(take) && take.IsHeld && _isRecording && _liveTake is null &&
            _lastVisualStateKind == CapsuleVisualStateKind.Listening)
            BeginLiveDictation(take);
    }

    private bool StartClickedInput(TakeContext take, ClickedField clicked, string? final = null)
    {
        if (take.RouteFailed || !clicked.Usable || !clicked.CanTransfer(take.RoutingCutoff) || take.IsCancellationRequested ||
            clicked.LateConfirmation && final is null ||
            _inlineWorker is { IsCompleted: false }) return false;
        if (!take.CurrentClickVersion) return false;
        take.LastOpen = Stopwatch.GetTimestamp();
        var mark = take.Trail.Find(clicked);
        take.Inline = new(clicked.Window, clicked.Field, () => clicked.Usable && take.CanContinueClick,
            take.HeldModifiers, take.Token, clicked.WithMark(mark, clicked.Open), requireDirect: true,
            released: () => take.RoutingCutoff != 0, mark: mark,
            recoveryText: clicked.LateConfirmation ? final : null);
        TrackInlineCancellation(take);
        return true;
    }

    private async Task<DictationDeliveryResult> FinishClickedInputAsync(TakeContext take, ClickedField pin,
        string text, CancellationToken token)
    {
        var refused = new DictationDeliveryResult(DictationDeliveryStatus.UnverifiedTarget);
        if (!pin.CanTransfer(take.RoutingCutoff))
        {
            AppLog.Write(pin.AwaitingConfirmation ? "Field route refused: reason=unconfirmed" :
                "Field route refused: reason=blocked");
            return refused;
        }
        var inspect = _interactionHooks.InspectField ?? InspectFieldAsync;
        async Task<DictationField> Confirm(CancellationToken ct)
        {
            if (!take.CanContinueClick || NativeMethods.GetForegroundWindow() != pin.Window ||
                GetFocusedChildWindow(pin.Window) != pin.Field.Focus) return default;
            var field = await RecheckFieldAsync(pin.Field, inspect, pin.Window, pin.Field.Focus, ct,
                FieldProbeStage.Confirmation).ConfigureAwait(false);
            if (field.Access == FieldAccess.Sensitive) return field;
            return take.CanContinueClick && pin.Usable && pin.Field.IsSameField(field) ? field : default;
        }

        if (pin.Native is null || pin.LateConfirmation)
        {
            // UIA/Chromium: ждём только редактор с подтверждённым RuntimeId.
            // Поздний клик не меняет адрес уже отпущенной записи.
            var result = await ClickedField.WaitForFocusAsync(() => take.CanContinueClick, () => pin.Usable,
                () => Confirm(token), () => OwnsCapsule(take), () => SetProcessingState("Проверяю поле", null), token);
            if (result == FieldAccess.Sensitive)
                return new(DictationDeliveryStatus.SuppressedForSensitiveTarget);
            if (result != FieldAccess.Writable)
            {
                AppLog.Write(take.CanContinueClick ? "Field route refused: reason=focus-not-restored" :
                    $"Field route refused: reason=input-or-watch source={take.InputWatch?.FirstAction}");
                return refused;
            }
        }
        if (take.Inline is null && !StartClickedInput(take, pin, text)) return refused;
        AppLog.Write(pin.Native is null ? "Field route verified: target=automation" :
            "Field route verified: target=native");
        var inline = take.Inline!;
        var delivery = await inline.FinishAsync(text);
        token.ThrowIfCancellationRequested();
        // Безопасный финал для большого документа или редактора без TextPattern.
        // После попытки правки повторная вставка запрещена, даже при тайм-ауте.
        if (pin.GameChat || pin.LateConfirmation || take.Trail.Find(pin) is not null ||
            !inline.NoSession || !inline.SafeToRetarget || !take.OriginUninterrupted ||
            (take.InputWatch?.ActionVersion ?? 0) != take.ClickInputVersion)
            return delivery ?? refused;
        var version = take.ClickWatch?.FocusVersion;
        bool Same() => pin.Usable && take.CurrentClickVersion && take.OriginUninterrupted &&
            take.ClickWatch?.FocusVersion == version &&
            NativeMethods.GetForegroundWindow() == pin.Window && GetFocusedChildWindow(pin.Window) == pin.Field.Focus;
        if (!Same() || (await Confirm(token)).Access != FieldAccess.Writable || !Same()) return refused;
        return await _delivery.DeliverToFieldAsync(text, pin.Window, pin.Field, Same, token, Confirm, Same, take.QueueFocus);
    }
}
