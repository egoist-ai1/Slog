namespace Egoist.Voice.Core;

/// <summary>Small literal index for high-confidence Russian pronunciations. No large dictionary or second decode.</summary>
internal static class ContextualTerms
{
    private static readonly SpellingIndex Terms;
    private static readonly string[] ClusterNames;

    static ContextualTerms()
    {
        var vocabulary = Vocabulary().ToArray();
        Terms = new(vocabulary.Concat(PopularTerms.Vocabulary()), protectInlineCode: true);
        ClusterNames = vocabulary.Where(e => e.Written == "Kubernetes").Select(e => e.Spoken).Distinct().ToArray();
    }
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
    private static readonly string[] ClusterSignals =
        ["кластер", "разверн", "сервис", "установ", "контейнер", "оркестрац", "деплой", "логи", "конфигурац", "настрой", "перезапусти"];
    private static readonly string[] QuerySignals =
        ["запрос на ", "запроса на ", "запросы на ", "запросов на ", "синтаксис ", "языке ", "запрос в файле "];
    private static readonly string[] ServerSignals = ["протокол ", "протокола ", "протоколу ", "сервер ", "сервера "];
    private static readonly string[] PodSignals = ["под ", "поды ", "подов "];
    private static readonly string[] PodActions = ["настрой ", "перезапусти ", "разверни ", "масштабируй ", "проверь ", "удали старые "];
    private static readonly string[] PodLists = ["логи ", "список ", "статус "];
    private static readonly string[] DocumentSignals =
        ["файл", "документ", "отчёт", "отчет", "формат", "экспорт", "печат", "генерац", "конверт", "скан", "pdf"];
    private static readonly string[] DatabaseSignals = ["база данных ", "базы данных ", "базе данных ", "базу данных ", "базой данных ", "субд "];
    private static readonly string[] SplitFileSignals = ["запрос в файле. "];
    private static readonly string[] SplitQuerySignals = ["запрос. "];
    private static readonly string[] DirectQuerySignals = ["запрос "];
    private static readonly string[] DocumentFormats =
        ["отчёт в ", "отчет в ", "документ в ", "файл в ", "сохрани в ", "в формате ", "экспорт в ", "экспортируй в "];
    private static readonly string[] GamingSignals = ["minecraft", "майнкрафт", "игров", "игры", "плагин для игры"];
    private static readonly string[] CargoWork = [" принимает груз", " разгружает судно", " переносит груз", " грузит контейнеры", " вышел на смену"];
    private static readonly string[] VibeCodingSignals = ["вайб-кодинг", "вайб кодинг", "вайбкодинг"];
    private static readonly string[] CursorControls = ["навед", "указател", "мыш", "перемести", "поставь", "на поле", "на строк"];
    private static readonly string[] SteamSignals = ["эпик геймс", "epic games", "магазин игр", "библиотек", "игров", "купил игру", "купить игру"];
    private static readonly string[] InPreposition = ["в "];
    private static readonly string[] MessagingSignals = ["дискорд", "discord", "мессенджер", "ссылк", "чат ", "видеозвон", "бота "];
    private static readonly string[] PostalSignals = ["почт", "телеграф", "бланк", "бумажн", "срочн"];
    private static readonly string[] ZoomSignals = ["видеозвон", "созвон", "видеоконференц", "конференц"];
    private static readonly string[] CameraControls = ["камер", "оптическ", "объектив", "увеличен", "приближен", "фокус"];
    private static readonly string[] AiSignals = ["chatgpt", "чат джипити", "чат джипти", "дипсик", "deepseek", "нейросет", "anthropic", "антропик"];
    private static readonly string[] CatControls = ["кошк", "котик", "котён", "котен", "питом", "порода", "по кличке"];
    private static readonly string[] PingActions = ["проверь ", "замерь ", "измерь ", "какой ", "высокий ", "низкий "];
    private static readonly string[] PingLocations = [" на сервере", " до сервера", " в игре"];
    private static readonly string[] ApiSignals = ["git", "гитхаб", "эндпоинт", "токен", "запрос", "интеграц", "сервер", "rest", "документац"];

