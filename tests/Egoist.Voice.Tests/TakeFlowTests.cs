using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.InteropServices;
using Egoist.Voice.Core;
using Egoist.Voice.Services;

namespace Egoist.Voice.Tests;

/// <summary>Очередь доставки, TakeContext, порог «Подключаю» и повтор старта при неготовой аудио-службе.</summary>
public sealed class TakeSequencerTests
{
    [Theory]
    [InlineData("password", false)]
    [InlineData("unverified", false)]
    [InlineData("pending", false)]
    [InlineData("late", false)]
    [InlineData("safe", true)]
    public void Failed_processing_can_save_audio_only_for_confirmed_origin(string mode, bool allowed)
    {
        var take = new TakeContext(1, 1, 15, CancellationToken.None);
        try
        {
            var field = new DictationField(mode switch
            {
                "password" => FieldAccess.Sensitive, "unverified" => FieldAccess.Unknown, _ => FieldAccess.Writable
            }) { ObservedAt = mode == "late" ? 101 : 50 };
            take.InitialFieldCheck = mode == "pending" ? new TaskCompletionSource<DictationField>().Task : Task.FromResult(field);
            take.Release(100);
            Assert.Equal(allowed, take.HasVerifiedOrigin);
        }
        finally { take.Dispose(); }
    }
    [Fact]
    public async Task Later_take_waits_for_all_earlier_takes_in_release_order()
    {
        var sequencer = new TakeSequencer();
        var first = sequencer.Enter();
        var second = sequencer.Enter();
        var third = sequencer.Enter();

        var secondTurn = second.WaitForTurnAsync(CancellationToken.None);
        var thirdTurn = third.WaitForTurnAsync(CancellationToken.None);
        Assert.True(first.WaitForTurnAsync(CancellationToken.None).IsCompletedSuccessfully);
        Assert.False(secondTurn.IsCompleted);

        // Вторая закончила раньше первой — третья всё равно ждёт первую.
        second.Complete();
        await Task.Delay(30);
        Assert.False(secondTurn.IsCompleted);
        Assert.False(thirdTurn.IsCompleted);

        first.Complete();
        await secondTurn.WaitAsync(TimeSpan.FromSeconds(2));
        await thirdTurn.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task Cancelled_wait_does_not_block_following_takes()
    {
        var sequencer = new TakeSequencer();
        var first = sequencer.Enter();
        var second = sequencer.Enter();
        using var cancellation = new CancellationTokenSource();
        var waiting = second.WaitForTurnAsync(cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAsync<TaskCanceledException>(() => waiting);
        second.Complete();
        first.Complete();
        await sequencer.Enter().WaitForTurnAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public void Take_keeps_its_own_target_and_token_after_dispose()
    {
        using var lifetime = new CancellationTokenSource();
        var first = new TakeContext(1, 100, (nint)111, lifetime.Token);
        var second = new TakeContext(2, 200, (nint)222, lifetime.Token);

        first.Cancel();
        Assert.True(first.IsCancellationRequested);
        Assert.False(second.IsCancellationRequested);
        Assert.Equal((nint)111, first.TargetWindow);
        Assert.Equal((nint)222, second.TargetWindow);

        first.Dispose();
        first.Cancel();
        Assert.True(first.Token.IsCancellationRequested);
        second.Dispose();
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(149, false)]
    [InlineData(150, true)]
    [InlineData(400, true)]
    public void Connecting_text_only_after_threshold_and_only_while_start_pending(int milliseconds, bool expected)
    {
        Assert.Equal(expected, ConnectingIndicatorPolicy.ShouldShow(TimeSpan.FromMilliseconds(milliseconds), true));
        Assert.False(ConnectingIndicatorPolicy.ShouldShow(TimeSpan.FromMilliseconds(milliseconds), false));
    }

    [Fact]
    public void Short_tap_is_decided_by_press_and_release_timestamps()
    {
        using var lifetime = new CancellationTokenSource();
        var take = new TakeContext(1, 1_000, 0, lifetime.Token);
        Assert.True(take.IsShortTapAt(1_000 + PushToTalkTiming.FromMs(100)));
        Assert.False(take.IsShortTapAt(1_000 + PushToTalkTiming.FromMs(400)));
        Assert.False(take.IsShortTapAt(0));
        take.Dispose();
    }
}

public sealed class MicrophoneStartupRetryTests
{
    private static COMException ServiceNotReady() => new("not ready", MicrophoneFailure.AudioServiceNotReadyHResult);

    [Fact]
    public void Delays_grow_from_half_a_second_to_five_seconds()
    {
        Assert.Equal(TimeSpan.FromSeconds(0.5), MicrophoneStartupRetry.Delay(1));
        var previous = TimeSpan.Zero;
        for (var retry = 1; retry <= MicrophoneStartupRetry.MaximumRetries; retry++)
        {
            var delay = MicrophoneStartupRetry.Delay(retry);
            Assert.True(delay >= previous && delay <= TimeSpan.FromSeconds(5));
            previous = delay;
        }
        Assert.Equal(TimeSpan.FromSeconds(5), previous);
    }

    [Fact]
    public async Task Retries_until_audio_service_is_ready_and_reports_each_wait()
    {
        var attempts = 0;
        var waits = new List<TimeSpan>();
        var notified = new List<int>();
        var result = await MicrophoneStartupRetry.CreateAsync(
            () => ++attempts < 4 ? throw ServiceNotReady() : Task.FromResult("ok"),
            notified.Add,
            (delay, _) => { waits.Add(delay); return Task.CompletedTask; },
            CancellationToken.None);

        Assert.Equal("ok", result);
        Assert.Equal(4, attempts);
        Assert.Equal([1, 2, 3], notified);
        Assert.Equal([TimeSpan.FromSeconds(0.5), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)], waits);
    }

    [Fact]
    public async Task Gives_up_after_ten_retries_and_rethrows()
    {
        var attempts = 0;
        await Assert.ThrowsAsync<COMException>(() => MicrophoneStartupRetry.CreateAsync<string>(
            () => { attempts++; throw ServiceNotReady(); },
            null,
            (_, _) => Task.CompletedTask,
            CancellationToken.None));
        Assert.Equal(MicrophoneStartupRetry.MaximumRetries + 1, attempts);
    }

    [Fact]
    public async Task Other_failures_are_not_retried()
    {
        var attempts = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() => MicrophoneStartupRetry.CreateAsync<string>(
            () => { attempts++; throw new InvalidOperationException("другая ошибка"); },
            null,
            (_, _) => Task.CompletedTask,
            CancellationToken.None));
        Assert.Equal(1, attempts);
    }

    [Fact]
    public void Wrapped_service_not_ready_is_still_recognised()
    {
        Assert.True(MicrophoneFailure.IsAudioServiceNotReady(new InvalidOperationException("x", ServiceNotReady())));
    }

    [Fact]
    public void Missing_and_busy_devices_get_different_messages()
    {
        var missing = MicrophoneFailure.Message(new MicrophoneUnavailableException("Системный микрофон сейчас недоступен."));
        var busy = MicrophoneFailure.Message(new COMException("busy", unchecked((int)0x8889000A)));
        Assert.Equal("Микрофон не найден", missing);
        Assert.Equal("Микрофон занят или недоступен", busy);
        Assert.NotEqual(missing, busy);
    }
}

[Collection("Actual capture window")]
public sealed class MainWindowTakeFlowTests(CaptureWindowDispatcher dispatcher)
{
    private sealed class RecordingInsertion : ITextInsertionService
    {
        internal ConcurrentQueue<(string Text, nint Target)> Inserted { get; } = new();

        public Task InsertAsync(string text, nint targetWindow, CancellationToken cancellationToken)
        {
            Inserted.Enqueue((text, targetWindow));
            return Task.CompletedTask;
        }
    }

    private sealed class NullClipboard : IClipboardService
    {
        internal int Copies { get; private set; }

        public Task CopyAsync(string text, CancellationToken cancellationToken)
        {
            Copies++;
            return Task.CompletedTask;
        }
    }

