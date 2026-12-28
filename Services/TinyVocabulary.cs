using System.IO;
using System.Text;
using System.Text.Json;
using Egoist.Voice.Core;

namespace Egoist.Voice.Services;

// Подсказка влияет лишь на поиск по звуку. Решение о замене остаётся за TranscriptPostProcessor.
internal sealed class TinyVocabulary
{
    private const int MaxBytes = 256 * 1024;
    private const int MaxWords = 32;
    private const string ProductNames =
        "TinyASR GitHub Telegram ChatGPT Codex Windows PowerShell Docker Python " +
        "GitLab OpenAI Linux Excel Figma";
    private readonly Lazy<string?> _context;

    private TinyVocabulary(Func<string?> create) => _context = new(create);
    internal string? Context => _context.Value;
    internal static TinyVocabulary Default { get; } = new(() => ProductNames);
    internal static TinyVocabulary FromTerms(IReadOnlyList<DictionaryTerm> terms) => new(() => CreateContext(terms));
    private static readonly TinyVocabulary Disabled = new(() => null);

    internal static TinyVocabulary FromSettings(DictationSettings settings, string path)
    {
        if (!settings.ContextualTerms) return Disabled;
        if (!settings.ApplyDictionary || (settings.PreserveSpokenWords && !settings.UsePersonalHints)) return Default;
        // Чтение только на потоке распознавания, один раз на снимок настроек.
        return new(() => Read(path));
    }

    private static string Read(string path)
    {
        try
        {
            using var file = File.OpenRead(path);
            if (file.Length is 0 or > MaxBytes) return ProductNames;
            var dictionary = JsonSerializer.Deserialize<UserDictionaryFile>(file,
                new JsonSerializerOptions { ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            return CreateContext(dictionary?.Terms ?? []);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return ProductNames;
        }
    }

    internal static string CreateContext(IEnumerable<DictionaryTerm> terms)
    {
        var words = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var aliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var term in terms)
        {
            if (term is not { Pattern: null, WholeWord: true, Written.Length: >= 3 and <= 40, Spoken.Count: > 0 })
                continue;
            // Длинный список произношений первой записи не должен вытеснять
            // названия остальных записей из ограниченного контекста потока.
            Add(words, term.Written);
            if (words.Count == MaxWords) break;
            foreach (var spoken in term.Spoken)
            {
                if (aliases.Count == MaxWords) break;
                if (spoken is { Length: >= 3 and <= 40 }) Add(aliases, spoken);
            }
        }
        foreach (var word in aliases)
        {
            if (words.Count == MaxWords) break;
            words.Add(word);
        }
        Add(words, ProductNames);
        return string.Join(' ', words);

        static void Add(HashSet<string> words, string value)
        {
            if (words.Count == MaxWords || !value.All(c => char.IsLetter(c) || c is ' ' or '-')) return;
            foreach (var word in value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                if (word.Length is >= 3 and <= 32 && words.Count < MaxWords) words.Add(word);
        }
    }

    internal static string Format(string text, bool punctuation, bool contextualTerms = true)
    {
        if (punctuation) return TinySpeechFormatting.Apply(RussianNumberNormalizer.Normalize(text), contextualTerms);
        var plain = new StringBuilder(text.Length);
        var space = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            var previous = i == 0 ? '\0' : text[i - 1];
            var next = i + 1 == text.Length ? '\0' : text[i + 1];
            var number = c is '.' or ',' or ':' or '/' && char.IsDigit(previous) && char.IsDigit(next);
            var token = c is '-' or '.' or '\'' && char.IsLetterOrDigit(previous) && char.IsLetterOrDigit(next);
            var sign = c is '-' or '−' && char.IsDigit(next);
            if (char.IsWhiteSpace(c) || (char.IsPunctuation(c) && c is not ('%' or '#' or '@' or '_') &&
                !number && !token && !sign))
            {
                space = plain.Length > 0;
                continue;
            }
            if (space) plain.Append(' ');
            plain.Append(c);
            space = false;
        }
        return RussianNumberNormalizer.Normalize(plain.ToString());
    }
}
