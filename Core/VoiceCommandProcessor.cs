using System.Text;
using System.Text.RegularExpressions;

namespace Egoist.Voice.Core;

/// <summary>
/// How a command's output joins the text around it. Every command drops the sentence boundary the
/// engine put in front of it — the user said "запятая", not "точка, потом запятая" — and openers
/// additionally swallow the space that would otherwise follow.
/// </summary>
[Flags]
public enum VoiceCommandGlue
{
    None = 0,

    /// <summary>Opening bracket or quote: the next word must sit flush against it.</summary>
    NoSpaceAfter = 1
}

public sealed record VoiceCommand(
    IReadOnlyList<string> Spoken,
    string Replacement,
    VoiceCommandGlue Glue = VoiceCommandGlue.None);

/// <summary>
/// Turns spoken formatting commands into the characters they name.
/// </summary>
/// <remarks>
/// The hard part is not the mapping, it is not firing inside ordinary speech: "точка входа" must
/// stay two words. A command is therefore only honoured when it occupies a whole segment between
/// sentence boundaries, which the engine already marks — GigaAM v3 e2e emits punctuation natively.
/// The same phrase embedded in a sentence is left alone.
/// </remarks>
public sealed class VoiceCommandProcessor
{
    private static readonly char[] Boundaries = ['.', ',', '!', '?', ';', ':', '\n', '\r'];

    public static IReadOnlyList<VoiceCommand> DefaultCommands { get; } =
    [
        new(["новая строка", "с новой строки", "новая строчка", "перенести строку", "перенеси строку"], "\n", VoiceCommandGlue.NoSpaceAfter),
        new(["новый абзац", "с нового абзаца"], "\n\n", VoiceCommandGlue.NoSpaceAfter),
        new(["запятая"], ","),
        new(["точка"], "."),
        new(["точка с запятой"], ";"),
        new(["двоеточие"], ":"),
        new(["тире", "длинное тире"], " —"),
        new(["вопросительный знак"], "?"),
        new(["восклицательный знак"], "!"),
        new(["многоточие", "троеточие", "три точки"], "…"),
        new(["открыть скобку", "скобка открывается"], " (", VoiceCommandGlue.NoSpaceAfter),
        new(["закрыть скобку", "скобка закрывается"], ")"),
        new(["открыть кавычки", "кавычки открываются"], " «", VoiceCommandGlue.NoSpaceAfter),
        new(["закрыть кавычки", "кавычки закрываются"], "»")
    ];

    private readonly Dictionary<string, VoiceCommand> _lookup;
    private readonly IReadOnlyList<InlineCommand> _inlinePunctuation;
    private readonly string[] _inlineAnchors;
    private readonly int _minInlineLength;

