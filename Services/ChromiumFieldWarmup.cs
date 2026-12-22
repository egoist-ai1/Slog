using System.Windows.Automation;

namespace Egoist.Voice.Services;

// При первом запросе Chromium строит дерево UIA и посылает событие фокуса.
// Делаем это до нажатия, не сохраняя элемент и не запрашивая его свойства.
internal static class ChromiumFieldWarmup
{
    private static long _generation;
    private static int _active;

    internal static void OnForeground(nint window, uint pid, string process, bool leavingGame)
    {
        var generation = Interlocked.Increment(ref _generation);
        if (IsChromiumHost(process)) _ = PrepareAsync(window, pid, generation, leavingGame);
    }

    private static async Task PrepareAsync(nint window, uint pid, long generation, bool leavingGame)
    {
        // Быстрый Alt+Tab оставляет только последнее окно. Один зависший провайдер
        // не должен остановить подготовку остальных или создать очередь запросов.
        // После игры запускаем немедленно, но никогда на потоке мыши или WPF.
        if (leavingGame)
            await Task.Run(() => Prepare(window, pid, generation)).ConfigureAwait(false);
        else
        {
            await Task.Delay(16).ConfigureAwait(false);
            Prepare(window, pid, generation);
        }
    }

    private static void Prepare(nint window, uint pid, long generation)
    {
        if (generation != Volatile.Read(ref _generation)) return;
        var active = Interlocked.Increment(ref _active);
        try
        {
            if (active > 2 || NativeMethods.GetForegroundWindow() != window ||
                GameForegroundPolicy.GetWindowThreadProcessId(window, out var current) == 0 || current != pid)
                return;
            using var cache = new CacheRequest { AutomationElementMode = AutomationElementMode.None }.Activate();
            _ = AutomationElement.FocusedElement;
        }
        catch (Exception)
        {
            // Подготовка необязательна. При нажатии будет независимая проверка.
        }
        finally { Interlocked.Decrement(ref _active); }
    }

    private static readonly HashSet<string> Hosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "msedge", "chrome", "brave", "vivaldi", "opera",
        "Codex", "ChatGPT", "Claude", "Code", "Cursor", "Windsurf",
        "Discord", "Slack", "Obsidian"
    };

    internal static bool IsChromiumHost(string process) => Hosts.Contains(process);
}
