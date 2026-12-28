using Egoist.Voice.Core;
using Egoist.Voice.Services;

namespace Egoist.Voice.Tests;

public sealed class TinyDictationQualityTests
{
    [Theory]
    [InlineData("Слово, вообще, пишется слитно.", "Слово «вообще» пишется слитно.")]
    [InlineData("Слово, во-первых, пишется через дефис.", "Слово «во-первых» пишется через дефис.")]
    [InlineData("Слово, точь-в-точь, пишется через дефис.", "Слово, точь-в-точь, пишется через дефис.")]
    [InlineData("Слово, речь, пишется с мягким знаком.", "Слово «речь» пишется с мягким знаком.")]
    public void QuotesTheWordWhoseSpellingIsExplainedOnlyInFormattedMode(string input, string expected)
    {
        var actual = TinyVocabulary.Format(input, punctuation: true, contextualTerms: false);
        Assert.Equal(expected, actual);
        Assert.Equal(expected, TinyVocabulary.Format(actual, punctuation: true));
        Assert.Equal(TinyVocabulary.Format(input, false), TinyVocabulary.Format(actual, false));
    }

    [Theory]
    [InlineData("Слово, конечно, важно.")]
    [InlineData("Слово, по мнению автора, пишется слитно.")]
    [InlineData("Слово, кажется, пишется иначе.")]
    [InlineData("Слово «часть» пишется с мягким знаком.")]
    [InlineData("Слово, также, пишется слитно?")]
    [InlineData("Слово, также, пишется слитно. См. https://example.org.")]
    [InlineData("Слово, также, пишется слитно.\nПроверь.")]
    [InlineData("Слово, также, пишется слитно. См. `test`.")]
    [InlineData("Слово, также пишется слитно.")]
    [InlineData("Слово также, пишется слитно.")]
    public void KeepsStatementsQuestionsAndLiteralsIntact(string text) =>
        Assert.Equal(text, TinySpeechFormatting.Apply(text));

    [Fact]
    public void ProductHintsStayBoundedAndFollowPersonalTerms()
    {
        var defaults = TinyVocabulary.Default.Context!.Split(' ');
        Assert.Contains("GitLab", defaults);
        Assert.Contains("Figma", defaults);
        Assert.Equal(defaults.Length, defaults.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        var terms = Enumerable.Range(0, 20)
            .Select(i => new DictionaryTerm(["Ультракит"], "Альфа" + (char)('а' + i))).ToArray();
        var hints = TinyVocabulary.CreateContext(terms).Split(' ');
        Assert.InRange(hints.Length, defaults.Length, 32);
        Assert.All(terms, term => Assert.Contains(term.Written, hints));
    }
}
