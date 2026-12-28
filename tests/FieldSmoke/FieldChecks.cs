using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Windows.Interop;
using System.Windows.Automation.Peers;
using System.Windows.Threading;
using Egoist.Voice;
using Egoist.Voice.Core;
using Egoist.Voice.Services;
using Wpf = System.Windows;
using Controls = System.Windows.Controls;
using Clipboard = System.Windows.Clipboard;

internal sealed partial class FieldChecks(MousePushToTalkService mouse)
{
    private const string Phrase = "Слог 42 — Ёж, тест!";
    private const string Original = "Slog clipboard sentinel 654";
    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;
    private static readonly MethodInfo Inspect = typeof(MainWindow).GetMethod("InspectInitialFieldAsync", BindingFlags.NonPublic | BindingFlags.Static)!;
    private static readonly MethodInfo Deliver = typeof(MainWindow).GetMethod("DeliverTakeAsync", Private)!;
    private static readonly FieldInfo Latest = typeof(MainWindow).GetField("_latestTake", Private)!;
    private readonly DictationDeliveryService delivery = new(new ClipboardService(), new TextInsertionService());
    private readonly bool peerMode = File.Exists(@"C:\DevLabIn\peer.flag");
    private Func<DictationField>? provider;
    private readonly FieldProbeLimiter limits = new();
    private MainWindow window = null!;
    private int passed;
    private int failed;
    private int presses;
    private int releases;
    private int changes;
    private int otherChanges;
    private TaskCompletionSource<PushToTalkEventArgs> pressed = new();
    private TaskCompletionSource<PushToTalkEventArgs> released = new();

