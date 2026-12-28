using System.Diagnostics;
using System.Windows.Automation;
using Egoist.Voice.Core;
using Egoist.Voice.Services;

namespace Egoist.Voice;

public partial class MainWindow
{
    // Ограничиваем число одновременных UIA-вызовов, но не блокируем все будущие диктовки,
    // если одно целевое окно зависло и ушло за бюджет.
    private static readonly FieldProbeLimiter FieldChecks = new();
    // В contenteditable под точкой могут быть текст, строка и несколько
    // вложенных групп. Границы чужих контролов не пересекаем.
    private const int ClickAncestorLimit = 12;

    private static Task<DictationField> InspectInitialFieldAsync(TakeContext take, FieldInspector inspect, PressTarget? target)
    {
        // Между первым ответом и распознаванием пользователь может уйти в соседнее
        // поле и вернуться. Ввод здесь ожидаем, включая отпускание кнопки диктовки.
        var focus = GetFocusedChildWindow(take.TargetWindow);
        GameForegroundPolicy.GetWindowThreadProcessId(take.TargetWindow, out var process);
        uint child = 0;
        if (focus != 0) GameForegroundPolicy.GetWindowThreadProcessId(focus, out child);
        take.RecordingFocus = new FieldFocusWatch(process, take.TargetWindow, childProcess: child,
            trackForeground: true, pointer: target?.QueueWatch);
        target?.QueueWatch?.HandOffToRecording();
        if (target is { } press && !press.Matches(NativeMethods.GetForegroundWindow(), process, focus))
            return Task.FromResult(default(DictationField));
        take.QueueFocus = target?.QueueWatch;
        return inspect(take.TargetWindow, focus, take.InitialProbeToken, FieldProbeStage.Initial, take.RecordingFocus);
    }

    private async Task<DictationDeliveryResult> DeliverTakeAsync(TakeContext take, string text, CancellationToken token)
    {
        await take.Routing.WaitAsync(token);
        if (take.PrivateOrigin) return new(DictationDeliveryStatus.SuppressedForSensitiveTarget);
        if (take.RouteFailed || take.WaitingForClick) return new(DictationDeliveryStatus.UnverifiedTarget);
        if (take.Clicked is { } pin)
            return await FinishClickedInputAsync(take, pin, text, token);
        if (take.Inline is { } inline)
        {
            var result = await inline.FinishAsync(text);
            token.ThrowIfCancellationRequested();
            if (result is not null) return result;
        }
        if (take.InitialFieldCheck is not { } initialCheck)
            return await _delivery.DeliverAsync(text, take.TargetWindow, token);
        var initial = await initialCheck.WaitAsync(token);
        if (initial.Access == FieldAccess.Sensitive) return new(DictationDeliveryStatus.SuppressedForSensitiveTarget);
        if (!take.HasVerifiedOrigin)
            return new(DictationDeliveryStatus.UnverifiedTarget);
        var canRecoverWindow = take.RecordingFocus?.HasPassiveOverlay != true;
        var canRecoverEditor = true;
        while (true)
        {
            var version = take.RecordingFocus?.FocusVersion ?? 0;
            var result = await DeliverToOriginAsync(take, initial, text, token);
            if (!result.MayReconfirm) return result;
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
            if (take.RecordingFocus is not { } watch || !ReferenceEquals(_latestTake, take) ||
                !watch.CanResume(initial, waiting: true) || take.QueueFocus?.RejectsOrigin(initial) == true)
                return result;
            // Только новый сброс во время текущей проверки или отдельный сброс
            // после возврата окна. Обе проверки UIA выполняются заново.
            if (canRecoverEditor && (watch.ReturnDisturbed || watch.EditorInterruptedSince(version)))
                canRecoverEditor = false;
            else if (canRecoverWindow && watch.HasPassiveOverlay)
                canRecoverWindow = false;
            else
                return result;
            token.ThrowIfCancellationRequested();
        }
    }