    // «Эмси» itself does not identify a protocol. The other head must independently
    // give MCP in the same compound, with the entire surrounding utterance intact.
    internal static string ConfirmServerName(string composed, string formatted)
    {
        const string spoken = "эмси-сервер";
        if (composed.Length <= formatted.Length || !formatted.Contains("MCP-сервер", StringComparison.Ordinal) ||
            IsFenced(composed)) return composed;
        var copied = 0;
        System.Text.StringBuilder? result = null;
        while (composed.IndexOf(spoken, copied, StringComparison.OrdinalIgnoreCase) is var at && at >= 0)
        {
            var other = (result?.Length ?? 0) + at - copied;
            if (other > formatted.Length || !formatted.AsSpan(other).StartsWith("MCP-сервер", StringComparison.Ordinal))
                return composed;
            var end = at + spoken.Length;
            while (end < composed.Length && char.IsLetter(composed[end])) end++;
            if (composed.AsSpan(at + spoken.Length, end - at - spoken.Length)
                    is not ("" or "а" or "у" or "ом" or "е" or "ы" or "ов" or "ам" or "ами" or "ах") ||
                !DictationWordBoundary.IsStandalone(composed, at, end - at)) return composed;
            var left = at;
            while (left > 0 && !IsBreak(composed[left - 1])) left--;
            while (end < composed.Length && !IsBreak(composed[end])) end++;
            if (Has(composed.AsSpan(left, end - left), GamingSignals)) return composed;
            result ??= new System.Text.StringBuilder(composed.Length);
            result.Append(composed, copied, at - copied).Append("MCP");
            copied = at + "эмси".Length;
        }
        if (result is null) return composed;
        var candidate = result.Append(composed, copied, composed.Length - copied).ToString();
        return candidate.Equals(formatted, StringComparison.OrdinalIgnoreCase) ? candidate : composed;
    }

    internal static string ConfirmSteam(string raw, string formatted)
    {
        // «Простим» — обычный глагол. Разделяем только по второй гипотезе,
        // если остальная фраза совпала целиком и разговор про игры.
        var at = raw.IndexOf("простим", StringComparison.OrdinalIgnoreCase);
        if (at < 0 || !DictationWordBoundary.IsStandalone(raw, at, 7) ||
            !Has(Neighbourhood(raw, at), SteamSignals) || IsFenced(raw) || raw.Contains('`')) return raw;
        var candidate = raw.Insert(at + 3, " ");
        return candidate.AsSpan().Equals(formatted.AsSpan().TrimEnd(".!?"), StringComparison.OrdinalIgnoreCase)
            ? candidate : raw;
    }

    internal static string ConfirmClusterObject(string raw, string formatted)
    {
        // In «поды в» the unstressed ending and devoiced preposition can be
        // joined to the cluster name. Keep a normal singular «под в» intact.
        var firstSpace = raw.IndexOf(' ');
        if (firstSpace > 0 && firstSpace < 20 && EndsWithAny(raw.AsSpan(0, firstSpace + 1), PodActions) &&
            formatted.AsSpan().StartsWith(raw.AsSpan(0, firstSpace + 1), StringComparison.OrdinalIgnoreCase))
        {
            var rest = raw.AsSpan(firstSpace + 1);
            var other = formatted.AsSpan(firstSpace + 1).TrimEnd(".!?");
            if (rest.StartsWith("под ", StringComparison.Ordinal) && IsFusedCluster(rest[4..]) &&
                StartsWithAny(other, FusedPodReadings) && other.Length < 30)
                return raw[..(firstSpace + 1)] + "поды в Kubernetes";
            if (rest.StartsWith("фд в ", StringComparison.Ordinal) && IsClusterName(rest[5..]) &&
                other.StartsWith("ФТ в ", StringComparison.OrdinalIgnoreCase) && IsClusterName(other[5..]))
                return raw[..(firstSpace + 1)] + "поды в Kubernetes";
        }
        const string command = "проверь в кластере ";
        if (!raw.StartsWith(command, StringComparison.OrdinalIgnoreCase) ||
            !IsClusterName(raw.AsSpan(command.Length))) return raw;
        // A fused preposition in the other head can hide a short direct object.
        const string fused = "проверь подфкластере ";
        if (formatted.StartsWith(fused, StringComparison.OrdinalIgnoreCase) &&
            IsClusterName(formatted.AsSpan(fused.Length).TrimEnd(".!?")))
            return raw.Insert("проверь ".Length, "поды ");
        return raw;
    }

