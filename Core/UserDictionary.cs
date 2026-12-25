using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Egoist.Voice.Core;

[Flags]
public enum EntityProfile
{
    General = 1,
    Technology = 2,
    Gaming = 4,
    All = General | Technology | Gaming
}

/// <summary>
/// One replacement rule. Either <see cref="Spoken"/> (literal forms, matched with Russian
/// inflection tolerance) or <see cref="Pattern"/> (a regular expression, for people who want it).
/// </summary>
public sealed record DictionaryTerm(
    [property: JsonPropertyName("spoken")] IReadOnlyList<string>? Spoken,
    [property: JsonPropertyName("written")] string Written,
    [property: JsonPropertyName("pattern")] string? Pattern = null,
    [property: JsonPropertyName("wholeWord")] bool WholeWord = true,
    [property: JsonIgnore] EntityProfile Profiles = EntityProfile.All,
    [property: JsonIgnore] IReadOnlyList<string>? BlockWhenTextContains = null);

public sealed record UserDictionaryFile(
    [property: JsonPropertyName("terms")] IReadOnlyList<DictionaryTerm> Terms);

/// <summary>
/// Deterministic vocabulary substitution applied after recognition.
/// </summary>
/// <remarks>
/// This is the deterministic half of a layered entity path. The current GigaAM Transducer can use
/// bounded sherpa contextual bias after a corpus gate, while this dictionary canonicalizes only
/// catalog-backed forms after decoding. Profile-gated aliases keep ambiguous ordinary Russian
/// words out of the general path, and user rules still win by being compiled last.
/// </remarks>
public sealed partial class UserDictionary
{
    private readonly List<CompiledTerm> _terms;
    private readonly Dictionary<uint, int[]>? _byBigram;
    private readonly int[] _unindexedTerms;

    private UserDictionary(List<CompiledTerm> terms)
    {
        _terms = terms;
        if (terms.Count <= 32)
        {
            _unindexedTerms = [];
            return;
        }

        // Строим 2-символьный нижнерегистровый индекс по SearchNeedle:
        // на реальной фразе проверяются 5–15 правил-кандидатов вместо 1000+.
        var buckets = new Dictionary<uint, List<int>>();
        var unindexed = new List<int>();
        for (var index = 0; index < terms.Count; index++)
        {
            var needle = terms[index].SearchNeedle;
            if (needle is { Length: >= 2 })
            {
                var key = MakeBigramKey(needle[0], needle[1]);
                if (!buckets.TryGetValue(key, out var list))
                {
                    list = [];
                    buckets[key] = list;
                }
                list.Add(index);
            }
            else
            {
                unindexed.Add(index);
            }
        }

        _byBigram = new Dictionary<uint, int[]>(buckets.Count);
        foreach (var (key, list) in buckets)
        {
            _byBigram[key] = list.ToArray();
        }
        _unindexedTerms = unindexed.ToArray();
    }

    // ToUpperInvariant совпадает с таблицей case-folding StringComparison.OrdinalIgnoreCase в .NET.
    private static uint MakeBigramKey(char first, char second) =>
        ((uint)char.ToUpperInvariant(first) << 16) | char.ToUpperInvariant(second);

    /// <summary>Truly empty. Used by tests and by the disabled path, not as a default.</summary>
    public static UserDictionary Empty { get; } = new([]);

    private static readonly Lazy<UserDictionary> BuiltInDictionary = new(() => FromTerms(BuiltInVocabulary.Terms));

    /// <summary>
    /// What the application ships with. This is the default the pipeline uses when the user has no
    /// dictionary of their own — previously that case fell back to <see cref="Empty"/>, which meant
    /// every known term stayed in Cyrillic until somebody wrote the rules by hand.
    /// </summary>
    /// <remarks>
    /// Built on first use rather than in a field initializer. Static initializers run in textual
    /// order, so a field declared here would be constructed before <c>CaseEndings</c> below it had
    /// a value — and would throw inside a type initializer, which surfaces as an unrelated error
    /// everywhere the type is touched.
    /// </remarks>
    public static UserDictionary BuiltIn => BuiltInDictionary.Value;

    public int Count => _terms.Count;

    /// <summary>Spoken forms, used to widen the mixed-speech suspicion map.</summary>
    public IEnumerable<string> SpokenForms => _terms
        .Where(term => term.Literal is not null && (term.Profiles & EntityProfile.General) != 0)
        .Select(term => term.Literal!);

    public IEnumerable<string> SpokenFormsFor(EntityProfile profile) => _terms
        .Where(term => term.Literal is not null && (term.Profiles & profile) != 0)
        .Select(term => term.Literal!);