    private async Task<DictationDeliveryResult> DeliverToOriginAsync(TakeContext take, DictationField initial,
        string text, CancellationToken token)
    {
        var recording = take.RecordingFocus;
        if (recording is { Changed: true } && recording.CanResume(initial) &&
            ReferenceEquals(_latestTake, take) && take.QueueFocus?.RejectsOrigin(initial) != true)
        {
            var settle = recording.RemainingSettleMs(unchecked((uint)Environment.TickCount));
            if (settle > 0) await Task.Delay(settle, token);
        }
        // Reacquire the actual window after any pending return. The original
        // subscription stays active throughout the wait and both fresh probes.
        var active = _interactionHooks.CaptureForegroundTarget();
        var focus = GetFocusedChildWindow(active);
        // Никакой активации окон. Если на границе доставки ещё висит краткий
        // оверлей, ждём только уже известное поле и только до работы с буфером.
        var waiting = active != take.TargetWindow || focus != initial.Focus;
        if (waiting && recording?.CanResume(initial, waiting: true) == true && ReferenceEquals(_latestTake, take))
        {
            for (int i = 0; active != take.TargetWindow || focus != initial.Focus; i++)
            {
                if (i >= 6 && !recording.CanWaitForOverlay(active, unchecked((uint)Environment.TickCount))) break;
                if (i == 6 && OwnsCapsule(take)) SetProcessingState("Жду возврата поля", null);
                await Task.Delay(16, token);
                active = _interactionHooks.CaptureForegroundTarget();
                focus = GetFocusedChildWindow(active);
                if (!recording.CanResume(initial, waiting: true) || !ReferenceEquals(_latestTake, take)) break;
            }
            if (active == take.TargetWindow && recording.Changed)
            {
                // Сначала обработать WinEvent возврата, затем заново проверить HWND и поле.
                await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
                var settle = recording.RemainingSettleMs(unchecked((uint)Environment.TickCount));
                if (settle > 0 && recording.CanResume(initial)) await Task.Delay(settle, token);
                active = _interactionHooks.CaptureForegroundTarget();
                focus = GetFocusedChildWindow(active);
            }
        }
        var inspect = _interactionHooks.InspectField ?? InspectFieldAsync;
        if (active == take.TargetWindow && focus == initial.Focus && recording is { HasPassiveOverlay: true } &&
            ReferenceEquals(_latestTake, take) && recording.CanResume(initial))
        {
            var verified = await recording.VerifyReturnedEditorAsync(initial,
                () => RecheckFieldAsync(initial, inspect, active, focus, token, FieldProbeStage.Return), token);
            if (verified == FieldAccess.Sensitive) return new(DictationDeliveryStatus.SuppressedForSensitiveTarget);
            if (verified != FieldAccess.Writable || !ReferenceEquals(_latestTake, take) ||
                _interactionHooks.CaptureForegroundTarget() != active || GetFocusedChildWindow(active) != focus)
                return new(DictationDeliveryStatus.UnverifiedTarget);
        }
        // Ответ UIA может описывать уже покинутое поле даже при неизменном HWND.
        // Подписка остаётся на потоке окна до завершения вставки, включая повторы.
        GameForegroundPolicy.GetWindowThreadProcessId(active, out var pid);
        var virtualField = initial.RuntimeId is { Length: > 0 };
        if (virtualField && pid == 0)
            return new(DictationDeliveryStatus.UnverifiedTarget);
        using var watch = virtualField ? new FieldFocusWatch(pid, active,
            childProcess: active == take.TargetWindow ? initial.ProviderProcess : 0, trackForeground: true,
            pointer: take.QueueFocus) : null;
        if (watch is { Available: false })
            return new(DictationDeliveryStatus.UnverifiedTarget);
        // Непрерывная подписка записи не сбрасывается. Уведомление во время
        // любой из двух новых проверок по-прежнему блокирует отправку.
        var resuming = virtualField && (waiting || recording?.Changed == true);
        bool CanResumeNow() => ReferenceEquals(_latestTake, take) &&
            recording?.CanResume(initial) == true && take.QueueFocus?.RejectsOrigin(initial) != true;
        var resumeAllowed = resuming && active == take.TargetWindow && focus == initial.Focus && CanResumeNow();
        bool Invalidated(bool stableInput = false) =>
            watch?.Invalidated(initial, stableInput || resumeAllowed) == true;
        var differentEditor = false;
        async Task<DictationField> Confirm(CancellationToken ct)
        {
            var window = _interactionHooks.CaptureForegroundTarget();
            var current = await RecheckFieldAsync(initial, inspect, window, GetFocusedChildWindow(window), ct,
                    FieldProbeStage.Confirmation)
                .ConfigureAwait(false);
            if (window == take.TargetWindow && current.Access == FieldAccess.Writable && !initial.IsSameField(current))
                differentEditor = true;
            if (watch is null || current.Access is FieldAccess.Sensitive or FieldAccess.Unknown) return current;
            // Обрабатываем ожидающее событие смены фокуса до передачи снимка службе вставки.
            return await Dispatcher.InvokeAsync(() => Invalidated(current.ProcessFromWindow) ? default : current,
                System.Windows.Threading.DispatcherPriority.Background, ct);
        }

        bool OriginStable() => resuming
            ? resumeAllowed && CanResumeNow() && recording?.InterveningInput != true
            : take.OriginUninterrupted;
        bool StillFocused() => OriginStable() && !Invalidated() && active == take.TargetWindow &&
            _interactionHooks.CaptureForegroundTarget() == take.TargetWindow &&
            GetFocusedChildWindow(take.TargetWindow) == focus;
        // Подтверждение свежего UIA-элемента выполняется после подготовки буфера, перед каждой записью.
        var delivery = await _delivery.DeliverToFieldAsync(text, take.TargetWindow, initial, StillFocused, token, Confirm,
            () => !Invalidated(), take.QueueFocus);
        return differentEditor && delivery.MayReconfirm ? delivery with { MayReconfirm = false } : delivery;
    }

