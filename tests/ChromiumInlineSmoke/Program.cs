using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Interop;
using Egoist.Voice.Core;
using Egoist.Voice.Services;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

// Изолированная проверка настоящего UIA TextPattern без перевода клавиатурного
// фокуса с рабочего окна. Вместо SendInput тест вызывает локальный insertText.
// Не проверяет системную маршрутизацию клавиш или физический хук.
internal static class Program
{
    private const string Page = """
        <meta charset="utf-8">
        <style>textarea,input,div{display:block;height:55px;width:380px;} p{margin:0}</style>
        <div contenteditable="true" role="textbox" aria-multiline="true" aria-label="paragraph"><p><br></p></div>
        <textarea aria-label="textarea"></textarea>
        <input aria-label="input">
        <div contenteditable="true" role="textbox" aria-multiline="true" aria-label="redraw"><p><br></p></div>
        <input aria-label="middle" value="До «» после">
        <input aria-label="cancel" placeholder="Ввод">
        <input aria-label="manual">
        <input aria-label="repeat" value="Начало. ">
        <input aria-label="burst">
        <input aria-label="switch">
        <input aria-label="neighbor">
        <textarea aria-label="long"></textarea>
        <input type="search" aria-label="search">
        <div role="textbox" contenteditable="plaintext-only" aria-label="plain"></div>
        <input aria-label="selection" value="До заменяемое после">
        <input aria-label="remove">
        <textarea aria-label="gap"></textarea>
        <textarea aria-label="late"></textarea>
        <textarea aria-label="recover-empty"></textarea>
        <textarea aria-label="recover-prefix"></textarea>
        <textarea aria-label="recover-next"></textarea>
        <div contenteditable="true" role="textbox" aria-multiline="true" aria-label="audio"><p><br></p></div>
        <script>
        let ed, changes, lost, other;
        const value = e => e.isContentEditable ? e.textContent : e.value;
        document.addEventListener('focusout',e=>{if(e.target===ed) ++lost});
        document.addEventListener('input',e=>{
          if(e.target!==ed){++other;return}
          ++changes;
          if(ed.ariaLabel==='redraw'){
            const pos=getSelection().anchorOffset,p=document.createElement('p');
            p.textContent=ed.textContent;
            ed.replaceChildren(p);
            if(p.firstChild)getSelection().collapse(p.firstChild, Math.min(pos,p.firstChild.length));
          }
        });
        function start(name){
          ed=document.querySelector('[aria-label='+name+']');
          ed.focus();
          if(name==='middle')ed.setSelectionRange(4,4);
          if(name==='selection')ed.setSelectionRange(3,13);
          if(name==='repeat')ed.setSelectionRange(ed.value.length,ed.value.length);
          changes=lost=other=0;
          return document.activeElement===ed && !document.hasFocus();
        }
        function good(text){
          return !document.hasFocus() && document.activeElement===ed && !lost && !other &&
                 value(ed)===text && changes>0;
        }
        </script>
        """;

