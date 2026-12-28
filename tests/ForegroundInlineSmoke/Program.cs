using System.Diagnostics;
using System.Runtime.InteropServices;
using Egoist.Voice;
using Egoist.Voice.Services;
using Egoist.Voice.Core;
using System.IO;

// Только по явному запуску с --local-foreground. Дочернее окно создаёт пустую
// страницу WebView2. Клик передаётся внутри этой страницы, указатель Windows
// не перемещается. Ввод разрешён только в созданное окно с известным PID.
internal static class Program
{
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
    static readonly string[] Steps = ["Привет", "Привет как", "Привет, как дела", "Привет, как дела сегодня",
        "Привет, как дела сегодня у тебя", "Привет, как дела сейчас у тебя", "Привет, как дела сейчас у тебя?"];

    [STAThread]
    static int Main(string[] args)
    {
        if (args is ["--editor"] && Console.IsInputRedirected && Console.IsOutputRedirected) return Editor.Run();
        if (args is not ["--local-foreground"] and not ["--local-foreground", "--audio" or "--recovery"]) return 2;
        try
        {
            var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            var run = dispatcher.InvokeAsync(async () =>
            {
                try { return await Run(args.Contains("--audio"), args.Contains("--recovery")); }
                finally { dispatcher.BeginInvokeShutdown(System.Windows.Threading.DispatcherPriority.Background); }
            }).Task.Unwrap();
            System.Windows.Threading.Dispatcher.Run();
            return run.GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"stopped {ex.GetType().Name} at {new StackTrace(ex, true).GetFrame(0)?.GetFileLineNumber()}");
            if (ex.Message is "click" or "prefix" or "miss" or "verify") Console.WriteLine(ex.Message);
            return 3;
        }
    }
    static async Task<int> Run(bool audio, bool recovery)
    {
        using var model = audio ? new TinyAsrNative(ModelManager.GetModelPath(VoiceRuntimeProfile.ModelsRoot, TinyAsrModels.Speech),
            ModelManager.GetModelPath(VoiceRuntimeProfile.ModelsRoot, TinyAsrModels.Vad), 2) : null;
        var pcm = audio ? AudioSampleReader.ReadMono16Khz(Path.Combine(AppContext.BaseDirectory, "sample.wav")) : [];
        if (audio && (pcm.Length == 0 || pcm.Length > 16000 * 6)) return 2;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(18));
        var token = cts.Token;
        using var watch = new FieldFocusWatch(0, 0);
        using var keys = new CancelKeyWatcher();
        keys.TrackPointer(watch, true);
        keys.BeginInline(watch);
        keys.Cancelled += (_, _) => cts.Cancel();
        keys.Arm();
        using var child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--editor")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true
        })!;
        child.StandardInput.AutoFlush = true;
        try
        {
            var h = nint.Parse(await child.StandardOutput.ReadLineAsync(token) ?? "0");
            Console.WriteLine($"ready={NativeMethods.GetForegroundWindow() == h} empty={NativeMethods.GetForegroundWindow() == 0}");
            if (h == 0 || GameForegroundPolicy.GetWindowThreadProcessId(h, out var pid) == 0 || pid != child.Id)
                throw new InvalidOperationException("No editor");
            bool Allowed()
            {
                if (token.IsCancellationRequested || watch.InterveningInput || NativeMethods.GetForegroundWindow() != h ||
                    GameForegroundPolicy.GetWindowThreadProcessId(h, out var owner) == 0 || owner != pid ||
                    GetAsyncKeyState(1) < 0 || GetAsyncKeyState(2) < 0 || child.HasExited)
                {
                    if (!cts.IsCancellationRequested)
                        Console.WriteLine($"manual={watch.FirstAction} foreground={NativeMethods.GetForegroundWindow() == h} closed={child.HasExited}");
                    cts.Cancel();
                    return false;
                }
                return true;
            }
            async Task<string> Query(string command)
            {
                if (!Allowed()) throw new OperationCanceledException();
                await child.StandardInput.WriteLineAsync(command);
                return await child.StandardOutput.ReadLineAsync(token) ?? throw new OperationCanceledException();
            }
            var checks = new FieldProbeLimiter();
            var passed = 0;
            if (recovery)
            {
                const string sentence = "Привет, как дела?";
                async Task<ClickedField> Click(string cmd)
                {
                    var point = (await Query(cmd)).Split(',');
                    await Task.Delay(90, token);
                    int x = int.Parse(point[0]), y = int.Parse(point[1]);
                    if (!Allowed() || PinnedField.RootAt(x, y) != h) throw new OperationCanceledException();
                    var field = await MainWindow.ResolveClickAsync(x, y, h, token, checks);
                    if (field is null || field.Window != h || !field.Usable || !Allowed())
                        throw new InvalidOperationException("click");
                    return field;
                }
                foreach (var scenario in new[] { "empty", "same", "neighbor" })
                {
                    Console.WriteLine($"recovery-start={scenario}");
                    var trail = new DictationTrail();
                    if (scenario != "empty")
                    {
                        var origin = await Click("0");
                        var stream = new InlineDictation(h, origin.Field, () => Allowed() && origin.Usable,
                            default, token, origin.Open, requireDirect: true);
                        stream.Post("Привет");
                        for (var t = 0; t < 100 && stream.VisibleText != "Привет"; t++) await Task.Delay(10, token);
                        await stream.PreserveAsync();
                        if (stream.VisibleText != "Привет" || stream.Mark is null) throw new InvalidOperationException("prefix");
                        trail.Remember(origin, stream.Mark);
                    }
                    var saved = new UnsentDictation();
                    saved.Keep(sentence, Stopwatch.GetTimestamp(), trail);
                    if (await saved.DeliverAsync(ClickedField.Blocked, Stopwatch.GetTimestamp(), Allowed, InlineDictation.Open, token) ||
                        await saved.DeliverAsync(ClickedField.Protected, Stopwatch.GetTimestamp(), Allowed, InlineDictation.Open, token))
                        throw new InvalidOperationException("miss");
                    var pin = await Click(scenario switch { "empty" => "2", "same" => "click 0", _ => "click 1" });
                    bool Same() => Allowed() && pin.Usable && NativeLiveEditTarget.ActiveFocusForWindow(h) == pin.Field.Focus;
                    using var focus = new FieldFocusWatch(pid, h, childProcess: pin.Field.ProviderProcess, trackForeground: true);
                    var version = focus.FocusVersion;
                    var current = await MainWindow.InspectFieldAsync(h, pin.Field.Focus, token);
                    Console.WriteLine($"available={focus.Available} same={pin.Field.IsSameField(current)} access={current.Access} current={Same()}");
                    if (!focus.Available || !pin.Field.IsSameField(current) || current.Access != FieldAccess.Writable)
                        throw new InvalidOperationException("verify");
                    var sent = await saved.DeliverAsync(pin, Stopwatch.GetTimestamp(),
                        () => Same() && version == focus.FocusVersion, pin.Open, token);
                    var proof = await Query(sentence);
                    var old = scenario != "neighbor" || await Query("old-prefix") == "true";
                    var ok = sent && !saved.Available && proof.StartsWith("1,1,1,0,0,") && proof.EndsWith(",1") && old;
                    Console.WriteLine($"recovery={scenario} sent={sent} proof={proof} old={old} pass={ok}");
                    if (ok) passed++;
                }
                Console.WriteLine($"passed={passed}/3");
                return passed == 3 ? 0 : 1;
            }
            foreach (var i in audio ? new[] { 0, 3 } : new[] { 0, 1, 2, 3, 4 })
            {
                Console.WriteLine($"start={i}");
                var point = (await Query(i.ToString())).Split(',');
                await Task.Delay(120, token);
                if (!Allowed()) break;
                var timer = Stopwatch.StartNew();
                var root = PinnedField.RootAt(int.Parse(point[0]), int.Parse(point[1]));
                if (root != h) { Console.WriteLine("wrong-root"); throw new OperationCanceledException(); }
                var pin = await MainWindow.ResolveClickAsync(int.Parse(point[0]), int.Parse(point[1]), root, token, checks);
                Console.Write($"case={i} probeMs={timer.ElapsedMilliseconds} access={pin?.Field.Access} ");
                if (pin is null || pin.Window != h || !pin.Usable || !Allowed()) { Console.WriteLine("refused"); continue; }
                var bounds = pin.Field.HighlightBounds;
                if (bounds.Width > 0 && bounds.Height > 0)
                {
                    if (await Query("bounds " + System.Text.Json.JsonSerializer.Serialize(
                        new[] { bounds.X, bounds.Y, bounds.Width, bounds.Height })) != "highlight")
                        throw new InvalidOperationException("highlight");
                    Console.Write("highlight ");
                }
                var status = await Query("");
                Console.Write($"empty={status} ");
                if (!status.StartsWith("1,1,1,0,0,")) { Console.WriteLine(); continue; }
                if (i != 4 && !status.EndsWith(",1")) throw new InvalidOperationException("click");
                var latest = await MainWindow.InspectFieldAsync(h, pin.Field.Focus, token);
                Console.Write($"recheck={latest.Access} same={pin.Field.IsSameField(latest)} ");
                if (!pin.Field.IsSameField(latest) || latest.Access != FieldAccess.Writable) { Console.WriteLine("refused"); continue; }
                var editor = new InlineDictation(h, pin.Field, () => Allowed() && pin.Usable, default, token, pin.Open, requireDirect: true);
                var total = 0;
                if (audio)
                {
                    var first = -1L;
                    var visible = 0;
                    var longest = 0;
                    string text;
                    using (var session = model!.OpenSession(TinyVocabulary.Default.Context, TinyAsrEngine.Beam, false))
                    {
                        string previous = "";
                        timer.Restart();
                        for (int j = 0; j < pcm.Length; j += 1024)
                        {
                            var end = Math.Min(pcm.Length, j + 1024);
                            var wait = (int)(end / 16d - timer.ElapsedMilliseconds);
                            if (wait > 0) await Task.Delay(wait, token);
                            if (!Allowed() || editor.Worker.IsCompleted) break;
                            var next = session.Push(pcm[j..end]);
                            var snapshot = (await Query("~")).Split(',');
                            if (snapshot[1] != "1" || snapshot[2] != "1" || snapshot[3] != "0" || snapshot[4] != "0" || snapshot[7] != "1")
                                throw new InvalidOperationException("focus");
                            var length = int.Parse(snapshot[5]);
                            if (length > longest)
                            {
                                if (first < 0) first = timer.ElapsedMilliseconds;
                                visible++;
                                longest = length;
                            }
                            if (string.IsNullOrWhiteSpace(next) || next == previous) continue;
                            var confirm = await MainWindow.InspectFieldAsync(h, pin.Field.Focus, token);
                            if (confirm.Access != FieldAccess.Writable || !confirm.IsSameField(pin.Field))
                                throw new InvalidOperationException("identity");
                            previous = next;
                            editor.Post(TinyVocabulary.Format(next, true)); total++;
                        }
                        editor.StopDrafts();
                        timer.Restart();
                        text = TinyVocabulary.Format(session.Finish(), true);
                    }
                    if (string.IsNullOrWhiteSpace(text) || text.Any(char.IsControl)) throw new InvalidOperationException("final");
                    var delivery = await editor.FinishAsync(text);
                    var proof = await Query(text);
                    var good = delivery?.Status == DictationDeliveryStatus.Inserted && proof.StartsWith("1,1,1,0,0,") &&
                        proof.EndsWith(",1") && visible >= 2 && total >= 2;
                    if (good) passed++;
                    Console.WriteLine($"drafts={total} increases={visible} firstMs={first} finishMs={timer.ElapsedMilliseconds} final={delivery?.Status} proof={proof} pass={good}");
                    continue;
                }
                foreach (var step in Steps)
                {
                    if (!Allowed()) break;
                    timer.Restart();
                    if (step == Steps[^1]) Console.Write($"final={(await editor.FinishAsync(step))?.Status} ");
                    else editor.Post(step);
                    do
                    {
                        await Task.Delay(16, token);
                        status = await Query(step);
                    } while (!status.StartsWith("1,1,1,0,0,") && timer.ElapsedMilliseconds < 660);
                    if (!status.StartsWith("1,1,1,0,0,") || i != 4 && !status.EndsWith(",1"))
                    {
                        Console.Write($"mismatch={status} stopped={editor.Worker.IsCompleted} noSession={editor.NoSession} ");
                        break;
                    }
                    Console.Write($"step{++total}={timer.ElapsedMilliseconds} ");
                    await Task.Delay(98, token);
                }
                var completed = await editor.FinishAsync();
                if (total == Steps.Length && completed?.Status == DictationDeliveryStatus.Inserted)
                {
                    // Следующая диктовка в том же поле, без повторного клика.
                    // Отмена должна убрать только второй диапазон.
                    var again = new InlineDictation(h, pin.Field, () => Allowed() && pin.Usable,
                        default, token, pin.Open, requireDirect: true);
                    again.Post(" Ещё");
                    timer.Restart();
                    do
                    {
                        await Task.Delay(20, token);
                        status = await Query(Steps[^1] + " Ещё");
                    } while (!status.StartsWith("1,1,1,0,0,") && timer.ElapsedMilliseconds < 650);
                    await again.FinishAsync();
                    var original = await Query(Steps[^1]);
                    var restored = again.SafeToRetarget && !again.NoSession && original.StartsWith("1,1,1,0,0,") &&
                        (i == 4 || original.EndsWith(",1"));
                    Console.Write($"repeat={status.StartsWith("1,1,1,0,0,")} restored={restored} ");
                    if (restored && status.StartsWith("1,1,1,0,0,")) passed++;
                }
                Console.WriteLine($"done={total} manual={watch.InterveningInput}");
            }
            var expected = audio ? 2 : 5;
            Console.WriteLine($"passed={passed}/{expected}");
            return passed == expected ? 0 : 1;
        }
        finally
        {
            cts.Cancel(); keys.Disarm();
            try { if (!child.HasExited) await child.StandardInput.WriteLineAsync("quit"); } catch { }
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3));
        }
    }
}
