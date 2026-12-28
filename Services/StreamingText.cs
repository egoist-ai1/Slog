using System.Text.RegularExpressions;

namespace Egoist.Voice.Services;

// В поле остаётся именно то, что редактор подтвердил до отпускания.
// Финал может продолжить строку, но не переписать даже один её символ.
internal static partial class StreamingText
{
    [GeneratedRegex(@"[\p{L}\p{M}\p{Nd}]+", RegexOptions.CultureInvariant)]
    private static partial Regex Words();

    // Вызывается только для префикса, подтверждённого в этом же поле.

    internal static string Complete(string visible, string final) => Complete(visible, final, out _);

    internal static string Complete(string visible, string final, out bool missingContinuation)
    {
        missingContinuation = false;
        if (visible.Length == 0) return final;
        if (string.IsNullOrWhiteSpace(final) || visible == final) return visible;
        if (final.StartsWith(visible, StringComparison.OrdinalIgnoreCase))
            return visible + final[visible.Length..];
        var left = Words().Matches(visible);
        var right = Words().Matches(final);
        if (left.Count == 0 || right.Count == 0)
        {
            missingContinuation = right.Count > 0;
            return visible;
        }
        // Финал мог оборваться задолго до последних четырёх слов.
        if (right.Count < left.Count)
        {
            var common = 0;
            while (common < right.Count && Same(left[common], right[common])) common++;
            if (common == right.Count) return visible;
        }

        // Пропускаем уже произнесённое. Для повторяющихся слов выбираем
        // совпадение с самым длинным контекстом, при равенстве — ближайшее.
        var last = left.Count - 1;
        var index = -1;
        var best = 0;
        var trailing = 0;
        for (var back = 0; back <= Math.Min(3, last); back++)
        {
            var x = last - back;
            for (var j = 0; j < right.Count; j++)
            {
                if (!Same(left[x], right[j])) continue;
                int run = 1;
                while (run < 12 && run <= x && run <= j && Same(left[x - run], right[j - run])) run++;
                var delta = Math.Abs(j - x);
                // Не считать короткий случайный предлог далеко от границы якорем.
                if (run == 1 && delta > 2) continue;
                int score = run * 16 - Math.Min(delta, 12) - back * 5;
                if (score <= best) continue;
                best = score;
                index = j;
                trailing = back;
            }
            if (back == 0 && best >= 30) break;
        }

        if (index < 0)
        {
            // Даже более короткий финал может содержать совсем другие слова.
            missingContinuation = true;
            return visible;
        }
        var anchor = index;
        index += trailing;
        // Модель могла добавить слова перед уже введённым последним словом.
        // Без перезаписи нельзя вставить даже пропущенное «не». Сохраняем
        // полный вариант для восстановления и не дублируем видимую часть.
        if (trailing > 0 && (index >= right.Count || !Same(left[last], right[index])))
        {
            for (var j = anchor + 1; j < right.Count; j++)
            {
                if (!Same(left[last], right[j])) continue;
                if (j > index) { missingContinuation = true; return visible; }
                index = j;
                break;
            }
        }
        if (index > last)
        {
            missingContinuation = true;
            return visible;
        }
        if (index >= right.Count)
        {
            missingContinuation = anchor + 1 < right.Count;
            return visible;
        }
        var end = right[index].Index + right[index].Length;
        var shownEnd = left[last].Index + left[last].Length;
        if (trailing > 0 && !Same(left[last], right[index]))
        {
            // Совпало лишь начало фразы. Можно закончить начатое слово,
            // но нельзя пропустить его замену и дописать всё, что за ней.
            if (shownEnd != visible.Length ||
                !right[index].ValueSpan.StartsWith(left[last].ValueSpan, StringComparison.OrdinalIgnoreCase))
            {
                missingContinuation = true;
                return visible;
            }
            end = right[index].Index + left[last].Length;
        }

        if (shownEnd < visible.Length)
        {
            // Существующий знак в конце не исправляем и не дублируем.
            if (index + 1 == right.Count) return visible;
            var separator = char.IsWhiteSpace(visible[^1]) ? "" : " ";
            return visible + separator + final[right[index + 1].Index..];
        }
        return visible + final[end..];

        static bool Same(Match a, Match b) => a.ValueSpan.Equals(b.ValueSpan, StringComparison.OrdinalIgnoreCase) ||
            a.Length == b.Length && a.Value.Replace('ё', 'е').Replace('Ё', 'Е').Equals(
                b.Value.Replace('ё', 'е').Replace('Ё', 'Е'), StringComparison.OrdinalIgnoreCase);
    }
}
