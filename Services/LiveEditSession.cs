using System.Runtime.InteropServices;
using System.Text;

namespace Egoist.Voice.Services;

internal readonly record struct LiveEditState(string Text, int Start, int End)
{
    internal bool Valid => Text is { Length: <= LiveEditSession.MaximumFieldLength } &&
        Start >= 0 && Start <= End && End <= Text.Length && ValidText(Text) &&
        Boundary(Start) && Boundary(End);

    private bool Boundary(int index) => index == 0 || index == Text.Length ||
        (!char.IsLowSurrogate(Text[index]) && !(Text[index - 1] == '\r' && Text[index] == '\n'));

    internal static bool ValidText(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\0') return false;
            if (!char.IsSurrogate(text[i])) continue;
            if (!char.IsSurrogatePair(text, i)) return false;
            i++;
        }
        return true;
    }
}

internal interface ILiveEditTarget
{
    LiveEditState? PendingSelection => null;
    LiveEditState? Read();
    LiveEditState? Confirm(LiveEditState expected, CancellationToken token, LiveEditState? alternate = null)
    {
        var state = Read();
        return state == expected || state == alternate ? state : null;
    }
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
    private readonly bool _emptyMarker;
    private bool _markerDisappeared;
    private readonly object _writeGate = new();
    private readonly object _operation = new();
    private LiveEditState _expected;
    private LiveEditState? _unconfirmed;
    private LiveEditState? _unconfirmedBare;
    private int _unconfirmedEnd;
    private string _draft = string.Empty;
    private bool _lost;
    private volatile bool _hasEdited;
    private volatile bool _editingClosed;

    internal bool HasEdited => _hasEdited;
    internal bool AwaitingWriteConfirmation => _unconfirmed is not null;
    // Квитанция содержит только собственную диктовку. Соседний текст поля
    // остаётся в сеансе и не переносится в память восстановления.
    internal DictationMark? Mark => !HasEdited || Restored ? null :
        new(_original.Start, _draft, _unconfirmed?.Text[_original.Start.._unconfirmedEnd],
            _unconfirmed is { } pending ? pending.Text.Length - _unconfirmedEnd :
            _expected.Text.Length - _original.Start - _draft.Length);

    internal LiveEditSession? Rejoin(DictationMark? mark, bool afterRelease, CancellationToken token,
        string? recoveryText = null)
    {
        if (_lost || token.IsCancellationRequested ||
            _original.Start != _original.End && mark?.OwnSelection(_original) != true) return null;
        if (afterRelease && !_emptyMarker && !string.IsNullOrWhiteSpace(recoveryText))
        {
            // Если пользователь уже дописал или вставил всю фразу, распознаём
            // её целиком на прежнем месте, не выделяя и не отправляя повторно.
            var start = mark?.Offset ?? _original.Start - recoveryText.Length;
            if (start >= 0 && start <= _original.Text.Length &&
                _original.Text.AsSpan(start).StartsWith(recoveryText.AsSpan(), StringComparison.Ordinal))
                return new LiveEditSession(_target, _original with { Start = start, End = start + recoveryText.Length })
                {
                    _expected = _original, _draft = recoveryText, _hasEdited = true
                };
        }
        if (mark is null) return this;
        if (_original.Text.Length == 0 || _emptyMarker) return mark.InFlight is null ? this : null;
        var prior = mark.Match(_original.Text);
        if (prior is null) return null;
        // Редактор или сам пользователь уже мог дописать несколько слов.
        // Соседний текст не запоминаем. Длину прежнего хвоста используем
        // только для проверки. Продолжать можно по точному началу финала.
        var shownLength = _original.Text.Length - mark.Offset - mark.FollowingLength;
        if (shownLength != prior.Length)
        {
            if (!afterRelease || shownLength <= prior.Length || recoveryText is null ||
                shownLength > recoveryText.Length ||
                !_original.Text.AsSpan(mark.Offset, shownLength).SequenceEqual(recoveryText.AsSpan(0, shownLength)))
                return null;
            prior = recoveryText[..shownLength];
        }
        if (afterRelease && recoveryText != null && recoveryText != prior &&
            StreamingText.Complete(prior, recoveryText) == prior) return null;
        var end = mark.Offset + prior.Length;
        var atEnd = _original with { Start = end, End = end };
        if (atEnd != _original && (!_target.Select(_original, end, end, token) ||
                _target.Confirm(atEnd, token) != atEnd)) return null;
        // Сохранить старую часть и при явной отмене нового участка.
        return new LiveEditSession(_target, _original with { Start = mark.Offset, End = end })
        {
            _expected = atEnd, _draft = prior, _hasEdited = true
        };
    }
    internal string VisibleText => _draft;
    internal Func<bool>? CanRevise { get; set; }
    internal Action? ConfirmedWrite { get; set; }
    internal bool IsCommitted { get; private set; }
    internal bool Restored { get; private set; }