    private static readonly string[] FusedPodReadings =
        ["под эвкубер", "подфубер", "подфкубер", "под фубер", "под эт хубер"];
    private static bool IsFusedCluster(ReadOnlySpan<char> word) =>
        word is "фкубернитеси" or "фгубернитеси" or "фгубернитесе" or "фубернитеси" or "фубернитесь" or "фуберните";

    private static readonly SpellingIndex BrokenCommands = new(
        [new("Настрой. пдф Kubernetes", "Настрой поды в Kubernetes")]);

    internal static string Apply(string text, bool structure)
    {
        if (IsFenced(text)) return text;
        text = Terms.Apply(text, Allowed);
        if (structure && text.Contains(". пдф ", StringComparison.Ordinal))
            text = BrokenCommands.Apply(text, static (input, at, term) =>
                input.AsSpan(at, term.Spoken.Length).SequenceEqual(term.Spoken) &&
                IsClusterSequence(Neighbourhood(input, at)));
        // The punctuation head sometimes splits the name from its generic noun at the very end.
        if (structure && text.EndsWith("базу данных. PostgreSQL", StringComparison.OrdinalIgnoreCase))
            return text[..^". PostgreSQL".Length] + " PostgreSQL.";
        if (structure && text.EndsWith(". SQL", StringComparison.Ordinal) &&
            (EndsWithAny(text.AsSpan(0, text.Length - 3), SplitFileSignals) ||
             EndsWithAny(text.AsSpan(0, text.Length - 3), SplitQuerySignals)))
            return text[..^". SQL".Length] + " SQL.";
        return text;
    }

    private static bool IsFenced(string text) =>
        text.Contains("```", StringComparison.Ordinal) || text.Contains("~~~", StringComparison.Ordinal);

