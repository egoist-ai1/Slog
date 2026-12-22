namespace Egoist.Voice.Core;

/// <summary>Small literal index for high-confidence Russian pronunciations. No large dictionary or second decode.</summary>
internal static class ContextualTerms
{
    private static readonly SpellingIndex Terms = new(Vocabulary());
    private static readonly string[] PythonSignals =
        ["верси", "скрипт", "код на ", "язык", "функци", "программ", "интерпретатор", "разработ", "библиотек", "установ", "обнови", "запусти", "пакет", "модуль", "напиши на ", "курс по ", "фреймворк", "проект на ", "pip "];
    private static readonly string[] PythonAnimals =
        ["зме", "террариум", "зоопарк", "рептили", "питом", "сетчат", "тигров", "королевск", "питается", "живёт", "живет", "полз", "укус", "накорм", "кормл", "удав"];
    private static readonly string[] CodexSignals =
        ["запусти", "перезапуск", "установ", "приложен", "агент", "модел", "промпт", "чат ", "openai", "опенай", "нейросет", "расширени", "терминал", "репозитор", "плагин", "попроси", "спроси у ", "задачу в "];
    private static readonly string[] Legal =
        ["правил", "гражданск", "уголовн", "трудов", "налогов", "правов", "чести", "законо", "стать", "семейн", "земельн", "бюджетн", "этик", "поведени", "административн", "жилищн", "процессуальн", "кодекс рф", "кодекса рф", "компании", "корпоративн", "организации", "сотрудник", "моральн", "банка", "дорожн", "таможенн", "профессиональн"];
    private static readonly string[] DockerSignals =
        ["запусти", "запуск", "установ", "перезагрузи", "контейнер", "образ", "сервер", "разверн", "обнови", "открой", "настро", "компоуз", "файл", "команд", "сборк", "собер", "верси", "сервис", "проект"];
    private static readonly string[] Port =
        ["порту", "портов", "судн", "грузчик", "погруз", "разгруз", "пристан", "корабл", "причал", "смену", "забастов"];
    private static readonly string[] RedisSignals =
        ["сервер", "кэш", "кеш", "хранилищ", "подключ", "установ", "кластер", "перезапусти", "базу данных"];
    private static readonly string[] Vegetables = ["овощ", "салат", "грядк", "редиск", "семен", "огород", "урожай"];

    internal static string Apply(string text, bool structure)
    {
        text = Terms.Apply(text, Allowed);
        // The punctuation head sometimes splits the name from its generic noun at the very end.
        if (structure && text.EndsWith("базу данных. PostgreSQL", StringComparison.OrdinalIgnoreCase))
            return text[..^". PostgreSQL".Length] + " PostgreSQL.";
        return text;
    }

    internal static bool Allowed(string text, int index, SpellingIndex.Entry entry)
    {
        if (entry.Written is not ("Docker" or "Python" or "Codex" or "Redis")) return true;
        if (entry.Spoken.StartsWith("пайт", StringComparison.Ordinal)) return true;
        // An IDE or a technical term elsewhere in this paragraph is not sufficient evidence.
        var start = index;
        var end = index + entry.Spoken.Length;
        for (; start > 0 && index - start < 68 && !IsBreak(text[start - 1]); start--) { }
        for (; end < text.Length && end - index < 76 && !IsBreak(text[end]); end++) { }
        var local = text.AsSpan(start, end - start);
        return entry.Written switch
        {
            "Python" => Has(local, PythonSignals) && !Has(local, PythonAnimals),
            "Codex" => Has(local, CodexSignals) && !Has(local, Legal),
            "Docker" => Has(local, DockerSignals) && !Has(local, Port),
            "Redis" => Has(local, RedisSignals) && !Has(local, Vegetables),
            _ => false
        };
    }

    private static bool IsBreak(char ch) => ch is '.' or '!' or '?' or ';' or '\n' or '\r' or ',' or '…';

    private static bool Has(ReadOnlySpan<char> local, string[] markers)
    {
        foreach (var marker in markers)
            if (local.Contains(marker, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static IEnumerable<SpellingIndex.Entry> Vocabulary()
    {
        string[] cases = ["", "а", "у", "е", "ом"];
        (string Name, string[] Roots)[] names =
        [
            ("GitHub", ["гитхаб", "гит хаб", "гитхап", "гидхаб"]),
            ("GitLab", ["гитлаб", "гит лаб"]),
            ("Docker", ["докер", "doker"]),
            ("Python", ["питон", "пайтон"]),
            ("Codex", ["кодекс"]),
            ("Redis", ["редис"]),
            ("Kubernetes", ["кубернетес", "кубернетис", "кубернитис", "кубернитес", "кубер нетес"]),
            ("PostgreSQL", ["постгрес", "пост грес", "постгрескл", "постгрес кью эл"]),
            ("TypeScript", ["тайпскрипт", "тайп скрипт"]),
            ("JavaScript", ["джаваскрипт", "джава скрипт"]),
            ("ChatGPT", ["чат джипити", "чат джипти", "чатджипити", "чатджипти", "чат джи пи ти", "чат гпт", "чат gpt", "chat gpt"]),
            ("Visual Studio Code", ["вижуал студио код", "визуал студио код", "вижуал студиокод", "визуал студиокод", "ви эс код"]),
            ("Node.js", ["нод джей эс", "ноуд джей эс", "нод джи эс"]),
            ("Windows", ["виндовс", "виндоус"]),
            ("PowerShell", ["пауэршелл", "пауэр шелл", "пауэршел"]),
            ("Telegram", ["телеграм"]),
            ("OpenAI", ["опен эй ай", "опенэйай"]),
            ("Discord", ["дискорд"])
        ];
        foreach (var (name, roots) in names)
        foreach (var root in roots)
        foreach (var suffix in cases)
            yield return new(root + suffix, name);
        foreach (var suffix in cases)
        foreach (var form in new[] { "mcp-сервер", "мспи-сервер", "эм си пи сервер" })
            yield return new(form + suffix, "MCP-сервер" + suffix);
        foreach (var pair in new (string Name, string[] Forms)[]
        {
            ("API", ["эй пи ай", "айпиай", "api"]), ("MCP", ["эм си пи", "mcp"]),
            ("SQL", ["эс кью эл", "эскьюэл", "эскюэл", "эс кью эль", "sql"]),
            ("HTML", ["эйч ти эм эл", "html"]), ("CSS", ["си эс эс", "css"]),
            ("HTTP", ["эйч ти ти пи", "http"]), ("HTTPS", ["эйч ти ти пи эс", "https"]),
            ("JSON", ["json"]), ("GPT", ["джи пи ти", "gpt"]),
            ("VS Code", ["vs code"]), ("ChatGPT", ["chatgpt"]), ("GitHub", ["github"]),
            ("TypeScript", ["typescript"]), ("JavaScript", ["javascript"]),
            ("Kubernetes", ["kubernetes"]), ("PostgreSQL", ["postgresql"])
        })
        foreach (var form in pair.Forms) yield return new(form, pair.Name);
    }
}
