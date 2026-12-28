using System.Collections.Concurrent;
using System.Reflection;
using System.Windows.Controls;
using System.Windows.Interop;
using Egoist.Voice.Core;
using Egoist.Voice.Services;

namespace Egoist.Voice.Tests;

[Collection("Actual capture window")]
public sealed class InlineDictationTests(CaptureWindowDispatcher dispatcher)
{
    [Fact]
    public Task Signed_draft_and_cancel_allow_rollback_but_user_typing_stops_it() =>
        dispatcher.RunAsync(() =>
        {
            using var host = HiddenEditor();
            uint tick = 1;
            using var watch = new FieldFocusWatch((uint)Environment.ProcessId, host.Handle, () => tick);
            Assert.False(CancelKeyWatcher.ObserveInput(watch, 0xE7, true, ++tick,
                TextInsertionService.InjectionSignature, 27, true));
            watch.CheckHeldInput();
            Assert.True(CancelKeyWatcher.ObserveInput(watch, 27, true, ++tick, 0, 27, true));
            Assert.False(CancelKeyWatcher.ObserveInput(watch, 27, false, ++tick, 0, 27, true));
            watch.CheckHeldInput();
            Assert.False(watch.InterveningInput);
            Assert.False(CancelKeyWatcher.ObserveInput(watch, 65, true, ++tick, 0, 27, true));
            Assert.Equal(FieldInputAction.Keyboard, watch.FirstAction);
            using var other = new FieldFocusWatch((uint)Environment.ProcessId, host.Handle, () => tick);
            Assert.False(CancelKeyWatcher.ObserveInput(other, 0xE7, false, ++tick,
                TextInsertionService.InjectionSignature, 27, false));
            other.CheckHeldInput();
            Assert.False(other.InterveningInput);
            Assert.True(CancelKeyWatcher.ObserveInput(other, 27, true, ++tick, 0, 27, false));
            Assert.True(other.InterveningInput);
            return Task.CompletedTask;
        });

    [Theory]
    [InlineData("Привет, мир", false)]
    [InlineData("Привет, мир!", true)]
    public Task Revisions_and_final_share_one_range_without_a_second_delivery(string final, bool corrected) =>
        dispatcher.RunAsync(async () =>
        {
            using var host = HiddenEditor();
            var editor = new Editor();
            await using var f = await CreateAsync(host, editor);
            f.Transcription.SampleHandler = (_, _) => Task.FromResult(final);
            await f.Window.ToggleRecordingAsync();
            await LiveTestSession.WaitUntilAsync(() => editor.State.Text == "До Привет после");
            Assert.True(f.Window.IsRecording);
            editor.NextWord = true;
            await LiveTestSession.WaitUntilAsync(() => editor.State.Text == "До Привет, мир после");
            await f.Window.ToggleRecordingAsync();
            Assert.Equal($"До {final} после", editor.State.Text);
            Assert.Equal(corrected ? new[] { "Привет", ", мир", "!" } : ["Привет", ", мир"], editor.Writes);
            Assert.Empty(editor.Deliveries);
            Assert.Equal(1, f.Transcription.SampleCalls);
            Assert.Equal(1, editor.Opens);
            Assert.Equal(0, f.Window.ActiveTakeCount);
        });

    [Theory]
    [InlineData("escape")]
    [InlineData("silence")]
    [InlineData("empty")]
    [InlineData("device")]
    [InlineData("shutdown")]
    public Task Empty_final_preserves_the_draft_and_cancellation_restores_the_selection(string scenario) =>
        dispatcher.RunAsync(async () =>
        {
            using var host = HiddenEditor();
            var editor = new Editor();
            await using var f = await CreateAsync(host, editor);
            await f.Window.ToggleRecordingAsync();
            await LiveTestSession.WaitUntilAsync(() => !editor.Writes.IsEmpty);
            if (scenario == "escape") await f.CancelAsync();
            else if (scenario == "device") f.Capture.EmitState(activeTakeCancelled: true);
            else if (scenario == "shutdown") await f.Window.ShutdownAsync();
            else
            {
                f.Capture.ReturnSpeech = scenario != "silence";
                f.Transcription.SampleHandler = (_, _) => Task.FromResult("");
                await f.Window.ToggleRecordingAsync();
            }
            await LiveTestSession.WaitUntilAsync(() => f.Window.ActiveTakeCount == 0);
            if (scenario is "silence" or "empty" or "device" or "shutdown")
            {
                Assert.Equal("До Привет после", editor.State.Text);
                Assert.Equal(["Привет"], editor.Writes);
            }
            else
            {
                Assert.Equal(Editor.Original, editor.State);
                Assert.Equal(["Привет", "старое"], editor.Writes);
            }
            Assert.Empty(editor.Deliveries);
        });