    public VoiceCommandProcessor(IEnumerable<VoiceCommand>? commands = null)
    {
        _lookup = new Dictionary<string, VoiceCommand>(StringComparer.Ordinal);
        var selectedCommands = (commands ?? DefaultCommands).ToArray();
        foreach (var command in selectedCommands)
        {
            foreach (var spoken in command.Spoken)
            {
                _lookup[Fold(spoken)] = command;
            }
        }

        _inlinePunctuation = selectedCommands
            .SelectMany(command => command.Spoken
                .Where(spoken => !string.IsNullOrWhiteSpace(spoken) && IsSafeInlineCommand(command, spoken))
                .Select(spoken => new InlineCommand(
                    BuildInlineExpression(spoken),
                    spoken,
                    command)))
            .OrderByDescending(command => command.Spoken.Length)
            .ToArray();

        // Короткий список уникальных опорных слов команд: отсекает ~95% обычных фраз за микросекунды через SIMD IndexOf без Regex.
        _inlineAnchors = _inlinePunctuation
            .Select(c => c.Anchor)
            .Where(a => a.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        _minInlineLength = _inlineAnchors.Length > 0
            ? _inlineAnchors.Min(a => a.Length)
            : int.MaxValue;
    }

    private static readonly HashSet<string> SafeInlineStructuralPhrases = new(StringComparer.Ordinal)
    {
        "с новой строки", "новая строчка", "перенести строку", "перенеси строку",
        "новый абзац", "с нового абзаца", "длинное тире",
        "открыть скобку", "скобка открывается", "закрыть скобку", "скобка закрывается",
        "открыть кавычки", "кавычки открываются", "закрыть кавычки", "кавычки закрываются"
    };

    private static bool IsSafeInlineCommand(VoiceCommand command, string spoken) =>
        command.Replacement is "," or "." or ";" or ":" or "?" or "!" or "…"
        || SafeInlineStructuralPhrases.Contains(Fold(spoken));

    public string Apply(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || _lookup.Count == 0)
        {
            return text;
        }

        var builder = new StringBuilder(text.Length);
        var start = 0;
        var replaced = false;
        var suppressLeadingSpace = false;

        while (start <= text.Length)
        {
            var end = text.IndexOfAny(Boundaries, start);
            var segmentEnd = end < 0 ? text.Length : end;
            var segment = text[start..segmentEnd];
            var delimiter = end < 0 ? string.Empty : text[end].ToString();

            // Точка внутри имени файла делит его на сегменты, но не задаёт голосовую команду.
            var joinedLeft = start >= 2 && text[start - 1] == '.' && char.IsLetterOrDigit(text[start - 2]);
            var joinedRight = end >= 0 && text[end] == '.' && end + 1 < text.Length && char.IsLetterOrDigit(text[end + 1]);
            if (!joinedRight && !(joinedLeft && segment.Length > 0 && !char.IsWhiteSpace(segment[0])) &&
                IsPureCommand(segment) && _lookup.TryGetValue(Fold(segment), out var command))
            {
                replaced = true;

                // The engine already closed the previous segment with a comma or a period. The user
                // asked for a specific mark, so that boundary is replaced rather than added to.
                // Перед открывающей кавычкой или скобкой запятая и двоеточие
                // относятся к предыдущей фразе. Сохраняем их и при отдельной команде.
                if (command.Replacement is not (" «" or " (") || builder.Length == 0 ||
                    builder[^1] is not (',' or ':'))
                    TrimTrailingPunctuation(builder);
                builder.Append(command.Replacement);
                suppressLeadingSpace = command.Glue.HasFlag(VoiceCommandGlue.NoSpaceAfter);
            }
            else
            {
                var inlineSegment = ReplaceInlinePunctuation(segment, joinedLeft, joinedRight, out var inlineReplaced);
                if (inlineReplaced)
                {
                    replaced = true;
                    var first = inlineSegment.AsSpan().TrimStart(' ');
                    if (builder.Length > 0 && builder[^1] == ',' && !first.IsEmpty &&
                        first[0] is ',' or '.' or '!' or '?' or ';' or ':' or '…' or '\n' or '—')
                        builder.Length--;
                    if (delimiter.Length > 0 && EndsWithPunctuation(inlineSegment))
                    {
                        delimiter = string.Empty;
                    }
                }
                builder.Append(suppressLeadingSpace ? inlineSegment.TrimStart() : inlineSegment).Append(delimiter);
                suppressLeadingSpace = false;
            }

            if (end < 0)
            {
                break;
            }
            start = end + 1;
        }

        return replaced ? Tidy(builder.ToString()) : text;
    }

    private string ReplaceInlinePunctuation(string segment, bool joinedLeft, bool joinedRight, out bool replaced)
    {
        if (segment.Length < _minInlineLength || !ContainsAnyAnchor(segment))
        {
            replaced = false;
            return segment;
        }

        var didReplace = false;
        foreach (var candidate in _inlinePunctuation)
        {
            if (candidate.Anchor.Length > 0 &&
                segment.IndexOf(candidate.Anchor, StringComparison.OrdinalIgnoreCase) < 0)
            {
                continue;
            }

            segment = candidate.Expression.Replace(segment, match =>
            {
                var end = match.Index + match.Length;
                if ((joinedLeft && match.Index == 0) || (joinedRight && end == segment.Length) ||
                    IsBlockedInlinePoint(candidate.Spoken, segment, end))
                {
                    return match.Value;
                }

                didReplace = true;
                return candidate.Command.Glue.HasFlag(VoiceCommandGlue.NoSpaceAfter)
                    ? candidate.Command.Replacement
                    : candidate.Command.Replacement + " ";
            });
        }
        replaced = didReplace;
        return segment;
    }

