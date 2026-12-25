using System.Buffers;
using System.Text;
using System.Text.RegularExpressions;

namespace Egoist.Voice.Core;

internal static partial class DictationLayout
{
    private const int MaximumCharacters = 32_768;
    private const int MinimumParagraphCharacters = 100;
    private const int MatchTimeoutMs = 100;
    private static readonly SearchValues<char> LiteralCharacters =
        SearchValues.Create("\\/@`<>{}=_|[]()\"«»#*\t");
    private static readonly SearchValues<char> Boundaries = SearchValues.Create(",.!?");
    private static readonly SearchValues<char> AmbiguousSyntax = SearchValues.Create(".-–—");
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
            if (text.AsSpan().IndexOfAny('\r', '\n') < 0)
                return FormatLine(text, cleanRepetitions);

            StringBuilder? result = null;
            var start = 0;
            var written = 0;
            while (start < text.Length)
            {
                var lineEnd = text.AsSpan(start).IndexOfAny('\r', '\n');
                var end = lineEnd < 0 ? text.Length : start + lineEnd;
                var line = text[start..end];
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
            HasLiteralSyntax(line))
            return line;

        if (cleanRepetitions && (line.Contains('…') || line.Contains("...", StringComparison.Ordinal)))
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

        return FormatBoundaries(line);
    }

    private static string FormatBoundaries(string line)
    {
        // Императив после принятой запятой не может быть вводной фразой абзаца.
        // Проверяем обе границы за один проход по исходной строке.
        (int Punctuation, int Next) firstEdit = default;
        List<(int Punctuation, int Next)>? additionalEdits = null;
        var length = line.Length;
        var sentenceStart = 0;
        var paragraphStart = 0;
        var remaining = line.AsSpan();
        while (true)
        {
            var offset = remaining.IndexOfAny(Boundaries);
            if (offset < 0) break;
            var punctuation = line.Length - remaining.Length + offset;
            remaining = remaining[(offset + 1)..];
            if (remaining.IsEmpty || remaining[0] != ' ') continue;
            remaining = remaining.TrimStart(' ');
            if (remaining.IsEmpty || !char.IsLetter(remaining[0])) continue;

            var next = line.Length - remaining.Length;
            if (line[punctuation] != ',')
            {
                sentenceStart = next;
                if (punctuation + 1 - paragraphStart < MinimumParagraphCharacters ||
                    remaining[0] is not ('Ч' or 'О' or 'П' or 'В') ||
                    !ParagraphTransition().IsMatch(remaining)) continue;

                length += 2 * Environment.NewLine.Length - (next - punctuation - 1);
                paragraphStart = next;
            }
            else
            {
                var first = line.AsSpan(sentenceStart, punctuation - sentenceStart);
                if (!RequestWithObject().IsMatch(first) || DependentClause().IsMatch(first) ||
                    !FollowingRequest().IsMatch(remaining))
                    continue;
                sentenceStart = next;
            }

            if (firstEdit.Next == 0) firstEdit = (punctuation, next);
            else (additionalEdits ??= []).Add((punctuation, next));
        }
        if (firstEdit.Next == 0) return line;

        // Выделяем только итоговую строку для одиночного изменения.
        // При нескольких изменениях храним позиции, без копий текста.
        return string.Create(length, (line, firstEdit, additionalEdits), static (output, state) =>
        {
            var copied = 0;
            WriteBoundary(state.line, ref copied, ref output, state.firstEdit);
            if (state.additionalEdits is not null)
                foreach (var edit in state.additionalEdits)
                    WriteBoundary(state.line, ref copied, ref output, edit);
            state.line.AsSpan(copied).CopyTo(output);
        });
    }

    private static void WriteBoundary(string line, ref int copied, ref Span<char> output,
        (int Punctuation, int Next) edit)
    {
        var prefix = line.AsSpan(copied, edit.Punctuation - copied);
        prefix.CopyTo(output);
        output = output[prefix.Length..];
        if (line[edit.Punctuation] == ',')
        {
            var spacing = line.AsSpan(edit.Punctuation + 1, edit.Next - edit.Punctuation - 1);
            output[0] = '.';
            spacing.CopyTo(output[1..]);
            output[spacing.Length + 1] = char.ToUpperInvariant(line[edit.Next]);
            output = output[(spacing.Length + 2)..];
            copied = edit.Next + 1;
            return;
        }

        output[0] = line[edit.Punctuation];
        var newline = Environment.NewLine.AsSpan();
        newline.CopyTo(output[1..]);
        newline.CopyTo(output[(1 + newline.Length)..]);
        output = output[(1 + 2 * newline.Length)..];
        copied = edit.Next;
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
    private static bool HasLiteralSyntax(ReadOnlySpan<char> line)
    {
        if (line.IndexOfAny(LiteralCharacters) >= 0) return true;
        var start = 1;
        while (start + 1 < line.Length)
        {
            var offset = line[start..^1].IndexOfAny(AmbiguousSyntax);
            if (offset < 0) break;
            var i = start + offset;
            start = i + 1;
            if (line[i] == '.' && char.IsLetter(line[i - 1]) && char.IsLetter(line[i + 1]))
                return true;
            if (line[i] is '-' or '–' or '—' && char.IsWhiteSpace(line[i - 1]) &&
                char.IsWhiteSpace(line[i + 1]) && i + 2 < line.Length && line[i + 2] is '-' or '–' or '—')
                return true;
        }
        return false;
    }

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

    [GeneratedRegex(@"^(?:Что касается|Отдельно (?:отмечу|скажу|добавлю)|" +
        @"Подводя итог|В заключение)\b", RegexOptions.CultureInvariant, MatchTimeoutMs)]
    private static partial Regex ParagraphTransition();
}
