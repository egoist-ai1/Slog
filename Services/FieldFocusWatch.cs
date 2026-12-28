using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace Egoist.Voice.Services;

// Только для начального снимка сразу после клика. Не попадает в журнал или историю.
internal readonly record struct PressClick(int X, int Y, uint Down, uint Press)
{
    internal bool Covers(uint time) => unchecked(time - Down) <= unchecked(Press - Down) + 64;
}

internal enum FieldInputAction { None, Button, Keyboard, UnmatchedInput }

// В Chromium у разных полей часто один HWND. Пока UIA готовит снимок,
// замечаем смену фокуса в целевом процессе, не запрашивая имя или текст элемента.
internal sealed class FieldFocusWatch : IDisposable
{
    private const uint ObjectFocus = 0x8005;
    private const uint SystemForeground = 0x0003;
    private readonly WinEventProc _callback;
    private readonly nint _hook;
    private readonly nint _childHook;
    private readonly nint _foregroundHook;
    private readonly bool _trackForeground;
    private readonly uint _childProcess;
    private readonly uint _process;
    private readonly Func<uint?> _lastInput;
    private readonly uint? _initialInput;
    private readonly FieldFocusWatch? _pointer;
    private volatile bool _changed;
    private int _actions;
    private int _firstAction;
    private int _heldShortcut;
    private FieldFocusWatch[]? _earlierInputs;
    private const uint MaxInputLagMs = 32;
    // Хук может дать отдельную метку на каждую миллисекунду. Обе границы
    // включены, поэтому 16 ячеек теряли реальное движение уже через 16 мс.
    private const int InputSlots = (int)MaxInputLagMs + 1;
    [InlineArray(InputSlots)]
    private struct InputTicks { private uint _first; }
    private struct InputHistory
    {
        private InputTicks _ticks;
        private int _head;
        private int _count;

        // Один поток хука публикует метку раньше, чем Windows обновит GetLastInputInfo.
        internal void Note(uint tick)
        {
            if (_count != 0 && _ticks[_head] == tick) return;
            var next = (_head + 1) % InputSlots;
            Volatile.Write(ref _ticks[next], tick);
            Volatile.Write(ref _head, next);
            if (_count < InputSlots) Volatile.Write(ref _count, _count + 1);
        }

        internal bool Contains(uint tick)
        {
            var count = Volatile.Read(ref _count);
            if (count == 0) return false;
            var head = Volatile.Read(ref _head);
            if (unchecked(Volatile.Read(ref _ticks[head]) - tick) > MaxInputLagMs) return false;
            // Совпасть должна сама метка. Временная близость не подтверждает ввод.
            for (var i = 0; i < count; i++)
            {
                var slot = (head + InputSlots - i) % InputSlots;
                if (Volatile.Read(ref _ticks[slot]) == tick) return true;
            }
            return false;
        }
    }

    // У мыши и клавиатуры разные потоки. Пакет клавиш первого слова не должен
    // вытеснить метку нажатия Mouse 4 или считаться движением при доставке.
    private InputHistory _movements;
    private InputHistory _injectedKeys;
    private long _triggerTick = -1;
    private long _physicalRelease;
    internal long PhysicalRelease => Interlocked.Read(ref _physicalRelease);
    internal void SetPhysicalRelease(long timestamp) => Interlocked.Exchange(ref _physicalRelease, timestamp);
    private long _previousTriggerTick = -1;
    private volatile bool _pointerFinished;
    private sealed record CancelArea(nint Handle, int X, int Y, int Right, int Bottom);
    private volatile CancelArea? _cancelArea;
    private bool _cancelPressed;
    private volatile bool _disposed;
    private long _handoffTick = -1;
    private uint _firstFocusEventTime;
    private uint? _episodeStarted;
    private uint _latestFocusEvent;
    private bool _acceptedClick;
    private int _focusVersion;
    private DispatcherTimer? _settle;
    private Func<Task<DictationField>>? _recheck;
    private DictationField _origin;
    private bool _checking;
    private long _sampleCompleted;
    private uint? _releaseInput;
    private uint _releasedAt;
    private uint? _awaySince;
    private nint _passiveWindow;
    private volatile bool _ambiguous;
    private bool _foregroundReturned;
    private bool _verifiedReturn;
    private const int TransientMs = 220;
    private const int PassiveReturnMs = 1000;
    private const int SettleMs = 96;