    [Theory]
    [InlineData("unknown")]
    [InlineData("timeout")]
    public Task Temporary_failure_waits_for_a_fresh_confirmation(string missing) =>
        dispatcher.RunAsync(async () =>
        {
            using var host = HiddenEditor();
            var editor = new Editor();
            await using var f = await CreateAsync(host, editor);
            await f.Window.ToggleRecordingAsync();
            await LiveTestSession.WaitUntilAsync(() => !editor.Writes.IsEmpty);
            editor.Change = missing;
            editor.NextWord = true;
            await LiveTestSession.WaitUntilAsync(() => editor.Misses != 0);
            Assert.Single(editor.Writes);
            editor.Change = null;
            await LiveTestSession.WaitUntilAsync(() => editor.State.Text == "До Привет, мир после");
            await f.Window.ToggleRecordingAsync();
            Assert.Equal("До Привет, мир после", editor.State.Text);
            Assert.Empty(editor.Deliveries);
        });

    [Theory]
    [InlineData("input")]
    [InlineData("different")]
    [InlineData("password")]
    [InlineData("manual-change")]
    public Task A_lost_target_is_never_overwritten_or_pasted_into_again(string scenario) =>
        dispatcher.RunAsync(async () =>
        {
            using var host = HiddenEditor();
            var editor = new Editor();
            await using var f = await CreateAsync(host, editor);
            await f.Window.ToggleRecordingAsync();
            await LiveTestSession.WaitUntilAsync(() => !editor.Writes.IsEmpty);
            if (scenario == "manual-change") editor.State = new("Введено вручную", 4, 4);
            else
            {
                if (scenario == "input")
                {
                    var take = Assert.IsType<TakeContext>(Private("_liveTake").GetValue(f.Window));
                    take.InputWatch!.NoteAction(FieldInputAction.Keyboard);
                }
                else editor.Change = scenario;
                editor.NextWord = true;
                await LiveTestSession.WaitUntilAsync(() => Private("_liveTake").GetValue(f.Window) is null);
            }
            var before = editor.State;
            await f.Window.ToggleRecordingAsync();
            Assert.Equal(before, editor.State);
            Assert.Single(editor.Writes);
            Assert.Empty(editor.Deliveries);
        });

    [Theory]
    [InlineData("unsupported")]
    [InlineData("off")]
    [InlineData("commands")]
    public Task Safe_final_path_still_works_without_an_inline_edit(string scenario) =>
        dispatcher.RunAsync(async () =>
        {
            using var host = HiddenEditor();
            var editor = new Editor { Unsupported = true };
            await using var f = await CreateAsync(host, editor);
            Private("_currentTextSettings").SetValue(f.Window, DictationSettings.Default with
            {
                InlineDictation = scenario != "off", PreserveSpokenWords = scenario != "commands"
            });
            await f.Window.ToggleRecordingAsync();
            Assert.Null(f.Window.FindName("LiveDraft"));
            var preview = Assert.IsType<LiveDictationPreview>(Private("_livePreview").GetValue(f.Window));
            await LiveTestSession.WaitUntilAsync(() => preview.Draft == "Привет");
            Assert.Empty(editor.Deliveries);
            await f.Window.ToggleRecordingAsync();
            Assert.Equal(scenario == "unsupported" ? 1 : 0, editor.Opens);
            Assert.Empty(editor.Writes);
            Assert.Equal(["copy:Итог", "insert:Итог"], editor.Deliveries);
        });

    [Fact]
    public Task Escape_during_a_pending_write_does_not_allow_a_late_draft() =>
        dispatcher.RunAsync(async () =>
        {
            using var host = HiddenEditor();
            using var resume = new ManualResetEventSlim();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var editor = new Editor
            {
                BeforeWrite = () =>
                {
                    entered.TrySetResult();
                    resume.Wait(TimeSpan.FromSeconds(3));
                }
            };
            await using var f = await CreateAsync(host, editor);
            await f.Window.ToggleRecordingAsync();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var cancellation = f.CancelAsync();
            resume.Set();
            await cancellation;
            Assert.Equal(Editor.Original, editor.State);
            Assert.Empty(editor.Writes);
            Assert.Empty(editor.Deliveries);
        });

