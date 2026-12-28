using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using System.Windows.Automation.Text;

namespace Egoist.Voice.Services;

internal readonly record struct LiveFieldProbe(LiveEditSession? Session, bool IsSensitive,
    LiveFieldIdentity? Identity = null);

internal enum LiveFieldFocus { Unknown, Same, Changed, Sensitive }

internal sealed class LiveFieldIdentity(nint window, int processId, int[] runtimeId)
{
    internal DictationField? Origin { get; init; }
    internal bool CheckDocumentAccess { get; init; }
    internal bool Sensitive { get; private set; }

    internal LiveFieldFocus CheckFocus(out AutomationElement? editor)
    {
        editor = null;
        if (Sensitive) return LiveFieldFocus.Sensitive;
        if (NativeMethods.GetForegroundWindow() != window) return LiveFieldFocus.Changed;
        var current = FocusedEditor(Origin);
        if (current is null) return LiveFieldFocus.Unknown;
        var password = current.GetCachedPropertyValue(AutomationElement.IsPasswordProperty, true);
        if (password is true)
        {
            Sensitive = true;
            return LiveFieldFocus.Sensitive;
        }
        var focusedId = RuntimeId(current);
        if (focusedId is not { Length: > 0 }) return LiveFieldFocus.Unknown;
        if (current.Cached.ProcessId == processId && current.Cached.ControlType == ControlType.Group)
            return LiveFieldFocus.Unknown;
        if (current.Cached.ProcessId != processId || !focusedId.AsSpan().SequenceEqual(runtimeId) ||
            (Origin is { } origin && current.Cached.ControlType.Id != origin.ControlTypeId))
            return LiveFieldFocus.Changed;
        var readOnly = current.GetCachedPropertyValue(ValuePattern.IsReadOnlyProperty, true);
        if (password is not false || !current.Cached.HasKeyboardFocus || !current.Cached.IsEnabled ||
            readOnly is true || readOnly is not false && !CheckDocumentAccess ||
            NativeMethods.GetForegroundWindow() != window) return LiveFieldFocus.Unknown;
        editor = current;
        return LiveFieldFocus.Same;
    }

    internal bool IsCurrent() => CheckFocus(out _) == LiveFieldFocus.Same;

    internal static int[]? RuntimeId(AutomationElement element) =>
        element.GetCachedPropertyValue(AutomationElement.RuntimeIdProperty, true) is int[] { Length: > 0 } id
            ? id : element.GetRuntimeId();

    internal static AutomationElement? FocusedEditor(DictationField? origin)
    {
        if (origin is { } field && NativeLiveEditTarget.FocusForWindow(NativeMethods.GetForegroundWindow()) != field.Focus)
            return null;
        var request = new CacheRequest();
        request.Add(AutomationElement.ProcessIdProperty);
        request.Add(AutomationElement.ControlTypeProperty);
        request.Add(AutomationElement.IsPasswordProperty);
        request.Add(AutomationElement.HasKeyboardFocusProperty);
        request.Add(AutomationElement.IsEnabledProperty);
        request.Add(ValuePattern.IsReadOnlyProperty);
        using var scope = request.Activate();
        var current = AutomationElement.FocusedElement;
        // В Chromium фокус UIA иногда остаётся на документе. Принимаем только
        // единственный дочерний редактор с уже подтверждённым RuntimeId.
        if (current is null || origin is not { } initial || current.Cached.ControlType != ControlType.Document ||
            current.Cached.HasKeyboardFocus) return current;
        var password = current.GetCachedPropertyValue(AutomationElement.IsPasswordProperty, true);
        if (password is true) return current;
        if (password is not false ||
            current.Cached.ProcessId != initial.ProviderProcess || initial.Focus == 0 ||
            !AutomationLiveEditTarget.BelongsToWindow(current, initial.Focus)) return null;
        var matches = current.FindAll(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.HasKeyboardFocusProperty, true));
        return matches.Count == 1 ? matches[0] : null;
    }
}

