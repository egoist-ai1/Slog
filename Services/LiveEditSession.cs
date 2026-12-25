using System.Runtime.InteropServices;
using System.Text;

namespace Egoist.Voice.Services;

internal readonly record struct LiveEditState(string Text, int Start, int End);

internal interface ILiveEditTarget
{
    LiveEditState? Read();
    bool Replace(LiveEditState expected, int start, int end, string text, CancellationToken cancellationToken,
        Func<bool> tryBeginWrite, bool restoring = false);
    bool Select(LiveEditState expected, int start, int end, CancellationToken cancellationToken);
}

/// <summary>Заменяет только диапазон текущей диктовки в исходном поле.</summary>
internal sealed class LiveEditSession
{
    internal const int MaximumFieldLength = 8192;
    private readonly ILiveEditTarget _target;
    private readonly LiveEditState _original;
    private readonly object _writeGate = new();
    private LiveEditState _expected;
    private LiveEditState? _unconfirmed;
    private string _draft = string.Empty;
    private bool _lost;
    private volatile bool _hasEdited;
    private volatile bool _editingClosed;

    internal bool HasEdited => _hasEdited;
    internal bool IsCommitted { get; private set; }

    internal LiveEditSession(ILiveEditTarget target, LiveEditState original)
    {
        _target = target;
        _original = original;
        _expected = original;
    }

    internal bool Update(string text, bool final = false, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested || _editingClosed || _lost || IsCommitted ||
            text.AsSpan().Contains('\0')) return false;
        if (HasEdited && text == _draft)
        {
            if (!final) return true;
            if (_target.Read() != _expected)
            {
                _lost = true;
                return false;
            }
            IsCommitted = final;
            return true;
        }
        var end = HasEdited ? _original.Start + _draft.Length : _original.End;
        var common = 0;
        while (common < Math.Min(_draft.Length, text.Length) && _draft[common] == text[common])
            common++;
        if (common < _draft.Length && char.IsLowSurrogate(_draft[common])) common--;
        if (_expected.Text.Length - (end - _original.Start) + text.Length > MaximumFieldLength)
            return false;

        var start = _original.Start + common;
        var updated = new LiveEditState(
            string.Concat(_original.Text.AsSpan(0, _original.Start), text.AsSpan(), _original.Text.AsSpan(_original.End)),
            _original.Start + text.Length, _original.Start + text.Length);
        if (!_target.Replace(_expected, start, end, text[common..], cancellationToken, TryBeginWrite) ||
            _target.Read() != updated)
        {
            _lost = true;
            return false;
        }
        _expected = updated;
        _unconfirmed = null;
        _draft = text;
        IsCommitted = final;
        return true;

        bool TryBeginWrite()
        {
            lock (_writeGate)
            {
                if (_editingClosed || cancellationToken.IsCancellationRequested) return false;
                // Тайм-аут после отправки не гарантирует, что поле осталось прежним.
                _unconfirmed = updated;
                _hasEdited = true;
                return true;
            }
        }
    }

    // Останавливает даже запоздавший предпросмотр, который ещё проверяет поле.
    internal bool CloseIfUnwritten()
    {
        lock (_writeGate)
        {
            if (HasEdited) return false;
            _editingClosed = true;
            return true;
        }
    }

    internal void RollBack(CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested || IsCommitted || !HasEdited || _target.Read() is not { } observed)
            return;
        // После тайм-аута ошибку можно исправить, только если поле в точности
        // содержит ожидаемый результат нашего последнего сообщения.
        if (observed != _unconfirmed && (observed != _expected || _draft.Length == 0)) return;
        var selected = _original.Text[_original.Start.._original.End];
        if (_target.Replace(observed, _original.Start, observed.End, selected, cancellationToken,
            () => !cancellationToken.IsCancellationRequested, restoring: true))
        {
            _target.Select(new LiveEditState(_original.Text, _original.End, _original.End),
                _original.Start, _original.End, cancellationToken);
        }
        _lost = true;
    }
}

/// <summary>Штатное Unicode-поле Win32 с операциями выбора и замены диапазона.</summary>
internal sealed class NativeLiveEditTarget(nint window, nint control, uint thread, uint process, bool richEdit) : ILiveEditTarget
{
    private const int WmGetText = 0x000D;
    private const int WmGetTextLength = 0x000E;
    private const int EmGetSel = 0x00B0;
    private const int EmGetLimitText = 0x00D5;
    private const int EmSetSel = 0x00B1;
    private const int EmReplaceSel = 0x00C2;
    private const uint AbortIfHung = 0x0002;
    private const uint TimeoutMs = 40;
    private const int PasswordStyle = 0x0020;
    private const int UnsafeStyles = PasswordStyle | 0x0800; // ES_PASSWORD, ES_READONLY
    private const int WsChild = 0x40000000;

