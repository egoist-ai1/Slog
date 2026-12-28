using System.Windows.Automation;

namespace Egoist.Voice.Services;

// При первом запросе Chromium строит дерево UIA и посылает событие фокуса.
// Готовим провайдер до нажатия. Элемент и его содержимое не сохраняем.
internal static class ChromiumFieldWarmup
{
    private static long _generation;
    private static int _active;

    internal static void OnForeground(nint window, uint pid, ForegroundApplication app, bool leavingGame)
    {
        var generation = Interlocked.Increment(ref _generation);
        if (app.IsGame) return;
        var yandex = IsYandexBrowser(app.ProcessName, app.ExecutablePath);
        if (yandex || IsChromiumHost(app.ProcessName))
            _ = PrepareAsync(leavingGame, () => Prepare(window, pid, generation, yandex));
    }

    internal static async Task PrepareAsync(bool leavingGame, Func<bool> prepare)
    {
        // Быстрый Alt+Tab оставляет только последнее окно. Один зависший провайдер
        // не должен остановить подготовку остальных или создать очередь запросов.
        // После игры запускаем немедленно, но никогда на потоке мыши или WPF.
        bool retry;
        if (leavingGame)
            retry = await Task.Run(prepare).ConfigureAwait(false);
        else
        {
            await Task.Delay(16).ConfigureAwait(false);
            retry = prepare();
        }
        // При возврате из игры Яндекс иногда сначала отдаёт оболочку страницы.
        // Повторяется только прогрев, с новой проверкой окна и без ожидания в диктовке.
        if (retry)
        {
            await Task.Delay(64).ConfigureAwait(false);
            prepare();
        }
    }

    private static bool Prepare(nint window, uint pid, long generation, bool yandex)
    {
        if (generation != Volatile.Read(ref _generation)) return false;
        var active = Interlocked.Increment(ref _active);
        try
        {
            if (active > 2 || NativeMethods.GetForegroundWindow() != window ||
                GameForegroundPolicy.GetWindowThreadProcessId(window, out var current) == 0 || current != pid)
                return false;
            var request = new CacheRequest { AutomationElementMode = AutomationElementMode.None };
            if (yandex)
            {
                request.Add(AutomationElement.ProcessIdProperty);
                request.Add(AutomationElement.IsPasswordProperty);
                request.Add(AutomationElement.ControlTypeProperty);
            }
            using var cache = request.Activate();
            var element = AutomationElement.FocusedElement;
            if (!yandex || generation != Volatile.Read(ref _generation)) return false;
            if (element is null) return true;
            return NeedsSecondProbe(pid, element.Cached.ProcessId, element.Cached.ControlType,
                element.GetCachedPropertyValue(AutomationElement.IsPasswordProperty, true) is true,
                element.GetCachedPropertyValue(AutomationElement.RuntimeIdProperty, true) is int[] { Length: > 0 });
        }
        catch (Exception)
        {
            // Подготовка необязательна. При нажатии будет независимая проверка.
            return false;
        }
        finally { Interlocked.Decrement(ref _active); }
    }

    internal static bool NeedsSecondProbe(uint pid, int reported, ControlType? type, bool password, bool hasId) =>
        !password && (reported == 0 || reported == pid) && (!hasId || type != ControlType.Edit);

    // browser.exe не уникален. Используем уже известный путь без нового обращения к процессу.
    internal static bool IsYandexBrowser(string name, string? path) =>
        name.Equals("browser", StringComparison.OrdinalIgnoreCase) && path is not null &&
        (path.EndsWith(@"\YandexBrowser\Application\browser.exe", StringComparison.OrdinalIgnoreCase) ||
         path.EndsWith(@"\YandexBrowserPersonal\Application\browser.exe", StringComparison.OrdinalIgnoreCase) ||
         path.EndsWith(@"\YandexBrowserBeta\Application\browser.exe", StringComparison.OrdinalIgnoreCase));

    private static readonly HashSet<string> Hosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "msedge", "chrome", "brave", "vivaldi", "opera",
        "Codex", "ChatGPT", "Claude", "Code", "Cursor", "Windsurf",
        "Discord", "Slack", "Obsidian"
    };

    internal static bool IsChromiumHost(string process) => Hosts.Contains(process);
}