    private static nint GetFocusedChildWindow(nint targetWindow) => NativeLiveEditTarget.FocusForWindow(targetWindow);

    private static async Task<DictationField> RecheckFieldAsync(DictationField initial, FieldInspector inspect,
        nint window, nint focus, CancellationToken token, FieldProbeStage stage)
    {
        var started = Stopwatch.GetTimestamp();
        var current = await inspect(window, focus, token, stage).ConfigureAwait(false);
        if (initial.AccessibleEditor is null || current.AccessibleEditor is null ||
            current.Access != FieldAccess.Writable) return current;
        bool Matches() => !token.IsCancellationRequested && focus == initial.Focus &&
            window == NativeMethods.GetForegroundWindow() && GetFocusedChildWindow(window) == focus;
        var remaining = FieldProbeLimiter.NormalBudget - Stopwatch.GetElapsedTime(started);
        if (!Matches()) return default;
        if (remaining <= TimeSpan.Zero) return DictationField.TimedOut;
        // MSAA и UIA делят один бюджет проверки поля. Тайм-аут не даёт
        // второй попытки ввода, даже если зависший провайдер позднее ответил.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(remaining);
        try
        {
            var field = await FieldChecks.RunAsync(initial.ProviderProcess, () =>
            {
                if (!Matches()) return default;
                var confirmed = ChromiumAccessibleFocus.Confirm(initial, current);
                return confirmed.Access == FieldAccess.Sensitive || Matches() ? confirmed : default;
            }, deadline.Token, stage).ConfigureAwait(false);
            return field.Access == FieldAccess.Sensitive || Stopwatch.GetElapsedTime(started) <= FieldProbeLimiter.NormalBudget
                ? field : DictationField.TimedOut;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            return DictationField.TimedOut;
        }
    }

