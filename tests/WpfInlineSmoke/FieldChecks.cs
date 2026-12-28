using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Automation;
using System.Windows.Media;
using Egoist.Voice;
using Egoist.Voice.Core;
using Egoist.Voice.Services;
using Wpf = System.Windows;

internal sealed partial class FieldChecks(MousePushToTalkService mouse)
{
    private static readonly bool PeerMode = File.Exists(@"C:\DevLabIn\peer.flag");
    private static readonly bool LegacyPreview = File.Exists(@"C:\DevLabIn\legacy.flag");
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static FieldInfo Field(string name) => typeof(MainWindow).GetField(name, Private)!;
    private int passed;

    internal async Task<int> RunAsync()
    {
        // Главный хук установит сам MainWindow.
        mouse.Dispose();
        var root = Path.Combine(Path.GetTempPath(), "slog-test");
        Environment.SetEnvironmentVariable("EGOIST_VOICE_DATA_ROOT", root);
        Environment.SetEnvironmentVariable("EGOIST_VOICE_MODELS_ROOT", Path.Combine(root, "Models"));
        Environment.SetEnvironmentVariable("EGOISTVOICE_LOG_DIRECTORY", Path.Combine(root, "Logs"));
        var app = new Wpf.Application { ShutdownMode = Wpf.ShutdownMode.OnExplicitShutdown };
        app.Resources["UiFont"] = new Wpf.Media.FontFamily("Segoe UI");
        Console.WriteLine($"Voice={typeof(MainWindow).Assembly.GetName().Version} peer={PeerMode} legacyPreview={LegacyPreview}");
        await CheckEditorAsync(false);
        if (!PeerMode) await CheckEditorAsync(true);
        var requested = PeerMode ? 4 : 9;
        Console.WriteLine($"summary peer={PeerMode} passed={passed} requested={requested}");
        if (passed != requested) return 1;
        File.WriteAllText(@"C:\DevLabOut\passed.txt", $"peer={PeerMode} passed={passed}");
        return 0;
    }

