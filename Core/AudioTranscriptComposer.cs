using System.Buffers;
using System.Text;

namespace Egoist.Voice.Core;

/// <summary>
/// Projects punctuation from a second recognition of the same audio onto the primary words.
/// The secondary hypothesis never supplies words, spelling, Latin case or digits.
/// </summary>
public static class AudioTranscriptComposer
{
    // Dictation-sized alignment only. Larger/structured input safely retains the primary text.
    // The largest edit-distance table is one MiB, regardless of caller input length.
    private const int MaximumInputCharacters = 32_768;
    private const int MaximumTokens = 512;
    private const int MaximumAlignmentCells = 262_144;

    public static string Compose(string? primary, string? secondaryAudioTranscript)
    {
        if (string.IsNullOrWhiteSpace(primary))
        {
            return string.Empty;
        }

        if (string.IsNullOrWhiteSpace(secondaryAudioTranscript) ||
            primary.Length > MaximumInputCharacters ||
            secondaryAudioTranscript.Length > MaximumInputCharacters)
        {
            return primary;
        }

        // Each pair of words needs at least one separating UTF-16 code unit.
        // At most 8 KiB of stack storage across both hypotheses.
        Span<Token> primaryBuffer = stackalloc Token[Math.Min(MaximumTokens, (primary.Length + 1) / 2)];
        if (!TryTokenize(primary, primaryBuffer, requirePlain: true, out var primaryCount) || primaryCount == 0)
        {
            return primary;
        }

        Span<Token> secondaryBuffer = stackalloc Token[Math.Min(MaximumTokens, (secondaryAudioTranscript.Length + 1) / 2)];
        if (!TryTokenize(secondaryAudioTranscript, secondaryBuffer, requirePlain: false, out var secondaryCount) ||
            secondaryCount == 0 ||
            (long)(primaryCount + 1) * (secondaryCount + 1) > MaximumAlignmentCells)
        {
            return primary;
        }

        // Если слова совпали, выравнивание уже известно: не строим таблицу расстояний
        // и не материализуем отдельную строку для каждого слова обеих гипотез.
        var words = primaryBuffer[..primaryCount];
        var formattedWords = secondaryBuffer[..secondaryCount];
        var mapping = WordsMatch(primary, words, secondaryAudioTranscript, formattedWords)
            ? null : Align(Keys(primary, words), Keys(secondaryAudioTranscript, formattedWords));
        var result = new StringBuilder(primary.Length);
        var joinWithHyphen = false;
        for (var index = 0; index < words.Length; index++)
        {
            if (index > 0 && !joinWithHyphen)
            {
                result.Append(' ');
            }
            joinWithHyphen = false;

            var word = words[index];
            var otherIndex = mapping is null ? index : mapping[index];
            var capitalize = otherIndex >= 0 && CanCapitalize(primary, word) &&
                Rune.IsUpper(Rune.GetRuneAt(secondaryAudioTranscript, formattedWords[otherIndex].Start));
            if (capitalize)
            {
                result.Append(char.ToUpperInvariant(primary[word.Start]));
                result.Append(primary.AsSpan(word.Start + 1, word.Length - 1));
            }
            else
            {
                result.Append(primary.AsSpan(word.Start, word.Length));
            }

            // Конец второй гипотезы не подтверждает границу внутри дословной фразы.
            // Если после него остались слова, сохраняем их без навязанной паузы.
            if (otherIndex >= 0 && (otherIndex + 1 < formattedWords.Length || index + 1 == words.Length))
            {
                var other = formattedWords[otherIndex];
                var afterEnd = otherIndex + 1 < formattedWords.Length
                    ? formattedWords[otherIndex + 1].Start
                    : secondaryAudioTranscript.Length;
                for (var offset = other.Start + other.Length; offset < afterEnd; offset++)
                {
                    var character = secondaryAudioTranscript[offset];
                    if (character == '-')
                    {
                        var isIntraWordHyphen = offset == other.Start + other.Length &&
                            afterEnd == offset + 1 &&
                            otherIndex + 1 < formattedWords.Length &&
                            index + 1 < words.Length &&
                            (mapping is null || mapping[index + 1] == otherIndex + 1);
                        if (isIntraWordHyphen)
                        {
                            result.Append('-');
                            joinWithHyphen = true;
                        }
                        else if (offset > other.Start + other.Length &&
                            char.IsWhiteSpace(secondaryAudioTranscript[offset - 1]))
                        {
                            if (result.Length > 0 && result[^1] != ' ')
                            {
                                result.Append(' ');
                            }
                            result.Append('—');
                        }
                    }
                    else if (character is '—' or '–')
                    {
                        var isIntraWordDash = offset == other.Start + other.Length &&
                            afterEnd == offset + 1 &&
                            otherIndex + 1 < formattedWords.Length &&
                            index + 1 < words.Length &&
                            (mapping is null || mapping[index + 1] == otherIndex + 1);
                        if (isIntraWordDash)
                        {
                            result.Append(character);
                            joinWithHyphen = true;
                        }
                        else
                        {
                            var hadLeadingSpace = offset > other.Start + other.Length &&
                                char.IsWhiteSpace(secondaryAudioTranscript[offset - 1]);
                            var hasTrailingSpace = offset + 1 < afterEnd &&
                                char.IsWhiteSpace(secondaryAudioTranscript[offset + 1]);
                            if ((hadLeadingSpace || hasTrailingSpace) && result.Length > 0 && result[^1] != ' ')
                            {
                                result.Append(' ');
                            }
                            result.Append(character);
                        }
                    }
                    else if (character is ',' or '.' or '!' or '?' or ';' or ':')
                    {
                        result.Append(character);
                    }
                }
            }
        }

        return result.ToString();
    }