    internal static bool Allowed(string text, int index, SpellingIndex.Entry entry)
    {
        if (entry.Written.StartsWith("поды", StringComparison.Ordinal) || entry.Written == "подов")
            return AllowPods(text, index, entry);
        if (entry.Written == "PDF")
            return EndsWithAny(text.AsSpan(0, index), DocumentFormats) &&
                !Has(Neighbourhood(text, index), ClusterNames) &&
                !text.AsSpan(index).StartsWith("ПДФ", StringComparison.Ordinal);
        // postgres is also a command, account and database identifier.
        if (entry.Spoken == "postgres") return EndsWithAny(text.AsSpan(0, index), DatabaseSignals);
        if (entry.Spoken == "яндекс музыки") return EndsWithAny(text.AsSpan(0, index), InPreposition);
        var shortSql = entry.Spoken is "эскью" or "эскю";
        var shortMcp = entry.Spoken == "мсип";
        var mcpServer = entry.Spoken.StartsWith("мсип-сервер", StringComparison.Ordinal);
        var cluster = entry.Written is "Kubernetes" or "в Kubernetes";
        var ambiguous = entry.Spoken is "пинк" or "клод кот" or "апи" or "телеграмме" ||
                        entry.Written is "Cursor" or "Steam" or "Zoom";
        if (!shortSql && !shortMcp && !mcpServer && !cluster && entry.Written is not ("докер" or "логи подов" or "кластер") &&
            entry.Written is not ("Docker" or "Python" or "Codex" or "Redis") && !ambiguous) return true;
        if (entry.Spoken.StartsWith("пайт", StringComparison.Ordinal)) return true;
        // An IDE or a technical term elsewhere in this paragraph is not sufficient evidence.
        var start = index;
        var end = index + entry.Spoken.Length;
        for (; start > 0 && index - start < 68 && !IsBreak(text[start - 1]); start--) { }
        for (; end < text.Length && end - index < 76 && !IsBreak(text[end]); end++) { }
        var local = text.AsSpan(start, end - start);
        var left = text.AsSpan(start, index - start);
        var right = local[(index - start + entry.Spoken.Length)..];
        // Short names can stand for other things. Require the neighbouring noun, not
        // a matching word in an unrelated part of a long message.
        if (shortSql)
            return EndsWithAny(left, QuerySignals) ||
                   EndsWithAny(text.AsSpan(0, index), SplitFileSignals) ||
                   EndsWithAny(left, DirectQuerySignals) && right.IsEmpty ||
                   index + entry.Spoken.Length == text.Length && EndsWithAny(text.AsSpan(0, index), SplitQuerySignals);
        if (shortMcp || mcpServer) return (mcpServer || EndsWithAny(left, ServerSignals)) && !Has(local, GamingSignals);
        if (entry.Written is "логи подов" or "кластер")
        {
            if (entry.Written == "логи подов" && !right.StartsWith(" в ", StringComparison.OrdinalIgnoreCase))
                return false;
            var name = right.StartsWith(" в ", StringComparison.OrdinalIgnoreCase) ? right[2..] : right;
            return name.StartsWith(" кластере ", StringComparison.OrdinalIgnoreCase) && Has(name, ClusterNames) ||
                   name.StartsWith(" кубернит", StringComparison.OrdinalIgnoreCase) ||
                   name.StartsWith(" кубернет", StringComparison.OrdinalIgnoreCase) ||
                   name.StartsWith(" Kubernetes", StringComparison.OrdinalIgnoreCase);
        }
        if (entry.Written == "в Kubernetes")
            return EndsWithAny(left, PodSignals) &&
                   (!entry.Spoken.StartsWith("фубер", StringComparison.Ordinal) || Has(left, ClusterSignals));
        if (cluster)
            return entry.Spoken.StartsWith("кубернет", StringComparison.Ordinal) ||
                   entry.Spoken.StartsWith("кубернит", StringComparison.Ordinal) ||
                   entry.Spoken.StartsWith("кубер нетес", StringComparison.Ordinal) || entry.Spoken == "kubernetes" ||
                   EndsWithAny(left, PodSignals) || Has(local, ClusterSignals);
        return entry.Written switch
        {
            "Python" => Has(local, PythonSignals) && !Has(local, PythonAnimals),
            "Codex" => (Has(local, CodexSignals) || Has(local, VibeCodingSignals)) && !Has(local, Legal),
            "Cursor" => Has(local, VibeCodingSignals) && !Has(local, CursorControls),
            "Steam" => Has(local, SteamSignals),
            "Zoom" => EndsWithAny(left, InPreposition) && Has(local, ZoomSignals) && !Has(local, CameraControls),
            "Telegram" => Has(local, MessagingSignals) && !Has(local, PostalSignals),
            "Claude Code" => Has(local, AiSignals) && !Has(local, CatControls),
            "API" => Has(local, ApiSignals),
            "пинг" => EndsWithAny(left, PingActions) && StartsWithAny(right, PingLocations),
            "Docker" => Has(local, DockerSignals) && !Has(local, Port),
            "докер" => left.EndsWith("в порту ", StringComparison.OrdinalIgnoreCase) &&
                       StartsWithAny(right, CargoWork),
            "Redis" => Has(local, RedisSignals) && !Has(local, Vegetables),
            _ => false
        };
    }