    [Fact]
    public async Task A_burst_of_words_is_visible_incrementally_and_revisions_keep_the_original_range()
    {
        var editor = new Editor();
        var inline = new InlineDictation(1, new(FieldAccess.Writable, 2, [42]), () => true, default, default,
            (_, _, _, _, _) => new(new LiveEditSession(editor, editor.State), false), requireDirect: true);
        inline.Post("Привет как дела");
        await LiveTestSession.WaitUntilAsync(() => editor.State.Text == "До Привет как дела после");
        Assert.Equal(["Привет", " как", " дела"], editor.Writes.ToArray());
        inline.Post("Привет, как дела у тебя");
        await LiveTestSession.WaitUntilAsync(() => editor.State.Text == "До Привет, как дела у тебя после");
        Assert.Equal(DictationDeliveryStatus.Inserted, (await inline.FinishAsync("Привет, как дела у тебя?"))?.Status);
        Assert.Equal("До Привет, как дела у тебя? после", editor.State.Text);
        Assert.Equal(["Привет", " как", " дела", ",", " у", " тебя", "?"], editor.Writes.ToArray());
    }

    [Fact]
    public async Task A_failed_final_keeps_confirmed_words_and_forbids_a_second_delivery()
    {
        var editor = new Editor();
        var inline = new InlineDictation(1, new(FieldAccess.Writable, 2), () => true, default, default,
            (_, _, _, _, _) => new(new LiveEditSession(editor, editor.State), false));
        inline.Post("Привет");
        await LiveTestSession.WaitUntilAsync(() => !editor.Writes.IsEmpty);
        var result = await inline.FinishAsync(new string('т', LiveEditSession.MaximumFieldLength + 1));
        Assert.Equal(DictationDeliveryStatus.UnverifiedTarget, result?.Status);
        Assert.Equal("До Привет после", editor.State.Text);
        Assert.False(inline.SafeToRetarget);
        Assert.Single(editor.Writes);
    }

    [Fact]
    public async Task Releasing_after_a_draft_never_replaces_its_capitalization_or_middle()
    {
        var editor = new Editor();
        var inline = new InlineDictation(1, new(FieldAccess.Writable, 2), () => true, default, default,
            (_, _, _, _, _) => new(new LiveEditSession(editor, editor.State), false));
        inline.Post("привет как дела");
        await LiveTestSession.WaitUntilAsync(() => editor.State.Text == "До привет как дела после");
        inline.StopDrafts();
        Assert.Equal(DictationDeliveryStatus.Inserted, (await inline.FinishAsync("Привет, как дела?"))?.Status);
        Assert.Equal(["привет", " как", " дела", "?"], editor.Writes);
        Assert.Equal("До привет как дела? после", editor.State.Text);
    }

    [Fact]
    public async Task Only_missing_words_can_be_sent_after_release()
    {
        var editor = new Editor();
        var inline = new InlineDictation(1, new(FieldAccess.Writable, 2), () => true, default, default,
            (_, _, _, _, _) => new(new LiveEditSession(editor, editor.State), false));
        inline.Post("Завтра буду там утром");
        await LiveTestSession.WaitUntilAsync(() => editor.State.Text == "До Завтра буду там утром после");
        inline.StopDrafts();
        var count = editor.Writes.Count;
        Assert.Equal(DictationDeliveryStatus.Inserted, (await inline.FinishAsync("Завтра, буду тут утром рано."))?.Status);
        Assert.Equal([" рано."], editor.Writes.Skip(count));
        Assert.Equal("До Завтра буду там утром рано. после", editor.State.Text);
    }

    [Fact]
    public async Task Direct_mode_handles_short_input_and_never_falls_back_blindly()
    {
        var editor = new Editor();
        InlineDictation NewInput(bool supported) => new(1, new(FieldAccess.Writable, 2), () => true,
            default, default, (_, _, _, _, _) => supported ? new(new LiveEditSession(editor, editor.State), false) : default,
            requireDirect: true);
        var shortTake = NewInput(true);
        Assert.Equal(DictationDeliveryStatus.Inserted, (await shortTake.FinishAsync("Готово"))?.Status);
        Assert.False(shortTake.SafeToRetarget);
        Assert.Equal("До Готово после", editor.State.Text);
        var unsupported = NewInput(false);
        Assert.Equal(DictationDeliveryStatus.UnverifiedTarget, (await unsupported.FinishAsync("Ещё"))?.Status);
        Assert.True(unsupported.NoSession);
        Assert.True(unsupported.SafeToRetarget);
        Assert.Single(editor.Writes);
        Assert.Empty(editor.Deliveries);
    }