    private static bool CanCapitalize(string text, Token word)
    {
        // Only the first Cyrillic letter may change case. Mixed/Latin names and digit labels
        // retain the exact primary spelling and case, including a lower-case product name.
        if (text[word.Start] is not (>= '\u0400' and <= '\u052f'))
        {
            return false;
        }

        foreach (var rune in text.AsSpan(word.Start, word.Length).EnumerateRunes())
        {
            if (Rune.IsNumber(rune) || rune.Value is >= 'A' and <= 'Z' or >= 'a' and <= 'z')
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsLexical(Rune rune) => Rune.IsLetter(rune) || Rune.IsNumber(rune);

    private static bool TryTokenize(string text, Span<Token> tokens, bool requirePlain, out int count)
    {
        count = 0;
        var offset = 0;
        while (offset < text.Length)
        {
            if (!Rune.TryGetRuneAt(text, offset, out var rune))
            {
                return false;
            }
            if (!IsLexical(rune))
            {
                // Protect explicit primary syntax, including line breaks, code, URLs and literals.
                if (requirePlain && (rune.Value is '\r' or '\n' || !Rune.IsWhiteSpace(rune)))
                {
                    return false;
                }
                offset += rune.Utf16SequenceLength;
                continue;
            }

            if (count == tokens.Length)
            {
                return false;
            }

            var start = offset;
            do
            {
                offset += rune.Utf16SequenceLength;
                if (offset == text.Length)
                {
                    break;
                }
                if (!Rune.TryGetRuneAt(text, offset, out rune))
                {
                    return false;
                }
            }
            while (IsLexical(rune));

            tokens[count++] = new Token(start, offset - start);
        }

        return true;
    }

    private static bool WordsMatch(string first, ReadOnlySpan<Token> left, string second, ReadOnlySpan<Token> right)
    {
        if (left.Length != right.Length) return false;
        for (var i = 0; i < left.Length; i++)
        {
            var a = first.AsSpan(left[i].Start, left[i].Length);
            var b = second.AsSpan(right[i].Start, right[i].Length);
            if (!a.Equals(b, StringComparison.OrdinalIgnoreCase)) return false;
        }
        return true;
    }

    private static string[] Keys(string text, ReadOnlySpan<Token> words)
    {
        var keys = new string[words.Length];
        for (var i = 0; i < keys.Length; i++)
            keys[i] = text.Substring(words[i].Start, words[i].Length).ToLowerInvariant().Replace('ё', 'е');
        return keys;
    }

    private static int[] Align(IReadOnlyList<string> primary, IReadOnlyList<string> secondary)
    {
        var width = secondary.Count + 1;
        var totalCells = (primary.Count + 1) * width;
        var distance = ArrayPool<int>.Shared.Rent(totalCells);
        try
        {
            for (var row = 0; row <= primary.Count; row++)
            {
                distance[row * width] = row;
            }
            for (var column = 0; column < width; column++)
            {
                distance[column] = column;
            }
            for (var row = 1; row <= primary.Count; row++)
            {
                for (var column = 1; column < width; column++)
                {
                    var substitution = primary[row - 1] == secondary[column - 1] ? 0 : 1;
                    distance[row * width + column] = Math.Min(
                        Math.Min(distance[(row - 1) * width + column] + 1,
                            distance[row * width + column - 1] + 1),
                        distance[(row - 1) * width + column - 1] + substitution);
                }
            }

            var mapping = new int[primary.Count];
            Array.Fill(mapping, -1);
            var x = primary.Count;
            var y = secondary.Count;
            while (x > 0 || y > 0)
            {
                var substitution = x > 0 && y > 0 && primary[x - 1] == secondary[y - 1] ? 0 : 1;
                // The prototype's deterministic tie order is diagonal, primary deletion, insertion.
                // Even a substituted anchor may supply punctuation, but never its secondary word.
                if (x > 0 && y > 0 &&
                    distance[x * width + y] == distance[(x - 1) * width + y - 1] + substitution)
                {
                    mapping[x - 1] = y - 1;
                    x--;
                    y--;
                }
                else if (x > 0 && distance[x * width + y] == distance[(x - 1) * width + y] + 1)
                {
                    x--;
                }
                else
                {
                    y--;
                }
            }

            return mapping;
        }
        finally
        {
            ArrayPool<int>.Shared.Return(distance);
        }
    }

    private readonly record struct Token(int Start, int Length);
}
