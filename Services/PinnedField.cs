using System.Drawing;
using System.Runtime.InteropServices;

namespace Egoist.Voice.Services;

// Между диктовками сохраняем только признаки окна. Текст и выделение читаем
// заново при открытии сеанса и сверяем перед каждой заменой в LiveEditSession.
internal sealed class PinnedField
{
    private const int ClassAtom = -32;
    private const uint Root = 2;
    private readonly nint _parent;
    private readonly int _controlId;
    private readonly uint _windowClass;
    private readonly uint _fieldClass;
    private readonly uint _windowThread;
    private volatile bool _invalidated;

    internal nint Window { get; }
    internal DictationField Field { get; }
    internal uint ThreadId { get; }
    internal bool RichEdit { get; }

    private PinnedField(nint window, DictationField field, uint windowThread, uint thread, bool richEdit)
    {
        Window = window;
        Field = field;
        _windowThread = windowThread;
        ThreadId = thread;
        RichEdit = richEdit;
        _parent = GetParent(field.Focus);
        _controlId = GetDlgCtrlID(field.Focus);
        _windowClass = GetClassLong(window, ClassAtom);
        _fieldClass = GetClassLong(field.Focus, ClassAtom);
    }

    // Клик по паролю, числовому или защищённому полю тоже снимает предыдущую цель.
    internal static nint RootAt(int x, int y) =>
        GetAncestor(WindowFromPhysicalPoint(new Point(x, y)), Root);

    internal static bool IsEditableClick(int x, int y) => EditableWindowAt(x, y) != 0;

    internal static nint EditableWindowAt(int x, int y)
    {
        var control = WindowFromPhysicalPoint(new Point(x, y));
        return NativeLiveEditTarget.EditorClass(control) is not null ? control : 0;
    }

    internal static PinnedField? Capture(int x, int y) =>
        Capture(x, y, NativeMethods.GetForegroundWindow);

    internal static PinnedField? Capture(int x, int y, Func<nint> foreground)
    {
        var window = foreground();
        if (window == 0) return null;
        var point = new Point(x, y);
        var control = WindowFromPhysicalPoint(point);
        if (control == 0 || control != NativeLiveEditTarget.ActiveFocusForWindow(window) ||
            NativeLiveEditTarget.EditorClass(control) is not { } kind) return null;
        var field = NativeLiveEditTarget.InspectNativeField(control, checkCapacity: false);
        if (field.Access != FieldAccess.Writable || field.DigitsOnly || field.ProviderProcess == 0) return null;
        // В Блокноте Windows 11 RichEditD2DPT и рамка окна работают на разных
        // потоках. Фиксируем оба идентификатора и проверяем их на каждой записи.
        var windowThread = GameForegroundPolicy.GetWindowThreadProcessId(window, out var process);
        var thread = GameForegroundPolicy.GetWindowThreadProcessId(control, out var editorProcess);
        if (windowThread == 0 || thread == 0 || process != field.ProviderProcess || editorProcess != process) return null;
        var pin = new PinnedField(window, field with { Monitor = NativeLiveEditTarget.MonitorForField(window) },
            windowThread, thread, kind != "EDIT");
        if (!pin.IsValid || PasteTargetPolicy.ResolveForWindow(window) is not
            { IsSensitive: false, Method: PasteMethod.ControlV, ProcessName.Length: > 0 } ||
            !NativeLiveEditTarget.Unmasked(control)) return null;
        return pin.IsValid && control == WindowFromPhysicalPoint(point) &&
            control == NativeLiveEditTarget.ActiveFocusForWindow(window) && foreground() == window ? pin : null;
    }

    // Вызывается и на потоке интерфейса. Здесь нет UIA и сообщений приложению.
    // После потери идентичности даже совпавший позднее HWND не возобновляет ввод.
    internal bool IsValid
    {
        get
        {
            if (_invalidated) return false;
            var control = Field.Focus;
            if (_windowClass != 0 && _fieldClass != 0 && _parent != 0 &&
                SameOwner(Window, _windowThread) && SameOwner(control, ThreadId) &&
                GetClassLong(Window, ClassAtom) == _windowClass && GetClassLong(control, ClassAtom) == _fieldClass &&
                GetParent(control) == _parent && GetDlgCtrlID(control) == _controlId &&
                GetAncestor(control, Root) == Window && IsWindowVisible(control) &&
                EnabledThroughWindow(control) && NativeLiveEditTarget.CanPin(control)) return !_invalidated;
            _invalidated = true;
            return false;
        }
    }

    private bool SameOwner(nint handle, uint thread) =>
        GameForegroundPolicy.GetWindowThreadProcessId(handle, out var process) == thread &&
        process == Field.ProviderProcess;

    private bool EnabledThroughWindow(nint control)
    {
        for (var handle = control; handle != 0 && IsWindowEnabled(handle); handle = GetParent(handle))
            if (handle == Window) return true;
        return false;
    }

    internal LiveEditSession? Open(Func<bool> unchanged, DictationMark? mark = null)
    {
        try { return unchanged() && IsValid ? NativeLiveEditTarget.OpenPinned(this, unchanged, mark) : null; }
        catch (Exception) { return null; }
    }

    [DllImport("user32.dll")]
    private static extern nint WindowFromPhysicalPoint(Point point);

    [DllImport("user32.dll")]
    private static extern nint GetAncestor(nint handle, uint flags);

    [DllImport("user32.dll")]
    private static extern nint GetParent(nint handle);

    [DllImport("user32.dll")]
    private static extern int GetDlgCtrlID(nint handle);

    [DllImport("user32.dll", EntryPoint = "GetClassLongW")]
    private static extern uint GetClassLong(nint handle, int index);

    [DllImport("user32.dll")]
    private static extern bool IsWindowEnabled(nint handle);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint handle);
}