    private static bool IsBreak(char ch) => ch is '.' or '!' or '?' or ';' or '\n' or '\r' or ',' or '…';

    private static bool AllowPods(string text, int index, SpellingIndex.Entry entry)
    {
        // Only repair a direct object in a Kubernetes command. Never turn an
        // explicit PDF, a document action, or a lone «под» into a plural noun.
        var left = text.AsSpan(0, index);
        var right = text.AsSpan(index + entry.Spoken.Length);
        var list = entry.Written == "подов";
        var comparison = EndsWithAny(left, ComparisonSignals);
        if (!EndsWithAny(left, list ? PodLists : PodActions) && !comparison) return false;
        if (text.AsSpan(index).StartsWith("ПДФ", StringComparison.Ordinal)) return false;
        var hasPreposition = right.StartsWith(" в ", StringComparison.OrdinalIgnoreCase);
        if (hasPreposition != (entry.Written is "подов" or "поды")) return false;
        if (right.IsEmpty || right[0] != ' ') return false;
        var name = right[(hasPreposition ? 3 : 1)..];
        var wordEnd = name.IndexOfAny(" .,!?:;\r\n");
        var word = wordEnd < 0 ? name : name[..wordEnd];
        if (!IsClusterName(word) || !DictationWordBoundary.IsStandalone(text, text.Length - name.Length, word.Length)) return false;
        var nearby = Neighbourhood(text, index);
        if (comparison)
        {
            // In a mixed comparison keep the document in the second position literal.
            if (hasPreposition || list || wordEnd < 0 || !name[wordEnd..].StartsWith(" и файл ", StringComparison.OrdinalIgnoreCase) ||
                word.Equals("Kubernetes", StringComparison.OrdinalIgnoreCase)) return false;
        }
        else if (Has(nearby, DocumentSignals)) return false;
        if (entry.Spoken != "пдф") return true;
        return !hasPreposition && !word.Equals("Kubernetes", StringComparison.OrdinalIgnoreCase) ||
               IsClusterSequence(nearby);
    }

    private static ReadOnlySpan<char> Neighbourhood(string text, int at)
    {
        var from = Math.Max(0, at - 80);
        return text.AsSpan(from, Math.Min(text.Length, at + 128) - from);
    }

    // Explicit PDF and document language take precedence even inside deployment instructions.
    private static bool IsClusterSequence(ReadOnlySpan<char> nearby) =>
        !Has(nearby, DocumentSignals) && Has(nearby, ClusterOperations) && Has(nearby, WorkloadOperations);

