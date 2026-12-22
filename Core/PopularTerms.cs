namespace Egoist.Voice.Core;

internal static class PopularTerms
{
    // Verbatim does not load UserDictionary. Use its existing aliases for distinctive names
    // whose pronunciation does not need a profile, a neighbouring word or implicit case endings.
    private static readonly HashSet<string> SharedNames = new(StringComparer.Ordinal)
    {
        "Claude Code", "Anthropic", "DeepSeek", "Perplexity", "Midjourney", "Hugging Face",
        "GigaChat", "Qwen", "Ollama", "Stable Diffusion", "GitHub Copilot",
        "Windsurf", "Docker Compose", "Cloudflare", "Supabase", "Firebase", "PowerPoint",
        "Bitbucket", "Android Studio", "IntelliJ IDEA", "PyCharm", "WebStorm", "Xcode",
        "Type-C", "Wi-Fi", "Bluetooth", "NVIDIA", "GeForce RTX", "Xbox", "PlayStation",
        "Nintendo Switch", "Steam Deck", "Epic Games Store", "Epic Games", "Unreal Engine", "Minecraft",
        "Fortnite", "CS:GO", "CS2", "Counter-Strike", "Dota 2", "League of Legends", "Valorant",
        "Elden Ring", "Black Myth: Wukong", "Helldivers 2", "S.T.A.L.K.E.R. 2", "Cyberpunk 2077",
        "Path of Exile", "Path of Exile 2", "GTA 5", "GTA 6", "Call of Duty",
        "GTA", "Baldur's Gate 3", "Apex Legends", "Escape from Tarkov", "PS5", "OBS Studio",
        "War Thunder", "World of Tanks", "World of Warcraft", "Battle.net", "GOG Galaxy",
        "WhatsApp", "Microsoft Teams", "Dropbox", "Google Drive", "Google Chrome", "YouTube", "Spotify", "Photoshop"
    };

    private static readonly HashSet<string> AmbiguousForms = new(StringComparer.OrdinalIgnoreCase)
    {
        "тимс", "колда", "вуконг", "хеллдайверс", "апекс", "тарков", "балдурс гейт", "балдурка"
    };

    internal static IEnumerable<SpellingIndex.Entry> Vocabulary()
    {
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var term in BuiltInVocabulary.Terms)
        {
            if (!SharedNames.Contains(term.Written) || (term.Profiles & EntityProfile.General) == 0 ||
                term.BlockWhenTextContains is not null) continue;
            foreach (var form in term.Spoken ?? [])
                if (IsSafeSharedForm(term.Written, form) && existing.Add(form))
                    yield return new(form, term.Written);
        }

