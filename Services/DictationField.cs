namespace Egoist.Voice.Services;

internal enum FieldAccess { Unknown, Sensitive, ReadOnly, Writable }

// Зависший провайдер не должен занять все рабочие потоки. После тайм-аута
// слот остаётся за вызовом до его фактического завершения.
internal sealed class FieldProbeLimiter
{
    private readonly Dictionary<uint, int> _inFlight = [];

    internal async Task<DictationField> RunAsync(uint process, Func<DictationField> inspect, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (_inFlight)
        {
            var count = _inFlight.GetValueOrDefault(process);
            if (process == 0 || count >= 2 || _inFlight.Values.Sum() >= 4) return default;
            _inFlight[process] = count + 1;
        }

        var query = Task.Run(() =>
        {
            try { return inspect(); }
            catch (Exception) { return default; }
            finally
            {
                lock (_inFlight)
                    if (--_inFlight[process] == 0) _inFlight.Remove(process);
            }
        });
        try { return await query.WaitAsync(TimeSpan.FromMilliseconds(160), token).ConfigureAwait(false); }
        catch (TimeoutException) { return default; }
    }
}

// Только метаданные. HWND различает нативные поля, RuntimeId — поля внутри одного окна WPF/Chromium.
internal readonly record struct DictationField(
    FieldAccess Access, nint Focus = 0, int[]? RuntimeId = null, bool SingleLine = false,
    bool NativeMultiline = false, bool DigitsOnly = false)
{
    internal bool Accepts(string text) => !DigitsOnly ||
        (text.Length > 0 && !text.AsSpan().ContainsAnyExceptInRange('0', '9'));

    internal bool IsSameField(DictationField other) =>
        Focus == other.Focus && (Focus != 0 || RuntimeId is { Length: > 0 }) &&
        RuntimeId.AsSpan().SequenceEqual(other.RuntimeId);

    internal string PrepareText(string text)
    {
        const string breaks = "\r\n\v\f\u0085\u2028\u2029";
        if (NativeMultiline) return text.ReplaceLineEndings("\r\n");
        if (!SingleLine || text.AsSpan().IndexOfAny(breaks.AsSpan()) < 0) return text;

        // Каждый добавленный пробел заменяет хотя бы один перенос.
        Span<char> result = text.Length <= 512 ? stackalloc char[text.Length] : new char[text.Length];
        var length = 0;
        var pendingSpace = false;
        foreach (var ch in text)
        {
            if (breaks.Contains(ch))
            {
                while (length > 0 && result[length - 1] is ' ' or '\t') length--;
                pendingSpace = length > 0;
                continue;
            }
            if (pendingSpace)
            {
                if (ch is ' ' or '\t') continue;
                if (result[length - 1] is not ('«' or '(' or '[' or '{') &&
                    ch is not (',' or '.' or ';' or ':' or '!' or '?' or ')' or ']' or '}' or '»'))
                    result[length++] = ' ';
                pendingSpace = false;
            }
            result[length++] = ch;
        }
        return new string(result[..length]);
    }
}
