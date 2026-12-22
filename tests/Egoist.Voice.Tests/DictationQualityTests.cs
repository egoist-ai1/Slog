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
    public void Prefix_lookup_respects_short_names_surrogates_and_longest_match()
    {
        foreach (var shortWord in new[] { "я", "ёж", "дом" })
        {
            var index = new SpellingIndex([new(shortWord, "A"), new(shortWord + " тут", "B"), new("B", "C")]);
            Assert.Equal("B A", index.Apply(shortWord.ToUpperInvariant() + " тут " + shortWord));
            var original = "при" + shortWord + " " + shortWord + "ик";
            Assert.Same(original, index.Apply(original));
        }
        Assert.Equal("имя", PersonalCorrections.Empty.With("𐐀ab", "имя")!.Apply("𐐨ab"));
    }

    [Theory]
    [InlineData("Проверь запрос на эскью.", "Проверь запрос на SQL.")]
    [InlineData("Проверь логи подо в кластере Kubernetes и запрос Эскью.", "Проверь логи подов в кластере Kubernetes и запрос SQL.")]
    [InlineData("Выполни запрос. эскью", "Выполни запрос SQL.")]
    [InlineData("Сохрани отчет в Пдф и отправь его в Telegram.", "Сохрани отчет в PDF и отправь его в Telegram.")]
    [InlineData("Сохрани запрос в файле. эскью", "Сохрани запрос в файле SQL.")]
    [InlineData("Сохрани запрос в файле. эскью. Затем продолжай.", "Сохрани запрос в файле. SQL. Затем продолжай.")]
    [InlineData("Подготовь эскюэл-запросы.", "Подготовь SQL-запросы.")]
    [InlineData("Исправь ошибку в эскью запросе.", "Исправь ошибку в SQL-запросе.")]
    [InlineData("Покажи логи мсип-серверов.", "Покажи логи MCP-серверов.")]
    [InlineData("Версия протокола Мсип.", "Версия протокола MCP.")]
    [InlineData("Настрой под фгубернитеси.", "Настрой под в Kubernetes.")]
    [InlineData("Настрой пдф хубернитеси.", "Настрой поды в Kubernetes.")]
    [InlineData("Покажи список подоф в кубернитесе.", "Покажи список подов в Kubernetes.")]
    [InlineData("Разверни сервис в Kubernetes. Покажи логи пдф в Kubernetes. Перезапусти кластер Kubernetes.", "Разверни сервис в Kubernetes. Покажи логи подов в Kubernetes. Перезапусти кластер Kubernetes.")]
    [InlineData("Оставь один под вкубернитесе.", "Оставь один под в Kubernetes.")]
    [InlineData("Разверни сервис в кубернитесь.", "Разверни сервис в Kubernetes.")]
    [InlineData("Покажи логи под в Kubernetes.", "Покажи логи подов в Kubernetes.")]
    [InlineData("Покажи логиподов в кубернитесе.", "Покажи логи подов в Kubernetes.")]
    [InlineData("Проверь кластер kubernitis.", "Проверь кластер Kubernetes.")]
    [InlineData("В порту Docker принимает груз.", "В порту докер принимает груз.")]
    [InlineData("Работаю с базой данных postgres.", "Работаю с базой данных PostgreSQL.")]
    public void Bounded_term_repairs_are_stable(string input, string expected)
    {
        Assert.Equal(expected, ContextualTerms.Apply(input, true));
        Assert.Equal(expected, ContextualTerms.Apply(expected, true));
    }

    [Theory]
    [InlineData("В порту Docker загрузит образ для терминала.")]
    [InlineData("Проверь мсип-сервер Minecraft.")]
    [InlineData("Запрос на помощь. Эскью запросил отчёт.")]
    [InlineData("Он подал запрос. Эскью пришёл позже.")]
    [InlineData("Отправь запрос Эскью сегодня.")]
    [InlineData("Проверь логи подо льдом.")]
    [InlineData("Сохрани отчёт в ПДФ.")]
    [InlineData("Мсип на сцене. Эмси-сервер.")]
    [InlineData("Введи имя пользователя postgres.")]
    [InlineData("Запусти postgres -D data.")]
    [InlineData("Он записал слово «губернитеси» под заголовком.")]
    [InlineData("Настрой фуберните.")]
    [InlineData("Запиши «Положи под фуберните» дословно.")]
    [InlineData("Файл «C:\\Работа\\проект мсип-сервер» и https://host/эскью-запрос.")]
    [InlineData("~~~\nзапрос в файле. SQL")]
    [InlineData("[запрос на эскью]")]
    [InlineData("Сохрани подзапрос в файле. эскью")]
    [InlineData("Найди логиподов и гластер.")]
    [InlineData("Адаптируй логи под Kubernetes.")]
    [InlineData("Настрой PDF в Kubernetes. Проверь кластер Kubernetes.")]
    [InlineData("Настрой ПДФ в Kubernetes. Проверь кластер Kubernetes.")]
    [InlineData("Проверь ПДФ-кластере Kubernetes.")]
    [InlineData("Проверь Пдф-кластере Kubernetes.")]
    [InlineData("Проверь Пдф кластере Kubernetes.")]
    [InlineData("Проверь пдф в Kubernetes. Проверь кластер Kubernetes.")]
    [InlineData("Настрой. пдф Kubernetes для экспорта документа.")]
    [InlineData("Настрой под фгуберниталог.")]
    [InlineData("Настрой пдф в Kubernetes.yaml. Проверь кластер и разверни сервис в Kubernetes.")]
    [InlineData("Настрой пдф в Kubernetes.")]
    [InlineData("Сохрани отчёт в пдф. Проверь кластер Kubernetes.")]
    [InlineData("Настрой пдф в Kubernetes. Проверь кластер и экспорт документов.")]
    [InlineData("Открой пдф в Kubernetes. Перезапусти кластер Kubernetes.")]
    [InlineData("Оставь один под в Kubernetes.")]
    [InlineData("Настрой под в Kubernetes.")]
    [InlineData("Покажи логи пдф в Kubernetes.")]
    [InlineData("~~~\nНастрой пдф в Kubernetes. Проверь кластер Kubernetes.")]
    public void Weak_signals_and_literal_data_do_not_authorize_terms(string input) =>
        Assert.Equal(input, ContextualTerms.Apply(input, true));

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
