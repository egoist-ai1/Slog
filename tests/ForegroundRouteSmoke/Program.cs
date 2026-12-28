using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using System.Windows.Threading;
using Egoist.Voice;
using Egoist.Voice.Core;
using Egoist.Voice.Services;
using Egoist.Voice.Tests;

// Явный тест только для заново созданного пустого окна. Нет Ctrl+V,
// Enter, работы с настоящим микрофоном, движения указателя или чтения чатов.
internal static class Program
{
    const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    static string[] Drafts = ["Сегодня", "Сегодня утром", "Сегодня утром мы",
        "Сегодня утром мы проверили", "Сегодня утром мы проверили новый"];
    static string Final = "Сегодня утром мы проверили новый редактор.";
    const string FixtureHash = "B270029C0E7BA100E8CD41B885E9F557B78D0AA21348D6C519E9EE3E7206AD6D";
    static int[] Reference(TinyAsrNative model, float[] pcm)
    {
        using var stream = model.OpenSession(TinyVocabulary.Default.Context,TinyAsrEngine.Beam,false);
        var checkpoints = new List<(int End,string Result)>();
        for (var pos = 0; pos < pcm.Length; pos += 1024)
        {
            var end = Math.Min(pos+1024,pcm.Length);
            var text = TinyVocabulary.Format(stream.Push(pcm[pos..end]),true);
            if (!string.IsNullOrWhiteSpace(text) && text != checkpoints.LastOrDefault().Result)
                checkpoints.Add((end,text));
        }
        Final = TinyVocabulary.Format(stream.Finish(), true);
        Check(Final == "До начала совещания осталось 18 минут.", "audio-reference");
        var stable = checkpoints.Where(p=>Final.StartsWith(p.Result,StringComparison.Ordinal)).ToList();
        Console.WriteLine($"TinyASR samples={pcm.Length} changes={checkpoints.Count} exactPrefixes={stable.Count} finalLength={Final.Length}");
        Check(stable.Count>=4,"audio-steps");
        var steps = new[] { stable[0], stable[1], stable[2], stable[^2], stable[^1] };
        Drafts = steps.Select(p=>p.Result).ToArray();
        return steps.Select(p=>p.End).ToArray();
    }
    sealed class Stream : ITinyAsrSession
    {
        public string Push(float[] samples) => Drafts[(int)samples[0]];
        public string Finish() => Final;
        public void Dispose() { }
    }
    sealed class NoFallback : IClipboardService, ITextInsertionService
    {
        public int Calls;
        public Task CopyAsync(string text, CancellationToken token) { Calls++; return Task.CompletedTask; }
        public Task InsertAsync(string text, nint target, CancellationToken token) { Calls++; return Task.CompletedTask; }
    }
    [StructLayout(LayoutKind.Sequential)]
    record struct Pt(int X, int Y);
    [DllImport("user32.dll")] static extern nint WindowFromPoint(Pt p);
    [DllImport("user32.dll")] static extern bool ScreenToClient(nint window, ref Pt pt);
    [DllImport("user32.dll")] static extern nint SendMessageTimeout(nint h, uint m, nint wp, nint lp, uint flags, uint ms, out nint result);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(nint context);
    static void Check(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException("check-" + reason);
    }
    [STAThread]
    static int Main(string[] args)
    {
        if (args is not ["--empty-window", "codex" or "notepad" or "edge", _, _, _, _,
            "return" or "quick" or "late" or "inspect" or "margin" or "audio" or "twice" or "audio-check" or "neighbor"]) return 2;
        SetProcessDpiAwarenessContext(-4);
        try
        {
            using var owner = new CaptureWindowDispatcher();
            owner.RunAsync(() => Run(nint.Parse(args[2]), uint.Parse(args[3]), args[1], new(int.Parse(args[4]),int.Parse(args[5])), args[6]))
                .GetAwaiter().GetResult();
            return 0;
        }
        catch (Exception e)
        {
            Console.WriteLine($"stop={e.GetType().Name} at={new StackTrace(e, true).GetFrame(0)?.GetFileLineNumber()}");
            if (e.Message.StartsWith("check-")) Console.WriteLine(e.Message);
            return 1;
        }
    }

