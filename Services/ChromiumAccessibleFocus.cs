using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using Accessibility;

namespace Egoist.Voice.Services;

// В служебных сеансах Chromium может публиковать в UIA только оболочку
// документа без RuntimeId. MSAA умеет вернуть сам редактор через accFocus.
// Никогда не читаем имя, текст или выделение. Не ищем "первое" поле страницы.
internal static class ChromiumAccessibleFocus
{
    private const uint Client = 0xfffffffc;
    private const int Self = 0;
    private const int Document = 0x0f;
    private const int Grouping = 0x14;
    private const int Text = 0x2a;
    private const int Protected = 0x20000000;
    private const int Focused = 0x4;
    private const int Focusable = 0x100000;
    private const int Unavailable = 0x01, ReadOnly = 0x40, Invisible = 0x8000, Offscreen = 0x10000;

    [DllImport("oleacc.dll", ExactSpelling = true)]
    private static extern int AccessibleObjectFromWindow(nint window, uint objectId, ref Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out IAccessible? result);

    [DllImport("oleacc.dll", ExactSpelling = true)]
    private static extern int AccessibleObjectFromPoint(System.Drawing.Point point,
        [MarshalAs(UnmanagedType.Interface)] out IAccessible? result, [MarshalAs(UnmanagedType.Struct)] out object child);

    internal static DictationField Inspect(nint focus, uint process, Func<bool>? stable, PressClick? click = null)
    {
        if (focus == 0 || process == 0 || stable?.Invoke() == false) return default;
        var iid = typeof(IAccessible).GUID;
        if (AccessibleObjectFromWindow(focus, Client, ref iid, out var node) != 0 || node is null)
            return default;
        var inDocument = false;
        for (var level = 0; level < 8; level++)
        {
            if (node.get_accState(Self) is not int state) return default;
            if ((state & Protected) != 0) return new(FieldAccess.Sensitive);
            if (node.get_accRole(Self) is not int role) return default;
            inDocument |= role == Document;
            var next = node.accFocus;
            if (next is IAccessible child && !ReferenceEquals(child, node))
            {
                node = child;
                continue;
            }
            if (next is not Self || !inDocument || stable?.Invoke() == false) return default;
            var editor = FromEditor(focus, process, node, role, state);
            if (click is not { } point || editor.Access != FieldAccess.Writable) return editor;
            // Страница могла отменить клик по соседнему полю. Старый редактор
            // остаётся сфокусирован, но не вправе получать эту диктовку.
            node.accLocation(out var x, out var y, out var w, out var h, Self);
            if (!Contains(point, x, y, w, h)) return default;
            var candidate = ResolveClick(focus, process, stable, () =>
            {
                if (AccessibleObjectFromPoint(new System.Drawing.Point(point.X, point.Y), out var hit, out var id) != 0 ||
                    hit is null || id is not Self || hit.get_accState(Self) is not int hitState ||
                    hit.get_accRole(Self) is not int hitRole) return default;
                return (hit, hitRole, hitState);
            });
            if (candidate.Access == FieldAccess.Sensitive) return candidate;
            if (!SameContext(editor, candidate) || stable?.Invoke() == false) return default;
            var verified = Confirm(editor, candidate);
            if (verified.Access == FieldAccess.Sensitive) return verified;
            return verified.Access == FieldAccess.Writable && stable?.Invoke() != false
                ? verified with { ClickConfirmed = true } : default;
        }
        return default;
    }

    internal static DictationField ResolveClick(nint focus, uint process, Func<bool>? stable,
        Func<(object? Node, int Role, int State)> hitTest)
    {
        // ChatGPT во время первой отрисовки может вернуть группу вместо
        // редактора. Повторяем лишь hit-test в исходной точке, без ввода.
        for (var i = 0; i < 2; i++)
        {
            if (i != 0) Thread.Sleep(16);
            if (stable?.Invoke() == false) return default;
            var hit = hitTest();
            if (hit.Node is null) return default;
            if ((hit.State & Protected) != 0) return new(FieldAccess.Sensitive);
            if (hit.Role != Grouping || (hit.State & (Unavailable | Invisible | Offscreen | ReadOnly)) != 0)
                return FromEditor(focus, process, hit.Node, hit.Role, hit.State);
        }
        return default;
    }

    internal static bool Contains(PressClick point, int x, int y, int width, int height) =>
        width > 0 && height > 0 && point.X >= x && point.Y >= y &&
        point.X < (long)x + width && point.Y < (long)y + height;

    internal static DictationField FromEditor(nint focus, uint process, object editor, int role, int state)
    {
        if ((state & Protected) != 0) return new(FieldAccess.Sensitive);
        if (role != Text || (state & (Focused | Focusable)) != (Focused | Focusable) ||
            (state & (Unavailable | Invisible | Offscreen)) != 0) return default;
        // Хэш только различает источники в протоколе виртуального поля.
        // Сравниваем также сам COM-объект, удерживаемый исходным снимком.
        var access = (state & ReadOnly) == 0 ? FieldAccess.Writable : FieldAccess.ReadOnly;
        return new DictationField(access, focus, [int.MinValue, RuntimeHelpers.GetHashCode(editor)])
        {
            ProviderProcess = process,
            ControlTypeId = ControlType.Edit.Id,
            AccessibleEditor = editor
        };
    }

    // У двух обращений к Chromium могут быть разные COM-обёртки. Совпадения
    // HWND недостаточно: исходный объект должен САМ оставаться сфокусированным
    // и доступным. Новый снимок также должен указывать на эту область ввода.
    internal static DictationField Confirm(DictationField origin, DictationField current)
    {
        if (origin.AccessibleEditor is not IAccessible original ||
            current.AccessibleEditor is not IAccessible fresh ||
            !SameContext(origin, current)) return default;
        if (original.get_accState(Self) is not int state || original.get_accRole(Self) is not int role)
            return default;
        var verified = FromEditor(origin.Focus, origin.ProviderProcess, original, role, state);
        if (verified.Access != FieldAccess.Writable) return verified;
        if (original.accFocus is not Self || fresh.accFocus is not Self) return default;
        original.accLocation(out var x, out var y, out var w, out var h, Self);
        fresh.accLocation(out var x2, out var y2, out var w2, out var h2, Self);
        if (w <= 0 || h <= 0 || (x, y, w, h) != (x2, y2, w2, h2)) return default;
        return original.get_accState(Self) is int finalState && original.accFocus is Self
            ? FromEditor(origin.Focus, origin.ProviderProcess, original, role, finalState) : default;
    }

    internal static bool SameContext(DictationField origin, DictationField current) =>
        origin.Access == FieldAccess.Writable && current.Access == FieldAccess.Writable &&
        origin.Focus != 0 && current.Focus == origin.Focus && origin.ProviderProcess != 0 &&
        current.ProviderProcess == origin.ProviderProcess && current.ControlTypeId == origin.ControlTypeId;
}
