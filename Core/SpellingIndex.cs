using System.Text;

namespace Egoist.Voice.Core;

/// <summary>One pass over the original text. A replacement never becomes another rule's input.</summary>
internal sealed class SpellingIndex
{
    internal readonly record struct Entry(string Spoken, string Written,
        [property: System.Text.Json.Serialization.JsonIgnore] bool MatchCase = false);
    private readonly Dictionary<ulong, Entry[]> _buckets;
    private readonly int _prefix;
    private readonly bool _protectInlineCode;

    internal SpellingIndex(IEnumerable<Entry> entries, bool protectInlineCode = false)
    {
        _protectInlineCode = protectInlineCode;
        var forms = entries.Where(e => e.Spoken.Length > 0).ToArray();
        // OrdinalIgnoreCase folds supplementary letters as a pair, not as two chars.
        // Keep the original first-char index for personal dictionaries containing them.
        _prefix = forms.Length == 0 || forms.Any(e => e.Spoken.Any(char.IsSurrogate))
            ? 1 : Math.Min(3, forms.Min(e => e.Spoken.Length));
        _buckets = forms.GroupBy(e => Key(e.Spoken))
            .ToDictionary(g => g.Key, g => g.OrderByDescending(e => e.Spoken.Length).ToArray());
    }

    private ulong Key(ReadOnlySpan<char> word)
    {
        ulong key = char.ToUpperInvariant(word[0]);
        if (_prefix >= 2) key = (key << 16) | char.ToUpperInvariant(word[1]);
        if (_prefix == 3) key = (key << 16) | char.ToUpperInvariant(word[2]);
        return key;
    }

    internal string Apply(string text, Func<string, int, Entry, bool>? allow = null)
    {
        if (_buckets.Count == 0 || text.Length == 0 || text.Contains("```", StringComparison.Ordinal) ||
            text.Contains("~~~", StringComparison.Ordinal)) return text;
        // Plain speech needs no key/section lookup. Avoid rescanning a whole recording
        // for every token. In very long structured input leave uncertain keys untouched.
        var checkKey = text.AsSpan().IndexOfAny('[', '/', '\\') >= 0 ||
            (text.Contains(':') && text.AsSpan().IndexOfAny('"', '\'') >= 0);
        // Spans can include whitespace, so the ordinary token boundary is insufficient.
        var checkInlineCode = _protectInlineCode && text.Contains('`');
        if (checkKey && text.Length > 8192)
        {
            if (checkInlineCode || !text.Contains('\n')) return text;
            return string.Join('\n', text.Split('\n').Select(line => Apply(line, allow)));
        }
        StringBuilder? result = null;
        var copied = 0;
        var codeDelimiterLength = 0;
        for (var i = 0; i <= text.Length - _prefix; i++)
        {
            if (checkInlineCode)
            {
                if (text[i] == '`')
                {
                    var start = i;
                    while (i + 1 < text.Length && text[i + 1] == '`') i++;
                    var length = i - start + 1;
                    if (codeDelimiterLength == 0) codeDelimiterLength = length;
                    else if (length == codeDelimiterLength) codeDelimiterLength = 0;
                    continue;
                }
                if (codeDelimiterLength != 0) continue;
            }
            if (i > 0 && (char.IsLetterOrDigit(text[i - 1]) || text[i - 1] == '_')) continue;
            var rest = text.AsSpan(i);
            if (!_buckets.TryGetValue(Key(rest), out var entries)) continue;
            foreach (var entry in entries)
            {
                var length = entry.Spoken.Length;
                if (!rest.StartsWith(entry.Spoken, StringComparison.OrdinalIgnoreCase) ||
                    (rest.Length > length && char.IsLetterOrDigit(rest[length])) ||
                    !DictationWordBoundary.IsStandalone(text, i, length, checkKey) ||
                    (allow != null && !allow(text, i, entry))) continue;
                if (!rest[..length].SequenceEqual(entry.Written))
                {
                    result ??= new StringBuilder(text.Length + 16);
                    result.Append(text, copied, i - copied);
                    if (entry.MatchCase && char.IsUpper(rest[0]))
                    {
                        if (rest[..length].IndexOfAnyInRange('а', 'я') < 0 && !rest[..length].Contains('ё'))
                            result.Append(entry.Written.ToUpperInvariant());
                        else
                            result.Append(char.ToUpperInvariant(entry.Written[0])).Append(entry.Written.AsSpan(1));
                    }
                    else
                        result.Append(entry.Written);
                    copied = i + length;
                }
                i += length - 1;
                break;
            }
        }
        return result == null ? text : result.Append(text, copied, text.Length - copied).ToString();
    }
}
