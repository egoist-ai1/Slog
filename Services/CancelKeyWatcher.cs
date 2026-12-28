using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace Egoist.Voice.Services;

/// <summary>
/// Watches for the cancel key while a dictation is in flight.
/// </summary>
/// <remarks>
/// <para>
/// Every product in this category cancels on Escape, and this one could not: the capsule is
/// <c>WS_EX_NOACTIVATE</c> and never holds keyboard focus, so a normal key handler would never
/// fire. A low-level hook is the only route.
/// </para>
/// <para>
/// The hook is installed only for the duration of a dictation and removed immediately afterwards.
/// A global keyboard hook that lives for the whole session would see every keystroke the user ever
/// types, which is not a reasonable thing for a dictation tool to do — and would put this process
/// on the critical path of the entire system's typing latency.
/// </para>
/// </remarks>
public sealed class CancelKeyWatcher : IDisposable
{
    private const int WhKeyboardLl = 13;
    private const int WhMouseLl = 14;
    private const int WmKeyDown = 0x0100;
    private const int WmKeyUp = 0x0101;
    private const int WmSysKeyDown = 0x0104;
    private const int WmSysKeyUp = 0x0105;
    private const int WmQuit = 0x0012;
    private const int WmUser = 0x0400;
    private const uint WmArm = WmUser + 1;
    private const uint WmDisarm = WmUser + 2;
    private const uint PmNoRemove = 0x0000;

    private readonly LowLevelKeyboardProc _callback;
    private readonly LowLevelKeyboardProc _clickCallback;
    private readonly Dispatcher? _dispatcher;
    private readonly ManualResetEventSlim _ready = new(false);
    private readonly Thread _thread;
    private uint _threadId;
    private nint _hook;
    private nint _clickHook;
    private volatile bool _watchClicks;
    private volatile bool _armed;
    private volatile FieldFocusWatch? _dictationPointer;
    private volatile bool _inline;
    private int _cancelRaised;
    private volatile bool _disposed;

    public CancelKeyWatcher(int virtualKey = 0x1B)
    {
        VirtualKey = virtualKey;
        _callback = HookCallback;
        _clickCallback = ClickCallback;
        _dispatcher = Dispatcher.FromThread(Thread.CurrentThread);
        _thread = new Thread(RunLoop)
        {
            IsBackground = true,
            Name = "EgoistVoice.CancelKey"
        };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _ready.Wait(TimeSpan.FromSeconds(2));
    }

    /// <summary>Rebindable: Escape collides with Vim, terminals and modal dialogs.</summary>
    public int VirtualKey { get; set; }

    public event EventHandler? Cancelled;

    internal void TrackPointer(FieldFocusWatch? pointer, bool watchClicks)
    {
        _inline = false;
        _dictationPointer = pointer;
        _watchClicks = watchClicks && pointer is not null;
    }

    internal void BeginInline(FieldFocusWatch? pointer)
    {
        if (pointer is not null && ReferenceEquals(pointer, _dictationPointer)) _inline = true;
    }

    internal static bool ObserveInput(FieldFocusWatch? watch, int key, bool down, uint time,
        nuint signature, int cancelKey, bool inline)
    {
        var injected = signature == TextInsertionService.InjectionSignature;
        var cancel = down && key == cancelKey && !injected;
        if (injected) watch?.NoteInjectedKey(time);
        else if (inline && key == cancelKey) watch?.NoteTrigger(time);
        else watch?.ObserveKey(key, down);
        return cancel;
    }

    /// <summary>Starts listening. Installs WH_KEYBOARD_LL only for the active dictation.</summary>
    public void Arm()
    {
        if (_disposed) return;
        Interlocked.Exchange(ref _cancelRaised, 0);
        _armed = true;
        var threadId = Volatile.Read(ref _threadId);
        if (threadId != 0) PostThreadMessage(threadId, WmArm, 0, 0);
    }

    /// <summary>Stops listening and immediately removes WH_KEYBOARD_LL so idle typing has zero overhead.</summary>
    public void Disarm()
    {
        _armed = false;
        _dictationPointer = null;
        var threadId = Volatile.Read(ref _threadId);
        if (threadId != 0) PostThreadMessage(threadId, WmDisarm, 0, 0);
    }

    private void RunLoop()
    {
        try
        {
            PeekMessage(out _, 0, WmUser, WmUser, PmNoRemove);
            Volatile.Write(ref _threadId, GetCurrentThreadId());
        }
        finally
        {
            TrySignalReady();
        }

        // Если Arm() пришёл раньше готовности очереди, ставим хук сразу.
        if (_armed && !_disposed) InstallHook();

        while (!_disposed)
        {
            var result = GetMessage(out var message, 0, 0, 0);
            if (result <= 0)
            {
                break;
            }
            if (message.Message == WmArm)
            {
                if (_armed && !_disposed) InstallHook();
                continue;
            }
            if (message.Message == WmDisarm)
            {
                if (!_armed) RemoveHook();
                continue;
            }
            TranslateMessage(ref message);
            DispatchMessage(ref message);
        }

        RemoveHook();
    }