    internal static async Task<DictationField> InspectFieldAsync(nint targetWindow, nint focus, CancellationToken token,
        FieldProbeStage stage = FieldProbeStage.Confirmation, FieldFocusWatch? recording = null)
    {
        if (targetWindow == 0 || token.IsCancellationRequested || NativeMethods.GetForegroundWindow() != targetWindow)
            return default;
        // Разрешение политики процесса может занять время после переключения окна.
        // Изменения фокуса в этот промежуток также делают поздний снимок ненадёжным.
        GameForegroundPolicy.GetWindowThreadProcessId(targetWindow, out var pid);
        uint childPid = 0;
        if (stage == FieldProbeStage.Initial && focus != 0)
            GameForegroundPolicy.GetWindowThreadProcessId(focus, out childPid);
        // Во время диктовки одна непрерывная подписка видит и снимок поля,
        // и ввод мыши. Для самостоятельной диагностики создаём свою.
        using var localWatch = stage == FieldProbeStage.Initial && recording is null
            ? new FieldFocusWatch(pid, targetWindow, childProcess: childPid, trackForeground: true) : null;
        var watch = recording ?? localWatch;
        var policy = PasteTargetPolicy.ResolveForWindow(targetWindow);
        if (policy.IsSensitive) return new(FieldAccess.Sensitive);
        var native = NativeLiveEditTarget.InspectNativeField(focus, checkCapacity: stage == FieldProbeStage.Confirmation);
        if (native.Access == FieldAccess.Sensitive)
            return new(FieldAccess.Sensitive);
        bool MatchesFocus() => NativeMethods.GetForegroundWindow() == targetWindow &&
            GetFocusedChildWindow(targetWindow) == focus;
        if (native.Access != FieldAccess.Unknown) return MatchesFocus() ? native : default;
        if (watch is { Available: false }) return default;
        var result = await FieldChecks.RunAsync(pid, () =>
        {
            if (token.IsCancellationRequested || !MatchesFocus()) return default;
            var click = stage == FieldProbeStage.Initial ? watch?.Click : null;
            uint? sampleTick = null;
            var field = InspectAutomationField(() =>
            {
                var element = AutomationElement.FocusedElement;
                // Cached FocusedElement уже фиксирует идентификатор. Проверки дерева
                // провайдера и доступности могут закончиться после краткого ухода.
                if (stage == FieldProbeStage.Initial && !sampleTick.HasValue)
                {
                    var tick = unchecked((uint)Environment.TickCount);
                    if (element is not null && MatchesFocus()) sampleTick = tick;
                }
                return element;
            }, focus, policy.Method, locate: stage == FieldProbeStage.Initial, click: click,
                stable: () => !token.IsCancellationRequested && MatchesFocus() &&
                    watch is not { InterveningInput: true } && watch is not { Changed: true });
            if (field.Access == FieldAccess.Sensitive) return field;
            if (stage == FieldProbeStage.Initial)
                return sampleTick.HasValue ? field with { FocusSampleTick = sampleTick } : default;
            return MatchesFocus() ? field : default;
        }, token, stage, watch?.Available == true ? watch.ConfirmInitialAsync : null, recording)
            .ConfigureAwait(stage == FieldProbeStage.Initial);
        if (stage == FieldProbeStage.Initial && recording is not null && !token.IsCancellationRequested)
            recording.TrackReturns(result, () => RecheckFieldAsync(result, InspectFieldAsync, targetWindow, focus,
                token, FieldProbeStage.Return));
        return result;
    }

    private static CacheRequest FieldRequest(bool locate)
    {
        // Запрашиваем метаданные одним вызовом. Текст, выделение и имя поля не запрашиваем.
        var request = new CacheRequest();
        request.Add(AutomationElement.ProcessIdProperty);
        request.Add(AutomationElement.IsPasswordProperty);
        request.Add(AutomationElement.HasKeyboardFocusProperty);
        request.Add(AutomationElement.IsEnabledProperty);
        request.Add(AutomationElement.ControlTypeProperty);
        request.Add(AutomationElement.ClassNameProperty);
        request.Add(ValuePattern.IsReadOnlyProperty);
        if (locate) request.Add(AutomationElement.BoundingRectangleProperty);
        return request;
    }