    internal async Task<int> RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "slog-field");
        Environment.SetEnvironmentVariable("EGOIST_VOICE_DATA_ROOT", root);
        Environment.SetEnvironmentVariable("EGOISTVOICE_LOG_DIRECTORY", Path.Combine(root, "Logs"));
        var app = new Wpf.Application { ShutdownMode = Wpf.ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new Wpf.ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/Egoist.Voice;component/Themes/Dark.xaml")
        });
        app.Resources["UiFont"] = new Wpf.Media.FontFamily("Segoe UI");
        app.Resources["AppPopupAnimation"] = Controls.Primitives.PopupAnimation.None;
        var settings = new DictationSettingsService(root);
        settings.Save(DictationSettings.Default with
        {
            IsCapturePaused = true, SoundFeedback = false, SaveRecentRecordings = false,
            Autostart = false, RestoreClipboard = true
        });
        if (settings.Load() is not { SaveRecentRecordings: false, Autostart: false, IsCapturePaused: true })
            throw new InvalidOperationException("Unexpected sandbox settings.");
        using var theme = new AppThemeService();
        using var services = new InactiveServices();
        using var history = new RecentRecordingHistoryService(Path.Combine(root, "history"));
        window = new MainWindow(services, services, delivery, services, settings, history, theme,
            new MainWindowInteractionHooks(NativeMethods.GetForegroundWindow, () => { }, () => { }, () => false,
                InspectGuestField));
        mouse.Pressed += (_, e) => { presses++; pressed.TrySetResult(e); };
        mouse.Released += (_, e) => { releases++; released.TrySetResult(e); };
        var browser = File.Exists(@"C:\DevLabIn\edge.flag");
        var online = File.Exists(@"C:\DevLabIn\online.flag");
        try
        {
            try { await AutomationAsync(); }
            catch (Exception ex)
            {
                Console.WriteLine($"WPF failure {ex.GetType().Name} {ex.Message} {ex.StackTrace}");
                failed++;
            }
            await NativeAsync();
            if (browser) await EdgeAsync(online);
        }
        finally
        {
            window.Dispose();
        }
        var requested = 10 + (browser ? 5 : 0) + (browser && online ? 1 : 0);
        Console.WriteLine($"summary passed={passed} failed={failed} requested={requested} mouse4={presses}/{releases}");
        if (failed != 0 || passed != requested ||
            presses != passed || releases != passed) return 1;
        File.WriteAllText(@"C:\DevLabOut\passed.txt", $"passed={passed}");
        return 0;
    }

    private async Task NativeAsync()
    {
        using var form = new Form { Text = "Slog native", Width = 600, Height = 400 };
        var first = new TextBox { Top = 20, Width = 500 };
        var second = new TextBox { Top = 70, Width = 500 };
        var password = new TextBox { Top = 120, Width = 500, UseSystemPasswordChar = true };
        form.Controls.AddRange([first, second, password]);
        form.Show();
        form.Activate();
        first.TextChanged += (_, _) => changes++;
        second.TextChanged += (_, _) => otherChanges++;
        password.TextChanged += (_, _) => otherChanges++;
        foreach (var test in new[] { "native", "native-move", "native-switch", "native-password" })
        {
            first.Clear();
            second.Clear();
            var target = test == "native-password" ? password : first;
            target.Focus();
            await Task.Delay(120);
            await CheckAsync(test, form.Handle, target.Handle, false, () => first.Text, () => second.Text,
                () => RequireFocus(second), () => RequireFocus(first), null);
        }
        form.Close();
        static void RequireFocus(TextBox input)
        {
            if (!input.Focus() || !input.Focused) throw new InvalidOperationException("Native focus did not move");
        }
    }

    private async Task AutomationAsync()
    {
        var channel = "slog-field-" + Guid.NewGuid().ToString("N");
        using var server = new NamedPipeServerStream(channel, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var proc = Program.Launch(Environment.ProcessPath!, "--editor", channel);
        Console.WriteLine("Starting isolated WPF editor");
        await server.WaitForConnectionAsync().WaitAsync(TimeSpan.FromSeconds(25));
        using var reader = new StreamReader(server);
        using var writer = new StreamWriter(server) { AutoFlush = true };
        var handle = (nint)long.Parse((await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(25)))!);
        Console.WriteLine("WPF ready");
        if (GameForegroundPolicy.GetWindowThreadProcessId(handle, out var owner) == 0 || owner != proc.Id)
            throw new InvalidOperationException("Not the WPF test window");
        Console.WriteLine($"WPF activation={NativeMethods.SetForegroundWindow(handle)}");
        string Send(string command)
        {
            writer.WriteLine(command);
            return reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(8)).GetAwaiter().GetResult()!;
        }
        string CheckFirst()
        {
            var parts = Send("status").Split(',');
            changes = int.Parse(parts[0]);
            otherChanges = int.Parse(parts[1]);
            return parts[2] == "yes" ? Phrase : parts[2] == "empty" ? "" : "Mismatch";
        }
        try
        {
            if (peerMode)
            {
                Console.WriteLine("WPF inspection=direct-AutomationPeer focus-events=GotKeyboardFocus-to-WinEvent");
                provider = () =>
                {
                    var answer = Send("inspect");
                    if (answer.StartsWith("error-")) { Console.WriteLine(answer); return default; }
                    if (answer == "password") return new(FieldAccess.Sensitive);
                    if (answer == "unknown") return default;
                    return new DictationField(FieldAccess.Writable, handle, answer.Split(',').Select(int.Parse).ToArray())
                    {
                        ControlTypeId = System.Windows.Automation.ControlType.Edit.Id, ProviderProcess = owner
                    };
                };
            }
            foreach (var test in new[] { "uia", "uia-move", "uia-switch", "uia-password", "uia-reset", "uia-overlay" })
            {
                Send(test);
                await Task.Delay(200);
                await CheckAsync(peerMode ? test.Replace("uia", "peer") : test, handle, handle, true, CheckFirst, () => otherChanges == 0 ? "" : "unexpected",
                    () => RequireFocus("second"), () => RequireFocus("first"), async () =>
                    {
                        Send("show");
                        await Task.Delay(320);
                        Send("return");
                    });
            }
            void RequireFocus(string field)
            {
                if (Send(field) != "ok") throw new InvalidOperationException("WPF focus did not move");
            }
        }
        finally
        {
            provider = null;
            if (!proc.HasExited) Send("exit");
            await proc.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8));
        }
    }

    // Session zero can expose the focus but fail to start the UIA COM server (0x8000401A).
    // The explicit provider test exercises the remaining production path with the guest's
    // actual focused element. Never substitute this path in the normal UIA run or the app.
    private async Task<DictationField> InspectGuestField(nint target, nint focus, CancellationToken token,
        FieldProbeStage stage, FieldFocusWatch? recording = null)
    {
        if (provider is not { } query)
            return await MainWindow.InspectFieldAsync(target, focus, token, stage, recording);
        GameForegroundPolicy.GetWindowThreadProcessId(target, out var pid);
        bool Matches() => NativeMethods.GetForegroundWindow() == target &&
            NativeLiveEditTarget.FocusForWindow(target) == focus;
        var result = await limits.RunAsync(pid, () =>
        {
            if (!Matches()) return default;
            var field = query();
            if (!Matches() || field.Focus != focus && field.Access != FieldAccess.Sensitive) return default;
            return field with { FocusSampleTick = unchecked((uint)Environment.TickCount) };
        }, token, stage, recording is null ? null : recording.ConfirmInitialAsync, recording);
        recording?.TrackReturns(result, () => InspectGuestField(target, focus, token, FieldProbeStage.Return));
        return result;
    }

    private static string InspectEditor(Controls.TextBox editor)
    {
        try
        {
            var peer = UIElementAutomationPeer.CreatePeerForElement(editor);
            if (peer is not TextBoxAutomationPeer || !peer.HasKeyboardFocus() || peer.IsPassword() ||
                !peer.IsEnabled() || editor.IsReadOnly) return "unknown";
            var runtimeId = typeof(AutomationPeer).GetMethod("GetRuntimeId", Private | BindingFlags.Public)!;
            return string.Join(",", (int[])runtimeId.Invoke(peer, null)!);
        }
        catch (Exception ex) { return "error-" + ex.GetBaseException().GetType().Name; }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern void NotifyWinEvent(uint eventId, nint window, int objectId, int childId);

    internal static int RunEditor(string channel)
    {
        using var client = new NamedPipeClientStream(".", channel, PipeDirection.InOut);
        client.Connect(10000);
        using var reader = new StreamReader(client);
        using var writer = new StreamWriter(client) { AutoFlush = true };
        var app = new Wpf.Application { ShutdownMode = Wpf.ShutdownMode.OnExplicitShutdown };
        var changes = 0;
        var otherChanges = 0;
        var first = new Controls.TextBox { Height = 36 };
        var second = new Controls.TextBox { Height = 36 };
        var password = new Controls.PasswordBox { Height = 36 };
        var panel = new Controls.StackPanel();
        panel.Children.Add(first);
        panel.Children.Add(second);
        panel.Children.Add(password);
        var editor = new Wpf.Window { Title = "Slog UIA", Content = panel, Width = 600, Height = 400 };
        var overlay = new Wpf.Window { Title = "Slog overlay", Width = 250, Height = 180 };
        editor.Show();
        var handle = new WindowInteropHelper(editor).Handle;
        if (File.Exists(@"C:\DevLabIn\peer.flag"))
        {
            // In the service session WPF may not bridge focus changes to MSAA.
            // Publish only real keyboard focus transitions in the test editor.
            first.GotKeyboardFocus += (_, _) => NotifyWinEvent(0x8005, handle, -4, 1);
            second.GotKeyboardFocus += (_, _) => NotifyWinEvent(0x8005, handle, -4, 2);
        }
        first.TextChanged += (_, _) => changes++;
        second.TextChanged += (_, _) => otherChanges++;
        password.PasswordChanged += (_, _) => otherChanges++;
        writer.WriteLine(handle);
        _ = Task.Run(() =>
        {
            try
            {
            while (reader.ReadLine() is { } command)
            {
                var reply = app.Dispatcher.Invoke(() =>
                {
                    switch (command)
                    {
                        case "inspect":
                            if (password.IsKeyboardFocused) return "password";
                            if (first.IsKeyboardFocused) return InspectEditor(first);
                            if (second.IsKeyboardFocused) return InspectEditor(second);
                            return "unknown";
                        case "status":
                            return $"{changes},{otherChanges}," + (first.Text == Phrase ? "yes" : first.Text.Length == 0 ? "empty" : "bad");
                        case "second": return second.Focus() && second.IsKeyboardFocused ? "ok" : "failed";
                        case "first": return first.Focus() && first.IsKeyboardFocused ? "ok" : "failed";
                        case "show": overlay.Show(); overlay.Activate(); break;
                        case "return": editor.Activate(); first.Focus(); overlay.Hide(); break;
                        case "exit": break;
                        default:
                            first.Clear(); second.Clear(); password.Clear(); editor.Activate();
                            if (command == "uia-password") password.Focus();
                            else first.Focus();
                            changes = otherChanges = 0;
                            break;
                    }
                    return "ok";
                });
                writer.WriteLine(reply);
                if (command == "exit") break;
            }
            }
            catch (IOException) { }
            app.Dispatcher.InvokeAsync(() => app.Shutdown());
        });
        return app.Run();
    }

    private async Task CheckAsync(string test, nint handle, nint focus, bool uia, Func<string> first, Func<string> second,
        Action switchField, Action returnField, Func<Task>? overlay)
    {
        changes = otherChanges = 0;
        pressed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var expectedCount = test.EndsWith("switch") || test.EndsWith("password") ? 0 : 1;
        var password = test.EndsWith("password");
        Program.CheckDesktop();
        if (NativeMethods.GetForegroundWindow() != handle || NativeLiveEditTarget.FocusForWindow(handle) != focus)
            throw new InvalidOperationException($"Wrong foreground before {test}, windowMatch={NativeMethods.GetForegroundWindow() == handle}, focusMatch={NativeLiveEditTarget.FocusForWindow(handle) == focus}");
        Clipboard.SetText(Original);
        var sequence = ClipboardService.GetClipboardSequenceNumber();
        using var button = new MouseHold();
        var down = await pressed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var target = down.Target!.Value;
        var take = new TakeContext(presses, down.PressTimestamp, target.Window, CancellationToken.None);
        try
        {
            Latest.SetValue(window, take);
            take.InitialFieldCheck = (Task<DictationField>)Inspect.Invoke(null,
                [take, (FieldInspector)InspectGuestField, target])!;
            var initial = await take.InitialFieldCheck;
            if (uia && !peerMode && initial.Access == FieldAccess.Unknown)
            {
                await Task.Run(() =>
                {
                    try
                    {
                        var check = MainWindow.InspectAutomationField(
                            () => System.Windows.Automation.AutomationElement.FocusedElement, focus, PasteMethod.ControlV, true);
                        Console.WriteLine($"probe={check.Access} pid={check.ProviderProcess} idlen={check.RuntimeId?.Length}");
                        using var request = new System.Windows.Automation.CacheRequest().Activate();
                        var el = System.Windows.Automation.AutomationElement.FocusedElement;
                        var cached = el?.GetCachedPropertyValue(System.Windows.Automation.AutomationElement.RuntimeIdProperty, true);
                        Console.WriteLine($"cache={cached?.GetType().Name} length={(cached as int[])?.Length} pid={el?.Current.ProcessId} class={el?.Current.ClassName} type={el?.Current.ControlType.Id}");
                        var root = System.Windows.Automation.AutomationElement.FromHandle(handle);
                        var find = new System.Windows.Automation.PropertyCondition(System.Windows.Automation.AutomationElement.HasKeyboardFocusProperty, true);
                        var local = MainWindow.InspectAutomationField(() => root.FindFirst(System.Windows.Automation.TreeScope.Descendants, find), focus, PasteMethod.ControlV, true);
                        Console.WriteLine($"focused-descendant={local.Access} pid={local.ProviderProcess} idlen={local.RuntimeId?.Length}");
                    }
                    catch(Exception e) { Console.WriteLine($"probe exception={e.GetType().Name} 0x{e.HResult:X8}"); }
                });
            }
            Console.WriteLine($"{test} origin={initial.Access} id={initial.RuntimeId != null} watch={take.RecordingFocus?.Available} pointer={take.QueueFocus?.Available}");
            await Task.Delay(230);
            button.Dispose();
            var up = await released.Task.WaitAsync(TimeSpan.FromSeconds(2));
            take.Release(up.ReleaseTimestamp);
            if (test.EndsWith("move"))
            {
                Program.SendMouse(1, 0);
                await Task.Delay(80);
            }
            if (test.EndsWith("switch") || test.EndsWith("reset"))
            {
                switchField();
                await Task.Delay(35);
                if (test.EndsWith("reset")) returnField();
                await Task.Delay(35);
            }
            var movement = take.QueueFocus?.IsMovement(NativeMethods.LastInputTick()) == true;
            var pendingOverlay = test.EndsWith("overlay") ? overlay!() : Task.CompletedTask;
            if (test.EndsWith("overlay")) await Task.Delay(33);
            Program.CheckDesktop();
            var timer = System.Diagnostics.Stopwatch.StartNew();
            var result = await (Task<DictationDeliveryResult>)Deliver.Invoke(window, [take, Phrase, take.Token])!;
            timer.Stop();
            await pendingOverlay;
            await Task.Delay(550);
            var restored = Clipboard.GetText() == Original && !Clipboard.ContainsData(ClipboardService.SessionFormat);
            var unchanged = ClipboardService.GetClipboardSequenceNumber() == sequence;
            var fallback = result.Status == DictationDeliveryStatus.ClipboardFallback && Clipboard.GetText() == Phrase;
            var exact = first() == (expectedCount == 1 ? Phrase : "") && second().Length == 0;
            var status = expectedCount == 1 ? result.Status == DictationDeliveryStatus.Inserted && result.ClipboardRestoreScheduled && restored
                : password ? result.Status == DictationDeliveryStatus.SuppressedForSensitiveTarget && unchanged && restored
                : fallback || result.Status == DictationDeliveryStatus.UnverifiedTarget && unchanged && restored;
            var ok = target.Window == handle && target.Focus == focus && !up.IsShortTap && presses == releases &&
                (password ? initial.Access == FieldAccess.Sensitive : initial.Access == FieldAccess.Writable && (initial.RuntimeId != null) == uia) &&
                status && exact && changes == expectedCount && otherChanges == 0 &&
                (!test.EndsWith("move") || movement) &&
                (!test.EndsWith("reset") || take.RecordingFocus?.Changed == true) &&
                (!test.EndsWith("overlay") || take.RecordingFocus?.HasPassiveOverlay == true);
            Console.WriteLine($"{test} ok={ok} status={result.Status} changes={changes}/{otherChanges} exact={exact} restored={restored} unchanged={unchanged} movement={movement} changed={take.RecordingFocus?.Changed} overlay={take.RecordingFocus?.HasPassiveOverlay} deliveryMs={timer.ElapsedMilliseconds}");
            if (ok) passed++;
            else failed++;
        }
        finally
        {
            take.Dispose();
            Latest.SetValue(window, null);
        }
    }

    private sealed class MouseHold : IDisposable
    {
        private bool _released;
        public MouseHold() => Program.SendMouse(0x80, 1);
        public void Dispose()
        {
            if (_released) return;
            Program.SendMouse(0x100, 1);
            _released = true;
        }
    }
}