    [Theory]
    [InlineData("same", DictationDeliveryStatus.Inserted)]
    [InlineData("other", DictationDeliveryStatus.ClipboardFallback)]
    [InlineData("sensitive", DictationDeliveryStatus.SuppressedForSensitiveTarget)]
    [InlineData("closed", DictationDeliveryStatus.UnverifiedTarget)]
    public Task Whole_phrase_is_inserted_once_into_the_original_nonsensitive_target(string scenario,
        DictationDeliveryStatus expected) =>
        dispatcher.RunAsync(async () =>
        {
            using var source = HiddenFieldWindow();
            using var other = HiddenFieldWindow();
            var insertion = new RecordingInsertion();
            var clipboard = new NullClipboard();
            await using var f = new WindowFixture(delivery: new(clipboard, insertion),
                inspect: (_, _, _, _, _) => Task.FromResult(new DictationField(FieldAccess.Writable, RuntimeId: [1])));
            await f.ReadyAsync();
            f.Foreground = source.Handle;
            var take = new TakeContext(900, System.Diagnostics.Stopwatch.GetTimestamp(), f.Foreground, CancellationToken.None)
            {
                InitialFieldCheck = Task.FromResult(new DictationField(
                    scenario == "sensitive" ? FieldAccess.Sensitive : FieldAccess.Writable, RuntimeId: [1]))
            };
            try
            {
                if (scenario == "closed") f.Foreground = 0;
                if (scenario == "other") f.Foreground = other.Handle;
                var result = await (Task<DictationDeliveryResult>)typeof(MainWindow)
                    .GetMethod("DeliverTakeAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(f.Window, [take, "Привет, мир!", take.Token])!;

                Assert.Equal(expected, result.Status);
                if (expected == DictationDeliveryStatus.UnverifiedTarget) Assert.Equal(0, clipboard.Copies);
                if (expected == DictationDeliveryStatus.Inserted)
                    Assert.Equal(("Привет, мир!", f.Foreground), Assert.Single(insertion.Inserted));
                else
                    Assert.Empty(insertion.Inserted);
            }
            finally { take.Dispose(); }
        });

    [DllImport("user32.dll")]
    private static extern void NotifyWinEvent(uint eventId, nint window, int objectId, int childId);

    private static System.Windows.Interop.HwndSource HiddenFieldWindow() =>
        new(new System.Windows.Interop.HwndSourceParameters
        {
            WindowStyle = unchecked((int)0x80000000), Width = 1, Height = 1
        });

    [Fact]
    public Task Returning_without_a_timestamped_origin_requires_manual_paste() =>
        dispatcher.RunAsync(async () =>
        {
            using var source = HiddenFieldWindow();
            var insertion = new RecordingInsertion();
            var clipboard = new NullClipboard();
            var field = new DictationField(FieldAccess.Writable, source.Handle, [9, 2])
                { ProviderProcess = (uint)Environment.ProcessId };
            await using var f = new WindowFixture(
                configure: capture => capture.ReturnSpeech = true,
                delivery: new DictationDeliveryService(clipboard, insertion),
                inspect: (_, _, _, _, _) => Task.FromResult(field));
            await f.ReadyAsync();
            f.Foreground = source.Handle;
            f.Transcription.SampleHandler = async (_, token) =>
            {
                NotifyWinEvent(0x8005, source.Handle, -4, 0);
                await Task.Delay(50, token);
                return "Проверка";
            };
            f.Press(PushToTalkSource.Keyboard);
            await WaitUntil(() => f.Window.IsRecording);
            await f.ReleaseAsync(PushToTalkSource.Keyboard);
            Assert.Equal(1, clipboard.Copies);
            Assert.Empty(insertion.Inserted);
        });

    [Theory]
    [InlineData("same", true)]
    [InlineData("after-release", true)]
    [InlineData("click", false)]
    [InlineData("earlier-event", false)]
    [InlineData("new-input", false)]
    [InlineData("short-overlay", true)]
    [InlineData("second-overlay", false)]
    [InlineData("long-overlay", false)]
    [InlineData("still-covered", false)]
    [InlineData("unknown-child", false)]
    [InlineData("password", false)]
    public Task Only_a_passive_focus_notification_after_an_identified_field_allows_reconfirmation(
        string scenario, bool expected) => dispatcher.RunAsync(async () =>
    {
        using var source = HiddenFieldWindow();
        var pid = (uint)Environment.ProcessId;
        uint? input = 42;
        using var watch = new FieldFocusWatch(pid, source.Handle, () => input);
        var field = new DictationField(FieldAccess.Writable, source.Handle, [8, 3])
            { ObservedAt = System.Diagnostics.Stopwatch.GetTimestamp(), ProviderProcess = pid, FocusSampleTick = 100 };
        if (scenario == "after-release") watch.NoteRelease(System.Diagnostics.Stopwatch.GetTimestamp());
        if (scenario == "click") input++;
        watch.ObserveFocusChange(120, knownWindow: true);
        if (scenario == "second-overlay")
        {
            watch.ObserveForeground(false, 10);
            watch.ObserveForeground(true, 30);
            watch.ObserveForeground(false, 40);
            watch.ObserveForeground(true, 60);
        }
        if (scenario is "short-overlay" or "long-overlay" or "still-covered")
        {
            watch.ObserveForeground(false, uint.MaxValue - 50);
            if (scenario != "still-covered") watch.ObserveForeground(true, scenario == "short-overlay" ? 10u : 220u);
        }
        if (scenario == "earlier-event") field = field with { FocusSampleTick = 140 };
        if (scenario == "unknown-child") field = field with { Focus = 0 };
        if (scenario == "password") field = field with { Access = FieldAccess.Sensitive };
        if (scenario != "after-release") watch.NoteRelease(System.Diagnostics.Stopwatch.GetTimestamp());
        if (scenario == "new-input") input++;
        Assert.Equal(expected, watch.CanResume(field));
        Assert.True(watch.Invalidated(field));
        Assert.False(field.IsSameField(field with { ControlTypeId = 50004 }));
        await Task.CompletedTask;
    });

    [Fact]
    public Task Same_window_focus_event_invalidates_an_already_sampled_final_response() => dispatcher.RunAsync(async () =>
    {
        using var source = HiddenFieldWindow();
        var field = new DictationField(FieldAccess.Writable, source.Handle, [1, 7])
            { ProviderProcess = (uint)Environment.ProcessId };
        var insertion = new RecordingInsertion();
        var clipboard = new NullClipboard();
        var calls = 0;
        await using var f = new WindowFixture(delivery: new(clipboard, insertion),
            inspect: async (_, _, token, _, _) =>
            {
                if (++calls == 2)
                {
                    // UIA уже успела снять A, а до возврата снимка у того же HWND появился B.
                    NotifyWinEvent(0x8005, source.Handle, -4, 0);
                    await Task.Delay(20, token);
                }
                return field;
            });
        await f.ReadyAsync();
        f.Foreground = source.Handle;
        var take = new TakeContext(901, System.Diagnostics.Stopwatch.GetTimestamp(), f.Foreground, CancellationToken.None)
        {
            InitialFieldCheck = Task.FromResult(field)
        };
        try
        {
            var result = await (Task<DictationDeliveryResult>)typeof(MainWindow)
                .GetMethod("DeliverTakeAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(f.Window, [take, "Тест", take.Token])!;
            Assert.Equal(DictationDeliveryStatus.UnverifiedTarget, result.Status);
            Assert.Equal(1, clipboard.Copies);
            Assert.Empty(insertion.Inserted);
        }
        finally { take.Dispose(); }
    });

    [Fact]
    public Task Windows_focus_change_is_observed_without_activating_a_window() => dispatcher.RunAsync(async () =>
    {
        using var source = HiddenFieldWindow();
        var pid = (uint)Environment.ProcessId;
        uint? input = 42;
        using var watch = new FieldFocusWatch(pid, source.Handle, () => input);
        var field = new DictationField(FieldAccess.Writable, RuntimeId: [1]) { ProviderProcess = pid };
        Assert.True(watch.Available);
        Assert.True(await watch.ConfirmInitialAsync(field, delayed: true));
        Assert.False(await watch.ConfirmInitialAsync(field with { ProviderProcess = pid + 1 }, delayed: true));
        Assert.False(await watch.ConfirmInitialAsync(field with { ProviderProcess = pid + 1 }, delayed: false));
        _ = System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeAsync(
            () => input = 43, System.Windows.Threading.DispatcherPriority.Input);
        Assert.False(await watch.ConfirmInitialAsync(field, delayed: true));
        Assert.True(await watch.ConfirmInitialAsync(field, delayed: false));
        var inherited = field with { ProcessFromWindow = true };
        Assert.False(await watch.ConfirmInitialAsync(inherited, delayed: false));
        Assert.True(watch.Invalidated(inherited));
        Assert.False(watch.Invalidated(field));
        input = 42;
        Assert.True(await watch.ConfirmInitialAsync(inherited, delayed: false));
        Assert.False(watch.Invalidated(inherited));
        // Синтетическое уведомление от своего скрытого HWND. Фокус и ввод не меняются.
        NotifyWinEvent(0x8005, source.Handle, -4, 0);
        Assert.False(await watch.ConfirmInitialAsync(field, delayed: false));
        Assert.False(await watch.ConfirmInitialAsync(field, delayed: true));
    });

    [Theory]
    [InlineData("ready", true)]
    [InlineData("late", false)]
    [InlineData("missing", false)]
    [InlineData("click", false)]
    [InlineData("sensitive", false)]
    [InlineData("unknown", false)]
    [InlineData("no-provider", false)]
    public Task Release_keeps_only_metadata_obtained_before_mouse_up(string scenario, bool expected) =>
        dispatcher.RunAsync(async () =>
    {
        using var source = HiddenFieldWindow();
        var pid = (uint)Environment.ProcessId;
        using var pointer = new FieldFocusWatch(pid, source.Handle, () => 42);
        using var watch = new FieldFocusWatch(pid, source.Handle, () => 42, trackForeground: true, pointer: pointer);
        var take = new TakeContext(1, 1, source.Handle, CancellationToken.None) { RecordingFocus = watch };
        var pending = new TaskCompletionSource<DictationField>(TaskCreationOptions.RunContinuationsAsynchronously);
        take.InitialFieldCheck = pending.Task;
        var probe = take.InitialProbeToken;
        var access = scenario switch
        {
            "sensitive" => FieldAccess.Sensitive,
            "unknown" => FieldAccess.Unknown,
            _ => FieldAccess.Writable
        };
        var field = new DictationField(access, source.Handle, [4, 7])
        {
            ProviderProcess = scenario == "no-provider" ? 0 : pid, FocusSampleTick = 100,
            ObservedAt = scenario == "late" ? 201 : 150
        };
        try
        {
            if (scenario != "missing") watch.NoteSample(field);
            if (scenario == "click") pointer.NoteAction();
            take.Release(200);
            Assert.Equal(!expected, probe.IsCancellationRequested);
            Assert.False(take.HasVerifiedOrigin);
            if (expected)
            {
                watch.ObserveFocusChange(110, knownWindow: true);
                Assert.True(await watch.ConfirmInitialAsync(field, delayed: true));
            }
            pending.SetResult(field);
            Assert.Equal(expected, take.HasVerifiedOrigin);
        }
        finally { take.Dispose(); }
    });

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public Task Pointer_movement_during_passive_blur_cannot_hide_a_click(bool clicked, bool expected) =>
        dispatcher.RunAsync(async () =>
    {
        using var source = HiddenFieldWindow();
        var pid = (uint)Environment.ProcessId;
        uint input = 41;
        using var pointer = new FieldFocusWatch(pid, source.Handle, () => input);
        using var watch = new FieldFocusWatch(pid, source.Handle, () => input, trackForeground: true, pointer: pointer);
        var field = new DictationField(FieldAccess.Writable, source.Handle, [4, 2])
            { ProviderProcess = pid, ObservedAt = 150, FocusSampleTick = 100 };
        if (clicked) pointer.NoteAction();
        pointer.NoteMovement(++input);
        watch.ObserveFocusChange(110, knownWindow: true);
        Assert.Equal(expected, await watch.ConfirmInitialAsync(field, delayed: true));
    });

    [Theory]
    [InlineData(101u, false, true)]
    [InlineData(99u, false, false)]
    [InlineData(100u, false, false)]
    [InlineData(101u, true, false)]
    public Task Passive_focus_event_after_sampling_does_not_discard_the_origin(
        uint eventTime, bool newInput, bool expected) => dispatcher.RunAsync(async () =>
    {
        using var source = HiddenFieldWindow();
        var pid = (uint)Environment.ProcessId;
        uint input = 42;
        using var watch = new FieldFocusWatch(pid, source.Handle, () => input, trackForeground: true);
        var field = new DictationField(FieldAccess.Writable, source.Handle, [4, 2])
            { ProviderProcess = pid, ObservedAt = System.Diagnostics.Stopwatch.GetTimestamp(), FocusSampleTick = 100 };
        if (newInput) input++;
        // Callback приходит после снятия поля во всех случаях. Учитываем время события Windows.
        watch.ObserveFocusChange(eventTime, knownWindow: true);
        Assert.Equal(expected, await watch.ConfirmInitialAsync(field, delayed: true));
    });

    [Theory]
    [InlineData(false, 300)]
    [InlineData(true, 300)]
    [InlineData(false, 20)]
    [InlineData(true, 20)]
    public Task Cold_field_after_switch_inserts_the_first_take_once_only_if_focus_stayed(bool changed, int delay) =>
        dispatcher.RunAsync(async () =>
    {
        var insertion = new RecordingInsertion();
        var clipboard = new NullClipboard();
        var probes = new FieldProbeLimiter();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        Task<DictationField>? initial = null;
        var stages = new ConcurrentQueue<FieldProbeStage>();
        var usedThreadPool = new ConcurrentQueue<bool>();
        // Только для отдельного запуска четырёх вариантов через --filter Cold_field_after_switch.
        var stress = Environment.GetEnvironmentVariable("EGOIST_VOICE_TEST_FIELD_LOAD") == "1";
        Task? load = null;
        var focusedId = 2;
        var process = (uint)Environment.ProcessId;
        using var source = HiddenFieldWindow();
        using var watch = new FieldFocusWatch(process, source.Handle, () => 123);
        Assert.True(watch.Available);
        await using var f = new WindowFixture(
            configure: capture => capture.ReturnSpeech = true,
            delivery: new DictationDeliveryService(clipboard, insertion) { RestoreClipboard = false },
            inspect: (_, _, token, stage, _) =>
            {
                stages.Enqueue(stage);
                if (stress && stage == FieldProbeStage.Confirmation && load is null)
                    load = BlockThreadPoolAsync();
                var result = probes.RunAsync(process, () =>
                {
                    usedThreadPool.Enqueue(Thread.CurrentThread.IsThreadPoolThread);
                    if (stage == FieldProbeStage.Initial)
                    {
                        started.TrySetResult();
                        if (!resume.Wait(TimeSpan.FromSeconds(3), token)) return default;
                    }
                    return new DictationField(FieldAccess.Writable, RuntimeId: [4, focusedId]) { ProviderProcess = process };
                }, token, stage, watch.ConfirmInitialAsync);
                if (stage == FieldProbeStage.Initial) initial = result;
                return result;
            });
        await f.ReadyAsync();
        f.Transcription.SampleHandler = (_, _) => Task.FromResult("первая фраза");
        f.Foreground = source.Handle;
        f.Press(PushToTalkSource.Keyboard);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await Task.Delay(delay);
            Assert.True(f.Window.IsRecording);
            Assert.False(initial!.IsCompleted);
            Assert.Equal(0, clipboard.Copies);
            if (changed)
            {
                focusedId = 3;
                NotifyWinEvent(0x8005, source.Handle, -4, 0);
            }
        }
        finally { resume.Set(); }
        var origin = await initial!;
        await f.ReleaseAsync(PushToTalkSource.Keyboard);

        if (stress && !changed)
        {
            Assert.NotNull(load);
            await load;
        }
        Assert.Equal(changed ? FieldAccess.Unknown : FieldAccess.Writable, origin.Access);
        Assert.Equal(changed ? 1 : 3, usedThreadPool.Count);
        Assert.DoesNotContain(true, usedThreadPool);
        if (changed)
        {
            Assert.Equal(0, clipboard.Copies);
            Assert.Empty(insertion.Inserted);
            Assert.Equal([FieldProbeStage.Initial], stages.ToArray());
            return;
        }
        Assert.Equal(("первая фраза", source.Handle), Assert.Single(insertion.Inserted));
        Assert.Equal(1, clipboard.Copies);
        Assert.Equal([FieldProbeStage.Initial, FieldProbeStage.Confirmation, FieldProbeStage.Confirmation],
            stages.ToArray());
    });

    private static async Task BlockThreadPoolAsync()
    {
        using var gate = new ManualResetEventSlim();
        var workers = Enumerable.Range(0, 64)
            .Select(_ => Task.Run(() => gate.Wait(TimeSpan.FromSeconds(1))))
            .ToArray();
        // Таймер на общем пуле сам мог бы зависнуть за заблокированными задачами.
        var release = new Thread(() =>
        {
            Thread.Sleep(225);
            gate.Set();
        }) { IsBackground = true };
        release.Start();
        var outcomes = await Task.WhenAll(workers);
        release.Join();
        Assert.DoesNotContain(false, outcomes);
    }

    [Theory]
    [InlineData("late", 0)]
    [InlineData("late-dispatch", 0)]
    [InlineData("unknown", 0)]
    [InlineData("sensitive", 0)]
    [InlineData("different-element", 1)]
    [InlineData("cancel", 0)]
    public Task Capture_never_rebinds_to_another_field_in_the_same_window(string scenario, int copies) =>
        dispatcher.RunAsync(async () =>
    {
        var clipboard = new NullClipboard();
        var insertion = new RecordingInsertion();
        var first = new TaskCompletionSource<DictationField>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var source = HiddenFieldWindow();
        var original = new DictationField(FieldAccess.Writable, RuntimeId: [5, 1]);
        var other = original with { RuntimeId = [5, 2] };
        CancellationToken initialToken = default;
        var lookups = 0;
        await using var f = new WindowFixture(
            configure: capture => capture.ReturnSpeech = true,
            delivery: new DictationDeliveryService(clipboard, insertion) { RestoreClipboard = false },
            inspect: (_, _, token, stage, _) =>
            {
                lookups++;
                if (stage == FieldProbeStage.Initial) initialToken = token;
                return stage == FieldProbeStage.Initial ? first.Task : Task.FromResult(other);
            });
        await f.ReadyAsync();
        f.Foreground = source.Handle;
        f.Transcription.SampleHandler = (_, _) => Task.FromResult("тест");
        f.Press(PushToTalkSource.Keyboard);
        await WaitUntil(() => f.Window.IsRecording);
        if (scenario is "late" or "cancel")
        {
            var finish = scenario == "late" ? f.ReleaseAsync(PushToTalkSource.Keyboard) : f.CancelAsync();
            Assert.True(initialToken.IsCancellationRequested);
            first.SetResult(other);
            await finish;
        }
        else
        {
            first.SetResult(scenario switch
            {
                "sensitive" => new DictationField(FieldAccess.Sensitive),
                "unknown" => default,
                // Сообщение об отпускании могло задержаться в очереди диспетчера.
                "late-dispatch" => other with { ObservedAt = long.MaxValue },
                _ => original
            });
            await f.ReleaseAsync(PushToTalkSource.Keyboard);
        }
        Assert.Empty(insertion.Inserted);
        Assert.Equal(copies, clipboard.Copies);
        if (copies == 0) Assert.Equal(1, lookups);
        if (scenario != "cancel") Assert.Equal(1, f.Transcription.SampleCalls);
    });

    [Fact]
    public Task Finishing_previous_take_does_not_disarm_the_next_released_take() => dispatcher.RunAsync(async () =>
    {
        await using var f = new WindowFixture(configure: capture => capture.ReturnSpeech = true,
            delivery: new DictationDeliveryService(new NullClipboard(), new RecordingInsertion()));
        await f.ReadyAsync();
        var first = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Transcription.SampleHandler = (call, _) => call == 1 ? first.Task : second.Task;
        f.Press(PushToTalkSource.Mouse);
        var releaseA = f.ReleaseAsync(PushToTalkSource.Mouse);
        await WaitUntil(() => f.Transcription.SampleCalls == 1);
        f.Press(PushToTalkSource.Mouse);
        var releaseB = f.ReleaseAsync(PushToTalkSource.Mouse);
        await WaitUntil(() => f.Transcription.SampleCalls == 2);
        first.SetResult("первый");
        try
        {
            await releaseA.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, f.Window.ActiveTakeCount);
            Assert.Equal(0, f.DisarmCount);
        }
        finally { second.SetResult("второй"); }
        await releaseB.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, f.DisarmCount);
    });