    internal FieldFocusWatch(uint process, nint target, Func<uint?>? lastInput = null, uint childProcess = 0,
        bool nativeMessageLoop = false, bool trackForeground = false, FieldFocusWatch? pointer = null,
        PressClick? click = null)
    {
        _process = process;
        _trackForeground = trackForeground;
        _childProcess = childProcess != process ? childProcess : 0;
        _lastInput = lastInput ?? NativeMethods.LastInputTick;
        _initialInput = _lastInput();
        _pointer = pointer;
        Click = click ?? pointer?.Click;
        _callback = (_, eventId, hwnd, _, _, _, eventTime) =>
        {
            // Запоздавшее уведомление о переходе до запуска наблюдателя WPF тоже важно.
            var until = Volatile.Read(ref _handoffTick);
            if (until >= 0 && unchecked((int)(eventTime - (uint)until)) > 0) return;
            if (eventId == SystemForeground)
            {
                if (hwnd == target && !_awaySince.HasValue) return;
                ObserveForeground(hwnd == target, eventTime, hwnd);
            }
            else if (hwnd != 0 && hwnd != target && !IsChild(target, hwnd)) return;
            ObserveFocusChange(eventTime, hwnd != 0);
        };
        // Уведомления и снятие подписки должны выполняться на одном потоке с очередью сообщений.
        if (process != 0 && (nativeMessageLoop || SynchronizationContext.Current is DispatcherSynchronizationContext))
        {
            _hook = SetWinEventHook(ObjectFocus, ObjectFocus, 0, _callback, process, 0, 0);
            if (_childProcess != 0)
                _childHook = SetWinEventHook(ObjectFocus, ObjectFocus, 0, _callback, _childProcess, 0, 0);
            if (trackForeground)
                _foregroundHook = SetWinEventHook(SystemForeground, SystemForeground, 0, _callback, 0, 0, 0);
        }
    }

    internal bool Available => !_disposed && _hook != 0 && (_childProcess == 0 || _childHook != 0) &&
        (!_trackForeground || _foregroundHook != 0) && _initialInput.HasValue;
    internal bool Changed => _changed;
    internal PressClick? Click { get; }
    internal bool PendingClick => Click is { } click && !_ambiguous && !InterveningInput &&
        Volatile.Read(ref _focusVersion) == 1 && click.Covers(_firstFocusEventTime);
    internal bool RejectsOrigin(DictationField field) => Changed && !(field.ClickConfirmed && PendingClick);
    internal int ActionVersion => Volatile.Read(ref _actions);
    internal bool InterveningInput => FirstAction != FieldInputAction.None;

    // Соседнее поле может получить и вернуть фокус за один такт Chromium,
    // без EVENT_OBJECT_FOCUS. Любой следующий клик отменяет подтверждение.
    internal FieldInputAction FirstAction => (FieldInputAction)Volatile.Read(ref _firstAction);

    internal void TrackHeldShortcut(int virtualKey) => Volatile.Write(ref _heldShortcut, virtualKey);

    internal void ObserveKey(int virtualKey, bool down)
    {
        // MOD_NOREPEAT фильтрует WM_HOTKEY, но не повторные нажатия
        // удерживаемой клавиши. После первого Up она снова является вводом.
        if (!down)
            Interlocked.CompareExchange(ref _heldShortcut, 0, virtualKey);
        else if (virtualKey != Volatile.Read(ref _heldShortcut))
            NoteAction(FieldInputAction.Keyboard);
    }
    internal void NoteAction(FieldInputAction source = FieldInputAction.Button)
    {
        MarkInput(source);
        if (Volatile.Read(ref _earlierInputs) is { } earlier)
            foreach (var previous in earlier) previous.MarkInput(source);
    }

    // Хук следит за последним нажатием, но ввод прерывает и более ранние
    // фразы в очереди. Передаём только факт ввода, без рекурсивной рассылки.
    internal void IncludePendingInputs(FieldFocusWatch[] earlier)
    {
        Volatile.Write(ref _earlierInputs, earlier);
        if (FirstAction is not FieldInputAction.None)
            foreach (var previous in earlier) previous.MarkInput(FirstAction);
    }

    private void MarkInput(FieldInputAction source)
    {
        Interlocked.CompareExchange(ref _firstAction, (int)source, (int)FieldInputAction.None);
        Interlocked.Increment(ref _actions);
    }

