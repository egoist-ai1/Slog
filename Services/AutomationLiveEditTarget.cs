using System.Windows.Automation;
using System.Windows.Automation.Text;

namespace Egoist.Voice.Services;

internal readonly record struct LiveFieldProbe(LiveEditSession? Session, bool IsSensitive,
    LiveFieldIdentity? Identity = null);

internal enum LiveFieldFocus { Unknown, Same, Changed, Sensitive }

internal sealed class LiveFieldIdentity(nint window, int processId, int[] runtimeId)
{
    internal LiveFieldFocus CheckFocus()
    {
        if (NativeMethods.GetForegroundWindow() != window) return LiveFieldFocus.Changed;
        var current = AutomationElement.FocusedElement;
        if (current is null) return LiveFieldFocus.Unknown;
        var password = current.GetCurrentPropertyValue(AutomationElement.IsPasswordProperty, true);
        if (password is true) return LiveFieldFocus.Sensitive;
        var focusedId = current.GetRuntimeId();
        if (focusedId is not { Length: > 0 }) return LiveFieldFocus.Unknown;
        if (current.Current.ProcessId != processId || !focusedId.AsSpan().SequenceEqual(runtimeId))
            return LiveFieldFocus.Changed;
        return password is false ? LiveFieldFocus.Same : LiveFieldFocus.Unknown;
    }

    internal bool IsCurrent() => CheckFocus() == LiveFieldFocus.Same;
}