    [Fact]
    public Task New_recording_starts_while_previous_is_recognizing_and_inserts_in_order_to_own_windows() =>
        dispatcher.RunAsync(async () =>
        {
            var insertion = new RecordingInsertion();
            await using var f = new WindowFixture(
                configure: capture => capture.ReturnSpeech = true,
                delivery: new DictationDeliveryService(new NullClipboard(), insertion) { RestoreClipboard = false });
            await f.ReadyAsync();
            var firstGate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            f.Transcription.SampleHandler = (call, _) => call == 1 ? firstGate.Task : Task.FromResult("второй");

            f.Foreground = 111;
            f.Press(PushToTalkSource.Keyboard);
            var firstRelease = f.ReleaseAsync(PushToTalkSource.Keyboard);
            await WaitUntil(() => f.Transcription.SampleCalls == 1);

            // Первая фраза ещё распознаётся — вторая запись разрешена и берёт своё окно-цель.
            Assert.True(f.Window.IsProcessing);
            Assert.True(f.Window.CanStartRecording);
            f.Foreground = 222;
            f.Press(PushToTalkSource.Keyboard);
            Assert.True(f.Window.IsRecording);
            Assert.Equal((nint)222, f.Window.CurrentTargetWindow);
            var secondRelease = f.ReleaseAsync(PushToTalkSource.Keyboard);
            await WaitUntil(() => f.Transcription.SampleCalls == 2);

            // Вторая уже распознана, но вставлять её нельзя раньше первой.
            await Task.Delay(100);
            Assert.True(insertion.Inserted.IsEmpty);

            firstGate.SetResult("первый");
            await Task.WhenAll(firstRelease, secondRelease).WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(
                [("первый", (nint)111), ("второй", (nint)222)],
                insertion.Inserted.ToArray());
            Assert.Equal(2, f.Capture.StartCount);
            Assert.False(f.Window.IsProcessing);
            Assert.Equal(0, f.Window.ActiveTakeCount);
        });