/// <summary>Текстовый провайдер Windows с доступом к положению каретки и точному диапазону.</summary>
internal sealed class AutomationLiveEditTarget(nint window, LiveFieldIdentity identity, TextPattern pattern,
    Func<bool>? gestureUnchanged, HotkeyModifiers allowedModifiers) : ILiveEditTarget
{
    private const int MaximumLength = LiveEditSession.MaximumFieldLength;
    private static readonly TimeSpan ConfirmBudget = TimeSpan.FromMilliseconds(210);

    internal static LiveFieldProbe Open(nint window, CancellationToken cancellationToken) =>
        OpenForGesture(window, cancellationToken, gestureUnchanged: null);

    internal static LiveFieldProbe OpenForGesture(nint window, CancellationToken cancellationToken,
        Func<bool>? gestureUnchanged, HotkeyModifiers allowedModifiers = HotkeyModifiers.None) =>
        OpenForGesture(window, cancellationToken, gestureUnchanged, expected: null, allowedModifiers);

    internal static LiveFieldProbe OpenForGesture(nint window, CancellationToken cancellationToken,
        Func<bool>? gestureUnchanged, DictationField? expected, HotkeyModifiers allowedModifiers = HotkeyModifiers.None)
    {
        if (expected is { } origin && (origin.Access != FieldAccess.Writable ||
            origin.RuntimeId is not { Length: > 0 } || origin.ProviderProcess == 0 ||
            origin.AccessibleEditor is not null)) return default;
        try { return Probe(window, cancellationToken, gestureUnchanged, expected, allowedModifiers); }
        catch (Exception) { return default; }
    }

    private static LiveFieldProbe Probe(nint window, CancellationToken cancellationToken,
        Func<bool>? gestureUnchanged, DictationField? expected, HotkeyModifiers allowedModifiers)
    {
        LiveFieldProbe probe = default;
        // При первом обращении Chromium может ещё строить дерево доступности.
        // Повторяем только в том же окне, пока жест пользователя не прерван.
        for (var attempt = 0; attempt < 3 && !cancellationToken.IsCancellationRequested; attempt++)
        {
            if (gestureUnchanged?.Invoke() is false) return probe;
            try
            {
                if (probe.Identity is { } previous && !previous.IsCurrent())
                    return previous.Sensitive ? new(null, IsSensitive: true) : probe;
                probe = TryOpen(window, cancellationToken, gestureUnchanged, allowedModifiers, expected);
            }
            catch (Exception error) when (expected.HasValue && error is ElementNotAvailableException or COMException)
            {
                // До первой записи повтор допустим только с фиксированным адресом.
            }
            if (probe.Identity is { Sensitive: true }) return new(null, IsSensitive: true);
            if (probe.Session is not null || probe.IsSensitive || NativeMethods.GetForegroundWindow() != window)
                return probe;
            if (attempt < 2) Thread.Sleep(30);
        }
        return probe;
    }

    private static LiveFieldProbe TryOpen(nint window, CancellationToken cancellationToken,
        Func<bool>? gestureUnchanged, HotkeyModifiers allowedModifiers, DictationField? expected)
    {
        if (window == 0 || window != NativeMethods.GetForegroundWindow() || cancellationToken.IsCancellationRequested)
            return default;
        var policy = PasteTargetPolicy.ResolveForWindow(window);
        if (policy.IsSensitive) return new(null, IsSensitive: true);
        if (policy.Method != PasteMethod.ControlV) return default;

        var element = LiveFieldIdentity.FocusedEditor(expected);
        GameForegroundPolicy.GetWindowThreadProcessId(window, out var process);
        if (element is null || process == 0 || (element.Cached.ProcessId != process && !BelongsToWindow(element, window)))
            return default;
        var password = element.GetCachedPropertyValue(AutomationElement.IsPasswordProperty, true);
        if (password is true) return new(null, IsSensitive: true);
        if (password is not false || !element.Cached.HasKeyboardFocus) return default;
        var type = element.Cached.ControlType;
        if (type != ControlType.Edit && type != ControlType.Document &&
            !(type == ControlType.ComboBox && element.GetCachedPropertyValue(ValuePattern.IsReadOnlyProperty, true) is false))
            return default;
        var id = LiveFieldIdentity.RuntimeId(element);
        if (id is not { Length: > 0 }) return default;
        var pid = element.Cached.ProcessId;
        if (expected is { } initial && (!initial.RuntimeId.AsSpan().SequenceEqual(id) ||
            type.Id != initial.ControlTypeId ||
            (initial.ProcessFromWindow
                ? pid != 0 || initial.ProviderProcess != process || !BelongsToWindow(element, initial.Focus)
                : pid != initial.ProviderProcess))) return default;
        var identity = new LiveFieldIdentity(window, pid, id)
        {
            Origin = expected,
            CheckDocumentAccess = element.GetCachedPropertyValue(ValuePattern.IsReadOnlyProperty, true) is not bool
        };
        var fallback = new LiveFieldProbe(null, IsSensitive: false, identity);
        if (!element.Cached.IsEnabled || !element.TryGetCurrentPattern(TextPattern.Pattern, out var provider) ||
            provider is not TextPattern textPattern || textPattern.SupportedTextSelection == SupportedTextSelection.None)
            return fallback;

        var target = new AutomationLiveEditTarget(window, identity, textPattern, gestureUnchanged, allowedModifiers);
        if (cancellationToken.IsCancellationRequested || target.ReadState(checkSelection: true) is not { } state ||
            state.Text[state.Start..state.End].Any(UnsupportedCharacter)) return fallback;
        // Не запрашиваем Name. В Chromium TextPattern пустого input может
        // возвращать его доступную подпись, а contenteditable — единственный <br>.
        var marker = state is { Start: 0, End: 0, Text.Length: > 0 } &&
            element.Current.FrameworkId == "Chrome" && target.IsCurrent() &&
            IsEmptyMarker(state, element.GetCurrentPropertyValue(ValuePattern.ValueProperty, true) as string);
        return !cancellationToken.IsCancellationRequested && target.IsCurrent()
            ? new(new LiveEditSession(target, state, marker), IsSensitive: false, identity) : fallback;
    }

    internal static bool IsEmptyMarker(LiveEditState state, string? value) =>
        state is { Start: 0, End: 0, Text.Length: > 0 } &&
        (value == "" || (state.Text is "\n" or "\r\n" && value == state.Text));

    public LiveEditState? PendingSelection { get; private set; }

    private static bool UnsupportedCharacter(char value) =>
        char.IsControl(value) || value is '\u2028' or '\u2029' or '\uFFFC';

    public LiveEditState? Read() => ReadState(checkSelection: false);

    private LiveEditState? ReadState(bool checkSelection)
    {
        AutomationElement? editor = null;
        return ReadVerified(() => gestureUnchanged?.Invoke() is not false
            ? identity.CheckFocus(out editor) : LiveFieldFocus.Changed, renew =>
        {
            if (renew)
            {
                // Старый TextPattern мог исчезнуть вместе с узлом UIA.
                // Берём новый только у повторно проверенного исходного поля.
                if (editor is null ||
                    identity.Origin is { ProcessFromWindow: true } origin && !BelongsToWindow(editor, origin.Focus) ||
                    !editor.TryGetCurrentPattern(TextPattern.Pattern, out var provider) ||
                    provider is not TextPattern fresh || fresh.SupportedTextSelection == SupportedTextSelection.None)
                    return null;
                pattern = fresh;
            }
            return ReadRange(pattern, identity.CheckDocumentAccess, checkSelection);
        });
    }

    internal static LiveEditState? ReadVerified(Func<LiveFieldFocus> focus, Func<bool, LiveEditState?> read)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (attempt != 0) Thread.Sleep(16);
            try
            {
                var before = focus();
                if (before == LiveFieldFocus.Unknown) continue;
                if (before != LiveFieldFocus.Same) return null;
                if (read(attempt != 0) is not { } result) continue;
                var after = focus();
                if (after == LiveFieldFocus.Same) return result;
                if (after != LiveFieldFocus.Unknown) return null;
            }
            catch (Exception error) when (error is ElementNotAvailableException or COMException)
            {
                // Только чтение. Выделение и отправка клавиш здесь не повторяются.
            }
        }
        return null;
    }

    internal static LiveEditState? ReadRange(TextPattern pattern, bool checkDocumentAccess, bool checkSelection)
    {
        var document = pattern.DocumentRange;
        if (checkDocumentAccess && document.GetAttributeValue(TextPattern.IsReadOnlyAttribute) is not false)
            return null;
        var text = document.GetText(MaximumLength + 1);
        var ranges = pattern.GetSelection();
        if (text.Length > MaximumLength || ranges is not [var selection]) return null;
        var start = GetOffset(document, selection, TextPatternRangeEndpoint.Start, text);
        var end = GetOffset(document, selection, TextPatternRangeEndpoint.End, text);
        var state = new LiveEditState(text, start, end);
        if (!state.Valid || !selection.GetText(MaximumLength + 1).AsSpan().SequenceEqual(text.AsSpan(start, end - start)))
            return null;
        if (checkSelection)
        {
            // До первой записи убеждаемся без смены выделения, что можем восстановить обе границы.
            var left = RangeAt(document, text, start);
            var right = start == end ? left : RangeAt(document, text, end);
            if (left is null || right is null ||
                !SameOffset(left, TextPatternRangeEndpoint.Start, start) ||
                !SameOffset(right, TextPatternRangeEndpoint.End, end))
                return null;

            // Конец последнего текстового узла и конец его родителя в Chrome
            // различны для CompareEndpoints. Проверяем точный префикс в UTF-16.
            bool SameOffset(TextPatternRange at, TextPatternRangeEndpoint endpoint, int offset) =>
                at.CompareEndpoints(endpoint, selection, endpoint) == 0 ||
                (offset == text.Length && GetOffset(document, at, endpoint, text) == offset);
        }
        return state;
    }

    public bool Select(LiveEditState expected, int start, int end, CancellationToken cancellationToken)
    {
        if (!CanEdit(cancellationToken) || Read() != expected) return false;
        if (expected.Start == start && expected.End == end) return true;
        var source = pattern;
        var selection = ReplacementRange(source, expected, start, end);
        if (selection is null || !CanEdit(cancellationToken) || Read() != expected ||
            !ReferenceEquals(source, pattern) || !IsCurrent() || !CanEdit(cancellationToken))
            return false;
        selection.Select();
        var selected = expected with { Start = start, End = end };
        PendingSelection = selected;
        return Confirm(selected, cancellationToken) is not null;
    }

    internal static TextPatternRange? ReplacementRange(TextPattern pattern, LiveEditState expected, int start, int end)
    {
        var document = pattern.DocumentRange;
        var selection = RangeAt(document, expected.Text, end);
        var beginning = RangeAt(document, expected.Text, start);
        if (selection is null || beginning is null) return null;
        selection.MoveEndpointByRange(TextPatternRangeEndpoint.Start, beginning, TextPatternRangeEndpoint.Start);
        return selection.GetText(MaximumLength + 1).AsSpan().SequenceEqual(expected.Text.AsSpan(start, end - start))
            ? selection : null;
    }

    public bool Replace(LiveEditState expected, int start, int end, string text, CancellationToken cancellationToken,
        Func<bool> tryBeginWrite, bool restoring = false)
    {
        if (!CanEdit(cancellationToken) || !TextInsertionService.CanSendLiveText(allowedModifiers) ||
            text.Any(UnsupportedCharacter))
            return false;
        if (text.Length == 0 && start == end) return Read() == expected;
        // Изменённое другим приложением выделение в UIA может появиться чуть позже DOM.
        // Перед отправкой клавиш дожидаемся устойчивого состояния.
        if (expected.Start != start || expected.End != end || start != end) Thread.Sleep(20);
        var selected = expected with { Start = start, End = end };
        if (!Select(expected, start, end, cancellationToken) ||
            (selected != expected && Read() != selected) ||
            !CanEdit(cancellationToken) ||
            !TextInsertionService.TrySendLiveText(text, window, cancellationToken,
                () => IsCurrent() && CanEdit(cancellationToken) && tryBeginWrite(), allowedModifiers))
            return false;
        PendingSelection = null;
        // Проверку результата выполняет LiveEditSession ровно в одном месте.
        return true;
    }

    public LiveEditState? Confirm(LiveEditState expected, CancellationToken cancellationToken,
        LiveEditState? alternate = null) =>
        AwaitAcknowledgement(expected, alternate, Read, () => CanEdit(cancellationToken) &&
            NativeMethods.GetForegroundWindow() == window, cancellationToken);

    // Дерево доступности иногда публикует текст и каретку в разных кадрах.
    // Повторяем только чтение. Каждый снимок заново проверяет RuntimeId,
    // доступность поля и жест. Пакет клавиш никогда не повторяется.
    internal static LiveEditState? AwaitAcknowledgement(LiveEditState expected, LiveEditState? alternate, Func<LiveEditState?> read,
        Func<bool> allowed, CancellationToken token)
    {
        var started = Stopwatch.GetTimestamp();
        while (!token.IsCancellationRequested && allowed())
        {
            try
            {
                if (read() is { } actual && (actual == expected || actual == alternate))
                    return !token.IsCancellationRequested && allowed() ? actual : null;
            }
            catch (ElementNotAvailableException) { }
            catch (COMException) { }
            catch (InvalidOperationException) { }
            if (Stopwatch.GetElapsedTime(started) >= ConfirmBudget || !allowed() ||
                token.WaitHandle.WaitOne(12)) break;
        }
        return null;
    }

    private bool IsCurrent() => gestureUnchanged?.Invoke() is not false && identity.IsCurrent();

    private bool CanEdit(CancellationToken token) =>
        !token.IsCancellationRequested && gestureUnchanged?.Invoke() is not false;

    internal static bool BelongsToWindow(AutomationElement element, nint window)
    {
        // Chromium может публиковать сфокусированное поле из другого процесса.
        // Привязываемся к цепочке именно захваченного окна, а не к классу процесса.
        var root = AutomationElement.FromHandle(window);
        AutomationElement? node = element;
        for (var depth = 0; depth < 40 && node is not null; depth++)
        {
            if (node.Equals(root)) return true;
            node = TreeWalker.RawViewWalker.GetParent(node);
        }
        return false;
    }

    private static int GetOffset(TextPatternRange document, TextPatternRange selection,
        TextPatternRangeEndpoint endpoint, string text)
    {
        var prefix = document.Clone();
        prefix.MoveEndpointByRange(TextPatternRangeEndpoint.End, selection, endpoint);
        var value = prefix.GetText(MaximumLength + 1);
        return text.StartsWith(value, StringComparison.Ordinal) ? value.Length : -1;
    }

    internal static TextPatternRange? RangeAt(TextPatternRange document, string text, int offset)
    {
        var prefix = document.Clone();
        prefix.MoveEndpointByRange(TextPatternRangeEndpoint.End, document, TextPatternRangeEndpoint.Start);
        // Character у провайдера может соответствовать целой графеме. Сверяем
        // точную строку перед изменением выделения, чтобы не задеть соседний текст.
        if (offset != 0 && !MoveToOffset(offset))
        {
            var count = StringInfo.ParseCombiningCharacters(text[..offset]).Length;
            if (count == offset) return null;
            prefix.MoveEndpointByRange(TextPatternRangeEndpoint.End, document, TextPatternRangeEndpoint.Start);
            if (!MoveToOffset(count)) return null;
        }
        prefix.MoveEndpointByRange(TextPatternRangeEndpoint.Start, prefix, TextPatternRangeEndpoint.End);
        return prefix;

        bool MoveToOffset(int count) =>
            prefix.MoveEndpointByUnit(TextPatternRangeEndpoint.End, TextUnit.Character, count) == count &&
            prefix.GetText(offset + 1).AsSpan().SequenceEqual(text.AsSpan(0, offset));
    }
}