    internal static NativeLiveEditTarget? Find(nint window)
    {
        if (window == 0 || window != NativeMethods.GetForegroundWindow()) return null;
        var thread = GameForegroundPolicy.GetWindowThreadProcessId(window, out var process);
        var focus = FocusForThread(thread);
        if (focus == 0 || !IsWindowUnicode(focus) || !IsWindowEnabled(focus)) return null;
        var name = new StringBuilder(32);
        if (GetClassName(focus, name, name.Capacity) == 0 ||
            !CanWrite(focus) || GameForegroundPolicy.GetWindowThreadProcessId(focus, out var owner) != thread ||
            owner != process)
            return null;
        var kind = name.ToString().ToUpperInvariant();
        return kind switch
        {
            "EDIT" => new(window, focus, thread, process, richEdit: false),
            "RICHEDIT50W" or "RICHEDITD2DPT" or "RICHEDIT20W" => new(window, focus, thread, process, richEdit: true),
            _ => null
        };
    }

    internal static bool IsPasswordField(nint window)
    {
        if (window == 0 || NativeMethods.GetForegroundWindow() != window) return false;
        var thread = GameForegroundPolicy.GetWindowThreadProcessId(window, out _);
        var focus = FocusForThread(thread);
        return focus != 0 && (GetWindowLong(focus, -16) & PasswordStyle) != 0 &&
            InspectNativeField(focus, checkCapacity: false).Access == FieldAccess.Sensitive;
    }

    internal static DictationField InspectNativeField(nint focus, bool checkCapacity = true)
    {
        if (focus == 0) return default;
        var name = new StringBuilder(128);
        if (GetClassName(focus, name, name.Capacity) == 0) return default;
        var kind = name.ToString().ToUpperInvariant();
        // WinForms регистрирует подкласс вида WindowsForms10.EDIT.app.0.… .
        const string prefix = "WINDOWSFORMS10.";
        if (kind.StartsWith(prefix, StringComparison.Ordinal))
        {
            var suffix = kind.IndexOf(".APP.", prefix.Length, StringComparison.Ordinal);
            if (suffix > prefix.Length) kind = kind[prefix.Length..suffix];
        }
        if (kind is not ("EDIT" or "RICHEDIT50W" or "RICHEDITD2DPT" or "RICHEDIT20W" or "RICHEDIT60W"))
            return default;
        const int multiline = 0x0004;
        const int number = 0x2000;
        var style = GetWindowLong(focus, -16);
        if ((style & PasswordStyle) != 0) return new(FieldAccess.Sensitive, focus);
        if ((style & WsChild) == 0) return default;
        var single = (style & multiline) == 0;
        GameForegroundPolicy.GetWindowThreadProcessId(focus, out var pid);
        var writable = (style & UnsafeStyles) == 0 && IsWindowEnabled(focus);
        var remaining = writable && checkCapacity ? RemainingCapacity(focus) : null;
        return new(writable ? FieldAccess.Writable : FieldAccess.ReadOnly,
            focus, SingleLine: single, NativeMultiline: !single && kind == "EDIT",
            DigitsOnly: kind == "EDIT" && (style & number) != 0)
        {
            ProviderProcess = pid,
            RemainingCharacters = remaining
        };
    }

    // EDIT и RichEdit могут обрезать вставку по MaxLength. Запрашиваем только длины,
    // без чтения содержимого поля. Если диапазон не помещается в два WORD, считаем
    // место без выделения: это может потребовать ручной вставки, но не обрежет текст.
    private static int? RemainingCapacity(nint focus)
    {
        if (SendMessageTimeout(focus, EmGetLimitText, 0, 0, AbortIfHung, TimeoutMs, out var limit) == 0)
            return DictationField.CapacityUnavailable;
        if (limit <= 0 || limit >= int.MaxValue) return null;
        if (SendMessageTimeout(focus, WmGetTextLength, 0, 0, AbortIfHung, TimeoutMs, out var length) == 0 ||
            length < 0 || length > int.MaxValue)
            return DictationField.CapacityUnavailable;
        var selected = 0;
        if (length is > 0 and <= ushort.MaxValue &&
            SendMessageTimeout(focus, EmGetSel, 0, 0, AbortIfHung, TimeoutMs, out var range) != 0)
        {
            var start = (int)(range & 0xffff);
            var end = (int)((range >> 16) & 0xffff);
            if (end >= start && end <= length) selected = end - start;
        }
        return Math.Max(0, (int)limit - ((int)length - selected));
    }

    internal LiveEditSession? Open()
    {
        var policy = PasteTargetPolicy.ResolveForWindow(window);
        return !policy.IsSensitive && policy.Method == PasteMethod.ControlV && Read() is { } state
            ? new LiveEditSession(this, state)
            : null;
    }