    private bool ContainsAnyAnchor(string segment)
    {
        foreach (var anchor in _inlineAnchors)
        {
            if (segment.IndexOf(anchor, StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
        }
        return false;
    }

    private static bool IsBlockedInlinePoint(string spoken, string text, int afterMatch)
    {
        if (!string.Equals(Fold(spoken), "точка", StringComparison.Ordinal))
        {
            return false;
        }

        var tail = text[afterMatch..].TrimStart();
        if (InlinePointNounPrefixes.Any(prefix => tail.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        var beforeEnd = Math.Max(0, afterMatch - spoken.Length);
        var head = text[..beforeEnd].TrimEnd();
        return InlinePointLeadingAdjectives.Any(adj =>
            head.EndsWith(adj, StringComparison.OrdinalIgnoreCase) &&
            (head.Length == adj.Length || !char.IsLetterOrDigit(head[head.Length - adj.Length - 1])));
    }

    private static bool EndsWithPunctuation(string value)
    {
        for (var index = value.Length - 1; index >= 0; index--)
        {
            if (value[index] == '\n')
            {
                return true;
            }
            if (char.IsWhiteSpace(value[index]))
            {
                continue;
            }
            return value[index] is ',' or '.' or ';' or ':' or '?' or '!' or '…' or '—' or '(' or '«';
        }
        return false;
    }

    private static Regex BuildInlineExpression(string spoken)
    {
        var words = spoken.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var body = string.Join(@"[\s\-]+", words.Select(Regex.Escape));
        return new Regex(
            @"(?<![\p{L}\p{N}_/\\@])" + body + @"(?![\p{L}\p{N}_/\\@])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromMilliseconds(25));
    }

    /// <summary>
    /// Rejects a segment that carries anything the command lookup would silently discard.
    /// </summary>
    /// <remarks>
    /// Folding drops everything that is not a letter, so "новая строка 5" collapsed onto the
    /// command key and the "5" disappeared from the user's text without a trace. Digits are
    /// especially likely here because number normalization runs before this pass.
    /// </remarks>
    private static bool IsPureCommand(string segment)
    {
        foreach (var character in segment)
        {
            if (!char.IsLetter(character) && !char.IsWhiteSpace(character))
            {
                return false;
            }
        }
        return true;
    }

    private static void TrimTrailingPunctuation(StringBuilder builder)
    {
        while (builder.Length > 0 &&
            (char.IsWhiteSpace(builder[^1]) || Array.IndexOf(Boundaries, builder[^1]) >= 0))
        {
            builder.Length--;
        }
    }

    private static string Tidy(string text)
    {
        var builder = new StringBuilder(text.Length);
        foreach (var character in text)
        {
            var previous = builder.Length > 0 ? builder[^1] : '\0';

            // Spaces that ended up next to a mark came from stitching segments, not from speech.
            if (character == ' ' && (previous is ' ' or '\n' or '(' or '«'))
            {
                continue;
            }

            if (character is ',' or '.' or '!' or '?' or ';' or ':' or ')' or '»' or '\n' && previous == ' ')
            {
                builder.Length--;
            }

            builder.Append(character);
        }

        return builder.ToString().Trim();
    }

    private static string Fold(string value)
    {
        var builder = new StringBuilder(value.Length);
        var lastWasSpace = true;
        foreach (var character in value)
        {
            if (char.IsWhiteSpace(character))
            {
                if (!lastWasSpace && builder.Length > 0)
                {
                    builder.Append(' ');
                    lastWasSpace = true;
                }
                continue;
            }

            if (!char.IsLetter(character))
            {
                continue;
            }

            var lowered = char.ToLowerInvariant(character);
            builder.Append(lowered is 'ё' ? 'е' : lowered);
            lastWasSpace = false;
        }

        return builder.ToString().Trim();
    }

    private static readonly string[] InlinePointNounPrefixes =
    [
        "вход", "зрени", "доступ", "опор", "рос", "кипени", "пересечени",
        "назначени", "отсчет", "отсчёт", "на карте", "маршрут",
        "невозврат", "соприкосновени", "продаж", "выдач", "сбор", "контрол"
    ];

    private static readonly string[] InlinePointLeadingAdjectives =
    [
        "отправная", "болевая", "высшая", "крайняя", "конечная", "начальная",
        "слабая", "сильная", "горячая", "мёртвая", "мертвая", "жирная", "пятая"
    ];

    private sealed record InlineCommand(Regex Expression, string Spoken, VoiceCommand Command)
    {
        internal string Anchor { get; } = Spoken
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .OrderByDescending(w => w.Length)
            .FirstOrDefault() ?? string.Empty;
    }
}