        (string Written, string[] Forms)[] names =
        [
            ("Roblox", ["роблокс", "роб локс", "roblox"]),
            ("Genshin Impact", ["геншин импакт", "геншин импэкт", "genshin impact"]),
            ("Honkai: Star Rail", ["хонкай стар рейл", "хонкай стар рэйл", "honkai star rail"]),
            ("Red Dead Redemption 2", ["ред дед редемпшен 2", "рэд дэд редемпшн 2", "рдр 2", "rdr2", "red dead redemption 2"]),
            ("PUBG", ["пабг", "пубг", "пабджи", "паб джи", "pubg"]),
            ("Overwatch 2", ["овервотч 2", "овер вотч 2", "overwatch 2"]),
            ("Marvel Rivals", ["марвел райвалс", "марвел райвелс", "marvel rivals"]),
            ("Rainbow Six Siege", ["рейнбоу сикс сидж", "рейнбоу сикс сиж", "rainbow six siege"]),
            ("Brawl Stars", ["бравл старс", "бравл старз", "броул старс", "brawl stars"]),
            ("Clash Royale", ["клеш рояль", "клаш рояль", "clash royale"]),
            ("Dead by Daylight", ["дед бай дейлайт", "дэд бай дэйлайт", "dead by daylight"]),
            ("Stardew Valley", ["стар дью валли", "стардью валли", "stardew valley"]),
            ("Rocket League", ["рокет лиг", "рокет лига", "rocket league"]),
            ("The Witcher 3", ["зэ витчер 3", "the witcher 3"]),
            ("Forza Horizon 5", ["форза хорайзон 5", "форца хорайзон 5", "forza horizon 5"]),
            ("GTA 5", ["джи ти эй 5", "джи ти эй пять"]),
            ("GTA 6", ["джи ти эй 6", "джи ти эй шесть"]),
            ("Cyberpunk 2077", ["киберпанк 20 77", "кибер панк 20 77", "cyberpunk 20 77"]),
            ("ARC Raiders", ["арк рейдерс", "арк рейдерз", "арк райдерс", "arc raiders"]),
            ("Lethal Company", ["летал компани", "летал кампани", "lethal company"]),
            ("Split Fiction", ["сплит фикшн", "сплит фикшен", "split fiction"]),
            ("Hollow Knight", ["холлоу найт", "холоу найт", "hollow knight"]),
            ("Hollow Knight: Silksong", ["холлоу найт силксонг", "холоу найт силк сонг", "hollow knight silksong", "hollow knight: silksong"]),
            ("Helldivers 2", ["хеллдайверс два", "хелдайверс два"]),
            ("Dota 2", ["доту 2", "доте 2", "доту два", "доте два"]),
            ("CS2", ["ка эс два", "ка эс 2", "кей эс два", "кей эс 2"]),
            ("iMessage", ["ай месседж", "аймесседж", "imessage"]),
            ("WhatsApp", ["ватсапе", "вотсапе", "вацапе", "ватсапа", "whatsapp'е", "whatsapp’е"]),
            ("Telegram", ["телеграмме"]),
            ("FaceTime", ["фейстайм", "фейс тайм", "facetime"]),
            ("Google Meet", ["гугл мит", "google meet"]),
            ("Яндекс Музыка", ["яндекс музыка"]),
            ("Яндекс Музыке", ["яндекс музыке", "яндекс музыки"]),
            ("Яндекс Диск", ["яндекс диск", "яндекс диске"]),
            ("ВКонтакте", ["вконтакте"]),
            ("Wildberries", ["вайлдберриз", "вайлдберис", "валберис", "wildberries"]),
            ("YouTube", ["ютубе", "ютуба", "ютьюбе"]),
            ("Viber", ["вайбер", "viber"]),
            ("WhatsApp", ["вотсап", "уотсап", "уатсап"]),
            ("Twitch", ["твич", "twitch"]),
            ("Google Chrome", ["гугл хроме", "гугл хрома", "гугл хромом"]),
            ("Zoom", ["зум", "зуме"]),
            ("Steam", ["стим", "стиме"]),
            ("Claude Code", ["клод кот"]),
            ("Google Gemini", ["гугл джемини", "гугл джеминай", "google gemini"]),
            ("Google AI Studio", ["гугл эй ай студио", "гугл аи студио", "google ai studio"]),
            ("Gemini CLI", ["джемини си эл ай", "джеминай си эл ай", "gemini cli"]),
            ("GitHub Copilot", ["гит хаб копайлот", "гит хаб копилот", "гитхаб copilot", "github копайлот",
                "github копилот", "github copilot", "гитхаб копайлот", "гитхаб копилот"]),
            ("Replit", ["реплит", "replit"]),
            ("ComfyUI", ["комфи ю ай", "комфи юай", "комфиюай", "comfyui"]),
            ("Cursor IDE", ["курсор ай ди и", "курсор иде", "cursor ide"]),
            ("Cursor", ["курсор", "курсора", "курсоре", "курсором"]),
            ("API", ["апи"]),
            ("OpenRouter", ["опен роутер", "опенраутер", "опенроутер", "openrouter"]),
            ("NotebookLM", ["ноутбук эл эм", "ноутбук лм", "notebooklm"]),
            ("LangChain", ["лэнгчейн", "лангчейн", "langchain"]),
            ("n8n", ["эн эйт эн", "эн восемь эн", "эн 8 эн", "n8n"]),
            ("FastAPI", ["фаст апи", "фаст-апи", "фастапи", "fastapi"]),
            ("Next.js", ["некст джей эс", "некст джи эс", "next.js"]),
            ("React Native", ["реакт нейтив", "реакт нейтиве", "react native"]),
            ("LLM", ["эл эл эм", "элэлэм", "ллм", "llm"]),
            ("CI/CD", ["си ай си ди", "сиай сиди", "сиайсиди", "ci/cd"]),
            ("ElevenLabs", ["элевен лабс", "илевен лабс", "элевенлабс", "elevenlabs"]),
            ("Playwright", ["плейрайт", "плэйрайт"]),
            ("Tailwind CSS", ["тейлвинд си эс эс", "тэйлвинд си эс эс", "tailwind css"])
        ];
        foreach (var (written, forms) in names)
        foreach (var form in forms)
            yield return new(form, written);

