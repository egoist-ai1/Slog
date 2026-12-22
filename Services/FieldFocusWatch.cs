using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace Egoist.Voice.Services;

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
    private volatile bool _interveningInput;
    private long _lastMovement = -1;
    private volatile bool _disposed;
    private long _handoffTick = -1;
    private uint _firstFocusEventTime;
    private long _sampleCompleted;
    private uint? _releaseInput;
    private uint? _awaySince;
    private volatile bool _ambiguous;
    private bool _foregroundReturned;
    private const int TransientMs = 220;

    internal FieldFocusWatch(uint process, nint target, Func<uint?>? lastInput = null, uint childProcess = 0,
        bool nativeMessageLoop = false, bool trackForeground = false, FieldFocusWatch? pointer = null)
    {
        _process = process;
        _trackForeground = trackForeground;
        _childProcess = childProcess != process ? childProcess : 0;
        _lastInput = lastInput ?? NativeMethods.LastInputTick;
        _initialInput = _lastInput();
        _pointer = pointer;
        _callback = (_, eventId, hwnd, _, _, _, eventTime) =>
        {
            // Запоздавшее уведомление о переходе до запуска наблюдателя WPF тоже важно.
            var until = Volatile.Read(ref _handoffTick);
            if (until >= 0 && unchecked((int)(eventTime - (uint)until)) > 0) return;
            if (eventId == SystemForeground)
            {
                if (hwnd == target && !_awaySince.HasValue) return;
                ObserveForeground(hwnd == target, eventTime);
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
    internal bool InterveningInput => _interveningInput;

    // Соседнее поле может получить и вернуть фокус за один такт Chromium,
    // без EVENT_OBJECT_FOCUS. Не запоминаем ни клавиши, ни координаты.
    internal void NoteClick() => _interveningInput = true;
    internal void NoteMovement(uint tick) => Volatile.Write(ref _lastMovement, tick);
    private bool IsMovement(uint? tick) => tick.HasValue && tick.Value == Volatile.Read(ref _lastMovement);

    internal void ObserveFocusChange(uint eventTime, bool knownWindow)
    {
        if (!_changed) _firstFocusEventTime = eventTime;
        // Время callback может отставать от события, если занят диспетчер.
        var input = _lastInput();
        if (!knownWindow || input != (_releaseInput ?? _initialInput) && _pointer?.IsMovement(input) != true ||
            unchecked(eventTime - _firstFocusEventTime) > TransientMs)
            _ambiguous = true;
        _changed = true;
    }

    internal void CheckHeldInput()
    {
        var last = _lastInput();
        if (last.HasValue && last != _initialInput && !IsMovement(last))
            _interveningInput = true;
    }

    // EVENT_OBJECT_FOCUS одного процесса не видит момент ухода в другое окно.
    // Время события Windows учитывает и задержку очереди диспетчера.
    internal void ObserveForeground(bool original, uint eventTime)
    {
        if (!original)
        {
            if (_foregroundReturned) _ambiguous = true;
            _awaySince ??= eventTime;
        }
        else if (_awaySince is { } left)
        {
            _foregroundReturned = true;
            if (unchecked(eventTime - left) > TransientMs) _ambiguous = true;
            _awaySince = null;
        }
    }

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
    internal void NoteRelease(long releaseTimestamp)
    {
        _releaseInput = _lastInput();
        if (_releaseInput is not { } input) { _ambiguous = true; return; }
        if (input == _initialInput) return;
        var releaseTick = unchecked((uint)(Environment.TickCount -
            (long)Stopwatch.GetElapsedTime(releaseTimestamp).TotalMilliseconds));
        // GetLastInputInfo и часы записи квантуются по-разному.
        if (Math.Abs((long)unchecked((int)(input - releaseTick))) > 20) _ambiguous = true;
    }

    private bool CanKeepSample(DictationField initial, bool waiting) =>
        (!_awaySince.HasValue || waiting && unchecked((uint)Environment.TickCount - _awaySince.Value) <= TransientMs) &&
        Available && !_ambiguous &&
        initial.Access == FieldAccess.Writable && initial.Focus != 0 && initial.ObservedAt > 0 &&
        initial.ProviderProcess != 0 && initial.RuntimeId is { Length: > 0 } &&
        initial.FocusSampleTick is { } sample && (!_changed || unchecked((int)(_firstFocusEventTime - sample)) > 0);

    internal bool CanResume(DictationField initial, bool waiting = false) =>
        _releaseInput.HasValue && _releaseInput == _lastInput() && CanKeepSample(initial, waiting);

    internal void HandOffToRecording() =>
        Volatile.Write(ref _handoffTick, unchecked((uint)Environment.TickCount));

    // Chromium может объединить быстрые переходы A → B → A в одно состояние.
    // При отсутствии PID у UIA дополнительно проверяем ввод в пределах самого запроса.
    internal bool Invalidated(DictationField field, bool requireStableInput = false) =>
        _changed || ((field.ProcessFromWindow || requireStableInput) && _lastInput() != _initialInput);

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
        if (_releaseInput.HasValue)
            return field.ObservedAt == Volatile.Read(ref _sampleCompleted) && CanResume(field, waiting: true);
        if (!Invalidated(field, delayed)) return true;
        var input = _lastInput();
        return (input == _initialInput || _pointer?.IsMovement(input) == true) &&
               CanKeepSample(field, waiting: true);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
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