    private async Task CheckEditorAsync(bool local)
    {
        var channel = "slog-wpf-" + Guid.NewGuid().ToString("N");
        using var pipe = new NamedPipeServerStream(channel, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var child = local ? null : Program.Launch(Environment.ProcessPath!, "--editor", channel);
        Thread? sta = null;
        if (local)
        {
            sta = new Thread(() => RunEditor(channel)) { IsBackground = true };
            sta.SetApartmentState(ApartmentState.STA);
            sta.Start();
        }
        await pipe.WaitForConnectionAsync().WaitAsync(TimeSpan.FromSeconds(15));
        using var reader = new StreamReader(pipe);
        using var writer = new StreamWriter(pipe) { AutoFlush = true };
        var ready = (await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)))!.Split('|');
        var handle = (nint)long.Parse(ready[0]);
        var point = new System.Drawing.Point(int.Parse(ready[1]), int.Parse(ready[2]));
        if (GameForegroundPolicy.GetWindowThreadProcessId(handle, out var pid) == 0 ||
            pid != (child?.Id ?? Environment.ProcessId)) throw new InvalidOperationException("Unverified test editor.");
        NativeMethods.SetForegroundWindow(handle);
        await Task.Delay(240);
        string Query(string command)
        {
            lock (pipe)
            {
                writer.WriteLine(command);
                return reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult()!;
            }
        }
        try
        {
            Console.WriteLine($"local={local} hwnd={handle} pid={pid}");
            var settings = new DictationSettingsService();
            settings.Save(DictationSettings.Default with
            {
                IsCapturePaused = false, SaveRecentRecordings = false, SoundFeedback = false, Autostart = false,
                PreserveSpokenWords = true, InlineDictation = true, TranslateToEnglish = false, RememberClickedField = true
            });
            new ActivationSettingsService().Save(new(ActivationBinding.Mouse4));
            using var theme = new AppThemeService();
            using var speech = new Speech();
            using var window = new MainWindow(speech, speech,
                new DictationDeliveryService(new ClipboardService(), new TextInsertionService()), speech, settings,
                new RecentRecordingHistoryService(Path.Combine(VoiceRuntimeProfile.DataRoot, "History")), theme);
            try
            {
                Field("_livePreview").SetValue(window, speech.Preview());
                window.OpenInlineField = InlineDictation.Open;
                if (PeerMode)
                {
                    var peer = new Peer(handle, pid, Query);
                    var hooks = (MainWindowInteractionHooks)Field("_interactionHooks").GetValue(window)!;
                    Field("_interactionHooks").SetValue(window, hooks with { InspectField = peer.InspectAsync });
                    window.OpenInlineField = peer.Open;
                }
                theme.ApplyDiagnostic(EffectiveAppTheme.Dark, reducedMotion: false);
                window.InitializeHotkey();
                if (window.CurrentMouseButtons != MouseActivationButtons.Mouse4) throw new InvalidOperationException("No Mouse 4.");
                await window.RefreshCaptureDevicesAsync();
                foreach (var test in new[] { "empty", "selection", "cancel", "interrupt", "remembered" })
                {
                    if (test == "remembered" && (PeerMode || local)) continue;
                    if (await CheckTakeAsync(window, speech, handle, point, Query, test)) passed++;
                }
            }
            finally { await window.ShutdownAsync(); window.Close(); }
        }
        finally
        {
            writer.WriteLine("exit");
            if (child is not null) await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8));
            if (sta is not null && !sta.Join(8000)) throw new TimeoutException("Editor STA.");
        }
    }

    private static async Task<bool> CheckTakeAsync(MainWindow window, Speech speech, nint hwnd,
        System.Drawing.Point point, Func<string, string> query, string test)
    {
        var selected = test is "selection" or "cancel";
        bool Foreground() => NativeMethods.GetForegroundWindow() == hwnd && NativeLiveEditTarget.FocusForWindow(hwnd) == hwnd;
        Status State() => JsonSerializer.Deserialize<Status>(query("status"))!;
        bool Focused(Status s) => Foreground() && s is { Focused: true, Lost: 0, Deactivated: 0, Clicks: 1, Other: 0 };
        bool Matches(Status s, string text) => s.Length == 0 &&
            s.Text == (selected ? Prefix + text + Suffix : text) &&
            s.Start == text.Length + (selected ? Prefix.Length : 0);
        var finals = speech.Finals;
        speech.Available = 0;
        query("reset");
        Program.CheckDesktop();
        if (NativeMethods.GetForegroundWindow() != hwnd || !SetCursorPos(point.X, point.Y))
            throw new InvalidOperationException("Missing test window.");
        Program.SendMouse(2, 0);
        Program.SendMouse(4, 0);
        if (!await WaitAsync(() => Focused(State()))) throw new InvalidOperationException("No focus after click.");
        if (test == "remembered")
        {
            // Хук отбрасывает программную левую кнопку для FieldClicked.
            // Передаём те же координаты, оставляем поиск редактора самому окну.
            var click = typeof(MainWindow).GetMethod("OnFieldClicked", Private)!;
            click.Invoke(window, click.GetParameters().Length switch
            {
                4 => [point.X, point.Y, hwnd, System.Diagnostics.Stopwatch.GetTimestamp()],
                3 => [point.X, point.Y, hwnd],
                _ => [point.X, point.Y]
            });
            if (Field("_clickProbe").GetValue(window) is Task probe) await probe;
        }
        if (selected) query("select");
        await Task.Delay(220);
        if (test == "empty") await ProbeAsync(hwnd, point);
        var ok = true;
        var activated = 0;
        var sizes = 0;
        var frames = 0;
        var draftFrames = 0;
        void Rendered(object? sender, EventArgs args)
        {
            if (!window.IsVisible) return;
            frames++;
            if (ShowsDraft(window)) draftFrames++;
        }
        void Activated(object? sender, EventArgs args) => activated++;
        void Sized(object sender, Wpf.SizeChangedEventArgs args) => sizes++;
        var capsule = (Wpf.FrameworkElement)window.FindName("CapsuleBody");
        window.Activated += Activated;
        capsule.SizeChanged += Sized;
        CompositionTarget.Rendering += Rendered;
        Program.SendMouse(0x80, 1);
        try
        {
            if (!await WaitAsync(() => window.IsRecording && window.IsVisible &&
                    window.CurrentVisualKind == CapsuleVisualStateKind.Listening))
                throw new InvalidOperationException("Mouse 4 did not start the visible capsule.");
            var take = (TakeContext)Field("_latestTake").GetValue(window)!;
            var initial = await take.InitialFieldCheck!;
            Console.WriteLine($"{test} access={initial.Access} idLen={initial.RuntimeId?.Length} pinned={take.Clicked is not null} foreground={Foreground()}");
            ok &= initial is { Access: FieldAccess.Writable, RuntimeId.Length: > 0 } &&
                (take.Clicked is { Usable: true }) == (test == "remembered");
            for (var step = 0; step < Speech.Drafts.Length; step++)
            {
                var draft = Speech.Drafts[step];
                speech.Available = step + 1;
                await Task.Delay(240);
                if (ok) await WaitAsync(() => Matches(State(), draft));
                var s = State();
                var written = Matches(s, draft);
                var visible = ShowsDraft(window);
                ok &= written && visible == LegacyPreview && window.IsVisible && Focused(s) &&
                    window.IsRecording && take.Inline is not null;
                Console.WriteLine($"{test} step={step+1} written={written} capsuleDraft={visible} width={capsule.ActualWidth:F0} " +
                    $"length={s.Text.Length} caret={s.Start}/{s.Length} focus={Focused(s)} changes={s.Changes} " +
                    $"action={take.InputWatch?.FirstAction} focusVersion={take.RecordingFocus?.FocusVersion} " +
                    $"origin={take.OriginUninterrupted} worker={take.Inline?.Worker.Status} noSession={take.Inline?.NoSession}");
                if (test == "interrupt" && step == 0)
                {
                    // Управляемое прерывание после первого слова, без перехода в другое окно.
                    window.Hide();
                    await Task.Delay(120);
                    ok &= !window.IsVisible && Focused(State());
                    window.Show();
                    Console.WriteLine($"interrupt resumed={window.IsVisible} live={Field("_liveTake").GetValue(window) is not null}");
                }
            }
            if (test == "cancel")
            {
                Escape();
                ok &= await WaitAsync(() => window.ActiveTakeCount == 0 && !window.IsRecording);
            }
        }
        finally
        {
            Program.SendMouse(0x100, 1);
            await Task.Delay(120);
            ok &= await WaitAsync(() => window.ActiveTakeCount == 0 && !window.IsProcessing, 6000);
            window.Activated -= Activated;
            capsule.SizeChanged -= Sized;
            CompositionTarget.Rendering -= Rendered;
        }
        var end = State();
        var exact = test == "cancel"
            ? speech.Finals == finals && end.Text == Original && end.Start == Prefix.Length && end.Length == Selected.Length
            : speech.Finals == finals + 1 && Matches(end, Speech.Final) && window.CurrentVisualKind == CapsuleVisualStateKind.Success;
        ok &= exact && Focused(end) && end.Changes > 0 && activated == 0 && frames > 1 &&
            (draftFrames > 0) == LegacyPreview;
        Console.WriteLine($"{test} exact={exact} state={window.CurrentVisualKind} lost={end.Lost} deactivated={end.Deactivated} " +
            $"activated={activated} sizeChanges={sizes} frames={frames} draftFrames={draftFrames} focus={Focused(end)} pass={ok}");
        return ok;
    }

    private static bool ShowsDraft(Wpf.DependencyObject node)
    {
        if (node is System.Windows.Controls.TextBlock { IsVisible: true } block &&
            block.Text.Contains(Speech.Drafts[0], StringComparison.Ordinal)) return true;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            if (ShowsDraft(VisualTreeHelper.GetChild(node, i))) return true;
        return false;
    }

    private static async Task<bool> WaitAsync(Func<bool> ready, int timeout = 2300)
    {
        var start = Stopwatch.GetTimestamp();
        while (!ready())
        {
            if (Stopwatch.GetElapsedTime(start).TotalMilliseconds > timeout) return false;
            await Task.Delay(24);
        }
        return true;
    }

    private static void Escape()
    {
        Program.CheckDesktop();
        TextInsertionService.Input down = new() { Type = 1, Union = new() { Keyboard = new() { VirtualKey = 0x1b } } };
        var up = down;
        up.Union.Keyboard.Flags = 2;
        if (SendInput(2, [down, up], TextInsertionService.NativeInputSize) != 2)
            throw new InvalidOperationException("Cannot send Escape.");
    }

    [DllImport("user32.dll")]
    private static extern uint SendInput(uint count, TextInsertionService.Input[] inputs, int size);

    private static async Task ProbeAsync(nint handle, System.Drawing.Point point)
    {
        await Task.Run(() =>
        {
            foreach (var method in new[] { "focus", "point", "window" })
            {
                try
                {
                    var el = method switch
                    {
                        "focus" => AutomationElement.FocusedElement,
                        "point" => AutomationElement.FromPoint(new Wpf.Point(point.X, point.Y)),
                        _ => AutomationElement.FromHandle(handle)
                    };
                    Console.Write($"{method}: exists={el is not null} ");
                    if (el is null) continue;
                    Console.Write($"type={el.Current.ControlType.Id} focused={el.Current.HasKeyboardFocus} ");
                    Console.Write($"pattern={el.TryGetCurrentPattern(TextPattern.Pattern, out var pattern)} ");
                    if (pattern is TextPattern text) Console.Write($"ranges={text.GetSelection().Length} ");
                    Console.WriteLine($"idLen={el.GetRuntimeId()?.Length}");
                }
                catch (Exception ex) { Console.WriteLine($"error={ex.GetType().Name} 0x{ex.HResult:X8}"); }
            }
        });
        var inspect = await MainWindow.InspectFieldAsync(handle, handle, default);
        Console.WriteLine($"inspection={inspect.Access} timedOut={inspect.ProbeTimedOut} idLen={inspect.RuntimeId?.Length}");
    }

    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);
}