        // Both stems are literal. The shared suffix is copied verbatim, never guessed.
        string[] nounCases = ["", "а", "у", "ом", "е", "ы", "ов", "ам", "ами", "ах"];
        (string Written, string[] Forms)[] nouns =
        [
            ("вайб-кодинг", ["вайб кодинг", "вайбкодинг"]),
            ("пул-реквест", ["пул реквест", "пулреквест", "пулл реквест", "пулл-реквест", "пуллреквест"]),
            ("матчмейкинг", ["матч мейкинг", "матч-мейкинг", "матч мэйкинг", "матчмэйкинг"]),
            ("скриншот", ["скрин шот", "скрин-шот"]),
            ("чекпоинт", ["чек поинт", "чек-поинт", "чек пойнт", "чекпойнт"]),
            ("саундтрек", ["саунд трек", "саунд-трек"]),
            ("спидран", ["спид ран", "спид-ран"]),
            ("хедшот", ["хед шот", "хэдшот", "хэд шот", "хед-шот"]),
            ("геймпад", ["гейм пад", "гейм-пад"]),
            ("фреймтайм", ["фрейм тайм", "фрейм-тайм"]),
            ("чат-бот", ["чат бот", "чатбот"]),
            ("фронтенд", ["фронт энд", "фронтэнд", "фронт-энд"]),
            ("бэкенд", ["бэк энд", "бек энд", "бэк-энд", "бэкэнд"]),
            ("фидбэк", ["фид бэк", "фидбек"]),
            ("плейлист", ["плей лист", "плей-лист"]),
            ("войс-чат", ["войс чат"]),
            ("фулстек", ["фулл стек", "фул стек", "фуллстек"]),
            ("фича-флаг", ["фича флаг", "фичефлаг"]),
            ("баг-репорт", ["баг репорт", "багрепорт"])
        ];
        foreach (var (written, forms) in nouns)
        foreach (var form in forms)
        foreach (var suffix in nounCases)
            yield return new(form + suffix, written + suffix, MatchCase: true);

        foreach (var stem in new[] { "кросс", "гейм" })
        foreach (var ending in new[] { "й", "я", "ю", "ем", "е", "и", "ев", "ям", "ями", "ях" })
        {
            yield return new(stem + " пле" + ending, stem + "пле" + ending, MatchCase: true);
            yield return new(stem + "-пле" + ending, stem + "пле" + ending, MatchCase: true);
            yield return new(stem + " плэ" + ending, stem + "пле" + ending, MatchCase: true);
        }

        foreach (var suffix in new[] { "ка", "ку", "ком", "ке", "ки", "ков", "кам", "ками", "ках" })
        {
            yield return new("видео звон" + suffix, "видеозвон" + suffix, MatchCase: true);
            yield return new("видео-звон" + suffix, "видеозвон" + suffix, MatchCase: true);
        }
        yield return new("видео звонок", "видеозвонок", MatchCase: true);
        yield return new("код ревью", "код-ревью", MatchCase: true);
        yield return new("кодревью", "код-ревью", MatchCase: true);
        yield return new("видео-звонок", "видеозвонок", MatchCase: true);
        yield return new("вайбкодинго", "вайб-кодинга", MatchCase: true);
        yield return new("вайб кодинго", "вайб-кодинга", MatchCase: true);
        yield return new("матч, мейкинг-кроссплей", "матчмейкинг, кроссплей", MatchCase: true);
        yield return new("пинк", "пинг", MatchCase: true);
        yield return new("кросс платформенный", "кроссплатформенный", MatchCase: true);
        yield return new("он лайн", "онлайн", MatchCase: true);
        yield return new("оф флайн", "офлайн", MatchCase: true);
        yield return new("оффлайн", "офлайн", MatchCase: true);
        yield return new("видео сообщение", "видеосообщение", MatchCase: true);
        yield return new("аудио сообщение", "аудиосообщение", MatchCase: true);
        yield return new("видео встреча", "видеовстреча", MatchCase: true);
    }

    private static bool IsSafeSharedForm(string written, string form)
    {
        // Some legacy entries include observed acoustic errors that also read as ordinary prose.
        // For these titles only share their full spoken name, without the short forms or guesses.
        if (written is "Path of Exile" or "Path of Exile 2")
            return form.StartsWith("path of exile", StringComparison.Ordinal) ||
                   form.StartsWith("пас оф экзайл", StringComparison.Ordinal) || form == "пасофэкзайл";
        return !AmbiguousForms.Contains(form);
    }
}