    internal static DictationField InspectAutomationField(Func<AutomationElement?> focused, nint focus, PasteMethod method,
        bool locate = false, PressClick? click = null, Func<bool>? stable = null)
    {
        var request = FieldRequest(locate);
        using var scope = request.Activate();
        var element = focused();
        var password = element?.GetCachedPropertyValue(AutomationElement.IsPasswordProperty, true);
        if (password is true) return new(FieldAccess.Sensitive);
        if (element is null) return default;
        var cachedId = element.GetCachedPropertyValue(AutomationElement.RuntimeIdProperty, true) as int[];
        var inactiveDocument = element.Cached.ControlType == ControlType.Document &&
            element.GetCachedPropertyValue(AutomationElement.HasKeyboardFocusProperty, true) is false;
        if (inactiveDocument)
        {
            // Electron и браузеры могут возвращать документ вместо вложенного
            // редактора. Проверяем его дерево, процесс и единственный фокус.
            if (password is not false || focus == 0 || stable?.Invoke() == false ||
                GameForegroundPolicy.GetWindowThreadProcessId(focus, out var host) == 0 ||
                host == 0 || element.Cached.ProcessId != host) return default;
            if (ReadFieldId(element) is not { Length: > 0 })
                return IsMessageHost(focus, out var process) && process == host
                    ? ChromiumAccessibleFocus.Inspect(focus, host, stable, click) : default;
            var recovered = ResolveDocumentFocus(element, request, focused, focus, stable, out element);
            if (recovered != FieldAccess.Writable || element is null) return new(recovered);
            password = element.GetCachedPropertyValue(AutomationElement.IsPasswordProperty, true);
            cachedId = ReadFieldId(element);
        }
        if (password is not false) return default;
        if (stable is not null && method == PasteMethod.ControlV &&
            element.GetCachedPropertyValue(AutomationElement.HasKeyboardFocusProperty, true) is not true)
            return default;
        // Некоторые хосты возвращают RuntimeId только по прямому запросу.
        // Сохраняем привязку к тому же объекту, в том числе при hit-test.
        var id = cachedId is { Length: > 0 } ? cachedId : ReadFieldId(element);
        if (id is not { Length: > 0 }) return default;
        var reported = element.Cached.ProcessId;
        var owner = ResolveFieldProcess(element, reported, focus);
        if (owner == 0) return default;
        var writable = IsWritable(element, method);
        var bounds = locate && element.GetCachedPropertyValue(AutomationElement.BoundingRectangleProperty, true)
            is System.Windows.Rect rectangle ? rectangle : System.Windows.Rect.Empty;
        var clicked = false;
        if (click.HasValue && writable && (bounds.IsEmpty || bounds.Width <= 0 || bounds.Height <= 0))
            return default;
        if (click is { } point && writable && !bounds.IsEmpty && bounds.Width > 0 && bounds.Height > 0 &&
            IsEditorType(element.Cached.ControlType))
        {
            // UIA и хук мыши используют физические координаты всего рабочего стола.
            // Отменённый страницей клик не должен отправлять текст старому редактору.
            var position = new System.Windows.Point(point.X, point.Y);
            if (!bounds.Contains(position)) return default;
            // В Chromium первый hit-test после перестройки страницы иногда
            // возвращает предыдущего соседа. Повторяем только поиск в точке,
            // не выбираем заново цель и не задерживаем старт аудиозахвата.
            for (var attempt = 0; attempt < 2 && !clicked; attempt++)
            {
                if (attempt != 0) Thread.Sleep(16);
                var hit = AutomationElement.FromPoint(position);
                // Текстовый узел может быть дочерним для редактора.
                // Не переходим через чужой редактор к общему контейнеру.
                for (var depth = 0; hit is not null && depth < ClickAncestorLimit; depth++)
                {
                    if (hit.GetCachedPropertyValue(AutomationElement.IsPasswordProperty, true) is true)
                        return new(FieldAccess.Sensitive);
                    if (element.Cached.ProcessId == hit.Cached.ProcessId &&
                        element.Cached.ControlType == hit.Cached.ControlType &&
                        ReadFieldId(hit) is { Length: > 0 } hitId && id.AsSpan().SequenceEqual(hitId))
                    {
                        clicked = true;
                        break;
                    }
                    var type = hit.Cached.ControlType;
                    if (attempt == 0 || depth == ClickAncestorLimit - 1 || IsEditorType(type) || IsClickBoundary(type)) break;
                    hit = TreeWalker.RawViewWalker.GetParent(hit, request);
                }
            }
            if (!clicked) return default;
        }
        // Edit сам по себе не доказывает однострочность, например WPF TextBox умеет оба режима.
        var single = element.Cached.ControlType == ControlType.Edit &&
            element.Cached.ClassName is "SearchBox" or "AutoSuggestBox" or "OmniboxViewViews";
        return new(writable ? FieldAccess.Writable : FieldAccess.ReadOnly, focus, id, single)
        {
            ProviderProcess = owner, ProcessFromWindow = reported == 0, ControlTypeId = element.Cached.ControlType.Id,
            ClickConfirmed = clicked,
            HighlightBounds = bounds,
            Monitor = !bounds.IsEmpty ? NativeMethods.MonitorForBounds(bounds) : 0
        };
    }

