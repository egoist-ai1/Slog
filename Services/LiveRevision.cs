using System.Collections;
using System.Globalization;

namespace Egoist.Voice.Services;

// Смещение считается после уже подтверждённых изменений слева от него.
internal readonly record struct LivePatch(int Offset, int Removed, string Inserted);

internal static class LiveRevision
{
    private readonly record struct Word(int Start, string Value)
    {
        internal int End => Start + Value.Length;
        internal bool Matches(Word other) => Value.Equals(other.Value, StringComparison.OrdinalIgnoreCase);
    }

    internal static IEnumerable<LivePatch> Changes(string before, string after)
    {
        if (before == after) yield break;
        if (after.StartsWith(before, StringComparison.Ordinal) &&
            (before.Length == 0 || StringInfo.GetNextTextElementLength(after.AsSpan(before.Length - 1)) == 1 &&
             char.IsLetterOrDigit(before[^1])))
        {
            yield return new(before.Length, 0, after[before.Length..]);
            yield break;
        }

        // Сначала сопоставляем целые слова. Отдельная запятая или пробел не
        // должны сдвинуть привязку повторяющихся слов. Регистр правим внутри слова.
        var left = Words(before);
        var right = Words(after);
        int a = 0, b = 0;
        foreach (var (oldWord, newWord) in Anchors(left, right))
        {
            if (Difference(before, a, oldWord.Start, after, b, newWord.Start) is { } gap) yield return gap;
            if (oldWord.Value != newWord.Value &&
                Difference(before, oldWord.Start, oldWord.End, after, newWord.Start, newWord.End) is { } word)
                yield return word;
            a = oldWord.End;
            b = newWord.End;
        }
        if (Difference(before, a, before.Length, after, b, after.Length) is { } tail) yield return tail;
    }

    private static List<Word> Words(string text)
    {
        var list = new List<Word>();
        var start = -1;
        for (int i = 0; i < text.Length; i += StringInfo.GetNextTextElementLength(text.AsSpan(i)))
        {
            if (char.IsLetterOrDigit(text, i))
            {
                if (start < 0) start = i;
            }
            else if (start >= 0)
            {
                list.Add(new(start, text[start..i]));
                start = -1;
            }
        }
        if (start >= 0) list.Add(new(start, text[start..]));
        return list;
    }

    private static IEnumerable<(Word, Word)> Anchors(List<Word> left, List<Word> right)
    {
        int i = 0, j = 0, m = left.Count, n = right.Count;
        while (i < m && j < n && left[i].Matches(right[j])) yield return (left[i++], right[j++]);
        while (m > i && n > j && left[m - 1].Matches(right[n - 1])) { m--; n--; }

        // Общая подпоследовательность. Для изменённого фрагмента достаточно
        // одной строки длин и одного бита на пару слов (до 2 МиБ при 8192 знаках).
        if (i < m && j < n)
        {
            int first = i, width = n - j, offset = j;
            var skipLeft = new BitArray((m - i) * width);
            var lengths = new int[n + 1];
            for (int x = m - 1; x >= first; x--)
            {
                var diagonal = 0;
                for (int y = n - 1; y >= offset; y--)
                {
                    var down = lengths[y];
                    if (left[x].Matches(right[y])) lengths[y] = 1 + diagonal;
                    else if (down >= lengths[y + 1]) skipLeft[(x - first) * width + y - offset] = true;
                    else lengths[y] = lengths[y + 1];
                    diagonal = down;
                }
            }
            while (i < m && j < n)
            {
                if (left[i].Matches(right[j])) yield return (left[i++], right[j++]);
                else if (skipLeft[(i - first) * width + j - offset]) i++;
                else j++;
            }
        }
        while (m < left.Count) yield return (left[m++], right[n++]);
    }

    private static LivePatch? Difference(string before, int a, int endA, string after, int b, int endB)
    {
        if (before.AsSpan(a, endA - a).SequenceEqual(after.AsSpan(b, endB - b))) return null;
        if (a == endA || b == endB) return new(b, endA - a, after[b..endB]);
        var x = before[a..endA];
        var y = after[b..endB];
        var indicesX = StringInfo.ParseCombiningCharacters(x);
        var indicesY = StringInfo.ParseCombiningCharacters(y);
        int start = 0, i = indicesX.Length, j = indicesY.Length;
        while (start < i && start < j && Equal(start, start)) start++;
        while (i > start && j > start && Equal(i - 1, j - 1)) { i--; j--; }
        var prefix = Index(indicesX, start, x.Length);
        return new(b + prefix, Index(indicesX, i, x.Length) - prefix, y[prefix..Index(indicesY, j, y.Length)]);

        bool Equal(int p, int q) => x.AsSpan(indicesX[p], Index(indicesX, p + 1, x.Length) - indicesX[p])
            .SequenceEqual(y.AsSpan(indicesY[q], Index(indicesY, q + 1, y.Length) - indicesY[q]));
        static int Index(int[] indices, int position, int length) => position == indices.Length ? length : indices[position];
    }
}
