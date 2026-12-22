using System.Text;
using System.Text.RegularExpressions;

namespace Egoist.Voice.Core;

internal static partial class DictationLayout
{
    private const int MaximumCharacters = 32_768;
    private const int MinimumParagraphCharacters = 100;
    private const int MatchTimeoutMs = 100;
    private const string SentenceStart = @"(?:^|(?<=[.!?])[ \t]+)";
    private const string Imperative =
        @"(?:сохрани(?:те)?|перезапусти(?:те)?|открой(?:те)?|закрой(?:те)?|проверь(?:те)?|" +
        @"отправь(?:те)?|отправляй(?:те)?|добавь(?:те)?|удали(?:те)?|удаляй(?:те)?|запусти(?:те)?|" +
        @"скопируй(?:те)?|вставь(?:те)?|включи(?:те)?|выключи(?:те)?|обнови(?:те)?)";

    internal static string Apply(string text, bool cleanRepetitions)
    {
        if (text.Length == 0 || text.Length > MaximumCharacters ||
            text.Contains("```", StringComparison.Ordinal) || text.Contains("~~~", StringComparison.Ordinal))
            return text;

        try
        {
            StringBuilder? result = null;
            var start = 0;
            var written = 0;
            while (start < text.Length)
            {
                var lineEnd = text.AsSpan(start).IndexOfAny('\r', '\n');
                var end = lineEnd < 0 ? text.Length : start + lineEnd;
                var line = start == 0 && end == text.Length ? text : text[start..end];
                var formatted = FormatLine(line, cleanRepetitions);
                if (formatted != line)
                {
                    result ??= new StringBuilder(text.Length);
                    result.Append(text.AsSpan(written, start - written)).Append(formatted);
                    written = end;
                }
                start = end + 1;
            }
            return result is null ? text : result.Append(text.AsSpan(written)).ToString();
        }
        catch (RegexMatchTimeoutException)
        {
            return text;
        }
    }

    private static string FormatLine(string line, bool cleanRepetitions)
    {
        if (line.Length == 0 || !char.IsLetter(line[0]) ||
            (line.Length < MinimumParagraphCharacters && !line.Contains(',') &&
                (!cleanRepetitions || (!line.Contains('…') && !line.Contains("...", StringComparison.Ordinal)))) ||
            LiteralSyntax().IsMatch(line))
            return line;

        if (cleanRepetitions)
        {
            line = InterruptedStart().Replace(line, match =>
            {
                var fragment = match.Groups["fragment"].ValueSpan;
                var completed = match.Groups["completed"].Value;
                if (match.Groups["lead"].Success != match.Groups["subject"].Success ||
                    fragment.Length >= completed.Length ||
                    !completed.AsSpan().StartsWith(fragment, StringComparison.OrdinalIgnoreCase) ||
                    ShortWord().IsMatch(fragment))
                    return match.Value;

                var spacing = match.Groups["spacing"].Value;
                var subject = match.Groups["subject"].Value;
                return subject.Length == 0
                    ? spacing + UppercaseFirst(completed)
                    : spacing + UppercaseFirst(subject) + completed;
            });
        }

        var list = line.Contains("во-первых", StringComparison.OrdinalIgnoreCase) ? FormatList(line) : null;
        if (list is not null)
            return list;

        if (line.Contains(',')) line = SeparateRequests(line);
        if (line.Length < MinimumParagraphCharacters) return line;

        var paragraphStart = 0;
        return ParagraphTransition().Replace(line, match =>
        {
            if (match.Index - paragraphStart < MinimumParagraphCharacters)
                return match.Value;

            paragraphStart = match.Index + match.Length;
            return Environment.NewLine + Environment.NewLine;
        });
    }

    private static string SeparateRequests(string line)
    {
        // Проверяем каждую запятую по левому и правому контексту. После
        // принятой границы следующий императив становится началом предложения.
        StringBuilder? result = null;
        var written = 0;
        var sentenceStart = 0;
        foreach (var match in ClauseBoundary().EnumerateMatches(line))
        {
            var next = match.Index + match.Length;
            if (line[match.Index] != ',')
            {
                sentenceStart = next;
                continue;
            }

            var first = line.AsSpan(sentenceStart, match.Index - sentenceStart);
            if (!RequestWithObject().IsMatch(first) || DependentClause().IsMatch(first) ||
                !FollowingRequest().IsMatch(line.AsSpan(next)))
                continue;

            result ??= new StringBuilder(line.Length);
            result.Append(line.AsSpan(written, match.Index - written))
                .Append('.').Append(line.AsSpan(match.Index + 1, next - match.Index - 1))
                .Append(char.ToUpperInvariant(line[next]));
            sentenceStart = next;
            written = next + 1;
        }
        return result is null ? line : result.Append(line.AsSpan(written)).ToString();
    }