    public LiveEditState? Read()
    {
        if (!IsCurrent() || !Send(WmGetTextLength, 0, 0, out var rawLength) ||
            rawLength.ToInt64() is < 0 or > LiveEditSession.MaximumFieldLength)
            return null;
        var length = rawLength.ToInt32();
        var buffer = new StringBuilder(length + 1);
        if (SendTextBuffer(control, WmGetText, length + 1, buffer, AbortIfHung, TimeoutMs, out var copied) == 0 ||
            copied.ToInt64() != length || !Send(EmGetSel, 0, 0, out var selection) || !IsCurrent())
            return null;
        var text = buffer.ToString();
        if (richEdit && text.AsSpan().IndexOfAny('\r', '\n') >= 0) return null;
        var packed = selection.ToInt64();
        var start = (int)(packed & 0xffff);
        var end = (int)((packed >> 16) & 0xffff);
        return start <= end && end <= length ? new LiveEditState(text, start, end) : null;
    }

    public bool Select(LiveEditState expected, int start, int end, CancellationToken cancellationToken) =>
        Read() == expected && !cancellationToken.IsCancellationRequested && IsCurrent() && Send(EmSetSel, start, end, out _);

    public bool Replace(LiveEditState expected, int start, int end, string text, CancellationToken cancellationToken,
        Func<bool> tryBeginWrite, bool restoring = false)
    {
        if (richEdit && text.AsSpan().IndexOfAny('\r', '\n') >= 0) return false;
        if (Read() != expected || cancellationToken.IsCancellationRequested) return false;
        if ((start != expected.Start || end != expected.End) &&
            (!Send(EmSetSel, start, end, out _) || !Send(EmGetSel, 0, 0, out var actual) ||
             actual.ToInt64() != ((end << 16) | start)))
            return false;
        return !cancellationToken.IsCancellationRequested && IsCurrent() && tryBeginWrite() &&
            SendText(control, EmReplaceSel, 1, text, AbortIfHung, TimeoutMs, out _) != 0;
    }

    internal bool HasFocus() =>
        NativeMethods.GetForegroundWindow() == window && FocusForThread(thread) == control &&
        GameForegroundPolicy.GetWindowThreadProcessId(control, out var owner) == thread &&
        owner == process;

    private bool IsCurrent() => HasFocus() && IsWindowEnabled(control) && CanWrite(control);

    private bool Send(int message, nint first, nint second, out nint result) =>
        SendMessageTimeout(control, message, first, second, AbortIfHung, TimeoutMs, out result) != 0;

    private static bool CanWrite(nint handle) =>
        (GetWindowLong(handle, -16) & (UnsafeStyles | WsChild)) == WsChild;

    internal static nint FocusForWindow(nint window) => window == 0
        ? 0 : FocusForThread(GameForegroundPolicy.GetWindowThreadProcessId(window, out _));

    internal static nint MonitorForField(nint window)
    {
        if (window == 0) return 0;
        var thread = GameForegroundPolicy.GetWindowThreadProcessId(window, out _);
        var info = new GuiThreadInfo { Size = Marshal.SizeOf<GuiThreadInfo>() };
        if (thread != 0 && GetGUIThreadInfo(thread, ref info) && info.Active == window && info.Focus != 0)
        {
            // Окно редактора может пересекать границу экранов. Нативная каретка точнее его центра.
            var point = new System.Drawing.Point(info.Left, info.Top);
            if (info.Caret == info.Focus && info.Bottom > info.Top && ClientToScreen(info.Caret, ref point))
            {
                var caretMonitor = MonitorFromPoint(point, 0);
                if (caretMonitor != 0) return caretMonitor;
            }
            var focused = NativeMethods.MonitorFromWindow(info.Focus, 0);
            if (focused != 0) return focused;
        }
        return NativeMethods.MonitorFromWindow(window, 0);
    }

    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(nint window, ref System.Drawing.Point point);

    [DllImport("user32.dll")]
    private static extern nint MonitorFromPoint(System.Drawing.Point point, uint flags);

    private static nint FocusForThread(uint id)
    {
        if (id == 0) return 0;
        var state = new GuiThreadInfo { Size = Marshal.SizeOf<GuiThreadInfo>() };
        return GetGUIThreadInfo(id, ref state) ? state.Focus : 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        internal int Size;
        internal uint Flags;
        internal nint Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        internal int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetGUIThreadInfo(uint id, ref GuiThreadInfo info);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowUnicode(nint handle);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowEnabled(nint handle);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(nint handle, int index);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(nint handle, StringBuilder name, int capacity);

    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW")]
    private static extern nint SendMessageTimeout(nint window, int message, nint wParam, nint lParam,
        uint flags, uint timeout, out nint result);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SendMessageTimeoutW")]
    private static extern nint SendText(nint window, int message, nint wParam, string text,
        uint flags, uint timeout, out nint result);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SendMessageTimeoutW")]
    private static extern nint SendTextBuffer(nint window, int message, nint wParam, StringBuilder text,
        uint flags, uint timeout, out nint result);
}