    private static bool IsMessageHost(nint focus, out uint pid)
    {
        pid = 0;
        if (focus == 0 || GameForegroundPolicy.GetWindowThreadProcessId(focus, out pid) == 0 || pid == 0)
            return false;
        var app = GameForegroundPolicy.Describe(pid);
        return ChromiumFieldWarmup.IsChromiumHost(app.ProcessName) ||
            ChromiumFieldWarmup.IsYandexBrowser(app.ProcessName, app.ExecutablePath);
    }

    // В некоторых сборках Chromium свойство в кэше UIA пустое. Обращаемся
    // к тому же объекту, не ищем новое поле при смене фокуса.
    private static int[]? ReadFieldId(AutomationElement element)
    {
        if (element.GetCachedPropertyValue(AutomationElement.RuntimeIdProperty, true) is int[] { Length: > 0 } id)
            return id;
        try { return element.GetRuntimeId(); }
        catch (System.Runtime.InteropServices.COMException e) when ((uint)e.HResult == 0x8000401A)
        {
            // CO_E_RUNAS_LOGON_FAILURE при недоступном сервере UIA.
            return null;
        }
    }

    // Chromium иногда возвращает документ страницы, хотя клавиатурный фокус у
    // вложенного редактора. У документа и редактора разные RuntimeId.
    internal readonly record struct FocusSnapshot(int Process, int[]? Id, ControlType? Type,
        bool? Password, bool? KeyboardFocus)
    {
        internal static FocusSnapshot Read(AutomationElement? element) => element is null ? default :
            new(element.Cached.ProcessId,
                ReadFieldId(element),
                element.Cached.ControlType,
                element.GetCachedPropertyValue(AutomationElement.IsPasswordProperty, true) as bool?,
                element.GetCachedPropertyValue(AutomationElement.HasKeyboardFocusProperty, true) as bool?);

        internal bool Matches(FocusSnapshot other) =>
            Process == other.Process && Type == other.Type && Id is { Length: > 0 } &&
            Id.AsSpan().SequenceEqual(other.Id);
    }

    private static FieldAccess ResolveDocumentFocus(AutomationElement document, CacheRequest request,
        Func<AutomationElement?> focused, nint focus, Func<bool>? stable, out AutomationElement? editor)
    {
        editor = null;
        var started = Stopwatch.GetTimestamp();
        var origin = FocusSnapshot.Read(document);
        if (origin.Id is not { Length: > 0 } ||
            !AutomationLiveEditTarget.BelongsToWindow(document, focus))
            return FieldAccess.Unknown;
        var condition = new PropertyCondition(AutomationElement.HasKeyboardFocusProperty, true);
        bool CanContinue() => stable?.Invoke() != false &&
            Stopwatch.GetElapsedTime(started) < FieldProbeLimiter.NormalBudget;
        AutomationElement? candidate = null;
        AutomationElement? verified = null;
        var result = FindDocumentEditor(origin, CanContinue, () =>
        {
            var matches = document.FindAll(TreeScope.Descendants, condition);
            if (matches.Count != 1) return (matches.Count, default);
            candidate = matches[0];
            return (1, FocusSnapshot.Read(candidate));
        }, () =>
        {
            var current = focused();
            if (current is not null) document = current;
            return FocusSnapshot.Read(current);
        }, () =>
        {
            verified = candidate!.GetUpdatedCache(request);
            return FocusSnapshot.Read(verified);
        });
        if (result == FieldAccess.Writable) editor = verified;
        return result;
    }

