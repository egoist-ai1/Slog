using System.Text.Json;
using System.Windows.Automation;
using Egoist.Voice.Services;

// Явный дополнительный режим для службы Windows Sandbox без интерактивного входа.
// Идентификатор и диапазоны предоставляет WPF в другом процессе. Вся запись текста
// идёт через штатный SendInput, включая подпись ввода и проверки перед отправкой.
internal sealed class Peer(nint hwnd, uint pid, Func<string, string> query)
{
    private readonly FieldProbeLimiter limits = new();

    private DictationField Inspect()
    {
        if (NativeMethods.GetForegroundWindow() != hwnd || NativeLiveEditTarget.FocusForWindow(hwnd) != hwnd)
            return default;
        var reply = query("peer-id");
        return reply.StartsWith('[') && JsonSerializer.Deserialize<int[]>(reply) is { Length: > 0 } id
            ? new DictationField(FieldAccess.Writable, hwnd, id)
            {
                ControlTypeId = ControlType.Edit.Id, ProviderProcess = pid,
                FocusSampleTick = unchecked((uint)Environment.TickCount)
            }
            : default;
    }

    internal async Task<DictationField> InspectAsync(nint window, nint focus, CancellationToken token,
        FieldProbeStage stage, FieldFocusWatch? recording = null)
    {
        if (window != hwnd || focus != hwnd) return default;
        var field = await limits.RunAsync(pid, Inspect, token, stage,
            recording is null ? null : recording.ConfirmInitialAsync, recording);
        recording?.TrackReturns(field, () => InspectAsync(window, focus, token, FieldProbeStage.Return));
        return field;
    }

    internal LiveFieldProbe Open(nint window, DictationField field, Func<bool> unchanged,
        HotkeyModifiers modifiers, CancellationToken token)
    {
        var target = new Target(hwnd, () => unchanged() && field.IsSameField(Inspect()), query, modifiers);
        return window == hwnd && !token.IsCancellationRequested && target.Read() is { Valid: true } state
            ? new(new LiveEditSession(target, state), false) : default;
    }

    private sealed class Target(nint hwnd, Func<bool> current, Func<string, string> query,
        HotkeyModifiers modifiers) : ILiveEditTarget
    {
        private LiveEditState? Request(string command)
        {
            if (!current()) return null;
            var reply = query(command);
            if (reply.StartsWith('{')) return JsonSerializer.Deserialize<LiveEditState>(reply);
            Console.WriteLine($"WPF provider failure={reply}");
            return null;
        }

        public LiveEditState? Read() => Request("peer-read");

        public bool Select(LiveEditState expected, int start, int end, CancellationToken token)
        {
            if (token.IsCancellationRequested || Read() != expected) return false;
            return (expected.Start == start && expected.End == end) ||
                Request($"peer-select {start} {end}") == (expected with { Start = start, End = end });
        }

        public bool Replace(LiveEditState expected, int start, int end, string text, CancellationToken token,
            Func<bool> begin, bool restoring = false)
        {
            Program.CheckDesktop();
            if (!Select(expected, start, end, token) ||
                !TextInsertionService.TrySendLiveText(text, hwnd, token, () => current() && begin(), modifiers))
                return false;
            var caret = start + text.Length;
            var next = new LiveEditState(expected.Text[..start] + text + expected.Text[end..], caret, caret);
            for (var attempt = 0; attempt < 6 && !token.IsCancellationRequested; attempt++)
            {
                if (Read() == next) return true;
                Thread.Sleep(10);
            }
            return false;
        }
    }
}