    [Fact]
    public Task Failure_of_one_take_does_not_break_the_next() => dispatcher.RunAsync(async () =>
    {
        var insertion = new RecordingInsertion();
        await using var f = new WindowFixture(
            configure: capture => capture.ReturnSpeech = true,
            delivery: new DictationDeliveryService(new NullClipboard(), insertion) { RestoreClipboard = false });
        await f.ReadyAsync();
        f.Transcription.SampleHandler = (call, _) =>
            call == 1 ? throw new InvalidOperationException("сбой модели") : Task.FromResult("после сбоя");

        f.Press(PushToTalkSource.Keyboard);
        await f.ReleaseAsync(PushToTalkSource.Keyboard);
        f.Press(PushToTalkSource.Keyboard);
        await f.ReleaseAsync(PushToTalkSource.Keyboard);

        Assert.Equal(["после сбоя"], insertion.Inserted.Select(item => item.Text).ToArray());
        Assert.Equal(0, f.Window.ActiveTakeCount);
    });

    [Fact]
    public Task Slow_start_shows_connecting_label_only_after_threshold() => dispatcher.RunAsync(async () =>
    {
        await using var f = new WindowFixture(); await f.ReadyAsync();
        var gate = f.Capture.Block("start");
        var start = f.Window.ToggleRecordingAsync();
        try
        {
            await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            // До порога подписи нет: компактное состояние.
            Assert.Equal(CapsuleVisualStateKind.Arming, f.Window.CurrentVisualKind);
            Assert.Null(f.Window.CurrentVisualLabel);
            await WaitUntil(() => f.Window.CurrentVisualLabel == "Подключаю");
            Assert.Equal(CapsuleVisualStateKind.Recognizing, f.Window.CurrentVisualKind);
        }
        finally { gate.Release.Set(); }
        await start;
        Assert.Equal(CapsuleVisualStateKind.Listening, f.Window.CurrentVisualKind);
        await f.CancelAsync();
    });

    [Fact]
    public Task Queued_mouse_press_cannot_drift_to_the_next_window() => dispatcher.RunAsync(async () =>
    {
        await using var f = new WindowFixture();
        await f.ReadyAsync();
        var original = f.Foreground;
        var press = new PushToTalkEventArgs(System.Diagnostics.Stopwatch.GetTimestamp(), 0, new PressTarget(original, 42, 101));
        f.Foreground = 2345;
        typeof(MainWindow).GetMethod("OnMouseHotkeyPressed", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(f.Window, [null, press]);
        Assert.Equal(original, f.Window.CurrentTargetWindow);
        await f.CancelAsync();
    });

    [Fact]
    public Task Mouse_press_distinguishes_movement_and_release_from_an_intervening_action() => dispatcher.RunAsync(async () =>
    {
        using var source = HiddenFieldWindow();
        uint? tick = 15;
        using var watch = new FieldFocusWatch((uint)Environment.ProcessId, source.Handle, () => tick);
        watch.CheckHeldInput();
        watch.NoteMovement(42);
        tick = 42;
        watch.CheckHeldInput();
        Assert.False(watch.InterveningInput);
        tick = 101;
        watch.CheckHeldInput();
        Assert.True(watch.InterveningInput);
        using var click = new FieldFocusWatch((uint)Environment.ProcessId, source.Handle, () => tick);
        click.NoteAction();
        click.NoteMovement(125);
        click.CheckHeldInput();
        Assert.True(click.InterveningInput);
        await Task.CompletedTask;
    });

    [Fact]
    public async Task Slow_return_probe_leaves_capacity_for_first_press_and_final_check()
    {
        var probes = new FieldProbeLimiter();
        var field = new DictationField(FieldAccess.Writable, (nint)1, [1, 2]);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        var held = probes.RunAsync(7, () =>
        {
            started.SetResult();
            resume.Wait(TimeSpan.FromSeconds(5));
            return field;
        }, CancellationToken.None, FieldProbeStage.Return);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(FieldAccess.Unknown, (await held).Access);
            var second = await probes.RunAsync(7, () => field, CancellationToken.None, FieldProbeStage.Return);
            Assert.Equal(FieldAccess.Unknown, second.Access);
            foreach (var stage in new[] { FieldProbeStage.Initial, FieldProbeStage.Confirmation })
            {
                var pooled = false;
                var result = await probes.RunAsync(7, () =>
                {
                    pooled = Thread.CurrentThread.IsThreadPoolThread;
                    return field;
                }, CancellationToken.None, stage);
                Assert.Equal(field.Access, result.Access);
                Assert.False(pooled);
            }
        }
        finally { resume.Set(); }
    }