    internal static FieldAccess FindDocumentEditor(FocusSnapshot origin, Func<bool> canContinue,
        Func<(int Count, FocusSnapshot Element)> find, Func<FocusSnapshot> focused, Func<FocusSnapshot> refresh)
    {
        FocusSnapshot? previous = null;
        for (var attempt = 0; attempt < 2 && canContinue(); attempt++)
        {
            try
            {
                if (attempt != 0)
                {
                    var current = focused();
                    if (current.Password == true) return FieldAccess.Sensitive;
                    if (!origin.Matches(current) || current.KeyboardFocus != false || current.Password != false ||
                        !canContinue()) return FieldAccess.Unknown;
                }
                var matches = find();
                if (matches.Count == 0) continue;
                if (matches.Count != 1) return FieldAccess.Unknown;
                var first = matches.Element;
                if (first.Password == true) return FieldAccess.Sensitive;
                if (first.Password != false || first.KeyboardFocus != true || !canContinue() ||
                    previous is { } known && !known.Matches(first)) return FieldAccess.Unknown;
                previous = first;
                // Проверяем тот же редактор и тот же документ после обхода.
                var latest = focused();
                if (latest.Password == true) return FieldAccess.Sensitive;
                if (latest.Password != false || !(origin.Matches(latest) && latest.KeyboardFocus == false ||
                    first.Matches(latest) && latest.KeyboardFocus == true)) return FieldAccess.Unknown;
                var fresh = refresh();
                return ConfirmDocumentFocus(origin, first, latest, fresh, canContinue());
            }
            catch (ElementNotAvailableException)
            {
                // Chromium может заменить объект между FindAll и GetUpdatedCache.
                // Поиск повторяем только в том же документе с прежним RuntimeId редактора.
            }
        }
        return FieldAccess.Unknown;
    }

    private static FieldAccess ConfirmDocumentFocus(FocusSnapshot document, FocusSnapshot candidate,
        FocusSnapshot latest, FocusSnapshot fresh, bool stable)
    {
        if (document.Password == true || candidate.Password == true || latest.Password == true || fresh.Password == true)
            return FieldAccess.Sensitive;
        if (!stable || document.Type != ControlType.Document || document.KeyboardFocus != false ||
            document.Password != false || latest.Password != false ||
            document.Process <= 0 || document.Id is not { Length: > 0 } ||
            candidate.Process != document.Process || document.Id.AsSpan().SequenceEqual(candidate.Id) ||
            !IsEditorType(candidate.Type) ||
            candidate.KeyboardFocus != true || candidate.Password != false ||
            !candidate.Matches(fresh) || fresh.KeyboardFocus != true || fresh.Password != false)
            return FieldAccess.Unknown;
        return (document.Matches(latest) && latest.KeyboardFocus == false) ||
            (candidate.Matches(latest) && latest.KeyboardFocus == true && latest.Password == false)
            ? FieldAccess.Writable : FieldAccess.Unknown;
    }

    internal static uint ResolveFieldProcess(AutomationElement element, int reported, nint focus)
    {
        if (reported > 0) return (uint)reported;
        // Edge может вернуть ноль на всём пути до корня. Нельзя подставлять PID
        // активного окна, пока не доказано, что элемент находится в его дереве.
        if (reported != 0 || focus == 0 ||
            GameForegroundPolicy.GetWindowThreadProcessId(focus, out var owner) == 0 || owner == 0)
            return 0;
        return AutomationLiveEditTarget.BelongsToWindow(element, focus) ? owner : 0;
    }

    private static bool IsEditorType(ControlType? type) =>
        type == ControlType.Edit || type == ControlType.Document || type == ControlType.ComboBox;

    private static bool IsClickBoundary(ControlType type) =>
        type == ControlType.Button || type == ControlType.MenuItem || type == ControlType.Window ||
        type == ControlType.Hyperlink || type == ControlType.ListItem || type == ControlType.CheckBox ||
        type == ControlType.RadioButton || type == ControlType.TabItem || type == ControlType.ScrollBar;

    private static bool IsWritable(AutomationElement element, PasteMethod method)
    {
        if (!element.Cached.IsEnabled) return false;
        // Терминал публикует буфер вывода только для чтения, ввод принимает по сочетанию клавиш.
        if (method is PasteMethod.ControlShiftV or PasteMethod.ShiftInsert) return true;
        var type = element.Cached.ControlType;
        if (!IsEditorType(type)) return false;
        if (element.GetCachedPropertyValue(ValuePattern.IsReadOnlyProperty, true) is bool readOnly)
            return !readOnly;
        return type != ControlType.ComboBox && element.TryGetCurrentPattern(TextPattern.Pattern, out var provider) &&
            provider is TextPattern pattern &&
            pattern.DocumentRange.GetAttributeValue(TextPattern.IsReadOnlyAttribute) is false;
    }
}
