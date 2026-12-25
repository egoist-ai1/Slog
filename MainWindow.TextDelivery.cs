using System.Windows.Automation;
using Egoist.Voice.Core;
using Egoist.Voice.Services;

namespace Egoist.Voice;

public partial class MainWindow
{
    // Ограничиваем число одновременных UIA-вызовов, но не блокируем все будущие диктовки,
    // если одно целевое окно зависло и ушло за бюджет.
    private static readonly FieldProbeLimiter FieldChecks = new();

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
            var result = await DeliverToOriginAsync(take, initial, text, token);
            if (!result.MayReconfirm) return result;
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
            if (take.RecordingFocus is not { HasPassiveOverlay: true } watch ||
                !ReferenceEquals(_latestTake, take) || !watch.CanResume(initial, waiting: true))
                return result;
            // Максимум один перехват окном и один отдельный blur после доказанного
            // возврата. После любой попытки отправить ввод MayReconfirm всегда false.
            if (canRecoverEditor && watch.ReturnDisturbed)
                canRecoverEditor = false;
            else if (!canRecoverWindow)
                return result;
            canRecoverWindow = false;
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
                () => inspect(active, focus, token, FieldProbeStage.Return), token);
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
        async Task<DictationField> Confirm(CancellationToken ct)
        {
            var window = _interactionHooks.CaptureForegroundTarget();
            var current = await inspect(window, GetFocusedChildWindow(window), ct, FieldProbeStage.Confirmation)
                .ConfigureAwait(false);
            if (watch is null || current.Access is FieldAccess.Sensitive or FieldAccess.Unknown) return current;
            // Обрабатываем ожидающее событие смены фокуса до передачи снимка службе вставки.
            return await Dispatcher.InvokeAsync(() => Invalidated(current.ProcessFromWindow) ? default : current,
                System.Windows.Threading.DispatcherPriority.Background, ct);
        }

        bool OriginStable() => !virtualField || take.QueueFocus?.InterveningInput != true &&
            (resuming ? resumeAllowed && CanResumeNow() : recording?.Changed != true);
        bool StillFocused() => OriginStable() && !Invalidated() && active == take.TargetWindow &&
            _interactionHooks.CaptureForegroundTarget() == take.TargetWindow &&
            GetFocusedChildWindow(take.TargetWindow) == focus;
        // Подтверждение свежего UIA-элемента выполняется после подготовки буфера, перед каждой записью.
        return await _delivery.DeliverToFieldAsync(text, take.TargetWindow, initial, StillFocused, token, Confirm,
            () => !Invalidated(), take.QueueFocus);
    }

    private static nint GetFocusedChildWindow(nint targetWindow) => NativeLiveEditTarget.FocusForWindow(targetWindow);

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
                if (stage == FieldProbeStage.Initial)
                {
                    var tick = unchecked((uint)Environment.TickCount);
                    if (element is not null && MatchesFocus()) sampleTick = tick;
                }
                return element;
            }, focus, policy.Method, locate: stage == FieldProbeStage.Initial, click: click);
            if (field.Access == FieldAccess.Sensitive) return field;
            if (stage == FieldProbeStage.Initial)
                return sampleTick.HasValue ? field with { FocusSampleTick = sampleTick } : default;
            return MatchesFocus() ? field : default;
        }, token, stage, watch?.Available == true ? watch.ConfirmInitialAsync : null, recording)
            .ConfigureAwait(stage == FieldProbeStage.Initial);
        if (stage == FieldProbeStage.Initial && recording is not null && !token.IsCancellationRequested)
            recording.TrackReturns(result, () => InspectFieldAsync(targetWindow, focus, token, FieldProbeStage.Return));
        return result;
    }

    internal static DictationField InspectAutomationField(Func<AutomationElement?> focused, nint focus, PasteMethod method,
        bool locate = false, PressClick? click = null)
    {
        // Запрашиваем метаданные одним вызовом. Текст, выделение и имя поля не запрашиваем.
        var request = new CacheRequest();
        request.Add(AutomationElement.ProcessIdProperty);
        request.Add(AutomationElement.IsPasswordProperty);
        request.Add(AutomationElement.IsEnabledProperty);
        request.Add(AutomationElement.ControlTypeProperty);
        request.Add(AutomationElement.ClassNameProperty);
        request.Add(ValuePattern.IsReadOnlyProperty);
        if (locate) request.Add(AutomationElement.BoundingRectangleProperty);
        using var scope = request.Activate();
        var element = focused();
        var password = element?.GetCachedPropertyValue(AutomationElement.IsPasswordProperty, true);
        if (password is true) return new(FieldAccess.Sensitive);
        if (password is not false || element is null) return default;
        var id = element.GetCachedPropertyValue(AutomationElement.RuntimeIdProperty, true) as int[];
        if (id is not { Length: > 0 }) return default;
        var reported = element.Cached.ProcessId;
        var owner = ResolveFieldProcess(element, reported, focus);
        if (owner == 0) return default;
        var writable = IsWritable(element, method);
        var bounds = locate && element.GetCachedPropertyValue(AutomationElement.BoundingRectangleProperty, true)
            is System.Windows.Rect rectangle ? rectangle : System.Windows.Rect.Empty;
        var clicked = false;
        if (click is { } point && writable && !bounds.IsEmpty && bounds.Width > 0 && bounds.Height > 0 &&
            (element.Cached.ControlType == ControlType.Edit || element.Cached.ControlType == ControlType.ComboBox))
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
                for (var depth = 0; hit is not null && depth < 4; depth++)
                {
                    if (hit.GetCachedPropertyValue(AutomationElement.IsPasswordProperty, true) is true)
                        return new(FieldAccess.Sensitive);
                    if (hit.GetCachedPropertyValue(AutomationElement.RuntimeIdProperty, true) is int[] hitId &&
                        id.AsSpan().SequenceEqual(hitId))
                    {
                        clicked = true;
                        break;
                    }
                    var type = hit.Cached.ControlType;
                    if (attempt == 0 || depth == 3 || type == ControlType.Edit ||
                        type == ControlType.ComboBox || type == ControlType.Document) break;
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
            Monitor = !bounds.IsEmpty ? NativeMethods.MonitorForBounds(bounds) : 0
        };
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

    private static bool IsWritable(AutomationElement element, PasteMethod method)
    {
        if (!element.Cached.IsEnabled) return false;
        // Терминал публикует буфер вывода только для чтения, ввод принимает по сочетанию клавиш.
        if (method is PasteMethod.ControlShiftV or PasteMethod.ShiftInsert) return true;
        var type = element.Cached.ControlType;
        if (type != ControlType.Edit && type != ControlType.Document && type != ControlType.ComboBox)
            return false;
        if (element.GetCachedPropertyValue(ValuePattern.IsReadOnlyProperty, true) is bool readOnly)
            return !readOnly;
        return element.TryGetCurrentPattern(TextPattern.Pattern, out var provider) &&
            provider is TextPattern pattern &&
            pattern.DocumentRange.GetAttributeValue(TextPattern.IsReadOnlyAttribute) is false;
    }
}
