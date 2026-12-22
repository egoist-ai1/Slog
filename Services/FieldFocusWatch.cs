using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace Egoist.Voice.Services;

// В Chromium у разных полей часто один HWND. Пока UIA готовит снимок,
// замечаем смену фокуса в целевом процессе, не запрашивая имя или текст элемента.
internal sealed class FieldFocusWatch : IDisposable
{
    private const uint ObjectFocus = 0x8005;
    private readonly WinEventProc _callback;
    private readonly nint _hook;
    private readonly nint _childHook;
    private readonly uint _childProcess;
    private readonly uint _process;
    private readonly Func<uint?> _lastInput;
    private readonly uint? _initialInput;
    private volatile bool _changed;
    private volatile bool _disposed;
    private long _handoffTick = -1;

    internal FieldFocusWatch(uint process, nint target, Func<uint?>? lastInput = null, uint childProcess = 0,
        bool nativeMessageLoop = false)
    {
        _process = process;
        _childProcess = childProcess != process ? childProcess : 0;
        _lastInput = lastInput ?? NativeMethods.LastInputTick;
        _initialInput = _lastInput();
        _callback = (_, _, hwnd, _, _, _, eventTime) =>
        {
            // Запоздавшее уведомление о переходе до запуска наблюдателя WPF тоже важно.
            var until = Volatile.Read(ref _handoffTick);
            if (until >= 0 && unchecked((int)(eventTime - (uint)until)) > 0) return;
            if (hwnd == 0 || hwnd == target || IsChild(target, hwnd)) _changed = true;
        };
        // Уведомления и снятие подписки должны выполняться на одном потоке с очередью сообщений.
        if (process != 0 && (nativeMessageLoop || SynchronizationContext.Current is DispatcherSynchronizationContext))
        {
            _hook = SetWinEventHook(ObjectFocus, ObjectFocus, 0, _callback, process, 0, 0);
            if (_childProcess != 0)
                _childHook = SetWinEventHook(ObjectFocus, ObjectFocus, 0, _callback, _childProcess, 0, 0);
        }
    }

    internal bool Available => !_disposed && _hook != 0 && (_childProcess == 0 || _childHook != 0) && _initialInput.HasValue;
    internal bool Changed => _changed;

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
        return !Invalidated(field, delayed);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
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
