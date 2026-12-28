namespace Egoist.Voice.Services;

internal sealed record DictationMark(int Offset, string Confirmed, string? InFlight, int FollowingLength = 0)
{
    internal bool OwnSelection(LiveEditState state) =>
        InFlight is null && state.Start == Offset && state.End - state.Start == Confirmed.Length &&
        Confirmed.Length > 0 && state.Text.Length == state.End + FollowingLength && Match(state.Text) is not null;

    internal string? Match(string text)
    {
        if (Offset < 0 || Offset > text.Length) return null;
        // Если последнее сообщение могло быть отправлено, его отсутствие
        // ещё не доказывает, что редактор не обработает его чуть позже.
        var expected = InFlight ?? Confirmed;
        return expected.Length > 0 && text.AsSpan(Offset).StartsWith(expected.AsSpan(), StringComparison.Ordinal)
            ? expected : null;
    }
}

// Адреса живут не дольше самой фразы. Не удерживаем COM-объекты, текст
// пользователя из чужих приложений или содержимое исходного выделения.
internal sealed class DictationTrail
{
    private readonly List<(nint Window, DictationField Field, DictationMark Mark)> _steps = [];
    internal DictationMark? Find(ClickedField next) => _steps.FindLast(s =>
        s.Window == next.Window && s.Field.IsSameField(next.Field)).Mark;

    internal void Remember(ClickedField? field, DictationMark? mark)
    {
        if (field is not { Window: not 0, Field.Access: FieldAccess.Writable, Field.AccessibleEditor: null } ||
            mark is null) return;
        var window = field.Window;
        var address = field.Field;
        _steps.RemoveAll(s => s.Window == window && s.Field.IsSameField(address));
        _steps.Add((window, address, mark));
    }
}
