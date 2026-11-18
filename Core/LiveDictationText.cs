using System.Text;

namespace Egoist.Voice.Core;

/// <summary>
/// Сшивает перекрывающиеся гипотезы черновика. При неоднозначном стыке ждёт
/// следующую гипотезу; точный итог всей записи подставляет вызывающий код.
/// </summary>
internal sealed class LiveDictationText
{
    // Сопоставляется только короткое окно. Уже подтверждённый префикс не токенизируется.
    private const int MaximumWindowCharacters = 4096;
    private const int MaximumWindowTokens = 32;
    private string _prefix = string.Empty;
    private string _windowText = string.Empty;
    private string _text = string.Empty;
    private Token[] _windowTokens = [];
    private long _windowStart = -1;

    private readonly record struct Token(int Start, int Length, string Key);

    internal string Update(string hypothesis, long audioWindowStart)
    {
        if (audioWindowStart < 0 || audioWindowStart < _windowStart ||
            hypothesis is null || hypothesis.Length > MaximumWindowCharacters)
            return _text;

        var candidate = hypothesis.Trim();
        if (audioWindowStart == _windowStart && candidate == _windowText) return _text;
        if (!TryTokenize(candidate, out var tokens)) return _text;

        if (_windowStart >= 0 && audioWindowStart != _windowStart)
        {
            if (!TryFindOverlap(tokens, out var previousStart, out var nextStart)) return _text;

            var previous = _windowTokens[previousStart];
            var next = tokens[nextStart];
            _prefix += _windowText[..previous.Start];
            // Заглавная в начале скользящего окна не делает слово заглавным посреди фразы.
            // Знаки и пробелы после совпавшего слова берутся из новой гипотезы.
            candidate = _windowText.Substring(previous.Start, previous.Length) +
                candidate[(next.Start + next.Length)..];
            TryTokenize(candidate, out tokens);
        }
        else if (_prefix.Length > 0 && _windowTokens[0].Key == tokens[0].Key)
        {
            var previous = _windowTokens[0];
            var next = tokens[0];
            candidate = _windowText.Substring(previous.Start, previous.Length) +
                candidate[(next.Start + next.Length)..];
            TryTokenize(candidate, out tokens);
        }

        _windowStart = audioWindowStart;
        _windowText = candidate;
        _windowTokens = tokens;
        _text = _prefix + _windowText;
        return _text;
    }

    private bool TryFindOverlap(Token[] next, out int previousStart, out int nextStart)
    {
        previousStart = 0;
        nextStart = 0;
        var longest = 0;
        // Первый токен может быть обрезанным концом слова на левой границе аудио.
        for (var skip = 0; skip <= 1; skip++)
        {
            for (var start = 0; start < _windowTokens.Length; start++)
            {
                var count = _windowTokens.Length - start;
                if (count <= longest || next.Length - skip < count ||
                    skip == 1 && !IsPartialHead(next, start, count))
                    continue;

                var matched = 0;
                while (matched < count && _windowTokens[start + matched].Key == next[skip + matched].Key)
                    matched++;
                if (matched != count || !IsReliableOverlap(next, start, skip, count)) continue;

                longest = count;
                previousStart = start;
                nextStart = skip;
            }
        }
        return longest > 0;
    }

    private bool IsPartialHead(Token[] next, int previousStart, int count)
    {
        if (previousStart == 0 || next.Length < 3 || count < 2) return false;
        var whole = _windowTokens[previousStart - 1].Key;
        var fragment = next[0].Key;
        return fragment.Length >= 2 && fragment.Length < whole.Length &&
               whole.EndsWith(fragment, StringComparison.Ordinal);
    }

    private bool IsReliableOverlap(Token[] next, int previousStart, int nextStart, int count)
    {
        var key = next[nextStart].Key;
        if (count > 1)
        {
            for (var index = 1; index < count; index++)
                if (next[nextStart + index].Key != key) return true;
            // «Да да» не сообщает, сколько повторов действительно пересекло границу.
            return false;
        }

        if (key.Length < 4) return false;
        for (var index = 0; index < _windowTokens.Length; index++)
            if (index != previousStart && _windowTokens[index].Key == key) return false;
        for (var index = 0; index < next.Length; index++)
            if (index != nextStart && next[index].Key == key) return false;
        return true;
    }

    private static bool TryTokenize(string text, out Token[] tokens)
    {
        var words = new List<Token>();
        for (var offset = 0; offset < text.Length;)
        {
            if (!Rune.TryGetRuneAt(text, offset, out var rune))
            {
                tokens = [];
                return false;
            }
            if (!Rune.IsLetterOrDigit(rune))
            {
                offset += rune.Utf16SequenceLength;
                continue;
            }
            if (words.Count == MaximumWindowTokens)
            {
                tokens = [];
                return false;
            }

            var start = offset;
            do
            {
                offset += rune.Utf16SequenceLength;
            }
            while (offset < text.Length && Rune.TryGetRuneAt(text, offset, out rune) &&
                   Rune.IsLetterOrDigit(rune));
            words.Add(new Token(start, offset - start, text[start..offset].ToLowerInvariant()));
        }
        tokens = words.ToArray();
        return tokens.Length > 0;
    }
}