    [Theory]
    [InlineData("same", true)]
    [InlineData("different", false)]
    [InlineData("password", false)]
    [InlineData("unknown", false)]
    [InlineData("interrupted", false)]
    [InlineData("click", false)]
    [InlineData("new-key", false)]
    public Task Separate_focus_episodes_require_verified_return_between_them(string scenario, bool expected) =>
        dispatcher.RunAsync(async () =>
    {
        using var source = HiddenFieldWindow();
        var pid = (uint)Environment.ProcessId;
        uint input = 42;
        using var pointer = new FieldFocusWatch(pid, source.Handle, () => input);
        using var watch = new FieldFocusWatch(pid, source.Handle, () => input, pointer: pointer);
        var field = new DictationField(FieldAccess.Writable, source.Handle, [7, 5])
            { ProviderProcess = pid, ObservedAt = 100, FocusSampleTick = 100 };
        var probes = 0;
        watch.TrackReturns(field, () =>
        {
            probes++;
            if (scenario == "interrupted") watch.ObserveFocusChange(190, true);
            return Task.FromResult(scenario switch
            {
                "different" => field with { RuntimeId = [7, 6] },
                "password" => field with { Access = FieldAccess.Sensitive },
                "unknown" => default,
                _ => field
            });
        });
        watch.ObserveFocusChange(120, true);
        watch.ObserveFocusChange(160, true);
        await WaitUntil(() => probes == 1);
        if (scenario == "click") pointer.NoteAction();
        if (scenario == "new-key") input++;
        watch.ObserveFocusChange(2120, true);
        watch.NoteRelease(System.Diagnostics.Stopwatch.GetTimestamp());
        Assert.Equal(expected, watch.CanResume(field));
        Assert.True(watch.Changed);
        await Task.Delay(130);
        Assert.Equal(1, probes);
    });

    [Fact]
    public Task A_transient_document_during_recording_does_not_join_two_separate_blurs() =>
        dispatcher.RunAsync(async () =>
    {
        using var source = HiddenFieldWindow();
        var pid = (uint)Environment.ProcessId;
        using var pointer = new FieldFocusWatch(pid, source.Handle, () => 42);
        using var watch = new FieldFocusWatch(pid, source.Handle, () => 42, pointer: pointer);
        var field = new DictationField(FieldAccess.Writable, source.Handle, [7, 5])
            { ProviderProcess = pid, ObservedAt = 100, FocusSampleTick = 100, ControlTypeId = 50004 };
        var probes = 0;
        watch.TrackReturns(field, () => Task.FromResult(++probes == 1
            ? field with { Access = FieldAccess.ReadOnly, RuntimeId = [7, 1], ControlTypeId = 50030 }
            : field));
        watch.ObserveFocusChange(115, true);
        await WaitUntil(() => probes == 2);
        watch.ObserveFocusChange(2120, true);
        watch.NoteReleaseAt(2300);
        Assert.True(watch.CanResume(field));
        Assert.Equal(2, probes);
    });

    [Theory]
    [InlineData("motion", true)]
    [InlineData("click", false)]
    [InlineData("keyboard", false)]
    [InlineData("old", false)]
    [InlineData("unknown", false)]
    [InlineData("no-sample", false)]
    [InlineData("stale", false)]
    public Task Only_a_fresh_passive_editor_event_can_restart_verification(string scenario, bool expected) =>
        dispatcher.RunAsync(() =>
    {
        using var source = HiddenFieldWindow();
        var pid = (uint)Environment.ProcessId;
        uint input = 42;
        using var pointer = new FieldFocusWatch(pid, source.Handle, () => input);
        using var watch = new FieldFocusWatch(pid, source.Handle, () => input, trackForeground: true, pointer: pointer);
        var field = new DictationField(FieldAccess.Writable, source.Handle, [7, 5])
            { ProviderProcess = pid, ObservedAt = 100, FocusSampleTick = 100 };
        if (scenario != "no-sample") watch.NoteSample(field);
        watch.NoteReleaseAt(250);
        if (scenario == "old") watch.ObserveFocusChange(280, true);
        var version = watch.FocusVersion;
        if (scenario != "old") watch.ObserveFocusChange(scenario == "stale" ? 200u : 280u, scenario != "unknown");
        if (scenario == "click") pointer.NoteAction();
        if (scenario == "keyboard") pointer.NoteAction(FieldInputAction.Keyboard);
        pointer.NoteMovement(++input);
        Assert.Equal(expected, watch.EditorInterruptedSince(version) && watch.CanResume(field));
        Assert.False(watch.EditorInterruptedSince(watch.FocusVersion));
        return Task.CompletedTask;
    });

    [Fact]
    public void Small_motion_after_a_completed_click_keeps_its_original_hit_test_point_only_once()
    {
        var click = new RecentFieldClick();
        click.Begin(-1800, 740, uint.MaxValue - 50);
        click.Observe(-1800, 740, release: true);
        click.Observe(-1798, 739, release: false);
        Assert.Equal(new PressClick(-1800, 740, uint.MaxValue - 50, 60), click.Take(-1797, 737, 60));
        Assert.Null(click.Take(-1797, 737, 60));
    }

    [Theory]
    [InlineData(true, 2, 50)]
    [InlineData(false, 5, 50)]
    [InlineData(false, 2, 201)]
    public void Drag_large_motion_and_old_click_do_not_authorize_late_focus(bool drag, int distance, uint age)
    {
        var click = new RecentFieldClick();
        click.Begin(0, 740, 100);
        if (!drag) click.Observe(0, 740, release: true);
        click.Observe(distance, 740, release: false);
        Assert.Null(click.Take(0, 740, 100 + age));
    }

