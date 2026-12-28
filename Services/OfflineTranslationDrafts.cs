namespace Egoist.Voice.Services;

// Кэш принадлежит одной записи. Его пополняет только исполнитель LiveTranslation,
// завершение читает результаты после выхода этого же исполнителя.
internal sealed class OfflineTranslationDrafts(
    Func<string, CancellationToken, Task<VoiceTranslationOutcome>> translate,
    Func<bool>? superseded = null)
{
    private const int Window = 7;
    private const int HistoryLimit = 16;
    private readonly record struct Pair(string Source, string Result);
    private readonly List<Pair> _segments = [];
    private readonly List<Pair> _recent = [];
    private readonly List<Pair> _drafts = [];
    private volatile bool _released;

    internal void StopDrafts() => _released = true;

    internal async Task<VoiceTranslationOutcome> PreviewAsync(string text, CancellationToken token)
    {
        var words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var results = new List<string>();
        var offset = 0;
        while (offset < words.Length)
        {
            token.ThrowIfCancellationRequested();
            // Заканчиваем только уже запущенное окно. Остаток возьмём из финальной
            // гипотезы, даже если старый черновик был длиннее нескольких окон.
            if (_released)
            {
                if (offset == 0)
                    return VoiceTranslationOutcome.Error(TranslationFailureKind.Cancelled, "Черновик остановлен");
                text = string.Join(' ', words, 0, offset);
                break;
            }
            var start = offset++;
            while (offset < words.Length && offset - start < Window &&
                   !EndsSentence(words[offset - 1])) offset++;
            var source = string.Join(' ', words, start, offset - start);
            var index = results.Count;
            if (index < _segments.Count && source == _segments[index].Source)
            {
                results.Add(_segments[index].Result);
                continue;
            }

            // ASR может несколько раз менять последнее слово и вернуться к прежней версии.
            var segment = _recent.FindLast(pair => pair.Source == source);
            if (segment.Result is null)
            {
                // Не запускаем модель для устаревшего хвоста. Уже готовые окна
                // пригодятся следующей гипотезе, предыдущий черновик остаётся в поле.
                if (superseded?.Invoke() == true)
                    return VoiceTranslationOutcome.Error(TranslationFailureKind.Cancelled, "Черновик обновлён");
                var translated = await TranslatePartAsync(source, token).ConfigureAwait(false);
                if (!translated.Succeeded) return translated;
                // OPUS часто заканчивает незавершённую гипотезу точкой.
                // Пока в исходнике нет конца предложения, оставляем место для хвоста.
                var output = translated.Text!;
                if (!EndsSentence(source) && EndsSentence(output) &&
                    output.Length > 1 && char.IsLetterOrDigit(output[^2]))
                    output = output[..^1];
                segment = new(source, output);
                Remember(_recent, segment);
            }
            if (index < _segments.Count) _segments[index] = segment;
            else _segments.Add(segment);
            results.Add(segment.Result);
        }
        for (var i = 1; i < results.Count; i++)
            if (!EndsSentence(results[i - 1])) results[i] = ContinueSentence(results[i]);
        var result = string.Join(' ', results);
        Remember(_drafts, new(text, result));
        return VoiceTranslationOutcome.Success(result);
    }

    private static void Remember(List<Pair> entries, Pair entry)
    {
        if (entries.Count == HistoryLimit) entries.RemoveAt(0);
        entries.Add(entry);
    }

    internal async Task<VoiceTranslationOutcome> FinishAsync(string final, string? shown, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(final))
            return VoiceTranslationOutcome.Error(TranslationFailureKind.Failed, "Не услышал");

        // В поле могло успеть попасть только начало перевода, а следующая
        // гипотеза уже переставила слова. Берём последнюю совместимую пару.
        var words = final.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        for (var i = _drafts.Count - 1; i >= 0; i--)
        {
            var pair = _drafts[i];
            if (!string.IsNullOrEmpty(shown) && pair.Result != shown &&
                !(pair.Result.StartsWith(shown, StringComparison.Ordinal) &&
                  char.IsWhiteSpace(pair.Result[shown.Length]))) continue;
            var tail = UntranslatedTail(pair.Source, final, words, pair.Result == shown, out var boundary);
            if (tail is null) continue;
            if (tail.Length == 0)
                return VoiceTranslationOutcome.Success(WithEnding(pair.Result, words[^1]));

            var suffix = await TranslatePartAsync(tail, token).ConfigureAwait(false);
            if (!suffix.Succeeded) return suffix;
            // После паузы ASR может поставить точку уже за показанным словом.
            var prefix = boundary is null ? pair.Result : WithEnding(pair.Result, boundary);
            var continuation = EndsSentence(prefix) ? suffix.Text! : ContinueSentence(suffix.Text!);
            return VoiceTranslationOutcome.Success(prefix + " " + continuation);
        }
        // Если редактор ещё пуст, допустим обычный перевод всей реплики.
        // При неподтверждённом стыке не заменяем принятый редактором текст.
        return string.IsNullOrEmpty(shown) ? await TranslatePartAsync(final, token).ConfigureAwait(false) :
            VoiceTranslationOutcome.Error(TranslationFailureKind.Failed, "Не удалось продолжить перевод");
    }

    private async Task<VoiceTranslationOutcome> TranslatePartAsync(string source, CancellationToken token)
    {
        var result = await translate(source, token).ConfigureAwait(false);
        if (!result.Succeeded) return result;
        var spaces = result.Text!.Count(char.IsWhiteSpace);
        if (spaces < 5) return result;
        var words = source.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
        // На одном-двух словах OPUS иногда сам придумывает длинное предложение.
        // Один повтор с изменённым знаком, без повторного перевода всей диктовки.
        var limit = words * 3 + 2;
        if (words > 3 || spaces < limit) return result;
        var alternative = EndsSentence(source) ? source[..^1] : source + ".";
        var retry = await translate(alternative, token).ConfigureAwait(false);
        if (!retry.Succeeded) return retry;
        return retry.Text!.Count(char.IsWhiteSpace) < limit
            ? VoiceTranslationOutcome.Success(WithEnding(retry.Text!, source))
            : VoiceTranslationOutcome.Error(TranslationFailureKind.Failed, "Не удалось перевести фразу");
    }

    private static string? UntranslatedTail(string source, string final, string[] words, bool visible,
        out string? boundary)
    {
        boundary = null;
        var previous = source.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        const string punctuation = ".,!?…:;«»\"";
        static bool Same(string left, string right) =>
            left.AsSpan().Trim(punctuation).Equals(right.AsSpan().Trim(punctuation), StringComparison.OrdinalIgnoreCase);

        var common = 0;
        while (common < previous.Length && common < words.Length && Same(previous[common], words[common])) common++;
        if (common == previous.Length)
        {
            if (common > 0) boundary = words[common - 1];
            return string.Join(' ', words, common, words.Length - common);
        }
        if (!visible) return null;

        // Финиш TinyASR может уточнить раннее слово. Для уже принятой строки
        // ищем ту же границу по контексту и повторам, что и при обычной диктовке.
        var completed = StreamingText.Complete(source, final, out var missingContinuation);
        if (missingContinuation) return null;
        if (completed.Length == source.Length)
        {
            return common == words.Length || Same(previous[^1], words[^1]) ? "" : null;
        }
        var suffix = completed.AsSpan(source.Length);
        // Нельзя переводить окончание уже показанного слова как отдельное слово.
        while (!suffix.IsEmpty && !char.IsWhiteSpace(suffix[0])) suffix = suffix[1..];
        return suffix.TrimStart().ToString();
    }

    private static bool EndsSentence(string text) => text[^1] is '.' or '!' or '?' or '…';

    // Соединительные слова OPUS нередко считает началом нового предложения.
    // Имена, аббревиатуры и местоимение I оставляем как есть.
    private static string ContinueSentence(string next)
    {
        var space = next.IndexOf(' ');
        return space > 0 && next[..space] is "And" or "Or" or "But" or "To" or "Of" or "At" or "In" or "With" or "For"
            ? char.ToLowerInvariant(next[0]) + next[1..] : next;
    }

    private static string WithEnding(string translated, string lastWord) =>
        lastWord[^1] is '.' or '!' or '?' or '…' && char.IsLetterOrDigit(translated[^1])
            ? translated + lastWord[^1] : translated;
}