    /// <summary>
    /// Parses a user dictionary and layers it over the built-in one. The user's entries are added
    /// last, so an identical spoken form written by the user wins — that is how a shipped rule gets
    /// overridden without needing a separate "remove" syntax.
    /// </summary>
    public static UserDictionary Parse(string json)
    {
        var file = JsonSerializer.Deserialize<UserDictionaryFile>(
            json,
            new JsonSerializerOptions { ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        return FromTerms(BuiltInVocabulary.Terms.Concat(file?.Terms ?? []));
    }

    public static UserDictionary FromTerms(IEnumerable<DictionaryTerm> terms)
    {
        var compiled = new List<CompiledTerm>();
        foreach (var term in terms)
        {
            if (string.IsNullOrEmpty(term.Written))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(term.Pattern))
            {
                try
                {
                    // A timeout, because this runs after every dictation: catastrophic backtracking
                    // in somebody's own rule would otherwise hang the pipeline outright.
                    compiled.Add(new CompiledTerm(term, null,
                        new Regex(
                            term.Pattern,
                            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                            PatternTimeout)));
                }
                catch (ArgumentException)
                {
                    // A malformed user pattern must not take the whole dictionary down with it.
                }
                continue;
            }

            foreach (var spoken in term.Spoken ?? [])
            {
                if (string.IsNullOrWhiteSpace(spoken))
                {
                    continue;
                }

                compiled.Add(new CompiledTerm(term, spoken, null));
            }
        }

        // A spoken form defined twice means the user redefined a shipped rule. Keeping the later
        // one is what lets them override "кодекс" without a separate removal syntax.
        // Keyed on the spoken form as written, not on its letters-only fold. Folding collapses
        // "гитхаб" and "гит хаб" onto the same key, and keeping only one of them silently drops a
        // variant the user may well be the one who says.
        var deduplicated = new List<CompiledTerm>(compiled.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var index = compiled.Count - 1; index >= 0; index--)
        {
            var term = compiled[index];
            if (term.DedupKey is null || seen.Add(term.DedupKey))
            {
                deduplicated.Add(term);
            }
        }

        // Longest first: "visual studio code" must win over "code", otherwise the shorter rule
        // eats the head of the longer one and the result is nonsense.
        deduplicated.Sort((left, right) => right.SortLength.CompareTo(left.SortLength));
        return new UserDictionary(deduplicated);
    }

    public string Apply(string text, EntityProfile profile = EntityProfile.General)
    {
        if (_terms.Count == 0 || string.IsNullOrEmpty(text))
        {
            return text;
        }

        if (_byBigram is null)
        {
            for (var index = 0; index < _terms.Count; index++)
            {
                text = ApplyTerm(text, _terms[index], profile);
            }
            return text;
        }

        // Один бит на правило сохраняет порядок приоритетов без HashSet и повторных сортировок.
        var words = (_terms.Count + 63) / 64;
        Span<ulong> pending = words <= 128 ? stackalloc ulong[words] : new ulong[words];
        pending.Clear();
        foreach (var index in _unindexedTerms)
            pending[index >> 6] |= 1UL << (index & 63);
        AddCandidates(text, -1, pending);
        for (var block = 0; block < words; block++)
        {
            while (pending[block] != 0)
            {
                var termIndex = (block << 6) + BitOperations.TrailingZeroCount(pending[block]);
                pending[block] &= pending[block] - 1;
                var updated = ApplyTerm(text, _terms[termIndex], profile);
                if (updated == text) continue;
                text = updated;
                AddCandidates(text, termIndex, pending);
            }
        }
        return text;
    }

    private void AddCandidates(string text, int afterIndex, Span<ulong> pending)
    {
        for (var i = 0; i + 1 < text.Length; i++)
        {
            if (_byBigram!.TryGetValue(MakeBigramKey(text[i], text[i + 1]), out var bucket))
            {
                foreach (var index in bucket)
                {
                    if (index > afterIndex)
                        pending[index >> 6] |= 1UL << (index & 63);
                }
            }
        }
    }

    private static string ApplyTerm(string text, CompiledTerm term, EntityProfile profile)
    {
        if ((term.Profiles & profile) == 0)
        {
            return text;
        }
        if (term.BlockWhenTextContains?.Any(marker =>
                text.Contains(marker, StringComparison.OrdinalIgnoreCase)) == true)
        {
            return text;
        }
        if (term.SearchNeedle is { Length: > 0 } needle &&
            !text.Contains(needle, StringComparison.OrdinalIgnoreCase))
        {
            return text;
        }

        // A single Latin name that only needs case repair must not depend on
        // the regex time budget while Windows is busy. Custom patterns have
        // no literal key. Keep the normal matcher for phrases, paths and code.
        if (term.DedupKey is { } key && text.Length == key.Length &&
            text.Equals(key, StringComparison.OrdinalIgnoreCase) &&
            text.Equals(term.Written, StringComparison.OrdinalIgnoreCase) &&
            IsLatinName(text) && IsLatinName(key) && IsLatinName(term.Written))
            return term.Written;

        return ReplaceMatches(text, term);
    }

    private static bool IsLatinName(string text)
    {
        foreach (var ch in text)
            if (!char.IsAsciiLetter(ch)) return false;
        return true;
    }

    // Создаём делегат замены только для прошедших предварительную проверку правил.
    private static string ReplaceMatches(string text, CompiledTerm term)
    {
        try
        {
            // A MatchEvaluator, not a replacement string: Regex.Replace would interpret "$1",
            // "$&" and "$$" inside the user's written form, so a term written as "$100" came
            // out as garbage or threw.
            return term.Expression.Replace(text, match =>
            {
                if (term.RequireProseBoundary && !DictationWordBoundary.IsStandalone(text, match.Index, match.Length))
                    return match.Value;
                // An explicit dictionary definition has no built-in exclusion list and wins as before.
                if (term is { Written: "Codex", BlockWhenTextContains: not null } &&
                    match.ValueSpan.StartsWith("кодекс", StringComparison.OrdinalIgnoreCase) &&
                    !ContextualTerms.Allowed(text, match.Index, new(match.Value, term.Written)))
                    return match.Value;
                return term.Written;
            });
        }
        catch (RegexMatchTimeoutException)
        {
            AppLogWrite("Правило словаря превысило лимит времени и пропущено");
            return text;
        }
    }

    /// <summary>
    /// Indirection so this type stays free of a service dependency; the host wires it once.
    /// </summary>
    internal static Action<string> AppLogWrite { get; set; } = _ => { };

    /// <summary>
    /// Russian case endings, longest first. An explicit list rather than "up to three letters":
    /// the loose form matched "кодекс" and "кодер" for the term "код", which is not tolerance of
    /// inflection but a wrong replacement in the middle of a sentence.
    /// </summary>
    private static readonly string[] CaseEndings =
    [
        "ами", "ями", "ах", "ях", "ов", "ев", "ем", "ом", "ой", "ей", "ий", "ый", "ые", "ым", "ых",
        "ам", "ям", "ах", "ую", "юю", "ее", "ие", "а", "у", "е", "ы", "и", "о", "я", "ю", "й", "ь"
    ];

    private static readonly Lazy<string> CaseEndingsPattern =
        new(() => string.Join('|', CaseEndings.Distinct().Select(Regex.Escape)));

    private static readonly TimeSpan PatternTimeout = TimeSpan.FromMilliseconds(50);

    private static Regex BuildRegex(string spoken, bool wholeWord)
    {
        var builder = new StringBuilder();
        if (wholeWord)
        {
            builder.Append(@"(?<![\p{L}\p{N}_/\\@])");
        }

        var words = spoken.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (var index = 0; index < words.Length; index++)
        {
            if (index > 0)
            {
                builder.Append(@"[\p{Zs}\t\-]+");
            }
            builder.Append(Regex.Escape(words[index]));
        }

        if (wholeWord)
        {
            builder.Append("(?:");
            builder.Append(CaseEndingsPattern.Value);
            // A spoken name may be repaired in prose, but never inside a path, email,
            // snake_case identifier or filename. A sentence-ending period remains valid.
            builder.Append(@")?(?![\p{L}\p{N}_/\\@]|\.[\p{L}\p{N}])");
        }

        return new Regex(
            builder.ToString(),
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            PatternTimeout);
    }

    private static string Fold(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var character in value)
        {
            if (char.IsLetter(character))
            {
                var lowered = char.ToLowerInvariant(character);
                builder.Append(lowered is 'ё' ? 'е' : lowered);
            }
        }
        return builder.ToString();
    }

