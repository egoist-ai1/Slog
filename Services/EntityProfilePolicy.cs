using System.IO;
using Egoist.Voice.Core;

namespace Egoist.Voice.Services;

/// <summary>
/// Selects only the extra entity domains justified by the local target or the current utterance.
/// No window title or transcript leaves the process, and neither is logged.
/// </summary>
internal static class EntityProfilePolicy
{
    private static readonly HashSet<string> TechnologyProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "code", "codex", "cursor", "windsurf", "devenv", "rider64", "idea64",
        "pycharm64", "webstorm64", "clion64", "datagrip64", "androidstudio64",
        "windowsterminal", "openconsole", "conhost", "cmd", "powershell", "pwsh",
        "bash", "wsl", "wt", "claude", "antigravity", "ghostty", "alacritty",
        "wezterm-gui", "wezterm", "tabby", "warp", "postman", "dbeaver", "obsidian"
    };

    private static readonly string[] TechnologyAnchors =
    [
        "антропик", "клод", "chatgpt", "чат джипити", "openai", "опенай", "github",
        "гитхаб", "gitlab", "гитлаб", "docker", "докер", "kubernetes", "кубернетес",
        "python", "пайтон", "javascript", "джаваскрипт", "visual studio", "vs code",
        "api", "эй пи ай", "pull request", "пул реквест", "бэкенд", "backend",
        "кодекс", "codex", "клауд", "cloud code", "курсор", "cursor", "мета",
        "rtx", "ртх", "ссд", "ssd", "райзен", "ryzen", "процессор", "видеокарта",
        "сервер", "деплой", "deploy", "пайплайн", "pipeline", "ci/cd", "devops",
        "девопс", "фронтенд", "frontend", "fullstack", "фулстек",
        "репозиторий", "коммит", "мерж", "терминал", "консоль", "микросервис",
        "база данных", "фреймворк", "библиотека", "компилятор", "эндпоинт",
        "контейнер", "скрипт", "плагин", "нейросеть", "промпт", "рефакторинг",
        "дебаг", "отладка", "бенчмарк", "парсер", "инференс", "квантизация", "логирование"
    ];

    private static readonly string[] GamingAnchors =
    [
        "игра", "игровой", "матч", "геймплей", "playstation", "плейстейшен", "xbox",
        "иксбокс", "minecraft", "майнкрафт", "fortnite", "фортнайт", "counter strike",
        "контр страйк", "dota", "дота", "epic games", "эпик геймс", "unreal engine",
        "анриал энджин", "unity", "юнити", "стим", "steam", "steam deck", "стим дек",
        "кс", "кс2", "cs2", "тарков", "апекс", "варзон", "вар тандер", "ps5", "нинтендо"
    ];

    private static readonly Dictionary<uint, string[]> TechnologyByBigram = BuildBigramIndex(TechnologyAnchors);
    private static readonly Dictionary<uint, string[]> GamingByBigram = BuildBigramIndex(GamingAnchors);

    private static uint MakeBigramKey(char first, char second) =>
        ((uint)char.ToUpperInvariant(first) << 16) | char.ToUpperInvariant(second);

    private static Dictionary<uint, string[]> BuildBigramIndex(string[] phrases)
    {
        // 2-символьный индекс по началу слова: проверяем только кандидатов на границе слова за один проход O(N).
        var buckets = new Dictionary<uint, List<string>>();
        foreach (var phrase in phrases)
        {
            if (phrase.Length < 2) continue;
            var key = MakeBigramKey(phrase[0], phrase[1]);
            if (!buckets.TryGetValue(key, out var list))
                buckets[key] = list = [];
            list.Add(phrase);
        }
        var result = new Dictionary<uint, string[]>(buckets.Count);
        foreach (var (key, list) in buckets)
            result[key] = list.ToArray();
        return result;
    }

    internal static EntityProfile ResolveForWindow(
        nint window,
        string transcript,
        bool technologyRequested) =>
        ResolveForWindow(window, transcript, technologyRequested, out _);

    internal static EntityProfile ResolveForWindow(
        nint window,
        string transcript,
        bool technologyRequested,
        out bool allowStructure)
    {
        var application = ForegroundApplication.Unknown;
        if (window != 0 &&
            GameForegroundPolicy.GetWindowThreadProcessId(window, out var processId) != 0 &&
            processId != 0)
        {
            application = GameForegroundPolicy.Describe(processId);
        }

        allowStructure = AllowStructure(application.ProcessName);
        return Resolve(
            transcript,
            application.ProcessName,
            application.IsGame,
            technologyRequested);
    }

    // Do not synthesize newlines that a terminal can treat as Enter.
    internal static bool AllowStructure(string processName) =>
        PasteTargetPolicy.Resolve(processName).Method == PasteMethod.ControlV;

    internal static EntityProfile Resolve(
        string transcript,
        string? processName,
        bool isGame,
        bool technologyRequested)
    {
        var profile = EntityProfile.General;
        var normalizedProcess = Path.GetFileNameWithoutExtension(processName ?? string.Empty);

        if (technologyRequested ||
            TechnologyProcesses.Contains(normalizedProcess) ||
            ContainsAnyCompletePhrase(transcript, TechnologyByBigram))
        {
            profile |= EntityProfile.Technology;
        }

        if (isGame || ContainsAnyCompletePhrase(transcript, GamingByBigram))
        {
            profile |= EntityProfile.Gaming;
        }

        return profile;
    }

    private static bool ContainsAnyCompletePhrase(string text, Dictionary<uint, string[]> index)
    {
        if (string.IsNullOrEmpty(text) || text.Length < 2)
            return false;

        var span = text.AsSpan();
        for (var i = 0; i <= span.Length - 2; i++)
        {
            if (i > 0 && char.IsLetterOrDigit(span[i - 1]))
                continue;
            if (char.IsWhiteSpace(span[i]))
                continue;

            var key = MakeBigramKey(span[i], span[i + 1]);
            if (!index.TryGetValue(key, out var candidates))
                continue;

            foreach (var phrase in candidates)
            {
                var end = i + phrase.Length;
                if (end <= span.Length &&
                    (end == span.Length || !char.IsLetterOrDigit(span[end])) &&
                    span.Slice(i, phrase.Length).Equals(phrase.AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }
}