    private static bool IsClusterName(ReadOnlySpan<char> word)
    {
        foreach (var form in ClusterNames)
            if (word.Equals(form, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static readonly string[] ComparisonSignals = ["сравни "];
    private static readonly string[] ClusterOperations = ["проверь кластер ", "перезапусти кластер ", "узлы кластера "];
    private static readonly string[] WorkloadOperations = ["разверни сервис ", "логи подов ", "создай контейнер "];

    private static bool Has(ReadOnlySpan<char> local, string[] markers)
    {
        foreach (var marker in markers)
            if (local.Contains(marker, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static bool StartsWithAny(ReadOnlySpan<char> right, string[] markers)
    {
        foreach (var marker in markers)
            if (right.StartsWith(marker, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static bool EndsWithAny(ReadOnlySpan<char> left, string[] markers)
    {
        foreach (var marker in markers)
        {
            if (!left.EndsWith(marker, StringComparison.OrdinalIgnoreCase)) continue;
            if (left.Length == marker.Length || char.IsWhiteSpace(left[^(marker.Length + 1)]) ||
                left[^(marker.Length + 1)] is '«' or '(' or '"') return true;
        }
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
            ("TinyASR", ["тайни аср", "тайни эй эс ар", "тайни эй эс эр", "тайни а эс эр", "тайни ас эр", "tiny asr", "тайни asr"]),
            ("GigaAM", ["гига ам", "гига эй эм", "гига а эм", "гигаам", "giga am"]),
            ("Voicebox", ["войсбокс", "войс бокс"]),
            ("Discord", ["дискорд"])
        ];
        foreach (var (name, roots) in names)
        foreach (var root in roots)
        foreach (var suffix in cases)
            yield return new(root + suffix, name);
        string[] nounCases = ["", "а", "у", "ом", "е", "ы", "ов", "ам", "ами", "ах"];
        foreach (var suffix in nounCases)
        foreach (var form in new[] { "mcp-сервер", "мспи-сервер", "мсип-сервер", "эм си пи сервер", "эмсипи-сервер" })
            yield return new(form + suffix, "MCP-сервер" + suffix);
        // Russian «в» before the first consonant can be decoded as a joined /f/.
        foreach (var form in new[] { "фкубернитеси", "фгубернитеси", "фубернитеси", "фубернитесь", "фуберните",
                     "фгубернитесе", "вкубернитесе", "вкубернетесе", "вкубернитесь", "вкубернете" })
            yield return new(form, "в Kubernetes");
        foreach (var stem in new[] { "эскью", "эскю", "эскьюл", "эскюл", "эскюэл", "эскьюэл", "sql" })
        foreach (var separator in new[] { "-", " " })
        foreach (var ending in nounCases)
            yield return new(stem + separator + "запрос" + ending, "SQL-запрос" + ending);
        yield return new("логиподов", "логи подов");
        foreach (var alias in new[] { "логипадов", "логиподофф", "логиподох" })
            yield return new(alias, "логи подов");
        foreach (var alias in new[] { "пдф", "фдф", "подв" })
        {
            yield return new(alias, "поды");
            yield return new(alias, "поды в");
        }
        foreach (var alias in new[] { "пдф", "фдф", "подоф", "пэдов", "фодов" })
            yield return new(alias, "подов");
        yield return new("под фкластере", "поды в кластере");
        yield return new("логи под", "логи подов");
        yield return new("логи подо", "логи подов");
        yield return new("пдф", "PDF");
        yield return new("пэ дэ эф", "PDF");
        yield return new("гластер", "кластер");
        yield return new("docker", "докер");
        yield return new("дакер", "докер");
        foreach (var pair in new (string Name, string[] Forms)[]
        {
            ("API", ["эй пи ай", "айпиай", "api"]), ("MCP", ["эм си пи", "mcp"]),
            ("SQL", ["эс кью эл", "эскью эл", "эскьюэл", "эскюэл", "эс кью эль", "эскьюэль", "эскьюл", "эскюл", "эскью", "эскю", "sql"]),
            ("MCP", ["мсип"]),
            ("Kubernetes", ["кубернитеси", "кубернитиз", "кубернитесь", "кубернетесь", "куберни тесси", "губернитесе", "губернитеси", "хубернитеси", "губернитесь",
                "хубернитесь", "хубернетеси", "хубернитесси", "хубернитис", "хубернитес", "kubernetesi",
                "кибернетесе", "кибернитесь", "кибернитеса", "кибернитиса", "kubernitis", "kubernities", "kubernetes'а"]),
            ("HTML", ["эйч ти эм эл", "html"]), ("CSS", ["си эс эс", "css"]),
            ("HTTP", ["эйч ти ти пи", "http"]), ("HTTPS", ["эйч ти ти пи эс", "https"]),
            ("JSON", ["json"]), ("GPT", ["джи пи ти", "gpt"]),
            ("VS Code", ["vs code"]), ("ChatGPT", ["chatgpt"]), ("GitHub", ["github"]),
            ("TypeScript", ["typescript"]), ("JavaScript", ["javascript"]),
            ("Kubernetes", ["kubernetes"]), ("PostgreSQL", ["postgresql", "postgres"])
        })
        foreach (var form in pair.Forms) yield return new(form, pair.Name);
    }
}