    internal void NoteTrigger(uint tick)
    {
        var current = Volatile.Read(ref _triggerTick);
        if (current == tick) return;
        Volatile.Write(ref _previousTriggerTick, current);
        Volatile.Write(ref _triggerTick, tick);
    }
    internal void NoteLeftRelease(int x, int y, uint tick)
    {
        if (ObserveCancelClick(x, y, tick, down: false)) return;
        if (Click is { } click && click.X == x && click.Y == y && unchecked(tick - click.Down) <= 500)
            NoteMovement(tick);
        else
            NoteAction();
    }

    internal void TrackCancelArea(nint handle, int x, int y, int right, int bottom)
    {
        if (_cancelArea is { } old && old.Handle == handle && old.X == x && old.Y == y &&
            old.Right == right && old.Bottom == bottom) return;
        _cancelArea = handle == 0 ? null : new(handle, x, y, right, bottom);
    }

    internal bool ContainsCancelPoint(int x, int y, nint window) =>
        _cancelArea is { } area && area.Handle == window &&
        x >= area.X && y >= area.Y && x < area.Right && y < area.Bottom;

    // Сама капсула не получает фокус. Только нажатие и отпускание на её кнопке
    // не прерывают откат. При перекрытии окна одного совпадения координат мало.
    internal bool ObserveCancelClick(int x, int y, uint tick, bool down)
    {
        var pending = _cancelPressed;
        _cancelPressed = false;
        if ((!down && !pending) || _cancelArea is null) return false;
        if (!ContainsCancelPoint(x, y, WindowFromPoint(new System.Drawing.Point(x, y))))
        {
            if (pending) NoteAction();
            return false;
        }
        _cancelPressed = down;
        NoteTrigger(tick);
        return true;
    }

    [DllImport("user32.dll")]
    private static extern nint WindowFromPoint(System.Drawing.Point point);
    internal void FinishPointer()
    {
        _pointerFinished = true;
        Volatile.Write(ref _earlierInputs, null);
    }
    internal bool PointerFinished => _pointerFinished;

    internal void NoteMovement(uint tick) => _movements.Note(tick);
    internal void NoteInjectedKey(uint tick) => _injectedKeys.Note(tick);

    internal bool IsMovement(uint? tick) =>
        tick is { } input && _movements.Contains(input) && !InterveningInput;

    private bool IsOwnInput(uint? tick)
    {
        if (InterveningInput || tick is not { } input) return false;
        var trigger = Volatile.Read(ref _triggerTick);
        return input == trigger || (trigger >= 0 && unchecked((uint)trigger - input) <= MaxInputLagMs &&
            input == Volatile.Read(ref _previousTriggerTick)) ||
            (_injectedKeys.Contains(input) || _movements.Contains(input)) && !InterveningInput;
    }

    internal void ObserveFocusChange(uint eventTime, bool knownWindow)
    {
        if (!_changed || _acceptedClick)
        {
            _firstFocusEventTime = eventTime;
            _acceptedClick = false;
        }
        _episodeStarted ??= eventTime;
        _latestFocusEvent = eventTime;
        _focusVersion++;
        // Время callback может отставать от события, если занят диспетчер.
        var input = _lastInput();
        if (!knownWindow || input != (_releaseInput ?? _initialInput) && _pointer?.IsOwnInput(input) != true ||
            unchecked(eventTime - _episodeStarted.Value) > TransientMs)
            _ambiguous = true;
        _changed = true;
        ScheduleRecheck();
    }

    // Отдельные краткие сбросы фокуса в длинной фразе не складываются
    // в один уход, только если между ними UIA подтвердила исходное поле.
    internal void TrackReturns(DictationField origin, Func<Task<DictationField>> recheck)
    {
        if (_disposed || _releaseInput.HasValue || _pointer is null ||
            origin.Access != FieldAccess.Writable || origin.RuntimeId is not { Length: > 0 }) return;
        _origin = origin;
        _recheck = recheck;
        if (_changed) ScheduleRecheck();
    }

