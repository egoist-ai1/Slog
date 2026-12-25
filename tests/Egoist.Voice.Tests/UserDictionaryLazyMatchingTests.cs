using Egoist.Voice.Core;

namespace Egoist.Voice.Tests;

public sealed class UserDictionaryLazyMatchingTests
{
    [Fact]
    public void Rejects_invalid_patterns_at_load_and_preserves_literal_boundaries()
    {
        var dictionary = UserDictionary.FromTerms([
            new(null, "ignored", Pattern: "("),
            new(null, "$1", Pattern: @"\bисходник\b"),
            new(["код", "код  проекта"], "X"),
            new(["плюс+"], "Y", WholeWord: false)
        ]);

        Assert.Equal(4, dictionary.Count);
        Assert.Equal("X, X и $1. Yтест", dictionary.Apply("код-проекта, кодом и исходник. плюс+тест"));
        Assert.Equal("код.сs", dictionary.Apply("код.сs"));
    }

    [Fact]
    public void Shares_first_use_across_profiles_without_changing_rule_order()
    {
        var dictionary = UserDictionary.FromTerms([
            new(["моя программа"], "бренд", Profiles: EntityProfile.Technology),
            new(["бренд"], "Brand", BlockWhenTextContains: ["вручную"])
        ]);

        Parallel.For(0, 64, index =>
        {
            var profile = index % 2 == 0 ? EntityProfile.Technology : EntityProfile.General;
            var expected = profile == EntityProfile.Technology ? "Brand" : "моя программа";
            Assert.Equal(expected, dictionary.Apply("моя программа", profile));
            Assert.Equal("бренд вручную", dictionary.Apply("бренд вручную", profile));
        });
    }
}