    private static readonly string[] Steps =
        ["Привет", "Привет как", "Привет, как дела", "Привет, как дела сегодня", "Привет, как дела сегодня?"];

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length is < 1 or > 2 || Directory.Exists(args[0])) return 2;
        var profile = args[0];
        var wav = args.ElementAtOrDefault(1);
        var cases = new List<string> { "paragraph", "textarea", "input", "redraw", "middle", "cancel", "manual", "repeat", "burst", "switch" };
        cases.AddRange(["long", "search", "plain", "selection", "remove", "gap", "late"]);
        cases.AddRange(["recover-empty", "recover-prefix", "recover-next"]);
        if (wav is not null) cases.Add("audio");
        var app = new Application();
        using var web = new WebView2();
        var window = new Window
        {
            ShowActivated = false, ShowInTaskbar = false, Left = -28000, Top = -28000,
            Width = 500, Height = 660, Content = web
        };
        int passed = 0;
        window.Loaded += async (_, _) =>
        {
            try
            {
                var handle = new WindowInteropHelper(window).Handle;
                var env = await CoreWebView2Environment.CreateAsync(userDataFolder: profile,
                    options: new CoreWebView2EnvironmentOptions("--force-renderer-accessibility --disable-background-networking --disable-sync"));
                await web.EnsureCoreWebView2Async(env);
                web.CoreWebView2.Settings.IsGeneralAutofillEnabled = false;
                web.CoreWebView2.Settings.IsPasswordAutosaveEnabled = false;
                var load = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                web.NavigationCompleted += (_, e) => load.TrySetResult(e.IsSuccess);
                web.NavigateToString(Page);
                if (!await load.Task.WaitAsync(TimeSpan.FromSeconds(8))) return;
                await Task.Delay(450);
                foreach (var name in cases)
                {
                    if (window.IsActive || await web.ExecuteScriptAsync($"start('{name}')") != "true") break;
                    await Task.Delay(130);
                    var watch = Stopwatch.StartNew();
                    try
                    {
                        var count = await Task.Run(() => Replay(handle, name, web, wav))
                            .WaitAsync(TimeSpan.FromSeconds(name == "audio" ? 35 : 8));
                        Console.WriteLine($"{name} steps={count} elapsedMs={watch.ElapsedMilliseconds}");
                        var expected = name switch { "cancel" or "manual" or "switch" or "remove" or "long" => 2,
                            "burst" => 4, "gap" or "late" => 3, _ => Steps.Length };
                        if (name.StartsWith("recover-")) expected = 1;
                        if (name == "audio" ? count >= 3 : count == expected) passed++;
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"{name} failure={ex.GetType().Name} HRESULT={ex.HResult:X}");
                        if (ex is TimeoutException) break;
                    }
                }
            }
            finally { window.Close(); }
        };
        app.Run(window);
        Console.WriteLine($"passed={passed}/{cases.Count}");
        return passed == cases.Count ? 0 : 1;
    }

    private static int Replay(nint handle, string name, WebView2 web, string? wav)
    {
        var e = AutomationElement.FromHandle(handle).FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.NameProperty, name));
        if (e is null || e.Current.IsPassword || e.Current.FrameworkId != "Chrome") return 0;
        var pattern = (TextPattern)e.GetCurrentPattern(TextPattern.Pattern);
        var initial = AutomationLiveEditTarget.ReadRange(pattern, false, true);
        if (initial is not { Valid: true } state) return 0;
        var marker = AutomationLiveEditTarget.IsEmptyMarker(state, e.GetCurrentPropertyValue(ValuePattern.ValueProperty, true) as string);
        Console.Write($"initial={state.Text.Length} marker={marker} ");
        bool Js(string code) => web.Dispatcher.InvokeAsync(() => web.ExecuteScriptAsync(code)).Task.Unwrap().GetAwaiter().GetResult() == "true";
        bool Insert(string text) => Js(text.Length == 0 ? "document.execCommand('delete')" :
            $"Array.from({JsonSerializer.Serialize(text)}).every(c=>document.execCommand('insertText',false,c))");
        bool Exact(string text) => Js($"good({JsonSerializer.Serialize(text)})");
        var edits = new List<string>();
        var timer = Stopwatch.StartNew();
        long first = -1;
        bool Write(string text)
        {
            if (!Insert(text)) return false;
            if (first < 0) first = timer.ElapsedMilliseconds;
            edits.Add(text);
            return true;
        }
        var target = new Editor(pattern, Write);
        var session = new LiveEditSession(target, state, marker);
        bool Same() => Js("document.activeElement===ed && !document.hasFocus()");
        var inline = new InlineDictation(handle, new(FieldAccess.Writable, handle, e.GetRuntimeId()), Same, default,
            default, (_, _, _, _, _) => new(session, false), requireDirect: true);
        bool WaitFor(string text) => SpinWait.SpinUntil(() => Exact(text) || inline.Worker.IsCompleted, 1200) && Exact(text);
        bool Finish(string? text = null) => inline.FinishAsync(text).GetAwaiter().GetResult()?.Status == DictationDeliveryStatus.Inserted;
        try
        {
            if (name == "audio")
            {
                var passed = ReplayAudio(inline, wav!, Exact, timer);
                Console.Write($"firstMs={first} ");
                return passed ? edits.Count : 0;
            }
            if (name is "gap" or "late")
            {
                inline.Post("Первая часть");
                if (!SpinWait.SpinUntil(() => inline.VisibleText == "Первая часть", 1200)) return 0;
                target.Gap = name;
                inline.Post("Первая часть продолжается");
                if (!SpinWait.SpinUntil(() => target.Encountered, 800)) return 0;
                Thread.Sleep(220);
                if (inline.Worker.IsCompleted) return 0;
                target.Gap = null;
                inline.Post("Первая часть продолжается после паузы");
                if (!WaitFor("Первая часть продолжается после паузы")) return 1;
                const string final = "Первая часть продолжается после паузы дальше.";
                return Finish(final) && Exact(final) && string.Concat(edits) == final ? 3 : 2;
            }
            if (name.StartsWith("recover-"))
            {
                var address = new Egoist.Voice.ClickedField(handle,
                    new DictationField(FieldAccess.Writable, handle, e.GetRuntimeId())
                    { ProviderProcess = (uint)e.Current.ProcessId }, null);
                var trail = new DictationTrail();
                if (name == "recover-prefix")
                {
                    inline.Post("Привет");
                    if (!SpinWait.SpinUntil(() => inline.VisibleText == "Привет", 1200)) return 0;
                    inline.PreserveAsync().GetAwaiter().GetResult();
                    trail.Remember(address, inline.Mark);
                    if (!Js("ed.setSelectionRange(2,2)===undefined")) return 0;
                }
                if (name == "recover-next")
                {
                    var old = AutomationElement.FromHandle(handle).FindFirst(TreeScope.Descendants,
                        new PropertyCondition(AutomationElement.NameProperty, "neighbor"));
                    if (old is null || !Js("document.querySelector('[aria-label=neighbor]').value='Привет',true")) return 0;
                    trail.Remember(address with { Field = address.Field with { RuntimeId = old.GetRuntimeId() } },
                        new(0, "Привет", null));
                }
                var saved = new Egoist.Voice.UnsentDictation();
                const string complete = "Привет, как дела?";
                saved.Keep(complete, 100, trail);
                LiveFieldProbe Open(nint w, DictationField f, Func<bool> unchanged, HotkeyModifiers modifiers,
                    CancellationToken ct) => target.Read() is { } now ? new(new LiveEditSession(target, now,
                        name != "recover-prefix" && marker), false) : default;
                if (saved.DeliverAsync(Egoist.Voice.ClickedField.Blocked, 101, Same, Open, default).GetAwaiter().GetResult() ||
                    saved.DeliverAsync(Egoist.Voice.ClickedField.Protected, 102, Same, Open, default).GetAwaiter().GetResult())
                    return 0;
                var sent = saved.DeliverAsync(address, 103, Same, Open, default).GetAwaiter().GetResult();
                return sent && !saved.Available && Exact(complete) && string.Concat(edits) == complete &&
                    (name != "recover-next" || Js("document.querySelector('[aria-label=neighbor]').value==='Привет'")) ? 1 : 0;
            }
            if (name == "long")
            {
                var span = string.Concat(Enumerable.Repeat(" слово", 130));
                var draft = "привет мир" + span + " утром здесь";
                var final = "Привет, мир" + span + " днём здесь";
                inline.Post(draft);
                if (!WaitFor(draft)) return 0;
                inline.Post(final);
                if (!WaitFor(final)) return 0;
                inline.StopDrafts();
                if (!Finish("Привет, мир" + span + " ночью здесь") || !Exact(final)) return 0;
                var written = edits.Sum(x => x.Length) - draft.Length;
                Console.Write($"changedChars={written} ");
                return Exact(final) && written == 5 && edits.TakeLast(3).SequenceEqual(["П", ",", "днё"]) &&
                    Js("ed.selectionStart===ed.value.length && ed.selectionEnd===ed.selectionStart") ? 2 : 1;
            }
            if (name == "remove")
            {
                inline.Post("Здесь очень очень хорошо");
                if (!WaitFor("Здесь очень очень хорошо")) return 0;
                inline.Post("Здесь очень хорошо");
                return WaitFor("Здесь очень хорошо") && Finish("Здесь очень хорошо") && Exact("Здесь очень хорошо") && edits[^1].Length == 0 &&
                    Js("ed.selectionStart===ed.value.length && ed.selectionEnd===ed.selectionStart") ? 2 : 1;
            }
            if (name == "burst")
            {
                inline.Post("Привет как дела");
                return WaitFor("Привет как дела") && Finish("Привет как дела?") &&
                    edits.SequenceEqual(["Привет", " как", " дела", "?"]) && Exact("Привет как дела?") ? 4 : 0;
            }
            var total = 0;
            foreach (var step in Steps)
            {
                if (step == Steps[^1])
                {
                    if (!Finish(step)) return total;
                }
                else inline.Post(step);
                var expected = name switch { "middle" => "До «" + step + "» после", "selection" => "До " + step + " после", "repeat" => "Начало. " + step, _ => step };
                if (!WaitFor(expected)) return total;
                total++;
                if (name == "cancel")
                {
                    Finish();
                    return session.Restored && Exact("") ? 2 : 1;
                }
                if (name == "manual")
                {
                    if (!Insert("!")) return 1;
                    Thread.Sleep(100);
                    return !Finish(Steps[1]) && Exact(step + "!") ? 2 : 1;
                }
                if (name == "switch")
                {
                    if (!Js("document.querySelector('[aria-label=neighbor]').focus();document.activeElement!==ed")) return 1;
                    return !Finish(Steps[1]) && Js("ed.value==='Привет' && document.activeElement.value===''") ? 2 : 1;
                }
            }
            return session.IsCommitted ? total : 0;
        }
        finally { Finish(); }
    }

    private static bool ReplayAudio(InlineDictation inline, string wav, Func<string, bool> exact, Stopwatch started)
    {
        var samples = AudioSampleReader.ReadMono16Khz(wav);
        if (samples.Length is 0 or > 20 * 16000) return false;
        using var model = new TinyAsrNative(
            ModelManager.GetModelPath(VoiceRuntimeProfile.ModelsRoot, TinyAsrModels.Speech),
            ModelManager.GetModelPath(VoiceRuntimeProfile.ModelsRoot, TinyAsrModels.Vad), 2);
        started.Restart();
        string final;
        using (var stream = model.OpenSession(TinyVocabulary.Default.Context, TinyAsrEngine.Beam, lowCpu: false))
        {
            string last = "";
            for (int i = 0; i < samples.Length; i += 1024)
            {
                var end = Math.Min(i + 1024, samples.Length);
                var wait = (int)(end / 16.0 - started.Elapsed.TotalMilliseconds);
                if (wait > 0) Thread.Sleep(wait);
                var draft = stream.Push(samples[i..end]);
                if (string.IsNullOrWhiteSpace(draft) || draft == last) continue;
                if (inline.Worker.IsCompleted) return false;
                inline.Post(TinyVocabulary.Format(draft, true, true));
                last = draft;
            }
            inline.StopDrafts();
            final = TinyVocabulary.Format(stream.Finish(), true);
        }
        return inline.FinishAsync(final).GetAwaiter().GetResult()?.Status == DictationDeliveryStatus.Inserted && exact(final);
    }

    private sealed class Editor(TextPattern pattern, Func<string, bool> insert) : ILiveEditTarget
    {
        public volatile string? Gap;
        public volatile bool Encountered;
        public LiveEditState? Read()
        {
            if (Gap == "gap" || Gap == "late" && Encountered) { Encountered = true; return null; }
            return AutomationLiveEditTarget.ReadRange(pattern, false, false);
        }

        public LiveEditState? Confirm(LiveEditState expected, CancellationToken token, LiveEditState? alternate = null)
        {
            if (Gap == "late") { Encountered = true; return null; }
            return AutomationLiveEditTarget.AwaitAcknowledgement(expected, alternate, Read, () => true, token);
        }

        public bool Select(LiveEditState expected, int start, int end, CancellationToken token)
        {
            if (Read() != expected) return false;
            if (start == expected.Start && end == expected.End) return true;
            var range = AutomationLiveEditTarget.ReplacementRange(pattern, expected, start, end);
            if (range is null || Read() != expected) return false;
            range.Select();
            return Confirm(expected with { Start = start, End = end }, token) is not null;
        }

        public bool Replace(LiveEditState expected, int start, int end, string text, CancellationToken token,
            Func<bool> begin, bool restoring = false) =>
            Select(expected, start, end, token) && begin() && insert(text);
    }
}