    private static string? FormatList(string line)
    {
        var markers = ListMarker().Matches(line);
        if (markers.Count < 2 || markers.Count > 5)
            return null;

        ReadOnlySpan<string> ordinals = ["во-первых", "во-вторых", "в-третьих", "в-четвёртых", "в-пятых"];
        for (var index = 0; index < markers.Count; index++)
        {
            var marker = markers[index];
            if (index == 0 && marker.Index > 0 && line[marker.Index - 1] == ',') return null;
            var ordinal = marker.Groups["ordinal"].ValueSpan;
            var expected = ordinals[index];
            if (!ordinal.Equals(expected, StringComparison.OrdinalIgnoreCase) &&
                !(index == 3 && ordinal.Equals("в-четвертых", StringComparison.OrdinalIgnoreCase)))
                return null;

            var itemStart = marker.Index + marker.Length;
            var itemEnd = index + 1 < markers.Count ? markers[index + 1].Index : line.Length;
            var item = line.AsSpan(itemStart, itemEnd - itemStart).Trim();
            if (item.IsEmpty || !char.IsLetterOrDigit(item[0]) || SentenceInsideItem().IsMatch(item))
                return null;
        }

        var result = new StringBuilder(line.Length);
        var heading = line.AsSpan(0, markers[0].Index).TrimEnd();
        if (!heading.IsEmpty)
            result.Append(heading).AppendLine().AppendLine();

        for (var index = 0; index < markers.Count; index++)
        {
            if (index > 0)
                result.AppendLine();
            var marker = markers[index];
            var ordinalStart = marker.Groups["ordinal"].Index;
            var end = index + 1 < markers.Count ? markers[index + 1].Index : line.Length;
            result.Append("- ").Append(char.ToUpperInvariant(line[ordinalStart]))
                .Append(line.AsSpan(ordinalStart + 1, end - ordinalStart - 1).TrimEnd());
        }
        return result.ToString();
    }

    private static string UppercaseFirst(string value) => char.IsUpper(value[0])
        ? value
        : char.ToUpperInvariant(value[0]) + value[1..];

    // Явное форматирование, пути, URL, цитаты, операторы и фрагменты кода.
    [GeneratedRegex("""[\\/@`<>{}=_|\[\]()"«»#*]|[\t]|\p{L}\.\p{L}|\s[-–—]\s[-–—]""",
        RegexOptions.CultureInvariant, MatchTimeoutMs)]
    private static partial Regex LiteralSyntax();

    // Оборванное слово помечено многоточием и непосредственно повторено целиком.
    // Вариант с «я» разрешён только при повторе того же короткого начала.
    [GeneratedRegex(@"(?<spacing>" + SentenceStart + @")(?<lead>[Яя][ ]+)?" +
        @"(?<fragment>[А-Яа-яЁё]{3,6})(?:…|\.{3})[ ]+" +
        @"(?<subject>[Яя][ ]+)?(?<completed>[а-яё]{3,32})(?=[ ,.!?;:]|$)",
        RegexOptions.CultureInvariant, MatchTimeoutMs)]
    private static partial Regex InterruptedStart();

    [GeneratedRegex(@"^(?:без|для|над|под|при|про|все|всё|ещ[её]|вот|уже|был|нет|как|там|сам|кто|что)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeoutMs)]
    private static partial Regex ShortWord();

    [GeneratedRegex(@"[,.!?][ ]+(?=\p{L})", RegexOptions.CultureInvariant, MatchTimeoutMs)]
    private static partial Regex ClauseBoundary();

    [GeneratedRegex(@"^(?:(?:затем|после этого)[ ]+)?(?:не[ ]+)?" + Imperative +
        @"[ ]+[\p{L}\p{N} -]{1,120}$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeoutMs)]
    private static partial Regex RequestWithObject();

    [GeneratedRegex(@"^(?:(?:затем|после этого)[ ]+)?(?:не[ ]+)?" +
        Imperative + @"[ ]+\p{L}",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeoutMs)]
    private static partial Regex FollowingRequest();

    [GeneratedRegex(@"\b(?:если|когда|котор\p{L}*|чтобы|что|как|будто|поскольку|" +
        @"хотя|либо|или|и|пока)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeoutMs)]
    private static partial Regex DependentClause();

    [GeneratedRegex(@"(?:^|(?<=[.,:;!?])[ ]+)(?<ordinal>во-первых|во-вторых|в-третьих|" +
        @"в-четв[её]ртых|в-пятых),[ ]+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeoutMs)]
    private static partial Regex ListMarker();

    [GeneratedRegex(@"[.!?][ ]+\p{Lu}", RegexOptions.CultureInvariant, MatchTimeoutMs)]
    private static partial Regex SentenceInsideItem();

    [GeneratedRegex(@"(?<=[.!?])[ ]+(?=(?:Что касается|Отдельно (?:отмечу|скажу|добавлю)|" +
        @"Подводя итог|В заключение)\b)",
        RegexOptions.CultureInvariant, MatchTimeoutMs)]
    private static partial Regex ParagraphTransition();
}