    private void InstallHook()
    {
        // При активации только клавиатурой нет постоянного наблюдателя
        // мыши. На время диктовки отмечаем лишь факт клика, без координат.
        if (_watchClicks && _clickHook == 0)
        {
            _clickHook = SetWindowsHookEx(WhMouseLl, _clickCallback, GetModuleHandle(null), 0);
            if (_clickHook == 0) _dictationPointer?.NoteAction(FieldInputAction.UnmatchedInput);
        }
        else if (!_watchClicks) RemoveClickHook();
        if (_hook != 0) return;
        _hook = SetWindowsHookEx(WhKeyboardLl, _callback, GetModuleHandle(null), 0);
        if (_hook == 0)
        {
            _dictationPointer?.NoteAction(FieldInputAction.UnmatchedInput);
            AppLog.Write("Cancel key watcher unavailable", new Win32Exception(Marshal.GetLastWin32Error()));
        }
    }

    private void RemoveHook()
    {
        RemoveClickHook();
        if (_hook == 0) return;
        UnhookWindowsHookEx(_hook);
        _hook = 0;
    }

    private void RemoveClickHook()
    {
        if (_clickHook == 0) return;
        UnhookWindowsHookEx(_clickHook);
        _clickHook = 0;
    }

    private nint ClickCallback(int code, nint message, nint data)
    {
        if (code >= 0 && _armed && _watchClicks && !_disposed && _dictationPointer is { } watch &&
            message is 0x0201 or 0x0202 or 0x0204 or 0x0207 or 0x020B)
        {
            // MSLLHOOKSTRUCT starts with POINT, mouseData, flags and time.
            var own = data != 0 && message is 0x0201 or 0x0202 &&
                watch.ObserveCancelClick(Marshal.ReadInt32(data), Marshal.ReadInt32(data, 4),
                    unchecked((uint)Marshal.ReadInt32(data, 16)), message == 0x0201);
            if (!own && message != 0x0202) watch.NoteAction();
        }
        return CallNextHookEx(_clickHook, code, message, data);
    }

    private nint HookCallback(int code, nint message, nint data)
    {
        if (code >= 0 && _armed && !_disposed && message is WmKeyDown or WmSysKeyDown or WmKeyUp or WmSysKeyUp)
        {
            try
            {
                var input = Marshal.PtrToStructure<KeyboardHookStruct>(data);
                var down = message is WmKeyDown or WmSysKeyDown;
                var inline = _inline;
                if (ObserveInput(_dictationPointer, input.VirtualKey, down, unchecked((uint)input.Time),
                                 input.ExtraInfo, VirtualKey, inline) &&
                    Interlocked.Exchange(ref _cancelRaised, 1) == 0)
                {
                    // До конца отката обязаны замечать ручной ввод даже после Esc.
                    // FinalizeTake снимет наблюдение после завершения работы редактора.
                    if (!inline) Disarm();
                    Raise();

                    // Deliberately not swallowed. The user pressed Escape at whatever they were
                    // working in; consuming it here would break their dialog or their editor.
                }
            }
            catch
            {
                // Never log from inside a low-level hook: it is a global lock and a file append.
            }
        }

        return CallNextHookEx(_hook, code, message, data);
    }

    private void Raise()
    {
        var handler = Cancelled;
        if (handler is null)
        {
            return;
        }

        if (_dispatcher is null)
        {
            handler(this, EventArgs.Empty);
            return;
        }

        _dispatcher.BeginInvoke(DispatcherPriority.Send, () => handler(this, EventArgs.Empty));
    }

    private void TrySignalReady()
    {
        try
        {
            _ready.Set();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _armed = false;
        var threadId = Volatile.Read(ref _threadId);
        if (threadId != 0)
        {
            PostThreadMessage(threadId, WmQuit, 0, 0);
        }
        if (_thread.Join(TimeSpan.FromSeconds(1)))
        {
            _ready.Dispose();
        }
    }

    private delegate nint LowLevelKeyboardProc(int code, nint message, nint data);

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardHookStruct
    {
        public int VirtualKey;
        public int ScanCode;
        public int Flags;
        public int Time;
        public nuint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMessage
    {
        public nint Window;
        public uint Message;
        public nuint WParam;
        public nint LParam;
        public uint Time;
        public int X;
        public int Y;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetWindowsHookEx(int hookId, LowLevelKeyboardProc callback, nint module, uint threadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(nint hook);

    [DllImport("user32.dll")]
    private static extern nint CallNextHookEx(nint hook, int code, nint message, nint data);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandle(string? moduleName);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern int GetMessage(out NativeMessage message, nint window, uint filterMin, uint filterMax);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PeekMessage(out NativeMessage message, nint window, uint min, uint max, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TranslateMessage(ref NativeMessage message);

    [DllImport("user32.dll")]
    private static extern nint DispatchMessage(ref NativeMessage message);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostThreadMessage(uint threadId, uint message, nuint wParam, nint lParam);
}