    private void ScheduleRecheck()
    {
        if (_recheck is null || _awaySince.HasValue || _checking || !CanKeepSample(_origin, false) ||
            _pointer?.InterveningInput == true) return;
        if (_settle is null)
        {
            _settle = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(SettleMs) };
            _settle.Tick += RecheckAfterReturn;
        }
        _settle.Stop();
        _settle.Start();
    }

    private async void RecheckAfterReturn(object? sender, EventArgs args)
    {
        _settle?.Stop();
        if (_recheck is not { } probe || _pointer?.InterveningInput == true || !CanKeepSample(_origin, false)) return;
        var version = _focusVersion;
        _checking = true;
        try
        {
            var current = await probe();
            if (_recheck is null || _disposed) return;
            // Браузер успел вернуть фокус окну, но ещё не восстановил редактор.
            // Если не закрыть этот эпизод, следующий сброс через несколько
            // секунд будет принят за один долгий уход из поля.
            if (version == _focusVersion && current.IsTransientContainerFor(_origin) &&
                _pointer?.InterveningInput == false && CanKeepSample(_origin, false))
            {
                await Task.Delay(32);
                if (_recheck is null || _disposed || version != _focusVersion ||
                    _pointer.InterveningInput || !CanKeepSample(_origin, false)) return;
                current = await probe();
                if (_recheck is null || _disposed) return;
            }
            if (current.Access is FieldAccess.Sensitive ||
                current.Access == FieldAccess.Writable && !_origin.IsSameField(current))
                _ambiguous = true;
            if (version == _focusVersion && current.Access == FieldAccess.Writable &&
                _origin.IsSameField(current) && _pointer?.InterveningInput != true && CanKeepSample(_origin, false))
                _episodeStarted = null;
        }
        catch (OperationCanceledException) { }
        catch (Exception) { AppLog.Write("Field probe unavailable: stage=Return, reason=provider"); }
        finally
        {
            _checking = false;
            if (version != _focusVersion) ScheduleRecheck();
        }
    }

    private void StopRechecks()
    {
        _recheck = null;
        if (_settle is null) return;
        _settle.Stop();
        _settle.Tick -= RecheckAfterReturn;
        _settle = null;
    }

    internal void CheckHeldInput()
    {
        // Таймер страхует только пропущенное первое событие. После реального
        // клика дублирующая отметка здесь обесценила бы новый адрес поля.
        if (InterveningInput) return;
        var last = _lastInput();
        if (last.HasValue && last != _initialInput && !IsOwnInput(last))
            NoteAction(FieldInputAction.UnmatchedInput);
    }

    // EVENT_OBJECT_FOCUS одного процесса не видит момент ухода в другое окно.
    // Время события Windows учитывает и задержку очереди диспетчера.
    internal void ObserveForeground(bool original, uint eventTime, nint window = 0)
    {
        if (!original)
        {
            if (_foregroundReturned) _ambiguous = true;
            // Mouse Up подтверждается с задержкой. Сохраним окно-кандидат до
            // NoteReleaseAt, где сверим время WinEvent с физическим отпусканием.
            if (_awaySince.HasValue)
            {
                if (_passiveWindow != 0 && window != _passiveWindow) _ambiguous = true;
                return;
            }
            if (_trackForeground && !_foregroundReturned && !_ambiguous && !_episodeStarted.HasValue &&
                _pointer is { InterveningInput: false } && Volatile.Read(ref _sampleCompleted) > 0 &&
                (!_releaseInput.HasValue || unchecked((int)(eventTime - _releasedAt)) >= 0))
                _passiveWindow = window;
            // При занятом диспетчере короткий blur редактора и последующий
            // оверлей приходят одной пачкой. У окна своя пара границ WinEvent.
            // Не сбрасываем флаг неоднозначности или первую метку смены поля.
            if (!_foregroundReturned && _pointer is { InterveningInput: false } &&
                Volatile.Read(ref _sampleCompleted) > 0 && _episodeStarted is { } start &&
                _latestFocusEvent != start && unchecked(eventTime - _latestFocusEvent) <= TransientMs)
                _episodeStarted = eventTime;
            _awaySince = eventTime;
        }
        else if (_awaySince is { } left)
        {
            _foregroundReturned = true;
            if (!_releaseInput.HasValue) _passiveWindow = 0;
            if (unchecked(eventTime - left) > ForegroundBudgetMs) _ambiguous = true;
            // События редактора при возврате отсчитываются от возврата, без
            // включения времени показа чужого окна в 220 мс смены поля.
            if (_passiveWindow != 0 && _episodeStarted == left) _episodeStarted = eventTime;
            _awaySince = null;
        }
    }

    private int ForegroundBudgetMs => HasPassiveOverlay ? PassiveReturnMs : TransientMs;
    internal bool HasPassiveOverlay => _releaseInput.HasValue && _passiveWindow != 0 && !_ambiguous;

    internal bool ReturnDisturbed => HasPassiveOverlay && _verifiedReturn && _episodeStarted.HasValue;

    internal int FocusVersion => _focusVersion;

    internal bool EditorInterruptedSince(int version) =>
        _focusVersion != version && _episodeStarted.HasValue && !_foregroundReturned && !_awaySince.HasValue &&
        !_ambiguous && _releaseInput.HasValue && _pointer is { InterveningInput: false } &&
        Volatile.Read(ref _sampleCompleted) > 0 && unchecked((int)(_latestFocusEvent - _releasedAt)) >= 0;

    internal bool CanWaitForOverlay(nint active, uint now) =>
        HasPassiveOverlay && active == _passiveWindow && _awaySince is { } left &&
        unchecked(now - left) < PassiveReturnMs && !_disposed &&
        _pointer is { InterveningInput: false };

    // Запоминаем только время готовности метаданных на рабочем потоке.
    // Решение о пригодности поля остаётся за ConfirmInitialAsync в диспетчере.
    internal void NoteSample(DictationField field)
    {
        if (field.Access == FieldAccess.Writable && field.Focus != 0 && field.FocusSampleTick.HasValue &&
            field.ProviderProcess != 0 && field.RuntimeId is { Length: > 0 })
            Volatile.Write(ref _sampleCompleted, field.ObservedAt);
    }

    internal bool SampleReadyBy(long releaseTimestamp)
    {
        var sampled = Volatile.Read(ref _sampleCompleted);
        return sampled > 0 && sampled <= releaseTimestamp && Available && !_ambiguous &&
               _pointer?.InterveningInput != true;
    }

    // Только подписка записи. Отпускание PTT само может обновить LastInputInfo.
    internal void NoteRelease(long releaseTimestamp) =>
        NoteReleaseAt(unchecked((uint)(Environment.TickCount -
            (long)Stopwatch.GetElapsedTime(releaseTimestamp).TotalMilliseconds)));

    internal void NoteReleaseAt(uint releaseTick)
    {
        TrackHeldShortcut(0);
        StopRechecks();
        _releasedAt = releaseTick;
        if (_awaySince is { } left && unchecked((int)(left - releaseTick)) < 0) _passiveWindow = 0;
        _releaseInput = _lastInput();
        if (_releaseInput is not { } input) { _ambiguous = true; return; }
        if (input == _initialInput || _pointer?.IsOwnInput(input) == true) return;
        // GetLastInputInfo и часы записи квантуются по-разному.
        if (Math.Abs((long)unchecked((int)(input - releaseTick))) > 20) _ambiguous = true;
    }

    private bool CanKeepSample(DictationField initial, bool waiting) =>
        (!_awaySince.HasValue || waiting && unchecked((uint)Environment.TickCount - _awaySince.Value) <= ForegroundBudgetMs) &&
        Available && !_ambiguous &&
        initial.Access == FieldAccess.Writable && initial.Focus != 0 && initial.ObservedAt > 0 &&
        initial.ProviderProcess != 0 && initial.RuntimeId is { Length: > 0 } &&
        initial.FocusSampleTick is { } sample && (!_changed || _acceptedClick || unchecked((int)(_firstFocusEventTime - sample)) > 0 ||
            initial.ClickConfirmed && PendingClick);

    // A pending return probe is cancelled on release. Chromium can still
    // report the document instead of the original editor during that frame.
    // Wait only for the remainder of the existing grace period. This does
    // not clear ambiguity, reset the episode or authorize a different field.
    internal int RemainingSettleMs(uint now)
    {
        if (!_episodeStarted.HasValue || _ambiguous || _disposed) return 0;
        var elapsed = unchecked(now - _latestFocusEvent);
        return elapsed < SettleMs ? SettleMs - (int)elapsed : 0;
    }

    // При возврате окна запрос UIA сам может вызвать отложенное событие
    // фокуса. Дождаться его до создания строгой подписки на время вставки.
    internal async Task<FieldAccess> VerifyReturnedEditorAsync(DictationField initial,
        Func<Task<DictationField>> probe, CancellationToken token)
    {
        for (int attempt = 0; attempt < 2 && HasPassiveOverlay && CanResume(initial); attempt++)
        {
            token.ThrowIfCancellationRequested();
            var version = _focusVersion;
            var current = await probe();
            if (current.Access == FieldAccess.Sensitive) return FieldAccess.Sensitive;
            if (current.Access == FieldAccess.Writable && !initial.IsSameField(current))
                return FieldAccess.Unknown;
            if (current.Access == FieldAccess.ReadOnly && current.ControlTypeId != System.Windows.Automation.ControlType.Group.Id &&
                current.ControlTypeId != System.Windows.Automation.ControlType.Document.Id)
                return FieldAccess.Unknown;

            // Только после перехвата. При новом событии ждём остаток тишины
            // от его метки. Вторая попытка не продлевает окно ещё раз.
            if (attempt == 0) await Task.Delay(16, token);
            await Dispatcher.Yield(DispatcherPriority.Background);
            if (!CanResume(initial)) return FieldAccess.Unknown;
            var settle = RemainingSettleMs(unchecked((uint)Environment.TickCount));
            if (version == _focusVersion && settle == 0 && current.Access == FieldAccess.Writable)
            {
                // Как в RecheckAfterReturn, закрываем только доказанный эпизод.
                // Последующий blur редактора имеет собственную границу в 220 мс.
                _episodeStarted = null;
                _verifiedReturn = true;
                return FieldAccess.Writable;
            }
            if (attempt == 0) await Task.Delay(Math.Max(settle + 16, 80), token);
        }
        return FieldAccess.Unknown;
    }

    internal bool CanResume(DictationField initial, bool waiting = false)
    {
        var input = _lastInput();
        return _releaseInput.HasValue && (_releaseInput == input || _pointer?.IsMovement(input) == true) &&
               _pointer?.InterveningInput != true && CanKeepSample(initial, waiting);
    }

    internal void HandOffToRecording() =>
        Volatile.Write(ref _handoffTick, unchecked((uint)Environment.TickCount));

    // Chromium может объединить быстрые переходы A → B → A в одно состояние.
    // При отсутствии PID у UIA дополнительно проверяем ввод в пределах самого запроса.
    internal bool Invalidated(DictationField field, bool requireStableInput = false)
    {
        if (_changed) return true;
        if (!field.ProcessFromWindow && !requireStableInput) return false;
        var input = _lastInput();
        return input != _initialInput && _pointer?.IsMovement(input) != true;
    }

    internal async ValueTask<bool> ConfirmInitialAsync(DictationField field, bool delayed)
    {
        // Вложенный провайдер может не посылать WinEvent от имени процесса окна.
        // Для позднего ответа дополнительно требуем тот же PID и отсутствие нового ввода.
        if (!Available || field.ProviderProcess == 0 ||
            (field.ProviderProcess != _process && (delayed || field.ProviderProcess != _childProcess))) return false;
        // Ответ UIA и событие фокуса могут попасть в очередь почти одновременно.
        // Сначала даём потоку обработать уже ожидающие уведомления Windows.
        await Dispatcher.Yield(DispatcherPriority.Background);
        if (_pointer?.InterveningInput == true) return false;
        if (field.ClickConfirmed && PendingClick && !_foregroundReturned && !_awaySince.HasValue)
        {
            _acceptedClick = true;
            _episodeStarted = null;
        }
        if (_releaseInput.HasValue)
            return field.ObservedAt == Volatile.Read(ref _sampleCompleted) && CanResume(field, waiting: true);
        if (!Invalidated(field, delayed)) return true;
        var input = _lastInput();
        return (input == _initialInput || _pointer?.IsOwnInput(input) == true) &&
               CanKeepSample(field, waiting: true);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopRechecks();
        if (_foregroundHook != 0) UnhookWinEvent(_foregroundHook);
        if (_childHook != 0) UnhookWinEvent(_childHook);
        if (_hook != 0) UnhookWinEvent(_hook);
        GC.KeepAlive(_callback);
    }

    private delegate void WinEventProc(nint hook, uint eventId, nint window, int objectId, int childId,
        uint threadId, uint eventTime);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsChild(nint parent, nint child);

    [DllImport("user32.dll")]
    private static extern nint SetWinEventHook(uint first, uint last, nint module, WinEventProc callback,
        uint processId, uint threadId, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWinEvent(nint hook);
}