    // На время перестройки провайдера ставим ввод на паузу. Если сообщение
    // уже ушло, допустимо только точное подтверждение, но не повторная отправка.
    internal bool ResumeVerified(CancellationToken token)
    {
        lock (_operation)
        {
            if (_editingClosed || token.IsCancellationRequested || IsCommitted || !_original.Valid) return false;
            LiveEditState? observed;
            try { observed = _target.Read(); }
            catch (Exception) { return false; }
            if (observed is not { } state || !state.Valid || token.IsCancellationRequested) return false;
            if (_unconfirmed is not null)
            {
                if (state != _unconfirmed && state != _unconfirmedBare) return false;
                _expected = state;
                if (_unconfirmedBare is not null) _markerDisappeared = state == _unconfirmedBare;
                _draft = state.Text[_original.Start.._unconfirmedEnd];
                _unconfirmed = _unconfirmedBare = null;
                ConfirmedWrite?.Invoke();
            }
            else if (state != _expected)
            {
                if (_target.PendingSelection != state || state.Text != _expected.Text ||
                    state.Start < _original.Start || state.End > _original.Start + _draft.Length) return false;
                _expected = state;
            }
            _lost = false;
            return true;
        }
    }

    internal LiveEditSession(ILiveEditTarget target, LiveEditState original, bool emptyMarker = false)
    {
        _target = target;
        _original = original;
        _emptyMarker = emptyMarker && original is { Start: 0, End: 0, Text.Length: > 0 };
        _expected = original;
        _lost = !original.Valid;
    }

    internal bool Complete(string text, CancellationToken token) => Complete(text, token, out _);

    internal bool Complete(string text, CancellationToken token, out bool incompatible)
    {
        incompatible = false;
        if (string.IsNullOrWhiteSpace(text) || text.Length > MaximumFieldLength || !LiveEditState.ValidText(text))
            return false;
        lock (_operation)
        {
            var result = StreamingText.Complete(_draft, text, out incompatible);
            return !incompatible && result.StartsWith(_draft, StringComparison.Ordinal) &&
                Update(result, true, token, appendOnly: true);
        }
    }

    internal bool Update(string text, bool final = false, CancellationToken cancellationToken = default,
        bool appendOnly = false)
    {
        lock (_operation)
        {
            try { return UpdateCore(text, final, cancellationToken, appendOnly); }
            catch (Exception)
            {
                // Провайдер может исчезнуть и после отправки. Повтор недопустим.
                _lost = true;
                return false;
            }
        }
    }