    /// <summary>Lower-cased and whitespace-collapsed, but otherwise the form as the author wrote it.</summary>
    private static string DedupKey(string spoken) =>
        string.Join(' ', spoken.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries));

    private static string SearchNeedle(string spoken)
    {
        var separator = spoken.IndexOfAny([' ', '-']);
        return separator > 0 ? spoken[..separator] : spoken;
    }

    private sealed class CompiledTerm(DictionaryTerm definition, string? spoken, Regex? expression)
    {
        private Regex? _expression = expression;
        private readonly string? _spoken = spoken;

        public string Written => definition.Written;
        public EntityProfile Profiles => definition.Profiles;
        public IReadOnlyList<string>? BlockWhenTextContains => definition.BlockWhenTextContains;
        public bool RequireProseBoundary => _spoken is not null && definition.WholeWord;
        public string? Literal { get; } = spoken is null ? null : Fold(spoken);
        public string? DedupKey { get; } = spoken is null ? null : UserDictionary.DedupKey(spoken);
        public string? SearchNeedle { get; } = spoken is null ? null : UserDictionary.SearchNeedle(spoken);
        public int SortLength => Literal?.Length ?? int.MaxValue;

        // Пользовательские шаблоны уже проверены при загрузке. Для буквальных форм
        // строим выражение после проверки профиля, исключений и наличия слова в тексте.
        public Regex Expression => Volatile.Read(ref _expression) ?? BuildExpression();

        private Regex BuildExpression()
        {
            var built = BuildRegex(_spoken!, definition.WholeWord);
            return Interlocked.CompareExchange(ref _expression, built, null) ?? built;
        }
    }
}
