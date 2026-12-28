using System.Text.RegularExpressions;

// Only numeric boundary labels cross the process boundary. -1 means an unaligned gap.
internal static class BoundaryScore
{
    private const string Marks = ".,?!:;—";

    private static (string Word, int Mark)[] Parse(string value)
    {
        var words = Regex.Matches(value, @"[а-яёa-z0-9]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (words.Count > 1024) throw new System.IO.InvalidDataException();
        var result = new (string, int)[words.Count];
        for (var i = 0; i < words.Count; i++)
        {
            var word = words[i];
            var end = i + 1 < words.Count ? words[i + 1].Index : value.Length;
            var gap = value.AsSpan(word.Index + word.Length, end - word.Index - word.Length);
            var at = gap.IndexOfAny(".,?!:;—–");
            // Do not score the interior separators of decimals or version strings.
            var number = gap.Length == 1 && gap[0] is '.' or ',' && end < value.Length &&
                char.IsAsciiDigit(word.Value[^1]) && char.IsAsciiDigit(value[end]);
            result[i] = (word.Value.ToLowerInvariant().Replace('ё', 'е'),
                number ? -1 : at < 0 ? 0 : 1 + Marks.IndexOf(gap[at] == '–' ? '—' : gap[at]));
        }
        return result;
    }

    internal static int[] Measure(string reference, string hypothesis)
    {
        var r = Parse(reference);
        var h = Parse(hypothesis);
        var d = new int[r.Length + 1, h.Length + 1];
        for (var i = 0; i <= r.Length; i++) d[i, 0] = i;
        for (var j = 0; j <= h.Length; j++) d[0, j] = j;
        for (var i = 1; i <= r.Length; i++)
            for (var j = 1; j <= h.Length; j++)
                d[i, j] = r[i-1].Word == h[j-1].Word ? d[i-1, j-1]
                    : 1 + Math.Min(d[i-1, j-1], Math.Min(d[i, j-1], d[i-1, j]));

        var map = Enumerable.Repeat(-1, r.Length + 1).ToArray();
        map[^1] = h.Length;
        int a = r.Length, b = h.Length;
        while (a > 0 && b > 0)
        {
            if (r[a-1].Word == h[b-1].Word) map[--a] = --b;
            else if (d[a, b] == d[a-1, b-1] + 1) { a--; b--; }
            else if (d[a, b] == d[a-1, b] + 1) a--;
            else b--;
        }
        return Enumerable.Range(0, r.Length).Select(i =>
            r[i].Mark >= 0 && map[i] >= 0 && map[i + 1] == map[i] + 1 ? h[map[i]].Mark : -1).ToArray();
    }
}