    static async Task Run(nint h, uint pid, string app, Pt blank, string scenario)
    {
        var isCodex = app == "codex";
        var edge = app == "edge";
        var audio = scenario is "audio" or "audio-check";
        var sample = Path.Combine(AppContext.BaseDirectory, "sample.wav");
        if (audio) Check(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(sample)))==FixtureHash,"fixture");
        using var model = !audio ? null : new TinyAsrNative(ModelManager.GetModelPath(VoiceRuntimeProfile.ModelsRoot, TinyAsrModels.Speech),
            ModelManager.GetModelPath(VoiceRuntimeProfile.ModelsRoot, TinyAsrModels.Vad), 2);
        var pcm = audio ? AudioSampleReader.ReadMono16Khz(sample) : [];
        var offsets = model is not null ? Reference(model,pcm) : [];
        if (scenario == "audio-check") return;
        var process = Process.GetProcessById((int)pid);
        Check(isCodex ? process.MainModule?.FileVersionInfo.ProductName == "Codex" :
            edge ? process.ProcessName.Equals("msedge", StringComparison.OrdinalIgnoreCase) :
            process.ProcessName.Equals("Notepad", StringComparison.OrdinalIgnoreCase), "application");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var token = timeout.Token;
        using var watch = new FieldFocusWatch(0, 0);
        using var keys = new CancelKeyWatcher();
        keys.TrackPointer(watch, true); keys.BeginInline(watch);
        keys.Cancelled += (_, _) => timeout.Cancel();
        keys.Arm();
        bool Allowed() => !token.IsCancellationRequested && !watch.InterveningInput &&
            NativeMethods.GetForegroundWindow() == h && GameForegroundPolicy.GetWindowThreadProcessId(h, out var owner) != 0 &&
            owner == pid && !process.HasExited && GetAsyncKeyState(1) >= 0 && GetAsyncKeyState(2) >= 0;
        void Guard() => Check(Allowed(), "interruption");
        Guard();
        var window = AutomationElement.FromHandle(h);
        var edits = window.FindAll(TreeScope.Descendants, isCodex || edge
            ? new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit)
            : new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document))
            .Cast<AutomationElement>().Where(e => !e.Current.IsOffscreen && e.Current.IsEnabled && !e.Current.IsPassword &&
                (!isCodex || e.Current.ClassName.Split(' ').Contains("ProseMirror")) &&
                (!edge || e.Current.Name=="Slog-3102-A")).ToArray();
        Check(edits.Length == 1, "editor-count");
        var editor = edits.Single();
        var first = editor;
        Check(scenario != "neighbor" || edge, "only-test-page");
        AutomationElement? other = null;
        if (scenario == "neighbor")
        {
            other = window.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, "Slog-3102-B"));
            Check(other is not null && !other.Current.IsPassword && other.Current.IsEnabled && !other.Current.IsOffscreen &&
                other.Current.ControlType == ControlType.Edit && other.Current.ProcessId == pid &&
                ((ValuePattern)other.GetCurrentPattern(ValuePattern.Pattern)).Current.Value.Length == 0, "empty-neighbor");
        }
        var rid = editor.GetRuntimeId();
        var originalRect = editor.Current.BoundingRectangle;
        Check(originalRect.Width > 100 && editor.Current.ProcessId == pid, "geometry");
        string Read()
        {
            Guard();
            Check(!editor.Current.IsPassword && editor.GetRuntimeId().SequenceEqual(rid), "id");
            var pattern = (TextPattern)editor.GetCurrentPattern(TextPattern.Pattern);
            var text = pattern.DocumentRange.GetText(140).TrimEnd('\r', '\n');
            return edge && text == "Slog-3102-B" &&
                ((ValuePattern)editor.GetCurrentPattern(ValuePattern.Pattern)).Current.Value.Length == 0 ? "" : text;
        }
        Check(Read().Length == 0, "not-empty");
        var blankElement = AutomationElement.FromPoint(new(blank.X, blank.Y));
        var role = blankElement.Current.ControlType;
        Console.WriteLine($"app={app} scenario={scenario} blank={role.ProgrammaticName} focus={editor.Current.HasKeyboardFocus}");
        Check(blankElement.Current.ProcessId == pid && !originalRect.Contains(blank.X, blank.Y) &&
            (role == ControlType.Group || role == ControlType.Document || role == ControlType.Pane || role == ControlType.TitleBar)
            && !blankElement.Current.IsKeyboardFocusable ||
            blankElement.Current.ProcessId == pid && role == ControlType.Document && (isCodex || edge) &&
            !originalRect.Contains(blank.X, blank.Y), "blank");
        if (scenario == "inspect") return;
        var sink = new NoFallback();
        await using var host = new WindowFixture(c => c.ReturnSpeech = true, initialReducedMotion: true,
            delivery: new DictationDeliveryService(sink, sink), inspect: MainWindow.InspectFieldAsync);
        var w = host.Window;
        host.Foreground = h;
        w.Opacity = 0;
        await host.ReadyAsync();
        int available = 0;
        var preview = new LiveDictationPreview(() => model is null ? new Stream() :
            model.OpenSession(TinyVocabulary.Default.Context,TinyAsrEngine.Beam,false), (_, offset) =>
        {
            var step = Volatile.Read(ref available);
            if (model is null) return offset < step ? [offset] : null;
            return step > 0 && offset < offsets[step-1] ? pcm[offset..Math.Min(pcm.Length,offset+1024)] : null;
        });
        typeof(MainWindow).GetField("_livePreview", Private)!.SetValue(w, preview);
        host.Transcription.SampleHandler = (_, _) => Task.FromResult(Final);
        TakeContext? take = null;
        var click = typeof(MainWindow).GetMethod("OnFieldClicked", Private)!;
        async Task Tap(bool inside, bool wait)
        {
            Guard();
            var rect = editor.Current.BoundingRectangle;
            var point = inside ? new Pt((int)rect.X+(isCodex || edge || scenario == "margin" ? 12 : 81),
                (int)rect.Y+Math.Min(14,(int)rect.Height/2)) : blank;
            var child = WindowFromPoint(point);
            Check(PinnedField.RootAt(point.X, point.Y) == h && child != 0 &&
                GameForegroundPolicy.GetWindowThreadProcessId(child,out var id) != 0 && id == pid, "point");
            var under = AutomationElement.FromPoint(new(point.X,point.Y));
            if (inside && !isCodex && !edge)
            {
                var focused = NativeLiveEditTarget.ActiveFocusForWindow(h);
                var policy = PasteTargetPolicy.ResolveForWindow(h);
                Console.WriteLine($"editor={NativeLiveEditTarget.EditorClass(child)} focused={child==focused} " +
                    $"thread={GameForegroundPolicy.GetWindowThreadProcessId(h,out _) == GameForegroundPolicy.GetWindowThreadProcessId(child,out _)} " +
                    $"nativeAccess={NativeLiveEditTarget.InspectNativeField(child,false).Access} pin={NativeLiveEditTarget.CanPin(child)} " +
                    $"unmasked={NativeLiveEditTarget.Unmasked(child)} policy={policy.Method} safe={!policy.IsSensitive}");
            }
            if (!inside) Check(under.GetRuntimeId().SequenceEqual(blankElement.GetRuntimeId()), "blank-moved");
            var client = point;
            Check(ScreenToClient(child,ref client), "client");
            var xy = (nint)((client.X & 65535) | client.Y << 16);
            take?.InputWatch?.NoteAction();
            Guard();
            foreach(var message in new uint[]{0x201,0x202})
                Check(SendMessageTimeout(child,message,message==0x201 ? 1 : 0,xy,2,200,out _) != 0, "click-message");
            var stamp = Stopwatch.GetTimestamp();
            take?.InputWatch?.NoteLeftRelease(point.X,point.Y,NativeMethods.LastInputTick() ?? 0);
            click.Invoke(w,[point.X,point.Y,h,stamp]);
            if (wait)
            {
                var task = (Task<ClickedField?>)typeof(MainWindow).GetField("_clickProbe", Private)!.GetValue(w)!;
                var pin = await task.WaitAsync(token);
                if (take != null) await take.Routing.WaitAsync(token);
                Guard();
                Console.WriteLine($"inside={inside} focus={editor.Current.HasKeyboardFocus} access={pin?.Field.Access} native={pin?.Native != null} afterMs={Stopwatch.GetElapsedTime(stamp).TotalMilliseconds:F0}");
                if (inside) Check(pin?.Usable == true && pin.Window == h && editor.Current.HasKeyboardFocus &&
                    (pin.Native != null || rid.SequenceEqual(pin.Field.RuntimeId!)), "field-address");
                else Check(pin is not {Usable:true}, "unexpected-target");
            }
        }
        async Task<bool> Wait(string text, int ms = 1400)
        {
            var timer = Stopwatch.StartNew();
            while(timer.ElapsedMilliseconds < ms)
            {
                if (Read() == text) return true;
                await Task.Delay(22,token);
            }
            return false;
        }
        string stage = "start";
        bool typed = false;
        try
        {
            await Tap(true,true);
            Check(Read().Length == 0,"empty-again");
            await w.ToggleRecordingAsync();
            take = (TakeContext)typeof(MainWindow).GetField("_latestTake", Private)!.GetValue(w)!;
            Check(take is { IsHeld:true, Clicked.Usable:true } && take.Clicked.Window == h,"armed");
            using var guard = new DispatcherTimerGuard(() =>
            {
                if (!Allowed()) { take!.Inline?.Reject(); take.Cancel(); }
            });
            for(int i=0;i<2;i++)
            {
                stage = "draft" + i;
                typed = true;
                Volatile.Write(ref available,i+1);
                Check(await Wait(Drafts[i]),stage);
                await Task.Delay(70, token);
            }
            stage = "miss";
            await Tap(false,true);
            Volatile.Write(ref available,4);
            await Task.Delay(200,token);
            Check(Read() == Drafts[1] && preview.Draft == Drafts[3], "capture-during-miss");
            var start = Stopwatch.GetTimestamp();
            if (scenario != "late")
            {
                stage = "return";
                if (other is not null)
                {
                    editor = other;
                    rid = editor.GetRuntimeId();
                    Check(Read().Length == 0,"clean-target");
                }
                await Tap(true,scenario != "quick");
                if (scenario is "return" or "margin" or "audio" or "twice" or "neighbor")
                {
                    var resumed = await Wait(Drafts[3]);
                    if (!resumed)
                    {
                        var state = AutomationLiveEditTarget.ReadRange((TextPattern)editor.GetCurrentPattern(TextPattern.Pattern),false,false);
                        Console.WriteLine($"resume field={state?.Text.Length} start={state?.Start} end={state?.End} held={take.IsHeld} active={take.CurrentClickVersion} ready={take.Clicked?.Usable} pending={take.WaitingForClick} worker={take.Inline?.Worker.Status} noSession={take.Inline?.NoSession} visible={take.Inline?.VisibleText?.Length} mark={take.Trail.Find(take.Clicked!)?.Confirmed.Length} draft={preview.Draft?.Length}");
                    }
                    Check(resumed,"resume");
                    if (scenario == "twice")
                    {
                        await Tap(false,true);
                        await Tap(false,true);
                        Check(Read() == Drafts[3],"second-pause");
                        await Tap(true,true);
                    }
                    Volatile.Write(ref available,5);
                    Check(await Wait(Drafts[4]),"next-word");
                }
            }
            stage = "release";
            var release = Stopwatch.GetTimestamp();
            var released = w.ToggleRecordingAsync();
            await released;
            if (scenario == "late") await Tap(true,true);
            var exact = await Wait(Final,900);
            await Task.Delay(125,token);
            var seen = Read();
            if (w.CanCopyUnsent && !exact) Console.WriteLine("pending=true");
            var ok = exact && seen==Final && editor.Current.HasKeyboardFocus && sink.Calls==0 && !w.CanCopyUnsent;
            if (other is not null)
            {
                var kept = ((TextPattern)first.GetCurrentPattern(TextPattern.Pattern)).DocumentRange.GetText(140)
                    .TrimEnd('\r','\n') == Drafts[1];
                Console.WriteLine($"oldPreserved={kept}");
                ok &= kept;
            }
            Console.WriteLine($"releaseAfterMs={Stopwatch.GetElapsedTime(start,release).TotalMilliseconds:F1} characters={seen.Length} exact={exact} focus={editor.Current.HasKeyboardFocus} fallback={sink.Calls} pass={ok}");
            Check(ok,"result");
        }
        finally
        {
            if (take is {IsHeld:true}) { take.Inline?.Reject(); take.Cancel(); }
            if (typed && Allowed())
            {
                var text=Read();
                Console.WriteLine($"stage={stage} length={text.Length} known={Drafts.Contains(text)||text==Final}");
                if (text.Length>0 && (Drafts.Contains(text)||text==Final) && editor.Current.HasKeyboardFocus)
                {
                    var pattern = (TextPattern)editor.GetCurrentPattern(TextPattern.Pattern);
                    var state = AutomationLiveEditTarget.ReadRange(pattern,false,false);
                    if (state is {} s && s.Text.TrimEnd('\r','\n')==text && Allowed())
                    {
                        var id = new LiveFieldIdentity(h,(int)pid,rid);
                        var target = new AutomationLiveEditTarget(h,id,pattern,Allowed,default);
                        Check(target.Replace(s,0,text.Length,"",token,Allowed,true),"remove");
                        Check(await Wait(""),"empty-after");
                        Console.WriteLine("cleared=true");
                        if (other is not null)
                        {
                            editor = first;
                            rid = first.GetRuntimeId();
                            Check(Read()==Drafts[1],"known-old");
                            first.SetFocus();
                            await Task.Delay(110,token);
                            var old = (TextPattern)first.GetCurrentPattern(TextPattern.Pattern);
                            var current = AutomationLiveEditTarget.ReadRange(old,false,false);
                            var prior = new AutomationLiveEditTarget(h,new LiveFieldIdentity(h,(int)pid,rid),old,Allowed,default);
                            Check(current is {} own && own.Text.TrimEnd('\r','\n')==Drafts[1] &&
                                prior.Replace(own,0,Drafts[1].Length,"",token,Allowed,true) && await Wait(""),"remove-old");
                            Console.WriteLine("oldCleared=true");
                        }
                    }
                }
            }
            keys.Disarm();
        }
    }

    sealed class DispatcherTimerGuard : IDisposable
    {
        readonly DispatcherTimer timer = new(DispatcherPriority.Send);
        public DispatcherTimerGuard(Action check)
        {
            timer.Interval=TimeSpan.FromMilliseconds(12);
            timer.Tick+=(_,_)=>check(); timer.Start();
        }
        public void Dispose()=>timer.Stop();
    }
}
