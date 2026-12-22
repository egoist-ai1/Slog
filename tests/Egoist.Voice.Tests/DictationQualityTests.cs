using System.IO;
using Egoist.Voice.Core;
using Egoist.Voice.Services;

namespace Egoist.Voice.Tests;

public sealed class DictationQualityTests
{
    [Theory]
    [InlineData("Собери образ для кубернитиса.", "Собери образ для Kubernetes.")]
    [InlineData("Обнови тайпскрипт в гитлабе.", "Обнови TypeScript в GitLab.")]
    [InlineData("Подключись к Постгресу.", "Подключись к PostgreSQL.")]
    [InlineData("Настрой базу данных. постгрес", "Настрой базу данных PostgreSQL.")]
    [InlineData("Перезапусти Doker.", "Перезапусти Docker.")]
    [InlineData("Добавь метод в Айпиай.", "Добавь метод в API.")]
    [InlineData("Проверь версию Питона.", "Проверь версию Python.")]
    [InlineData("Спроси у чат Джипти.", "Спроси у ChatGPT.")]
    [InlineData("Проверь запрос в эскюэл.", "Проверь запрос в SQL.")]
    [InlineData("Подключи mcp-сервер.", "Подключи MCP-сервер.")]
    [InlineData("Запусти кодекс.", "Запусти Codex.")]
    [InlineData("Перезапусти сервер Редис.", "Перезапусти сервер Redis.")]
    [InlineData("Нужен скрипт на питоне. В зоопарке питон.", "Нужен скрипт на Python. В зоопарке питон.")]
    [InlineData("Открой трудовой кодекс. Запусти кодекс.", "Открой трудовой кодекс. Запусти Codex.")]
    [InlineData("Проверь проект на гитхабе, затем открой окно.", "Проверь проект на GitHub. Затем открой окно.")]
    public void Both_product_modes_apply_the_same_bounded_spelling(string input, string expected)
    {
        var profile = EntityProfilePolicy.Resolve(input, null, false, false);
        foreach (var mode in new[] { "verbatim", "dictionary" })
        {
            var processor = App.CreateAsrEvalPostProcessor(mode);
            Assert.Equal(expected, processor.Process(input, profile));
            Assert.Equal(expected, processor.Process(expected, profile));
        }
    }

    [Theory]
    [InlineData("Обнови кодекс компании.")]
    [InlineData("Обнови кодекс музея.")]
    [InlineData("Открой кодекс на нужной странице.")]
    [InlineData(@"Файл «C:\Работа\мой гитхаб проект.txt».")]
    [InlineData("Файл «docs/мой гитхаб проект.txt».")]
    [InlineData("Файл docs/мой гитхаб проект.txt.")]
    [InlineData("Файл docs/мой гитхаб проект.txt. Затем открой GitHub.")]
    [InlineData("Открой семейный кодекс.")]
    [InlineData("Докер разгрузил судно в порту.")]
    [InlineData("В террариуме живёт питон.")]
    [InlineData("На грядке редис.")]
    [InlineData("Поставь курсор в начало строки.")]
    [InlineData("Принесли телеграмму.")]
    [InlineData("Не открывай файл C:\\гитхаб\\кодекс.txt.")]
    [InlineData("Пример https://host/тайпскрипт, сохраняй my_гитхаб и гитхаб.рф.")]
    public void Ordinary_words_and_identifiers_survive_even_in_an_editor(string text)
    {
        foreach (var mode in new[] { "verbatim", "dictionary" })
            Assert.Equal(text, App.CreateAsrEvalPostProcessor(mode)
                .Process(text, EntityProfile.General | EntityProfile.Technology));
    }

    [Fact]
    public void Literal_mode_does_not_load_the_large_dictionary_or_remove_starts()
    {
        var dictionary = new Lazy<UserDictionary>(() => throw new InvalidOperationException());
        var processor = new TranscriptPostProcessor(dictionary, DictationSettings.Default.ToPostProcessingOptions());
        Assert.Equal("Сох… сохрани 20 файлов на GitHub.", processor.Process("Сох… сохрани 20 файлов на гитхабе."));
        Assert.False(dictionary.IsValueCreated);
    }