    private bool UpdateCore(string text, bool final, CancellationToken cancellationToken, bool appendOnly)
    {
        if (cancellationToken.IsCancellationRequested || _editingClosed || _lost || IsCommitted ||
            string.IsNullOrWhiteSpace(text) || text.Length > MaximumFieldLength || !LiveEditState.ValidText(text))
            return false;
        if (HasEdited && text == _draft)
        {
            if (!final) return true;
            if (_target.Confirm(_expected, cancellationToken) is null)
            {
                _lost = true;
                return false;
            }
            return ConfirmUpdate();
        }
        var oldLength = HasEdited ? _draft.Length : _original.End - _original.Start;
        if (_expected.Text.Length - oldLength + text.Length > MaximumFieldLength) return false;

        if (appendOnly && HasEdited)
        {
            // На финале допускается только нулевой диапазон после диктовки.
            var end = _original.Start + _draft.Length;
            if (!text.StartsWith(_draft, StringComparison.Ordinal) ||
                !Write(end, end, text[_draft.Length..], text.Length)) return false;
        }
        else if (!HasEdited)
        {
            if (!Write(_original.Start, _original.End, text, text.Length)) return Paused();
        }
        else
        {
            foreach (var change in LiveRevision.Changes(_draft, text))
            {
                var start = _original.Start + change.Offset;
                var nextLength = _draft.Length - change.Removed + change.Inserted.Length;
                if (!Write(start, start + change.Removed, change.Inserted, nextLength)) return Paused();
            }
        }

        // Курсор после исправления в середине должен вернуться к концу диктовки,
        // даже когда справа уже был текст пользователя.
        var caret = _original.Start + text.Length;
        if (_expected.End != caret)
        {
            var atEnd = _expected with { Start = caret, End = caret };
            if (!_target.Select(_expected, caret, caret, cancellationToken) ||
                _target.Confirm(atEnd, cancellationToken) is null)
            {
                _lost = true;
                return false;
            }
            _expected = atEnd;
        }
        return _draft == text && ConfirmUpdate();

        bool Paused()
        {
            if (_lost || final || cancellationToken.IsCancellationRequested || CanRevise?.Invoke() != false) return false;
            var end = _original.Start + _draft.Length;
            var current = _target.PendingSelection is { } own && own.Text == _expected.Text && _target.Read() == own
                ? own : _expected;
            if (current == _expected && (!HasEdited || current.Start == end && current.End == end)) return true;
            if (!HasEdited || !_target.Select(current, end, end, cancellationToken)) return false;
            _expected = current with { Start = end, End = end };
            return _target.Confirm(_expected, cancellationToken) is not null;
        }

        bool ConfirmUpdate()
        {
            lock (_writeGate)
            {
                if (_editingClosed || cancellationToken.IsCancellationRequested) return false;
                IsCommitted = final;
                return true;
            }
        }

        bool Write(int start, int end, string value, int nextLength)
        {
            if (_editingClosed || cancellationToken.IsCancellationRequested ||
                !final && CanRevise?.Invoke() == false) return false;
            var cursor = start + value.Length;
            var updated = new LiveEditState(
                string.Concat(_expected.Text.AsSpan(0, start), value.AsSpan(), _expected.Text.AsSpan(end)),
                cursor, cursor);
            // Только первая запись может убрать подпись или <br> пустого Chromium.
            LiveEditState? bare = _emptyMarker && !HasEdited ? new(value, value.Length, value.Length) : null;
            if (!updated.Valid || !_target.Replace(_expected, start, end, value, cancellationToken, TryBeginWrite) ||
                _target.Confirm(updated, cancellationToken, bare) is not { } confirmed)
            {
                if (final || _unconfirmed is not null || CanRevise?.Invoke() != false) _lost = true;
                return false;
            }
            _expected = confirmed;
            if (bare is not null) _markerDisappeared = confirmed == bare;
            _draft = confirmed.Text.Substring(_original.Start, nextLength);
            _unconfirmed = null;
            _unconfirmedBare = null;
            ConfirmedWrite?.Invoke();
            return true;

            bool TryBeginWrite()
            {
                lock (_writeGate)
                {
                    if (_editingClosed || cancellationToken.IsCancellationRequested ||
                        !final && CanRevise?.Invoke() == false) return false;
                    _unconfirmed = updated;
                    _unconfirmedBare = bare;
                    _unconfirmedEnd = _original.Start + nextLength;
                    _hasEdited = true;
                    return true;
                }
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

    internal void RollBack(CancellationToken cancellationToken = default, Func<bool>? canRestore = null)
    {
        lock (_writeGate) _editingClosed = true;
        lock (_operation)
        {
            try { RestoreOriginal(cancellationToken, canRestore); }
            catch (Exception) { _lost = true; }
        }
    }

    private void RestoreOriginal(CancellationToken cancellationToken, Func<bool>? canRestore)
    {
        if (cancellationToken.IsCancellationRequested || IsCommitted || !HasEdited || _target.Read() is not { } observed)
            return;
        // После тайм-аута ошибку можно исправить, только если поле в точности
        // содержит ожидаемый результат нашего последнего сообщения.
        // Отмена могла прийти после Select, пока ещё не отправлена замена.
        var draftEnd = _original.Start + _draft.Length;
        var pending = _target.PendingSelection == observed && observed.Text == _expected.Text &&
            observed.Start >= _original.Start && observed.End <= draftEnd;
        if (observed != _unconfirmed && observed != _unconfirmedBare &&
            (_draft.Length == 0 || (observed != _expected && !pending))) return;
        var selected = _original.Text[_original.Start.._original.End];
        var restored = new LiveEditState(_original.Text, _original.End, _original.End);
        var allowEmpty = _markerDisappeared || observed == _unconfirmedBare;
        var ownedEnd = observed == _unconfirmed || observed == _unconfirmedBare ? _unconfirmedEnd : draftEnd;
        if (_target.Replace(observed, _original.Start, ownedEnd, selected, cancellationToken,
            () => !cancellationToken.IsCancellationRequested && canRestore?.Invoke() != false, restoring: true) &&
            _target.Confirm(restored, cancellationToken, allowEmpty ? new("", 0, 0) : null) is not null)
        {
            Restored = _original.Start == _original.End ||
                (_target.Select(restored, _original.Start, _original.End, cancellationToken) && _target.Read() == _original);
            _unconfirmed = null;
            _unconfirmedBare = null;
            _draft = string.Empty;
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
    private const int EmGetPasswordChar = 0x00D2;
    private const int EmGetLimitText = 0x00D5;
    private const int EmSetSel = 0x00B1;
    private const int EmReplaceSel = 0x00C2;
    private const uint AbortIfHung = 0x0002;
    private const uint TimeoutMs = 40;
    private const int PasswordStyle = 0x0020;
    private const int UnsafeStyles = PasswordStyle | 0x0800; // ES_PASSWORD, ES_READONLY
    private const int WsChild = 0x40000000;
    private Func<bool>? GestureUnchanged { get; init; }
    private PinnedField? Pin { get; init; }
    public LiveEditState? PendingSelection { get; private set; }

    internal static NativeLiveEditTarget? Find(nint window)
    {
        if (window == 0 || window != NativeMethods.GetForegroundWindow()) return null;
        var thread = GameForegroundPolicy.GetWindowThreadProcessId(window, out var process);
        var focus = FocusForThread(thread);
        if (focus == 0 || !IsWindowUnicode(focus) || !IsWindowEnabled(focus)) return null;
        if (!CanWrite(focus) || GameForegroundPolicy.GetWindowThreadProcessId(focus, out var owner) != thread ||
            owner != process)
            return null;
        return EditorClass(focus) is { } kind ? new(window, focus, thread, process, kind != "EDIT") : null;
    }

    internal static bool IsPasswordField(nint window)
    {
        if (window == 0 || NativeMethods.GetForegroundWindow() != window) return false;
        var thread = GameForegroundPolicy.GetWindowThreadProcessId(window, out _);
        var focus = FocusForThread(thread);
        return focus != 0 && (GetWindowLong(focus, -16) & PasswordStyle) != 0 &&
            InspectNativeField(focus, checkCapacity: false).Access == FieldAccess.Sensitive;
    }

    internal static string? EditorClass(nint focus)
    {
        var name = new StringBuilder(128);
        if (GetClassName(focus, name, name.Capacity) == 0) return null;
        var kind = name.ToString().ToUpperInvariant();
        // WinForms регистрирует подкласс вида WindowsForms10.EDIT.app.0.… .
        const string prefix = "WINDOWSFORMS10.";
        if (kind.StartsWith(prefix, StringComparison.Ordinal))
        {
            var suffix = kind.IndexOf(".APP.", prefix.Length, StringComparison.Ordinal);
            if (suffix > prefix.Length) kind = kind[prefix.Length..suffix];
        }
        return kind is "EDIT" or "RICHEDIT50W" or "RICHEDITD2DPT" or "RICHEDIT20W" or "RICHEDIT60W"
            ? kind : null;
    }

    internal static DictationField InspectNativeField(nint focus, bool checkCapacity = true)
    {
        if (focus == 0 || EditorClass(focus) is not { } kind) return default;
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

    internal LiveEditSession? Open(DictationField expected, Func<bool> gestureUnchanged)
    {
        try
        {
            if (expected.Access != FieldAccess.Writable || !gestureUnchanged() ||
                !expected.IsSameField(InspectNativeField(control, checkCapacity: false))) return null;
            return new NativeLiveEditTarget(window, control, thread, process, richEdit)
                { GestureUnchanged = gestureUnchanged }.Open();
        }
        catch (Exception) { return null; }
    }

    internal static LiveEditSession? OpenPinned(PinnedField pin, Func<bool> unchanged, DictationMark? mark) =>
        new NativeLiveEditTarget(pin.Window, pin.Field.Focus, pin.ThreadId, pin.Field.ProviderProcess, pin.RichEdit)
            { Pin = pin, GestureUnchanged = unchanged }.Open(mark);

    internal LiveEditSession? Open(DictationMark? mark = null)
    {
        var policy = PasteTargetPolicy.ResolveForWindow(window);
        return !policy.IsSensitive && policy.Method == PasteMethod.ControlV && Read() is { Valid: true } state &&
            (!richEdit || state.Start == state.End || mark?.OwnSelection(state) == true)
            ? new LiveEditSession(this, state)
            : null;
    }

    public LiveEditState? Read()
    {
        if (!IsCurrent() || !Send(WmGetTextLength, 0, 0, out var rawLength) ||
            rawLength.ToInt64() is < 0 or > LiveEditSession.MaximumFieldLength)
            return null;
        var length = rawLength.ToInt32();
        var buffer = new StringBuilder((richEdit ? 2 * length : length) + 2);
        if (!IsCurrent() || SendTextBuffer(control, WmGetText, buffer.Capacity, buffer, AbortIfHung, TimeoutMs, out var copied) == 0 ||
            copied != buffer.Length || (Pin is not null && !IsCurrent()) ||
            !Send(EmGetSel, 0, 0, out var selection) || !IsCurrent())
            return null;
        return FromNativeText(buffer.ToString(), length, selection, richEdit);
    }

    internal static LiveEditState? FromNativeText(string text, int length, nint selection, bool richEdit)
    {
        // RichEdit 2+ считает перевод строки одной позицией. WM_GETTEXT может вернуть пару CRLF.
        var copied = text.Length;
        if (richEdit) text = text.Replace("\r\n", "\r");
        if ((length != copied && length != text.Length) || (richEdit && text.Contains('\n'))) return null;
        var packed = selection.ToInt64();
        var start = (int)(packed & 0xffff);
        var end = (int)((packed >> 16) & 0xffff);
        var state = new LiveEditState(text, start, end);
        return state.Valid ? state : null;
    }

    public bool Select(LiveEditState expected, int start, int end, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested || Read() != expected || !IsCurrent() ||
            cancellationToken.IsCancellationRequested || !Send(EmSetSel, start, end, out _)) return false;
        PendingSelection = expected with { Start = start, End = end };
        return Read() == PendingSelection;
    }

    public bool Replace(LiveEditState expected, int start, int end, string text, CancellationToken cancellationToken,
        Func<bool> tryBeginWrite, bool restoring = false)
    {
        if (cancellationToken.IsCancellationRequested || !IsCurrent() || (richEdit && text.Contains('\n')))
            return false;
        var field = InspectNativeField(control, checkCapacity: false);
        if (field.Access != FieldAccess.Writable || (field.DigitsOnly && text.AsSpan().ContainsAnyExceptInRange('0', '9')) ||
            (field.SingleLine && text.AsSpan().IndexOfAny('\r', '\n') >= 0) ||
            !Send(EmGetLimitText, 0, 0, out var limit) ||
            (limit > 0 && expected.Text.Length - (end - start) + text.Length > limit)) return false;
        if (start != expected.Start || end != expected.End)
        {
            if (!Select(expected, start, end, cancellationToken)) return false;
        }
        else if (Read() != expected) return false;
        if (!IsCurrent() || cancellationToken.IsCancellationRequested || !tryBeginWrite() ||
            SendText(control, EmReplaceSel, 1, text, AbortIfHung, TimeoutMs, out _) == 0) return false;
        PendingSelection = null;
        return true;
    }

    internal bool HasFocus() =>
        NativeMethods.GetForegroundWindow() == window && FocusForThread(thread) == control &&
        GameForegroundPolicy.GetWindowThreadProcessId(control, out var owner) == thread &&
        owner == process;

    private bool IsCurrent()
    {
        if (GestureUnchanged?.Invoke() is false) return false;
        // Только поле, подтверждённое кликом, допускает фоновую замену диапазона.
        // Пока редактор отвечал на EM_GETPASSWORDCHAR, цель могла смениться.
        if (Pin is { } pin)
            return pin.IsValid && Unmasked(control) && pin.IsValid && GestureUnchanged?.Invoke() is true;
        return HasFocus() && IsWindowUnicode(control) && IsWindowEnabled(control) && CanWrite(control) &&
            EditorClass(control) is { } kind && richEdit == (kind != "EDIT") && Unmasked(control);
    }

    internal static bool Unmasked(nint control) =>
        SendMessageTimeout(control, EmGetPasswordChar, 0, 0, AbortIfHung, TimeoutMs, out var mask) != 0 && mask == 0;

    internal static bool CanPin(nint control)
    {
        const int number = 0x2000;
        return IsWindowUnicode(control) && (GetWindowLong(control, -16) & (UnsafeStyles | WsChild | number)) == WsChild;
    }

    private bool Send(int message, nint first, nint second, out nint result) =>
        SendMessageTimeout(control, message, first, second, AbortIfHung, TimeoutMs, out result) != 0;

    private static bool CanWrite(nint handle) =>
        (GetWindowLong(handle, -16) & (UnsafeStyles | WsChild)) == WsChild;

    internal static nint FocusForWindow(nint window) => window == 0
        ? 0 : FocusForThread(GameForegroundPolicy.GetWindowThreadProcessId(window, out _));

    internal static nint ActiveFocusForWindow(nint window) => window == 0
        ? 0 : FocusForThread(GameForegroundPolicy.GetWindowThreadProcessId(window, out _), window);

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

    private static nint FocusForThread(uint id, nint active = 0)
    {
        if (id == 0) return 0;
        var state = new GuiThreadInfo { Size = Marshal.SizeOf<GuiThreadInfo>() };
        return GetGUIThreadInfo(id, ref state) && (active == 0 || state.Active == active) ? state.Focus : 0;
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
