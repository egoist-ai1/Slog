using System.Security.Cryptography;
using Egoist.Voice.Core;
using Egoist.Voice.Services;

namespace Egoist.Voice.Tests;

public sealed class TinyVocabularyTests
{
    [Fact]
    public void Long_takes_split_only_at_confirmed_pauses_and_keep_repeated_words()
    {
        var samples = Enumerable.Repeat(0.15f, 36 * 16_000).ToArray();
        Assert.Equal(samples.Length, Assert.Single(TinyAsrEngine.PlanLongTake(samples)).Samples.Length);
        Array.Clear(samples, 17 * 16_000, 16_000);
        var chunks = TinyAsrEngine.PlanLongTake(samples);
        Assert.Equal(2, chunks.Count);
        Assert.All(chunks, chunk => Assert.InRange(chunk.Samples.Length, 1, 19 * 16_000));
        Assert.True(chunks[1].SilentOverlap);
        Assert.Equal(samples.Length + 3840, chunks.Sum(c => c.Samples.Length));
        Assert.Equal("Да да", TranscriptChunkJoiner.Join([chunks[0].WithText("Да"), chunks[1].WithText("да")]));
    }

    [Fact]
    public void InvalidReloadDoesNotMutateTheLastDictionary()
    {
        var root = Directory.CreateTempSubdirectory("slog-reload-");
        var settings = new DictationSettingsService(root.FullName);
        try
        {
            File.WriteAllText(settings.DictionaryPath, """
                {"terms":[{"spoken":["Ультракит"],"written":"Ultrakit"}]}
                """);
            var snapshot = Assert.IsType<DictationSettingsService.DictionarySnapshot>(settings.ReadDictionarySnapshot());
            File.WriteAllText(settings.DictionaryPath, "{");
            Assert.Null(settings.ReadDictionarySnapshot());
            Assert.Contains("Ultrakit", snapshot.Bias.Context);
            Assert.Equal("Ultrakit", snapshot.Dictionary.Apply("Ультракит"));
        }
        finally
        {
            File.Delete(settings.DictionaryPath);
            root.Delete();
        }
    }

    [Fact]
    public void FailedNativeStartupOffersRetryAndNeverClaimsDownload()
    {
        var status = ModelProgressFormatter.ControlCenter(false,
            new ModelTransferProgress("TinyASR", 1, 1, ModelTransferStage.Failed, 0, 0, 0, 0));
        Assert.True(status.IsFailure);
        Assert.True(status.CanRetry);
        Assert.Contains("Восстановите комплект", status.StatusText);
    }

    [Fact]
    public void PersonalTermsRequireDictionaryContextAndExplicitOptInForVerbatim()
    {
        using var temporary = new Fixture();
        File.WriteAllText(temporary.Path, """
            {"terms":[{"spoken":["Васильков"],"written":"Василькофф"}]}
            """);
        foreach (var contextual in new[] { false, true })
        foreach (var dictionary in new[] { false, true })
        foreach (var verbatim in new[] { false, true })
        foreach (var optIn in new[] { false, true })
        {
            var settings = new DictationSettings
            {
                ContextualTerms = contextual, ApplyDictionary = dictionary, PreserveSpokenWords = verbatim,
                UsePersonalHints = optIn
            };
            var hints = TinyVocabulary.FromSettings(settings, temporary.Path).Context;
            Assert.Equal(contextual, hints is not null);
            Assert.Equal(contextual && dictionary && (!verbatim || optIn), hints?.Contains("Васильков") == true);
            Assert.Equal(contextual && dictionary && (!verbatim || optIn), hints?.Contains("Василькофф") == true);
        }
    }

    [Fact]
    public void MalformedOrOversizedDictionaryDoesNotPreventDictation()
    {
        using var temporary = new Fixture();
        var enabled = DictationSettings.Default with { PreserveSpokenWords = false };
        foreach (var content in new[] { "", "{", new string('x', 262145), """{"terms":[null]}""" })
        {
            File.WriteAllText(temporary.Path, content);
            Assert.Equal(TinyVocabulary.Default.Context, TinyVocabulary.FromSettings(enabled, temporary.Path).Context);
        }
    }

    [Fact]
    public void BiasIsBoundedAndExcludesPatternsAndExpansions()
    {
        var hints = TinyVocabulary.CreateContext([
            new(["пример"], "Шаблон", ".*"),
            new(["запрос"], "Фрагмент", WholeWord: false),
            new(["текст"], "Вставка\nавтоматом"),
            new(["Фламинго"], "Фламинго"),
            ..Enumerable.Range(0, 60).Select(n => new DictionaryTerm(["товар"], "Серия" + (char)('А' + n)))
        ]);
        Assert.Equal(32, hints.Split(' ').Length);
        Assert.DoesNotContain("Шаблон", hints);
        Assert.DoesNotContain("Фрагмент", hints);
        Assert.DoesNotContain("Вставка", hints);
        Assert.Equal(1, hints.Split(' ').Count(word => word == "Фламинго"));
    }