    [Fact]
    public Task Release_of_a_stationary_click_can_finish_after_mouse_ptt_but_drag_or_new_input_cannot() =>
        dispatcher.RunAsync(() =>
    {
        using var source = HiddenFieldWindow();
        uint tick = 17;
        using var pointer = new FieldFocusWatch((uint)Environment.ProcessId, source.Handle, () => tick,
            click: new PressClick(-1700, 400, uint.MaxValue - 23, tick));
        pointer.NoteLeftRelease(-1700, 400, tick = 66);
        pointer.CheckHeldInput();
        Assert.False(pointer.InterveningInput);
        pointer.NoteLeftRelease(-1680, 400, tick = 80);
        pointer.CheckHeldInput();
        Assert.True(pointer.InterveningInput);
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData("same", true)]
    [InlineData("mismatch", false)]
    [InlineData("late", false)]
    [InlineData("again", false)]
    [InlineData("click", false)]
    public Task Delayed_click_focus_requires_the_same_hit_test_and_one_timely_event(string scenario, bool expected) =>
        dispatcher.RunAsync(async () =>
    {
        using var source = HiddenFieldWindow();
        var pid = (uint)Environment.ProcessId;
        using var pointer = new FieldFocusWatch(pid, source.Handle, () => 100, click: new PressClick(10, 20, 70, 100));
        using var watch = new FieldFocusWatch(pid, source.Handle, () => 100, pointer: pointer);
        var field = new DictationField(FieldAccess.Writable, source.Handle, [7, 5])
        {
            ProviderProcess = pid, ObservedAt = 200, FocusSampleTick = 180, ClickConfirmed = scenario != "mismatch"
        };
        var first = scenario == "late" ? 165u : 100u;
        pointer.ObserveFocusChange(first, true);
        watch.ObserveFocusChange(first, true);
        if (scenario == "again") { pointer.ObserveFocusChange(140, true); watch.ObserveFocusChange(140, true); }
        if (scenario == "click") pointer.NoteAction();
        Assert.Equal(expected, !pointer.RejectsOrigin(field));
        Assert.Equal(expected, await watch.ConfirmInitialAsync(field, false));
        if (expected)
        {
            watch.ObserveFocusChange(250, true);
            watch.ObserveFocusChange(370, true);
            watch.NoteRelease(System.Diagnostics.Stopwatch.GetTimestamp());
            Assert.True(watch.CanResume(field));
            Assert.Equal(86, watch.RemainingSettleMs(380));
        }
    });

    [Theory]
    [InlineData("returned", true)]
    [InlineData("wrap", true)]
    [InlineData("keyboard", false)]
    [InlineData("click", false)]
    [InlineData("unknown-input", false)]
    [InlineData("no-return", false)]
    [InlineData("second", false)]
    [InlineData("unknown-focus", false)]
    [InlineData("overdue", false)]
    [InlineData("prior-blur", false)]
    [InlineData("no-sample", false)]
    [InlineData("before-release", false)]
    [InlineData("two-windows", false)]
    [InlineData("zero-window", false)]
    [InlineData("queued-before-release", false)]
    [InlineData("debounce", true)]
    public Task Passive_overlay_after_release_requires_one_verified_return(string scenario, bool allowed) =>
        dispatcher.RunAsync(() =>
    {
        using var source = HiddenFieldWindow();
        var pid = (uint)Environment.ProcessId;
        uint input = 42;
        using var pointer = new FieldFocusWatch(pid, source.Handle, () => input);
        using var watch = new FieldFocusWatch(pid, source.Handle, () => input, trackForeground: true, pointer: pointer);
        uint left = scenario == "wrap" ? uint.MaxValue - 320 : 900;
        var field = new DictationField(FieldAccess.Writable, source.Handle, [7, 5])
            { ProviderProcess = pid, ObservedAt = 100, FocusSampleTick = left - 400, ProcessFromWindow = true };
        if (scenario != "no-sample") watch.NoteSample(field);
        if (scenario == "prior-blur") watch.ObserveFocusChange(left - 50, true);
        if (scenario is not ("before-release" or "debounce"))
            watch.NoteReleaseAt(scenario == "queued-before-release" ? left + 50 : left - 50);
        watch.ObserveForeground(false, left, scenario == "zero-window" ? 0 : 555);
        watch.ObserveFocusChange(left, true);
        if (scenario == "two-windows") watch.ObserveForeground(false, left + 30, 556);
        if (scenario == "returned")
        {
            Assert.True(watch.CanWaitForOverlay(555, left + 733));
            Assert.False(watch.CanWaitForOverlay(556, left + 733));
            Assert.False(watch.CanWaitForOverlay(555, left + 1000));
        }
        if (scenario == "before-release") watch.NoteReleaseAt(left + 50);
        if (scenario == "debounce") watch.NoteReleaseAt(left - 20);
        if (scenario == "click") pointer.NoteAction();
        if (scenario == "keyboard") pointer.NoteAction(FieldInputAction.Keyboard);
        if (scenario == "unknown-input") input++;
        var back = unchecked(left + (scenario == "overdue" ? 1001u : 734u));
        if (scenario != "no-return")
        {
            watch.ObserveForeground(true, back);
            watch.ObserveFocusChange(back, scenario != "unknown-focus");
            watch.ObserveFocusChange(back + 16, true);
        }
        if (scenario == "second")
        {
            watch.ObserveForeground(false, back + 24, 555);
            watch.ObserveForeground(true, back + 35);
        }
        Assert.Equal(allowed, watch.CanResume(field));
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData("late-event", "Writable", 2)]
    [InlineData("unready", "Writable", 2)]
    [InlineData("group", "Writable", 2)]
    [InlineData("different", "Unknown", 1)]
    [InlineData("password", "Sensitive", 1)]
    [InlineData("click", "Unknown", 1)]
    [InlineData("readonly", "Unknown", 1)]
    [InlineData("unstable", "Unknown", 2)]
    public Task Return_probe_requires_quiet_original_editor(string scenario, string expected, int count) =>
        dispatcher.RunAsync(async () =>
    {
        using var source = HiddenFieldWindow();
        var pid = (uint)Environment.ProcessId;
        using var pointer = new FieldFocusWatch(pid, source.Handle, () => 42);
        using var watch = new FieldFocusWatch(pid, source.Handle, () => 42, trackForeground: true, pointer: pointer);
        uint now = unchecked((uint)Environment.TickCount);
        var field = new DictationField(FieldAccess.Writable, source.Handle, [7, 5])
        {
            ProviderProcess = pid, ObservedAt = 100, FocusSampleTick = now - 1200,
            ControlTypeId = System.Windows.Automation.ControlType.Edit.Id
        };
        watch.NoteSample(field);
        watch.NoteReleaseAt(now - 1000);
        watch.ObserveForeground(false, now - 850, 555);
        watch.ObserveFocusChange(now - 850, true);
        watch.ObserveForeground(true, now - 116);
        watch.ObserveFocusChange(now - 116, true);
        int calls = 0;
        Task<DictationField> Probe()
        {
            calls++;
            if (scenario == "unstable" || scenario == "late-event" && calls == 1)
                watch.ObserveFocusChange(unchecked((uint)Environment.TickCount), true);
            if (scenario == "click") pointer.NoteAction();
            return Task.FromResult(scenario switch
            {
                "different" => field with { RuntimeId = [7, 6] },
                "password" => new DictationField(FieldAccess.Sensitive),
                "readonly" => field with { Access = FieldAccess.ReadOnly },
                "unready" when calls == 1 => default,
                "group" when calls == 1 => field with { Access = FieldAccess.ReadOnly,
                    ControlTypeId = System.Windows.Automation.ControlType.Group.Id },
                _ => field
            });
        }
        Assert.Equal(expected, (await watch.VerifyReturnedEditorAsync(field, Probe, CancellationToken.None)).ToString());
        Assert.Equal(count, calls);
        Assert.False(watch.ReturnDisturbed);
        if (expected == "Writable")
        {
            // Второй blur произошёл уже после закрытия первого эпизода.
            watch.ObserveFocusChange(now + 370, true);
            watch.ObserveFocusChange(now + 435, true);
            Assert.True(watch.ReturnDisturbed);
            Assert.True(watch.CanResume(field));
            watch.ObserveFocusChange(now + 591, true);
            Assert.False(watch.CanResume(field));
        }
    });

    [Theory]
    [InlineData("same", true)]
    [InlineData("twice", false)]
    [InlineData("stale", false)]
    [InlineData("no-return", false)]
    [InlineData("long", false)]
    [InlineData("click", false)]
    [InlineData("unknown", false)]
    public Task Queued_editor_blur_and_single_overlay_have_independent_durations(string scenario, bool expected) =>
        dispatcher.RunAsync(() =>
    {
        using var source = HiddenFieldWindow();
        var pid = (uint)Environment.ProcessId;
        using var pointer = new FieldFocusWatch(pid, source.Handle, () => 42);
        using var watch = new FieldFocusWatch(pid, source.Handle, () => 42, pointer: pointer);
        var field = new DictationField(FieldAccess.Writable, source.Handle, [7, 5])
            { ProviderProcess = pid, ObservedAt = 100, FocusSampleTick = 100 };
        watch.NoteSample(field);
        watch.ObserveFocusChange(120, true);
        if (scenario != "no-return") watch.ObserveFocusChange(180, scenario != "unknown");
        if (scenario == "click") pointer.NoteAction();
        var left = scenario == "stale" ? 2120u : 350u;
        watch.ObserveForeground(false, left);
        watch.ObserveFocusChange(left, true);
        var returned = left + (scenario == "long" ? 230u : 40u);
        watch.ObserveForeground(true, returned);
        watch.ObserveFocusChange(returned, true);
        if (scenario == "twice") { watch.ObserveForeground(false, 400); watch.ObserveForeground(true, 420); }
        watch.NoteRelease(System.Diagnostics.Stopwatch.GetTimestamp());
        Assert.Equal(expected, watch.CanResume(field));
        return Task.CompletedTask;
    });

    [Fact]
    public Task Pending_return_uses_only_the_unspent_settle_time_and_keeps_ambiguity() =>
        dispatcher.RunAsync(async () =>
    {
        using var source = HiddenFieldWindow();
        using var watch = new FieldFocusWatch((uint)Environment.ProcessId, source.Handle, () => 42u);
        Assert.Equal(0, watch.RemainingSettleMs(12));
        watch.ObserveFocusChange(uint.MaxValue - 19, true);
        watch.NoteRelease(System.Diagnostics.Stopwatch.GetTimestamp());
        Assert.Equal(76, watch.RemainingSettleMs(0));
        Assert.Equal(0, watch.RemainingSettleMs(76));
        Assert.Equal(0, watch.RemainingSettleMs(300));
        watch.ObserveFocusChange(15, false);
        Assert.Equal(0, watch.RemainingSettleMs(16));
        Assert.True(watch.Changed);
        await Task.CompletedTask;
    });

    [Theory]
    [InlineData("motion", true)]
    [InlineData("click", false)]
    [InlineData("keyboard", false)]
    public Task Own_button_and_motion_across_release_do_not_hide_an_intervening_action(string scenario, bool expected) =>
        dispatcher.RunAsync(async () =>
    {
        using var source = HiddenFieldWindow();
        var pid = (uint)Environment.ProcessId;
        uint input = 42;
        using var pointer = new FieldFocusWatch(pid, source.Handle, () => input);
        using var watch = new FieldFocusWatch(pid, source.Handle, () => input, pointer: pointer);
        var field = new DictationField(FieldAccess.Writable, source.Handle, [7, 5])
            { ProviderProcess = pid, ObservedAt = 100, FocusSampleTick = 100, ProcessFromWindow = true };
        pointer.NoteTrigger(++input);
        pointer.CheckHeldInput();
        pointer.NoteMovement(++input);
        pointer.NoteMovement(input + 1);
        pointer.CheckHeldInput();
        Assert.False(pointer.InterveningInput);
        input += 4;
        pointer.NoteTrigger(input);
        watch.ObserveFocusChange(160, true);
        watch.NoteRelease(System.Diagnostics.Stopwatch.GetTimestamp());
        using var delivery = new FieldFocusWatch(pid, source.Handle, () => input, pointer: pointer);
        if (scenario == "click") pointer.NoteAction();
        pointer.NoteMovement(++input);
        if (scenario == "keyboard") input++;
        Assert.Equal(expected, watch.CanResume(field));
        Assert.Equal(!expected, delivery.Invalidated(field));
        await Task.CompletedTask;
    });

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public Task Delayed_movement_sample_survives_a_burst_across_release(bool wrap, bool whileHeld) =>
        dispatcher.RunAsync(async () =>
    {
        using var source = HiddenFieldWindow();
        var pid = (uint)Environment.ProcessId;
        uint input = wrap ? uint.MaxValue - 5 : 10;
        using var pointer = new FieldFocusWatch(pid, source.Handle, () => input);
        using var watch = new FieldFocusWatch(pid, source.Handle, () => input, pointer: pointer);
        var field = new DictationField(FieldAccess.Writable, source.Handle, [7, 5])
            { ProviderProcess = pid, ObservedAt = 100, FocusSampleTick = 100, ProcessFromWindow = true };
        pointer.NoteTrigger(++input);
        ++input;
        if (whileHeld)
        {
            for (uint i = 0; i < 8; i++) pointer.NoteMovement(unchecked(input + i));
            pointer.CheckHeldInput();
            Assert.False(pointer.InterveningInput);
        }
        input = unchecked(input + 9);
        pointer.NoteTrigger(input);
        watch.NoteRelease(System.Diagnostics.Stopwatch.GetTimestamp());
        using var delivery = new FieldFocusWatch(pid, source.Handle, () => input, pointer: pointer);
        input++;
        for (uint i = 0; i < 10; i++) pointer.NoteMovement(input + 2 * i);
        Assert.True(watch.CanResume(field));
        Assert.False(delivery.Invalidated(field));
        input++;
        Assert.False(watch.CanResume(field));
        Assert.True(delivery.Invalidated(field));
        pointer.NoteAction();
        pointer.NoteMovement(++input);
        Assert.False(watch.CanResume(field));
        Assert.True(delivery.Invalidated(field));
        await Task.CompletedTask;
    });

    [Fact]
    public void Delayed_movement_sample_does_not_mask_keyboard_or_unknown_trigger()
    {
        uint input = 40;
        using var pointer = new FieldFocusWatch(0, 0, () => input);
        pointer.NoteTrigger(++input);
        pointer.NoteTrigger(45);
        pointer.CheckHeldInput();
        Assert.False(pointer.InterveningInput);
        pointer.NoteTrigger(95);
        input = 45;
        pointer.CheckHeldInput();
        Assert.Equal(FieldInputAction.UnmatchedInput, pointer.FirstAction);
        pointer.NoteMovement(input);
        Assert.False(pointer.IsMovement(input));
        using var other = new FieldFocusWatch(0, 0, () => input);
        other.NoteMovement(input);
        other.NoteAction(FieldInputAction.Keyboard);
        other.NoteAction();
        Assert.Equal(FieldInputAction.Keyboard, other.FirstAction);
        Assert.False(other.IsMovement(input));
    }

    [Fact]
    public void New_input_marks_each_pending_take_once_and_does_not_poison_the_next_one()
    {
        using var first = new FieldFocusWatch(0, 0);
        using var second = new FieldFocusWatch(0, 0);
        using var third = new FieldFocusWatch(0, 0);
        second.IncludePendingInputs([first]);
        third.IncludePendingInputs([first, second]);
        third.NoteMovement(120);
        Assert.False(first.InterveningInput);
        third.NoteAction();
        foreach (var watch in new[] { first, second, third })
        {
            Assert.Equal(1, watch.ActionVersion);
            Assert.Equal(FieldInputAction.Button, watch.FirstAction);
        }
        using var next = new FieldFocusWatch(0, 0);
        next.IncludePendingInputs([first]);
        Assert.False(next.InterveningInput);
    }

    [Fact]
    public void Keyboard_activation_ignores_only_repeats_until_the_first_release()
    {
        const int space = 0x20;
        using var watch = new FieldFocusWatch(0, 0, () => 100);
        watch.TrackHeldShortcut(space);
        for (var i = 0; i < 100; i++) watch.ObserveKey(space, down: true);
        watch.ObserveKey(0xA2, down: false);
        watch.ObserveKey(space, down: true);
        Assert.False(watch.InterveningInput);
        watch.ObserveKey(space, down: false);
        watch.ObserveKey(space, down: true);
        Assert.Equal(FieldInputAction.Keyboard, watch.FirstAction);

        using var late = new FieldFocusWatch(0, 0, () => 100);
        late.TrackHeldShortcut(space);
        late.NoteReleaseAt(100);
        late.ObserveKey(space, down: true);
        Assert.True(late.InterveningInput);
    }

    [Fact]
    public void Native_editor_rejects_a_new_caret_click_typing_and_a_focus_round_trip()
    {
        foreach (var action in new[] { "motion", "click", "keyboard", "return" })
        {
            using var pointer = new FieldFocusWatch(0, 0, () => 41);
            using var recording = new FieldFocusWatch(0, 0, () => 41, pointer: pointer);
            var take = new TakeContext(1, 1, 123, CancellationToken.None)
            {
                QueueFocus = pointer, RecordingFocus = recording,
                InitialFieldCheck = Task.FromResult(new DictationField(FieldAccess.Writable, 42))
            };
            try
            {
                take.Release(System.Diagnostics.Stopwatch.GetTimestamp());
                if (action == "click") pointer.NoteAction();
                if (action == "keyboard") recording.NoteAction(FieldInputAction.Keyboard);
                if (action == "return")
                {
                    recording.ObserveFocusChange(100, true);
                    recording.ObserveFocusChange(120, true);
                }
                pointer.NoteMovement(300);
                Assert.Equal(action == "motion", take.OriginUninterrupted);
            }
            finally { take.Dispose(); }
        }
    }

    [Fact]
    public void High_rate_motion_keeps_every_observed_millisecond_in_the_input_lag_window()
    {
        uint tick = uint.MaxValue - 19;
        using var pointer = new FieldFocusWatch(0, 0, () => tick);
        tick++;
        for (uint i = 0; i <= 32; i++)
            pointer.NoteMovement(unchecked(tick + i));
        pointer.CheckHeldInput();
        Assert.False(pointer.InterveningInput);
        Assert.True(pointer.IsMovement(tick));
        pointer.NoteMovement(unchecked(tick + 33));
        Assert.False(pointer.IsMovement(tick));
        pointer.NoteAction(FieldInputAction.Keyboard);
        Assert.False(pointer.IsMovement(unchecked(tick + 33)));
    }

    [Fact]
    public void Movement_history_expires_and_never_accepts_a_gap_or_unknown_input()
    {
        using var pointer = new FieldFocusWatch(0, 0, () => 10);
        Assert.False(pointer.IsMovement(null));
        Assert.False(pointer.IsMovement(0));
        pointer.NoteMovement(41);
        pointer.NoteMovement(45);
        pointer.NoteMovement(47);
        pointer.NoteMovement(48);
        Assert.True(pointer.IsMovement(41));
        Assert.False(pointer.IsMovement(44));
        pointer.NoteMovement(99);
        Assert.False(pointer.IsMovement(41));
        Assert.True(pointer.IsMovement(99));
    }

    [Fact]
    public Task Queued_mouse_press_rejects_virtual_focus_change_even_with_identical_hwnd() => dispatcher.RunAsync(async () =>
    {
        using var source = HiddenFieldWindow();
        var pid = (uint)Environment.ProcessId;
        using var watch = new FieldFocusWatch(pid, source.Handle, nativeMessageLoop: true);
        var press = new PressTarget(source.Handle, pid, source.Handle) { QueueWatch = watch };
        Assert.True(press.Matches(source.Handle, pid, source.Handle));
        NotifyWinEvent(0x8005, source.Handle, -4, 0);
        await WaitUntil(() => watch.Changed);
        Assert.False(press.Matches(source.Handle, pid, source.Handle));
        watch.Dispose();
        Assert.False(watch.Available);
    });

    [Fact]
    public Task Safe_switch_after_handoff_is_seen_by_recording_only() => dispatcher.RunAsync(async () =>
    {
        using var source = HiddenFieldWindow();
        var pid = (uint)Environment.ProcessId;
        using var queued = new FieldFocusWatch(pid, source.Handle, nativeMessageLoop: true);
        using var recording = new FieldFocusWatch(pid, source.Handle);
        queued.HandOffToRecording();
        await Task.Delay(50);
        NotifyWinEvent(0x8005, source.Handle, -4, 0);
        await WaitUntil(() => recording.Changed);
        Assert.False(queued.Changed);
    });

    private static async Task AssertCapsuleOpensToFullWidth(WindowFixture f)
    {
        await WaitUntil(() => f.Window.CurrentVisualKind == CapsuleVisualStateKind.Listening);
        Assert.Equal(128, f.Window.CapsuleWidthTarget);
        var deadline = DateTime.UtcNow.AddSeconds(1);
        while (Math.Abs(f.Window.CapsuleWidth - 128) > 0.5 && DateTime.UtcNow < deadline)
            await Task.Delay(20);
        Assert.InRange(f.Window.CapsuleWidth, 127.5, 128.5);
    }

    [Fact]
    public Task Press_while_inserted_capsule_is_visible_ends_with_full_width() => dispatcher.RunAsync(async () =>
    {
        await using var f = new WindowFixture(configure: capture => capture.ReturnSpeech = true, initialReducedMotion: false,
            delivery: new DictationDeliveryService(new NullClipboard(), new RecordingInsertion()) { RestoreClipboard = false });
        await f.ReadyAsync();
        f.Transcription.SampleHandler = (_, _) => Task.FromResult("текст");
        f.Press(PushToTalkSource.Keyboard);
        await f.ReleaseAsync(PushToTalkSource.Keyboard);
        await WaitUntil(() => f.Window.CurrentVisualKind == CapsuleVisualStateKind.Success &&
            Math.Abs(f.Window.CapsuleWidth - f.Window.CapsuleWidthTarget) < 0.5);
        f.Press(PushToTalkSource.Keyboard);
        await AssertCapsuleOpensToFullWidth(f);
        await f.CancelAsync();
    });

    [Fact]
    public Task Press_while_capsule_shows_recognizing_ends_with_full_width() => dispatcher.RunAsync(async () =>
    {
        await using var f = new WindowFixture(configure: capture => capture.ReturnSpeech = true, initialReducedMotion: false,
            delivery: new DictationDeliveryService(new NullClipboard(), new RecordingInsertion()) { RestoreClipboard = false });
        await f.ReadyAsync();
        var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Transcription.SampleHandler = (call, _) => call == 1 ? gate.Task : Task.FromResult("второй");
        f.Press(PushToTalkSource.Keyboard);
        var releaseA = f.ReleaseAsync(PushToTalkSource.Keyboard);
        await WaitUntil(() => f.Transcription.SampleCalls == 1 && f.Window.CurrentVisualKind == CapsuleVisualStateKind.Recognizing);
        await WaitUntil(() => Math.Abs(f.Window.CapsuleWidth - 76) < 0.5);
        f.Press(PushToTalkSource.Keyboard);
        try { await AssertCapsuleOpensToFullWidth(f); }
        finally { gate.SetResult("первый"); }
        await f.CancelAsync();
        await releaseA.WaitAsync(TimeSpan.FromSeconds(5));
    });

    [Fact]
    public Task First_press_with_hidden_window_ends_with_full_width() => dispatcher.RunAsync(async () =>
    {
        await using var f = new WindowFixture(initialReducedMotion: false); await f.ReadyAsync();
        Assert.False(f.Window.IsVisible);
        f.Press(PushToTalkSource.Keyboard);
        await AssertCapsuleOpensToFullWidth(f);
        await f.CancelAsync();
    });

    [Fact]
    public Task Fast_start_goes_straight_to_listening_without_connecting_label() => dispatcher.RunAsync(async () =>
    {
        await using var f = new WindowFixture(); await f.ReadyAsync();
        await f.Window.ToggleRecordingAsync();
        Assert.Equal(CapsuleVisualStateKind.Listening, f.Window.CurrentVisualKind);
        Assert.NotEqual("Подключаю", f.Window.CurrentVisualLabel);
        await f.CancelAsync();
    });

    [Fact]
    public Task Timestamps_reach_capture_and_short_tap_hides_quietly() => dispatcher.RunAsync(async () =>
    {
        await using var f = new WindowFixture(); await f.ReadyAsync();
        f.Press(PushToTalkSource.Mouse);
        await f.ReleaseAsync(PushToTalkSource.Mouse);

        Assert.NotEqual(0, f.Capture.LastPressTimestamp);
        Assert.True(f.Capture.LastReleaseTimestamp >= f.Capture.LastPressTimestamp);
        // Без речи короткий тап не оставляет красной ошибки.
        Assert.NotEqual(CapsuleVisualStateKind.Error, f.Window.CurrentVisualKind);
    });

    [Fact]
    public Task Press_after_a_take_released_while_its_start_was_queued_is_not_lost() => dispatcher.RunAsync(async () =>
    {
        await using var f = new WindowFixture(); await f.ReadyAsync();
        var stopGate = f.Capture.Block("stop");
        f.Press(PushToTalkSource.Keyboard);                          // C: старт сразу
        var releaseC = f.ReleaseAsync(PushToTalkSource.Keyboard);    // Stop(C) дописывает хвост
        await stopGate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));

        f.Press(PushToTalkSource.Keyboard);                          // A: старт ждёт в очереди
        Assert.False(f.Window.CanStartRecording);                    // A удерживается: новый старт запрещён
        var releaseA = f.ReleaseAsync(PushToTalkSource.Keyboard);    // A отпущена до конца своего старта
        Assert.True(f.Window.CanStartRecording);                     // отпущенная запись больше не блокирует

        f.Press(PushToTalkSource.Keyboard);                          // B: должна начаться
        Assert.Equal(3, f.Window.ActiveTakeCount);
        Assert.True(f.Window.IsRecording);
        Assert.Equal(2, f.Capture.TailCapCount);                     // хвост A и C обрезан нажатием
        var releaseB = f.ReleaseAsync(PushToTalkSource.Keyboard);

        stopGate.Release.Set();
        await Task.WhenAll(releaseC, releaseA, releaseB).WaitAsync(TimeSpan.FromSeconds(5));

        // Устройство отдаётся строго по очереди: Start(B) не обгоняет Stop(A).
        Assert.Equal(["start", "stop", "start", "stop", "start", "stop"],
            f.Capture.Calls.Where(call => call is "start" or "stop").ToArray());
        Assert.Equal(0, f.Window.ActiveTakeCount);
    });

