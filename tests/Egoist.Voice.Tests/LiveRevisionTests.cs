using System.Globalization;
using Egoist.Voice.Services;

namespace Egoist.Voice.Tests;

public sealed class LiveRevisionTests
{
    [Theory]
    [InlineData("Привет как дела", "Привет, как дела?", ",?")]
    [InlineData("Тут мы мы проверим", "Тут мы проверим", "")]
    [InlineData("Скажи слово тут", "Скажи ещё слово тут", "ещё ")]
    [InlineData("Проверь это после", "Проверь это, после", ",")]
    [InlineData("Пиши е", "Пиши е\u0301", "е\u0301")]
    [InlineData("Мой тест🙂", "Мой тест🙃", "🙃")]
    [InlineData("До\r\nпосле", "До\nпосле", "\n")]
    public void Leaves_same_words_untouched(string old, string next, string inserted)
    {
        var edits = LiveRevision.Changes(old, next).ToArray();
        Assert.Equal(inserted, string.Concat(edits.Select(p => p.Inserted)));
        Check(old, next, edits);
    }

    [Fact]
    public void Edits_reconstruct_hypotheses_without_splitting_text_elements()
    {
        var random = new Random(399);
        string[] parts = ["да", "ДА", "ещё", "ген", "тут", "да", "е\u0300", "🙂", "👩‍🔬", "\r\n", " ", ", ", "!", " да"];
        string Sentence() => string.Concat(Enumerable.Range(0, random.Next(1, 18)).Select(_ => parts[random.Next(parts.Length)]));
        for (int test = 0; test < 1200; test++)
        {
            var old = Sentence();
            var next = Sentence();
            Check(old, next, LiveRevision.Changes(old, next));
        }
    }

    private static void Check(string old, string next, IEnumerable<LivePatch> edits)
    {
        foreach (var change in edits)
        {
            var boundaries = StringInfo.ParseCombiningCharacters(old).Append(old.Length);
            Assert.Contains(change.Offset, boundaries);
            Assert.Contains(change.Offset + change.Removed, boundaries);
            Assert.NotEqual(old.Substring(change.Offset, change.Removed), change.Inserted);
            old = old.Remove(change.Offset, change.Removed).Insert(change.Offset, change.Inserted);
        }
        Assert.Equal(next, old);
    }
}