    [Fact]
    public async Task Transfer_requires_a_verified_rollback_and_respects_an_external_edit()
    {
        foreach (var changed in new[] { false, true })
        {
            var editor = new Editor();
            var inline = new InlineDictation(1, new(FieldAccess.Writable, 2), () => true, default, default,
                (_, _, _, _, _) => new(new LiveEditSession(editor, editor.State), false), requireDirect: true);
            inline.Post("Проба");
            await LiveTestSession.WaitUntilAsync(() => !editor.Writes.IsEmpty);
            if (changed) editor.State = new("Ручная правка", 0, 0);
            await inline.FinishAsync();
            Assert.Equal(!changed, inline.SafeToRetarget);
            Assert.Equal(changed ? "Ручная правка" : Editor.Original.Text, editor.State.Text);
            Assert.Empty(editor.Deliveries);
        }
    }

    [Fact]
    public async Task Structured_final_replaces_the_draft_without_sending_enter_or_tab()
    {
        var editor = new Editor();
        var inline = new InlineDictation(1, new(FieldAccess.Writable, 2, [42]), () => true,
            HotkeyModifiers.None, CancellationToken.None,
            (_, _, _, _, _) => new(new LiveEditSession(editor, editor.State), false));
        inline.Post("Первая");
        await LiveTestSession.WaitUntilAsync(() => editor.State.Text == "До Первая после");
        var result = await inline.FinishAsync("Первая\r\n\tвторая");
        Assert.Equal(DictationDeliveryStatus.Inserted, result?.Status);
        Assert.Equal("До Первая вторая после", editor.State.Text);
        Assert.Equal(["Первая", " вторая"], editor.Writes.ToArray());
        Assert.Empty(editor.Deliveries);
    }