    [Fact]
    public Task Held_take_blocks_new_start_until_it_is_released() => dispatcher.RunAsync(async () =>
    {
        await using var f = new WindowFixture(); await f.ReadyAsync();
        var gate = f.Capture.Block("start");
        f.Press(PushToTalkSource.Keyboard);
        try
        {
            await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(f.Window.CanStartRecording);
            Assert.Equal(0, f.Capture.TailCapCount);
        }
        finally { gate.Release.Set(); }
        await WaitUntil(() => f.Capture.Active);
        Assert.False(f.Window.CanStartRecording);
        await f.ReleaseAsync(PushToTalkSource.Keyboard);
        Assert.True(f.Window.CanStartRecording);
    });

    [Fact]
    public Task Cancelled_take_between_start_and_stop_check_is_finalized() => dispatcher.RunAsync(async () =>
    {
        await using var f = new WindowFixture(); await f.ReadyAsync();
        var window = f.Window;
        var take = new TakeContext(900, System.Diagnostics.Stopwatch.GetTimestamp(), 0, CancellationToken.None)
        {
            Phase = TakePhase.Recording,
            StartTask = Task.CompletedTask
        };
        take.ReleaseTimestamp = take.PressTimestamp + 1;
        take.Cancel(); // отменили после конца старта, до проверки в FinishPendingRecordingAsync
        var takes = (List<TakeContext>)typeof(MainWindow)
            .GetField("_activeTakes", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
        takes.Add(take);
        Assert.Equal(1, window.ActiveTakeCount);

        await (Task)typeof(MainWindow).GetMethod("FinishPendingRecordingAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(window, [take])!;

        Assert.Equal(0, window.ActiveTakeCount);
        Assert.Equal(TakePhase.Done, take.Phase);
        Assert.True(take.CaptureReleased.Task.IsCompleted);
    });

    [Fact]
    public Task Lost_capture_session_cancels_only_live_takes_not_the_ones_being_recognized() => dispatcher.RunAsync(async () =>
    {
        var insertion = new RecordingInsertion();
        await using var f = new WindowFixture(
            configure: capture => capture.ReturnSpeech = true,
            delivery: new DictationDeliveryService(new NullClipboard(), insertion) { RestoreClipboard = false });
        await f.ReadyAsync();
        var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Transcription.SampleHandler = (_, _) => gate.Task;

        f.Press(PushToTalkSource.Keyboard);
        var release = f.ReleaseAsync(PushToTalkSource.Keyboard);
        await WaitUntil(() => f.Transcription.SampleCalls == 1);

        f.Capture.EmitState(activeTakeCancelled: true); // сессия захвата потеряна, но звук этой записи уже получен
        gate.SetResult("распознано");
        await release.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(["распознано"], insertion.Inserted.Select(item => item.Text).ToArray());
    });

    [Fact]
    public Task A_saved_spelling_applies_only_to_the_next_take() => dispatcher.RunAsync(async () =>
    {
        var insertion = new RecordingInsertion();
        await using var f = new WindowFixture(configure: c => c.ReturnSpeech = true,
            delivery: new DictationDeliveryService(new NullClipboard(), insertion) { RestoreClipboard = false });
        await f.ReadyAsync();
        var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Transcription.SampleHandler = (_, _) => gate.Task;
        f.Press(PushToTalkSource.Keyboard);
        var release = f.ReleaseAsync(PushToTalkSource.Keyboard);
        await WaitUntil(() => f.Transcription.SampleCalls == 1);
        f.Window.UseCorrections(PersonalCorrections.Empty.With("тест", "переведи на английский пример")!);
        gate.SetResult("тест");
        await release.WaitAsync(TimeSpan.FromSeconds(5));
        f.Press(PushToTalkSource.Keyboard);
        await f.ReleaseAsync(PushToTalkSource.Keyboard);
        Assert.Equal(["тест", "переведи на английский пример"], insertion.Inserted.Select(x => x.Text).ToArray());
    });

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Условие не выполнилось за 5 с.");
            await Task.Delay(10);
        }
    }
}
