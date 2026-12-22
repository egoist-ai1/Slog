namespace Egoist.Voice.Core;

/// <summary>Only explicit, short, literal spelling pairs. No field contents or transcript history.</summary>
internal sealed class PersonalCorrections
{
    internal const int Limit = 256;
    internal const int Width = 80;
    internal static readonly PersonalCorrections Empty = new([]);
    private readonly SpellingIndex _index;
    internal IReadOnlyList<SpellingIndex.Entry> Entries { get; }

    private PersonalCorrections(SpellingIndex.Entry[] entries)
    {
        Entries = Array.AsReadOnly(entries);
        _index = new SpellingIndex(entries);
    }

    internal string Apply(string text) => _index.Apply(text);

    internal static PersonalCorrections? From(SpellingIndex.Entry[] entries)
    {
        if (entries.Length > Limit || entries.Any(e => !Valid(e)) ||
            entries.Select(e => e.Spoken).Distinct(StringComparer.OrdinalIgnoreCase).Count() != entries.Length)
            return null;
        return new(entries);
    }

    private static bool Valid(SpellingIndex.Entry pair) =>
        Safe(pair.Spoken) && Safe(pair.Written) && pair.Spoken != pair.Written;

    private static bool Safe(string? s) =>
        !string.IsNullOrWhiteSpace(s) && s.Length <= Width && s == s.Trim() &&
        s.Any(char.IsLetter) && !s.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029');

    internal PersonalCorrections? With(string spoken, string written)
    {
        var replacement = new SpellingIndex.Entry(spoken.Trim(), written.Trim());
        if (!Valid(replacement)) return null;
        return From([.. Entries.Where(e => !Same(e.Spoken, replacement.Spoken)), replacement]);
    }

    internal PersonalCorrections Without(string spoken) =>
        new(Entries.Where(e => !Same(e.Spoken, spoken)).ToArray());

    private static bool Same(string left, string right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}