    [Fact]
    public void Layout_and_terms_have_separate_switches()
    {
        const string input = "Открой гитхаб, проверь проект.";
        Assert.Equal("Открой GitHub, проверь проект.",
            App.CreateAsrEvalPostProcessor("verbatim", punctuation: false).Process(input));
        Assert.Equal("~~~\napi\n~~~", App.CreateAsrEvalPostProcessor("verbatim").Process("~~~\napi\n~~~"));
        foreach (var settings in new[] { DictationSettings.Default with { FormatSpeechPunctuation = false },
                                        DictationSettings.Default with { StructureDictation = false } })
            Assert.Equal("Открой GitHub, проверь проект.",
                new TranscriptPostProcessor(options: settings.ToPostProcessingOptions()).Process(input));
        var plain = DictationSettings.Default with { ContextualTerms = false };
        Assert.Equal("Открой гитхаб. Проверь проект.",
            new TranscriptPostProcessor(options: plain.ToPostProcessingOptions()).Process(input));
    }

    [Theory]
    [InlineData("WindowsTerminal.exe")]
    [InlineData("pwsh")]
    [InlineData("putty")]
    public void Never_introduces_line_breaks_in_a_terminal(string process)
    {
        const string input = "Во-первых, открой файл. Во-вторых, проверь текст.";
        var processor = App.CreateAsrEvalPostProcessor("verbatim");
        var allow = EntityProfilePolicy.AllowStructure(process);
        Assert.False(allow);
        Assert.Equal(input, processor.ProcessBeforeCorrections(input, EntityProfile.Technology, allow));
        Assert.Contains("\r\n", processor.Process(input));
    }

    [Fact]
    public void Ordered_list_with_comma_boundaries_preserves_the_words()
    {
        var result = App.CreateAsrEvalPostProcessor("verbatim").Process("Во-первых, проверь файл, во-вторых, отправь письмо.");
        Assert.Equal("- Во-первых, проверь файл,\r\n- Во-вторых, отправь письмо.", result);
    }

    [Fact]
    public void Long_repeated_terms_are_mapped_without_stacking_replacements()
    {
        var input = string.Concat(Enumerable.Repeat("гитхаб ", 10000));
        var expected = string.Concat(Enumerable.Repeat("GitHub ", 10000));
        Assert.Equal(expected, ContextualTerms.Apply(input, true));
    }

    [Fact]
    public void Corrections_are_literal_longest_first_and_cannot_create_commands()
    {
        var personal = PersonalCorrections.Empty.With("моя", "её")!.With("моя фраза", "точка")!
            .With("точка", "другая")!.With("голос", "$100 голос")!;
        var processor = App.CreateAsrEvalPostProcessor("dictionary").WithCorrections(personal);
        Assert.Equal("точка", processor.Process("Моя фраза"));
        Assert.Equal("$100 голос", personal.Apply("голос"));
        Assert.Equal(@"C:\голос\app #голос x_голос [голос] голос.txt", personal.Apply(@"C:\голос\app #голос x_голос [голос] голос.txt"));
        Assert.Equal("Слово", PersonalCorrections.Empty.With("слово", "Слово")!.Apply("слово"));
        Assert.Null(personal.With("голос", "a\nb"));
        Assert.Null(personal.With("a", "a"));
        Assert.Null(personal.With(" ", "b"));
    }

    [Fact]
    public void Personal_output_overrides_canonical_terms_and_respects_stale_snapshots()
    {
        var folder = Directory.CreateTempSubdirectory("slog-corrections-");
        var path = Path.Combine(folder.FullName, "corrections.json");
        try
        {
            var store = new CorrectionStore(path);
            var before = store.Load()!;
            var updated = before.With("GitHub", "Гитхаб")!;
            Assert.True(store.TrySave(before, updated));
            Assert.False(store.TrySave(before, before.With("проект", "Project")!));
            var restored = new CorrectionStore(path).Load()!;
            foreach (var mode in new[] { "dictionary", "verbatim" })
                Assert.Equal("Открой Гитхаб.", App.CreateAsrEvalPostProcessor(mode)
                    .WithCorrections(restored).Process("Открой гитхаб."));
            Assert.True(store.TrySave(restored, restored.Without("github")));
            Assert.Empty(new CorrectionStore(path).Load()!.Entries);
            File.WriteAllText(path, "[{");
            Assert.Null(store.Load());
            Assert.False(store.TrySave(before, updated));
            Assert.Equal("[{", File.ReadAllText(path));
        }
        finally { File.Delete(path); folder.Delete(); }
    }
}