    [Fact]
    public async Task An_unresponsive_provider_loses_write_permission_even_after_it_returns()
    {
        using var resume = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var editor = new Editor();
        var stillAllowed = true;
        var inline = new InlineDictation(1, new(FieldAccess.Writable, 2), () => true, HotkeyModifiers.None,
            CancellationToken.None, (_, _, guard, _, _) =>
            {
                entered.TrySetResult();
                resume.Wait(TimeSpan.FromSeconds(4));
                stillAllowed = guard();
                return new(new LiveEditSession(editor, editor.State), false);
            });
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            inline.Post("Черновик");
            var finish = inline.FinishAsync("Итог");
            Assert.Same(finish, inline.FinishAsync());
            Assert.Equal(DictationDeliveryStatus.UnverifiedTarget, (await finish)?.Status);
        }
        finally { resume.Set(); }
        await inline.Worker.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(stillAllowed);
        Assert.Empty(editor.Writes);
    }

    [Fact]
    public Task Cancel_area_follows_the_capsule_after_release_until_finalization() =>
        dispatcher.RunAsync(async () =>
        {
            using var host = HiddenEditor();
            var editor = new Editor();
            await using var f = await CreateAsync(host, editor);
            var final = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            f.Transcription.SampleHandler = (_, token) => final.Task.WaitAsync(token);
            await f.Window.ToggleRecordingAsync();
            await LiveTestSession.WaitUntilAsync(() => !editor.Writes.IsEmpty);
            var button = Assert.IsType<Button>(f.Window.FindName("CloseButton"));
            var window = new WindowInteropHelper(f.Window).Handle;
            var watch = Assert.IsType<TakeContext>(Private("_latestTake").GetValue(f.Window)).InputWatch!;
            (int x, int y) Center()
            {
                f.Window.UpdateLayout();
                var p = button.PointToScreen(new System.Windows.Point(button.ActualWidth / 2, button.ActualHeight / 2));
                return ((int)p.X, (int)p.Y);
            }
            var before = Center();
            Assert.True(watch.ContainsCancelPoint(before.x, before.y, window));
            var stopping = f.Window.ToggleRecordingAsync();
            try
            {
                await LiveTestSession.WaitUntilAsync(() => f.Transcription.SampleCalls == 1);
                var after = Center();
                Assert.NotEqual(before, after);
                Assert.False(watch.ContainsCancelPoint(before.x, before.y, window));
                Assert.False(watch.ContainsCancelPoint(after.x, after.y, host.Handle));
                Assert.True(watch.ContainsCancelPoint(after.x, after.y, window));
                await f.CancelAsync();
                Assert.False(watch.ContainsCancelPoint(after.x, after.y, window));
            }
            finally { final.TrySetResult("Итог"); }
            await stopping;
            Assert.Equal(Editor.Original, editor.State);
            Assert.Empty(editor.Deliveries);
        });

    [Fact]
    public Task Next_take_waits_for_the_previous_caret_before_opening() =>
        dispatcher.RunAsync(async () =>
        {
            using var host = HiddenEditor();
            var editor = new Editor();
            await using var f = await CreateAsync(host, editor);
            var first = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            f.Transcription.SampleHandler = (n, token) => n == 1 ? first.Task.WaitAsync(token) : Task.FromResult("Привет, мир!");
            await f.Window.ToggleRecordingAsync();
            await LiveTestSession.WaitUntilAsync(() => !editor.Writes.IsEmpty);
            var stopping = f.Window.ToggleRecordingAsync();
            try
            {
                await LiveTestSession.WaitUntilAsync(() => f.Transcription.SampleCalls == 1);
                await f.Window.ToggleRecordingAsync();
                Assert.Null(f.Window.FindName("LiveDraft"));
                var preview = Assert.IsType<LiveDictationPreview>(Private("_livePreview").GetValue(f.Window));
                await LiveTestSession.WaitUntilAsync(() => preview.Draft == "Привет");
                Assert.Equal(1, editor.Opens);
            }
            finally { first.TrySetResult("Привет! "); }
            await stopping;
            await LiveTestSession.WaitUntilAsync(() => editor.State.Text == "До Привет!Привет после");
            editor.NextWord = true;
            await LiveTestSession.WaitUntilAsync(() => editor.State.Text == "До Привет!Привет, мир после");
            await f.Window.ToggleRecordingAsync();
            Assert.Equal("До Привет!Привет, мир! после", editor.State.Text);
            Assert.Equal(2, editor.Opens);
            Assert.Empty(editor.Deliveries);
        });

    private static HwndSource HiddenEditor() => new(new HwndSourceParameters
    {
        WindowStyle = unchecked((int)0x80000000), Width = 1, Height = 1
    });

    private static FieldInfo Private(string name) =>
        typeof(MainWindow).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;

    [Theory]
    [InlineData("miss")]
    [InlineData("late")]
    [InlineData("release")]
    [InlineData("system")]
    public async Task Transient_UIA_loss_or_device_pause_never_erases_an_accepted_prefix(string scenario)
    {
        var editor = new Editor();
        var released = false;
        var inline = new InlineDictation(1, new(FieldAccess.Writable, 2, [7]), () => true, default, default,
            (_, _, _, _, _) => new(new LiveEditSession(editor, editor.State), false),
            requireDirect: true, released: () => Volatile.Read(ref released));
        inline.Post("Привет");
        await LiveTestSession.WaitUntilAsync(() => inline.VisibleText == "Привет");
        if (scenario == "system")
        {
            await inline.PreserveAsync();
            await inline.FinishAsync();
            Assert.Equal("До Привет после", editor.State.Text);
            return;
        }
        var seen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        editor.BeforeWrite = () =>
        {
            editor.BeforeWrite = null;
            if (scenario == "release") Volatile.Write(ref released, true);
            if (scenario == "miss") editor.RefuseOnce = true;
            if (scenario == "late") editor.SkipRead = true;
            seen.TrySetResult();
        };
        inline.Post(scenario == "release" ? "привет" : "Привет всем");
        await seen.Task.WaitAsync(TimeSpan.FromSeconds(2));
        if (scenario != "release")
        {
            inline.Post("Привет всем сегодня");
            await LiveTestSession.WaitUntilAsync(() => inline.VisibleText == "Привет всем сегодня");
        }
        inline.StopDrafts();
        Assert.Equal(DictationDeliveryStatus.Inserted, (await inline.FinishAsync("Привет всем сегодня!"))?.Status);
        Assert.Equal("До Привет всем сегодня! после", editor.State.Text);
        Assert.Equal("Привет всем сегодня!", string.Concat(editor.Writes));
    }

    [Fact]
    public async Task An_empty_continuation_in_a_second_field_is_not_a_cancellation()
    {
        var editor = new Editor();
        var inline = new InlineDictation(1, new(FieldAccess.Writable, 2), () => true, default, default,
            (_, _, _, _, _) => new(new LiveEditSession(editor, editor.State), false), requireDirect: true);
        inline.Post("мир");
        await LiveTestSession.WaitUntilAsync(() => inline.VisibleText == "мир");
        await inline.FinishAsync("");
        Assert.Equal("До мир после", editor.State.Text);
        Assert.Single(editor.Writes);
    }

    [Fact]
    public Task A_recovery_copy_requires_an_explicit_action_and_expires_after_use() =>
        dispatcher.RunAsync(() =>
        {
            var unsent = new UnsentDictation();
            unsent.Keep("Фраза");
            Assert.False(unsent.Copy(_ => throw new InvalidOperationException()));
            Assert.True(unsent.Available);
            string? value = null;
            Assert.True(unsent.Copy(text => value = text));
            Assert.Equal("Фраза", value);
            Assert.False(unsent.Copy(_ => throw new Exception()));
            Assert.False(unsent.Available);
            return Task.CompletedTask;
        });

    private static async Task<WindowFixture> CreateAsync(HwndSource host, Editor editor)
    {
        var f = new WindowFixture(c => c.ReturnSpeech = true, initialReducedMotion: true,
            delivery: new DictationDeliveryService(editor, editor) { ReadInputTick = () => 11 },
            inspect: (_, focus, _, _, _) =>
            {
                if (editor.Change is "unknown" or "timeout")
                {
                    Interlocked.Increment(ref editor.Misses);
                    return Task.FromResult(editor.Change == "timeout" ? DictationField.TimedOut : default);
                }
                return Task.FromResult(new DictationField(
                    editor.Change == "password" ? FieldAccess.Sensitive : FieldAccess.Writable, focus,
                    [editor.Change == "different" ? 2 : 1]) { ProviderProcess = (uint)Environment.ProcessId });
            });
        f.Window.Opacity = 0;
        f.Foreground = host.Handle;
        await f.ReadyAsync();
        f.Transcription.SampleHandler = (_, _) => Task.FromResult("Итог");
        f.Window.OpenInlineField = (_, _, _, _, _) =>
        {
            Interlocked.Increment(ref editor.Opens);
            return editor.Unsupported ? default : new(new LiveEditSession(editor, editor.State), false);
        };
        Private("_livePreview").SetValue(f.Window, new LiveDictationPreview(
            () => new LiveTestSession(samples => samples[0] == 0 ? "Привет" : "Привет, мир"),
            (_, offset) => offset < (editor.NextWord ? 2 : 1) ? [offset] : null));
        return f;
    }

    private sealed class Editor : ILiveEditTarget, IClipboardService, ITextInsertionService
    {
        internal static readonly LiveEditState Original = new("До старое после", 3, 9);
        private LiveEditState _state = Original;
        internal LiveEditState State
        {
            get { lock (this) return _state; }
            set { lock (this) _state = value; }
        }
        internal int Opens;
        internal int Misses;
        internal bool Unsupported;
        internal Action? BeforeWrite;
        internal volatile bool NextWord;
        internal string? Change;
        internal ConcurrentQueue<string> Writes { get; } = new();
        internal ConcurrentQueue<string> Deliveries { get; } = new();
        internal bool RefuseOnce, SkipRead;
        public LiveEditState? Read()
        {
            if (!SkipRead) return State;
            SkipRead = false;
            return null;
        }
        public bool Replace(LiveEditState expected, int start, int end, string text, CancellationToken token,
            Func<bool> tryBeginWrite, bool restoring = false)
        {
            BeforeWrite?.Invoke();
            if (RefuseOnce) { RefuseOnce = false; return false; }
            lock (this)
            {
                if (_state != expected || token.IsCancellationRequested || !tryBeginWrite()) return false;
                _state = new(expected.Text[..start] + text + expected.Text[end..], start + text.Length, start + text.Length);
                Writes.Enqueue(text);
                return true;
            }
        }
        public bool Select(LiveEditState expected, int start, int end, CancellationToken token)
        {
            if (State != expected || token.IsCancellationRequested) return false;
            State = expected with { Start = start, End = end };
            return true;
        }
        public Task CopyAsync(string text, CancellationToken token)
        {
            Deliveries.Enqueue("copy:" + text);
            return Task.CompletedTask;
        }
        public Task InsertAsync(string text, nint target, CancellationToken token)
        {
            Deliveries.Enqueue("insert:" + text);
            return Task.CompletedTask;
        }
    }
}