/// <summary>Текстовый провайдер Windows с доступом к положению каретки и точному диапазону.</summary>
internal sealed class AutomationLiveEditTarget(nint window, LiveFieldIdentity identity, TextPattern pattern,
    Func<bool>? gestureUnchanged, HotkeyModifiers allowedModifiers) : ILiveEditTarget
{
    private const int MaximumLength = LiveEditSession.MaximumFieldLength;
    private const int ConfirmAttempts = 6;
    private const int ConfirmDelayMilliseconds = 10;

    internal static LiveFieldProbe Open(nint window, CancellationToken cancellationToken) =>
        OpenForGesture(window, cancellationToken, gestureUnchanged: null);

    internal static LiveFieldProbe OpenForGesture(nint window, CancellationToken cancellationToken,
        Func<bool>? gestureUnchanged, HotkeyModifiers allowedModifiers = HotkeyModifiers.None)
    {
        LiveFieldProbe probe = default;
        // При первом обращении Chromium может ещё строить дерево доступности.
        // Повторяем только в том же окне, пока жест пользователя не прерван.
        for (var attempt = 0; attempt < 3 && !cancellationToken.IsCancellationRequested; attempt++)
        {
            if (gestureUnchanged?.Invoke() is false ||
                (probe.Identity is { } previous && !previous.IsCurrent()))
                return probe;
            probe = TryOpen(window, cancellationToken, gestureUnchanged, allowedModifiers);
            if (probe.Session is not null || probe.IsSensitive || NativeMethods.GetForegroundWindow() != window)
                return probe;
            if (attempt < 2) Thread.Sleep(30);
        }
        return probe;
    }

    private static LiveFieldProbe TryOpen(nint window, CancellationToken cancellationToken,
        Func<bool>? gestureUnchanged, HotkeyModifiers allowedModifiers)
    {
        if (window == 0 || window != NativeMethods.GetForegroundWindow() || cancellationToken.IsCancellationRequested)
            return default;
        var policy = PasteTargetPolicy.ResolveForWindow(window);
        if (policy.IsSensitive) return new(null, IsSensitive: true);
        if (policy.Method != PasteMethod.ControlV) return default;

        var element = AutomationElement.FocusedElement;
        GameForegroundPolicy.GetWindowThreadProcessId(window, out var process);
        if (element is null || (element.Current.ProcessId != process && !BelongsToWindow(element, window)))
            return default;
        var password = element.GetCurrentPropertyValue(AutomationElement.IsPasswordProperty, true);
        if (password is true) return new(null, IsSensitive: true);
        if (password is not false) return default;
        var type = element.Current.ControlType;
        if (type != ControlType.Edit && type != ControlType.Document) return default;
        var identity = new LiveFieldIdentity(window, element.Current.ProcessId, element.GetRuntimeId());
        var fallback = new LiveFieldProbe(null, IsSensitive: false, identity);
        if (!element.Current.IsEnabled || !element.TryGetCurrentPattern(TextPattern.Pattern, out var provider) ||
            provider is not TextPattern textPattern || textPattern.SupportedTextSelection == SupportedTextSelection.None)
            return fallback;

        var writable = element.TryGetCurrentPattern(ValuePattern.Pattern, out var value) && value is ValuePattern valuePattern
            ? !valuePattern.Current.IsReadOnly
            : textPattern.DocumentRange.GetAttributeValue(TextPattern.IsReadOnlyAttribute) is false;
        if (!writable) return fallback;
        var target = new AutomationLiveEditTarget(window, identity, textPattern, gestureUnchanged, allowedModifiers);
        return !cancellationToken.IsCancellationRequested && target.Read() is { } state
            ? new(new LiveEditSession(target, state), IsSensitive: false, identity)
            : fallback;
    }

    public LiveEditState? Read()
    {
        if (!IsCurrent()) return null;
        var document = pattern.DocumentRange;
        var text = document.GetText(MaximumLength + 1);
        var ranges = pattern.GetSelection();
        if (text.Length > MaximumLength || ranges is not [var selection]) return null;
        var start = GetOffset(document, selection, TextPatternRangeEndpoint.Start);
        var end = GetOffset(document, selection, TextPatternRangeEndpoint.End);
        return start <= end && end <= text.Length && IsCurrent() ? new(text, start, end) : null;
    }

    public bool Select(LiveEditState expected, int start, int end, CancellationToken cancellationToken) =>
        SelectCore(expected, start, end, cancellationToken, restoring: true);

    private bool SelectCore(LiveEditState expected, int start, int end, CancellationToken cancellationToken, bool restoring)
    {
        if (!CanEdit(cancellationToken, restoring) || Read() != expected) return false;
        if (expected.Start == start && expected.End == end) return true;
        var document = pattern.DocumentRange;
        var selection = RangeAt(document, expected.Text, end);
        var beginning = RangeAt(document, expected.Text, start);
        if (selection is null || beginning is null || !CanEdit(cancellationToken, restoring) || !IsCurrent())
            return false;
        selection.MoveEndpointByRange(TextPatternRangeEndpoint.Start, beginning, TextPatternRangeEndpoint.Start);
        if (!CanEdit(cancellationToken, restoring) || !IsCurrent()) return false;
        selection.Select();
        return Confirm(expected with { Start = start, End = end }, cancellationToken);
    }

    public bool Replace(LiveEditState expected, int start, int end, string text, CancellationToken cancellationToken,
        Func<bool> tryBeginWrite, bool restoring = false)
    {
        if (!CanEdit(cancellationToken, restoring) || !TextInsertionService.CanSendLiveText(allowedModifiers) ||
            text.Any(char.IsControl))
            return false;
        if (text.Length == 0 && start == end) return Read() == expected;
        // Изменённое другим приложением выделение в UIA может появиться чуть позже DOM.
        // Перед отправкой клавиш дожидаемся устойчивого состояния.
        Thread.Sleep(20);
        if (!SelectCore(expected, start, end, cancellationToken, restoring) || !IsCurrent() ||
            !CanEdit(cancellationToken, restoring) ||
            !TextInsertionService.TrySendLiveText(text, window, cancellationToken, tryBeginWrite, allowedModifiers))
            return false;
        var caret = start + text.Length;
        var updated = string.Concat(expected.Text.AsSpan(0, start), text.AsSpan(), expected.Text.AsSpan(end));
        return Confirm(new LiveEditState(updated, caret, caret), cancellationToken);
    }

    private bool Confirm(LiveEditState expected, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < ConfirmAttempts && !cancellationToken.IsCancellationRequested; attempt++)
        {
            if (Read() == expected) return true;
            if (!IsCurrent()) return false;
            Thread.Sleep(ConfirmDelayMilliseconds);
        }
        return false;
    }

    private bool IsCurrent() => identity.IsCurrent();

    private bool CanEdit(CancellationToken token, bool restoring) =>
        !token.IsCancellationRequested && (restoring || gestureUnchanged?.Invoke() is not false);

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

    private static int GetOffset(TextPatternRange document, TextPatternRange selection, TextPatternRangeEndpoint endpoint)
    {
        var prefix = document.Clone();
        prefix.MoveEndpointByRange(TextPatternRangeEndpoint.End, selection, endpoint);
        return prefix.GetText(MaximumLength + 1).Length;
    }

    private static TextPatternRange? RangeAt(TextPatternRange document, string text, int offset)
    {
        var prefix = document.Clone();
        prefix.MoveEndpointByRange(TextPatternRangeEndpoint.End, document, TextPatternRangeEndpoint.Start);
        // Character у провайдера может соответствовать целой графеме. Сверяем
        // точную строку перед изменением выделения, чтобы не задеть соседний текст.
        if (offset != 0 && (prefix.MoveEndpointByUnit(TextPatternRangeEndpoint.End, TextUnit.Character, offset) != offset ||
                           !prefix.GetText(offset + 1).AsSpan().SequenceEqual(text.AsSpan(0, offset))))
            return null;
        prefix.MoveEndpointByRange(TextPatternRangeEndpoint.Start, prefix, TextPatternRangeEndpoint.End);
        return prefix;
    }
}