    [Theory]
    [InlineData("Не меняй 12:30, GitHub и -3,5%.", "Не меняй 12:30 GitHub и -3,5%")]
    [InlineData("Что-то на Node.js?", "Что-то на Node.js")]
    [InlineData("«Мир», 3.9.5!", "Мир 3.9.5")]
    [InlineData("", "")]
    public void PlainModePreservesNegationAndLiterals(string input, string expected)
    {
        Assert.Equal(expected, TinyVocabulary.Format(input, false));
        Assert.Equal(input, TinyVocabulary.Format(input, true));
    }

    [Fact]
    public void TechnicalTermSpellingRespectsContextSwitch()
    {
        const string input = "Проверяю тайни аср.";
        Assert.Equal("Проверяю TinyASR.", ContextualTerms.Apply(input, false));
        Assert.Equal("Открыть тайны мира.", ContextualTerms.Apply("Открыть тайны мира.", false));
        var off = DictationSettings.Default with { ContextualTerms = false };
        Assert.Equal(input, new TranscriptPostProcessor(options: off.ToPostProcessingOptions()).Process(input));
    }

    [Theory]
    [InlineData("В 21 веке отклик 1.25 мс.", "В XXI веке отклик 1,25 мс.")]
    [InlineData("К концу 19 века.", "К концу XIX века.")]
    [InlineData("Вес −1.2 кг.", "Вес −1,2 кг.")]
    [InlineData("Прошло 3 века и 2 столетия.", "Прошло 3 века и 2 столетия.")]
    [InlineData("Версия 3.9.4, 10.0.0.1, 1.000 км.", "Версия 3.9.4, 10.0.0.1, 1.000 км.")]
    [InlineData("https://test/3.1 км, v2.1 мс", "https://test/3.1 км, v2.1 мс")]
    [InlineData("~~~ 1.5 мс ~~~", "~~~ 1.5 мс ~~~")]
    public void FormattingHandlesRussianUnitsAndLeavesLiteralsAlone(string input, string expected)
    {
        Assert.Equal(expected, TinyVocabulary.Format(input, true));
        Assert.Equal(expected, TinyVocabulary.Format(expected, true));
    }

    [Fact]
    public void TechnicalNamesAndMeasurementsAreIndependent()
    {
        Assert.Equal("Сравни TinyASR и GigaAM в Voicebox.",
            ContextualTerms.Apply("Сравни тайни а эс эр и гига эй эм в войс боксе.", false));
        Assert.Equal("В 21 веке 1.25 мс", TinyVocabulary.Format("В 21 веке 1.25 мс.", false));
    }

    [Fact]
    public void VersionSpellingHonoursContextAndPunctuationSwitches()
    {
        const string input = "Проверь гига ам вэ 4.";
        Assert.Equal("Проверь GigaAM v4.", TinyVocabulary.Format(input, true));
        Assert.Equal(input, TinyVocabulary.Format(input, true, contextualTerms: false));
        Assert.Equal("Проверь гига ам вэ 4", TinyVocabulary.Format(input, false));
    }

    [Theory]
    [InlineData("Версия 3 точка 9 точка 7.", "Версия 3.9.7.")]
    [InlineData("Это программа. Которая работает без сети.", "Это программа, которая работает без сети.")]
    [InlineData("Слог это локальное приложение.", "Слог — это локальное приложение.")]
    [InlineData("Распознавание речи это процесс.", "Распознавание речи — это процесс.")]
    [InlineData("Открой это приложение.", "Открой это приложение.")]
    [InlineData("Оставь файл. Который ты выбрал?", "Оставь файл. Который ты выбрал?")]
    [InlineData("Уже стемнело. Который день идёт дождь.", "Уже стемнело. Который день идёт дождь.")]
    [InlineData("Гига ам вэ 4.1.", "Гига ам вэ 4.1.")]
    [InlineData("Адрес 10 точка 0 точка 0 точка 1.", "Адрес 10 точка 0 точка 0 точка 1.")]
    [InlineData("~~~ Версия 3 точка 9 точка 7. ~~~", "~~~ Версия 3 точка 9 точка 7. ~~~")]
    public void RepairsOnlyAnchoredPhrases(string input, string expected)
    {
        var output = TinyVocabulary.Format(input, true);
        Assert.Equal(expected, output);
        Assert.Equal(expected, TinyVocabulary.Format(output, true));
    }

    [Theory]
    [InlineData("По мере того, как рос спрос, менялась цена.", "По мере того как рос спрос, менялась цена.")]
    [InlineData("Вернусь, после того, как всё проверю.", "Вернусь, после того как всё проверю.")]
    [InlineData("Ушли все, но, по крайней мере, 12 вернулись.", "Ушли все, но по крайней мере 12 вернулись.")]
    [InlineData("И, по крайней мере, трое остались.", "И по крайней мере трое остались.")]
    [InlineData("Знаю, что, если ждать, то успеем.", "Знаю, что если ждать, то успеем.")]
    [InlineData("Пишут, что, хотя темно, но свет не нужен.", "Пишут, что хотя темно, но свет не нужен.")]
    [InlineData("По предварительным данным они в пути.", "По предварительным данным, они в пути.")]
    [InlineData("Самая высокая гора это Эверест.", "Самая высокая гора — это Эверест.")]
    [InlineData("Есть два города, один из которых Казань.", "Есть два города, один из которых — Казань.")]
    [InlineData("Он ответил, «Мы не опоздаем».", "Он ответил: «Мы не опоздаем».")]
    [InlineData("Когда все собрались, она добавила, «Анна скоро приедет».", "Когда все собрались, она добавила: «Анна скоро приедет».")]
    public void ClauseFormattingPreservesWordsAndIsIdempotent(string input, string expected)
    {
        var result = TinySpeechFormatting.Apply(input);
        Assert.Equal(expected, result);
        Assert.Equal(result, TinySpeechFormatting.Apply(result));
        Assert.Equal(TinyVocabulary.Format(input, false), TinyVocabulary.Format(result, false));
    }

    [Theory]
    [InlineData("Лишь после того, как я ушёл, он ответил.")]
    [InlineData("И, по крайней мере, я пытался.")]
    [InlineData("Он понял, что, если ждать, можно опоздать.")]
    [InlineData("По предварительным данным следствия, он уехал.")]
    [InlineData("По последним сообщениям мы судим о настроении автора.")]
    [InlineData("По последним сообщениям они судят о настроении автора.")]
    [InlineData("Он сказал, она не ответила.")]
    [InlineData("Он ответил, мы не опоздаем.")]
    [InlineData("Самое время это сделать.")]
    [InlineData("Есть два города, один из которых Иван уже видел.")]
    [InlineData("Как он сказал, мы не опоздаем.")]
    [InlineData("Он ответил, что мы не опоздаем.")]
    [InlineData("Он сказал, Андрей, не торопись.")]
    [InlineData("И, по крайней мере, трое остались?")]
    [InlineData("И, по крайней мере, трое открыли https://example.org.")]
    [InlineData("И, по крайней мере, трое открыли www.example.org.")]
    [InlineData("И, по крайней мере, трое написали на a@example.org.")]
    [InlineData("И, по крайней мере, трое\nостались.")]
    [InlineData("И, по крайней мере, трое выбрали `x`.")]
    [InlineData("~~~ По мере того, как росли цены, менялся спрос. ~~~")]
    public void ClauseFormattingSkipsAmbiguousOrLiteralText(string input)
    {
        Assert.Equal(input, TinySpeechFormatting.Apply(input));
    }

    [Fact]
    public void CorruptedPayloadIsRefusedEvenAtTheSameSize()
    {
        using var temporary = new Fixture();
        File.WriteAllBytes(temporary.Path, [1, 2, 3]);
        var hash = Convert.ToHexString(SHA256.HashData(new byte[] { 1, 2, 3 }));
        using (TinyAsrEngine.Verify(temporary.Path, hash)) { }
        File.WriteAllBytes(temporary.Path, [1, 3, 2]);
        Assert.Throws<InvalidDataException>(() => TinyAsrEngine.Verify(temporary.Path, hash));
        Assert.Throws<InvalidDataException>(() => TinyAsrEngine.Verify(temporary.Path, null));
    }

    [Fact]
    public void OnlyTinyProfileSupportsPreviewAndNeverDownloads()
    {
        using var temporary = new Fixture();
        using var manager = new ModelManager(VoiceRuntimeProfile.Models, temporary.Path + ".models", allowDownload: false);
        using var speech = (RussianSpeechQualityService)VoiceRuntimeProfile.CreateTranscription(manager);
        Assert.False(speech.PrimaryAvailable);
        Assert.Null(speech.OpenLiveSession());
        Assert.Equal(VoiceRuntimeProfile.ModelName == "TinyASR", speech.SupportsLivePreview);
        if (!speech.SupportsLivePreview) return;
        Assert.True(VoiceRuntimeProfile.IsPortable);
        Assert.False(VoiceRuntimeProfile.ManagesWindowsStartup);
        Assert.Equal(40_461_808, VoiceRuntimeProfile.Models.Sum(model => model.SizeBytes));
        Assert.All(VoiceRuntimeProfile.Models, model => Assert.StartsWith("tinyasr-", model.Id));
    }

    private sealed class Fixture : IDisposable
    {
        public string Path { get; } = System.IO.Path.GetTempFileName();
        public void Dispose() => File.Delete(Path);
    }
}
