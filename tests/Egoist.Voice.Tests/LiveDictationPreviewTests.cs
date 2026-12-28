using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using Egoist.Voice.Services;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Egoist.Voice.Tests;

public sealed class LiveDictationPreviewTests
{
    [Fact]
    public void FractionalPreviewRetainsOnlyABoundedTail()
    {
        using var preview = new StreamingCaptureConverter(new WaveFormat(44100, 16, 1), previewOnly: true);
        var second = new byte[44100 * 2];
        var position = 0;
        for (var i = 0; i < 12; i++)
        {
            preview.Append(second);
            while (preview.ReadLiveSamples(position) is { } samples) position += samples.Length;
            Assert.InRange(preview.RetainedSampleBytes, 1, 17 * 4096 * 4);
        }
        Assert.InRange(position, 11 * 16000, 12 * 16000);
        Assert.Throws<InvalidOperationException>(() => preview.ReadLiveSamples(0));
        Assert.Throws<InvalidOperationException>(() => preview.Complete());
    }

    [Fact]
    public void ShortFractionalRateTakeCanPreviewBeforeTheFirstFinalBlock()
    {
        var format = WaveFormat.CreateIeeeFloatWaveFormat(44100, 1);
        var samples = Enumerable.Range(0, 35280).Select(i => 0.2f * (float)Math.Sin(i / 16d)).ToArray();
        var pcm = MemoryMarshal.AsBytes(samples.AsSpan()).ToArray();
        var buffer = new CaptureSessionBuffer(32000, 4, format);
        buffer.Begin(pcm.Length);
        buffer.Append(pcm);
        if (Core.VoiceRuntimeProfile.ModelName == "TinyASR")
            Assert.True(buffer.ReadLiveSamples(0) is { Length: >= 7680 });
        using var take = buffer.Complete();
        Assert.Null(buffer.ReadLiveSamples(0));
        var final = take.Convert(format);
        var reference = AudioCaptureService.ConvertToMono16Khz(pcm, format);
        Assert.True(MemoryMarshal.AsBytes(reference.AsSpan()).SequenceEqual(MemoryMarshal.AsBytes(final.AsSpan())));
    }

    [Theory]
    [InlineData(16000)]
    [InlineData(44100)]
    [InlineData(48000)]
    public void Reading_across_blocks_is_contiguous_and_leaves_the_final_flush_intact(int rate)
    {
        var format = WaveFormat.CreateIeeeFloatWaveFormat(rate, 1);
        using var converter = new StreamingCaptureConverter(format);
        var samples = Enumerable.Range(0, 3 * rate + 731).Select(i => (float)Math.Sin(i / 17d)).ToArray();
        var pcm = MemoryMarshal.AsBytes(samples.AsSpan()).ToArray();
        var preview = new List<float>();
        for (var start = 0; start < samples.Length; start += 1137)
        {
            converter.Append(pcm.AsSpan(start * 4, Math.Min(1137, samples.Length - start) * 4));
            while (converter.ReadLiveSamples(preview.Count) is { } part)
            {
                Assert.InRange(part.Length, 1, 8192);
                preview.AddRange(part);
                Array.Clear(part);
            }
        }
        Assert.True(preview.Count >= 32000);
        var final = converter.Complete();
        Assert.True(preview.SequenceEqual(final.Take(preview.Count)));
        var reference = AudioCaptureService.ConvertToMono16Khz(pcm, format);
        Assert.True(MemoryMarshal.AsBytes(reference.AsSpan()).SequenceEqual(MemoryMarshal.AsBytes(final.AsSpan())));
    }

    [Fact]
    public async Task Only_the_current_capture_is_readable_and_completion_is_still_published_once()
    {
        var microphone = new Microphone();
        using var capture = new AudioCaptureService(microphone, false, false, null, false,
            _ => new(microphone, null, "synthetic"), () => microphone.Now);
        var published = 0;
        capture.SamplesAvailable += (_, _) => published++;
        microphone.Push(0.1f);
        var pressed = microphone.Now;
        capture.Start(pressed);
        microphone.Push(0.2f);
        Assert.Null(capture.ReadLiveSamples(pressed - 1, 0));
        var first = Assert.IsType<float[]>(capture.ReadLiveSamples(pressed, 0));
        Assert.Equal(640, first.Length);
        Assert.Equal(0.1f, first[0]);
        Assert.Equal(0.2f, first[^1]);
        Assert.Null(capture.ReadLiveSamples(pressed, first.Length));
        Assert.Equal(0, published);
        var next = microphone.Now;
        capture.CapTail(next);
        Assert.Null(capture.ReadLiveSamples(pressed, 0));
        var completed = await capture.StopAsync(next, default).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(first, completed.Samples);
        Assert.Equal(1, published);
        capture.Start(next);
        microphone.Push(0.3f);
        Assert.Null(capture.ReadLiveSamples(pressed, 0));
        var second = Assert.IsType<float[]>(capture.ReadLiveSamples(next, 0));
        Assert.Equal(320, second.Length);
        Assert.All(second, sample => Assert.Equal(0.3f, sample));
        await capture.CancelAsync();
        Assert.Null(capture.ReadLiveSamples(next, 0));
        Assert.Equal(1, published);
    }

    [Fact]
    public async Task A_slow_push_cannot_block_stop_or_publish_into_a_newer_phrase()
    {
        using var gate = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var opens = 0;
        var first = new LiveTestSession(_ =>
        {
            entered.SetResult();
            gate.Wait(TimeSpan.FromSeconds(4));
            return "устарело";
        });
        var second = new LiveTestSession(s => s.Single() == 100 ? "новая фраза" : "пропущенная фраза");
        await using var preview = new LiveDictationPreview(() => ++opens == 1 ? first : second,
            (press, offset) => offset == 0 ? [press] : null);
        preview.Start(1, null);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            preview.Stop();
            Assert.Null(preview.Draft);
            for (var i = 2; i <= 100; i++) preview.Start(i, null);
            Assert.Equal(1, opens);
            Assert.False(first.Disposed);
            Assert.Equal(string.Empty, preview.Draft);
        }
        finally { gate.Set(); }
        await LiveTestSession.WaitUntilAsync(() => preview.Draft == "новая фраза");
        Assert.True(first.Disposed);
        Assert.Equal(2, opens);
        await preview.DisposeAsync();
        Assert.True(second.Disposed);
        Assert.Equal(0, first.Finishes + second.Finishes);
    }

    [Fact]
    public async Task Cold_start_retries_after_warmup_and_a_decode_failure_clears_the_preview()
    {
        var warming = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var opens = 0;
        var session = new LiveTestSession(_ => throw new InvalidOperationException("synthetic"));
        await using var preview = new LiveDictationPreview(() => ++opens == 1 ? null : session,
            (_, offset) => offset == 0 ? [0.1f] : null);
        preview.Start(10, warming.Task);
        await LiveTestSession.WaitUntilAsync(() => Volatile.Read(ref opens) == 1);
        warming.SetResult();
        await LiveTestSession.WaitUntilAsync(() => preview.Draft is null);
        Assert.True(session.Disposed);
        Assert.Equal(2, opens);
    }

    private sealed class Microphone : IWaveIn, IMicrophoneDeviceCatalog
    {
        internal long Now { get; private set; } = 5 * Stopwatch.Frequency;
        public WaveFormat WaveFormat { get; set; } = WaveFormat.CreateIeeeFloatWaveFormat(16000, 1);
        public event EventHandler<WaveInEventArgs>? DataAvailable;
        public event EventHandler<StoppedEventArgs>? RecordingStopped { add { } remove { } }
        public event EventHandler? DevicesChanged { add { } remove { } }
        public IReadOnlyList<MicrophoneDeviceInfo> GetActiveDevices() => [new("synthetic", "Synthetic", true)];
        public MMDevice OpenCaptureDevice(string? deviceId) => throw new NotSupportedException();
        public void StartRecording() { }
        public void StopRecording() { }
        public void Dispose() { }

        internal void Push(float value)
        {
            Now += Stopwatch.Frequency / 50;
            var bytes = MemoryMarshal.AsBytes(Enumerable.Repeat(value, 320).ToArray().AsSpan()).ToArray();
            DataAvailable?.Invoke(this, new(bytes, bytes.Length));
        }
    }
}

internal sealed class LiveTestSession(Func<float[], string> push) : ITinyAsrSession
{
    internal bool Disposed { get; private set; }
    internal int Finishes { get; private set; }
    public string Push(float[] samples) => push(samples);
    public string Finish() { Finishes++; return string.Empty; }
    public void Dispose() => Disposed = true;

    internal static async Task WaitUntilAsync(Func<bool> ready)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        while (!ready()) await Task.Delay(10, timeout.Token);
    }
}

[Collection("Actual capture window")]
public sealed class LiveDictationWindowTests(CaptureWindowDispatcher dispatcher)
{
    [Fact]
    public Task Revisions_never_change_or_activate_the_capsule_and_only_the_final_is_delivered() =>
        dispatcher.RunAsync(async () =>
        {
            using var host = HiddenEditor();
            var sink = new Sink();
            await using var f = await CreateWindowAsync(host, sink,
                (_, focus, _, _, _) => Task.FromResult(Editor(focus)));
            const string first = "Утро";
            const string revised = "Сегодня тёплое утро, на улице свежий воздух и яркое солнце";
            const string final = "Итоговая фраза";
            var available = 1;
            var session = new LiveTestSession(s => s[0] == 0 ? first : revised);
            var preview = new LiveDictationPreview(() => session, (_, offset) =>
                offset < Volatile.Read(ref available) ? [offset] : null);
            SetPreview(f.Window, preview);
            f.Transcription.SampleHandler = (_, _) => Task.FromResult(final);
            await f.Window.ToggleRecordingAsync();
            await LiveTestSession.WaitUntilAsync(() => preview.Draft == first);
            Assert.Null(f.Window.FindName("LiveDraft"));
            Assert.Equal(128, f.Window.CapsuleWidthTarget);
            Assert.False(f.Window.ShowActivated);
            Assert.False(f.Window.IsActive);
            Assert.Null(f.Window.CurrentVisualLabel);
            Assert.Empty(sink.Copied);
            Assert.Empty(sink.Inserted);
            Volatile.Write(ref available, 2);
            await LiveTestSession.WaitUntilAsync(() => preview.Draft == revised);
            Assert.Equal(128, f.Window.CapsuleWidthTarget);
            Assert.False(f.Window.IsActive);
            typeof(MainWindow).GetField("_recordingStartedUtc", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(f.Window, DateTime.UtcNow.AddSeconds(-75));
            var timer = Assert.IsType<TextBlock>(f.Window.FindName("RecordingTimerText"));
            await LiveTestSession.WaitUntilAsync(() => timer.IsVisible);
            Assert.Equal(172, f.Window.CapsuleWidthTarget);
            Assert.Empty(sink.Copied);
            Assert.Empty(sink.Inserted);
            var gate = f.Capture.Block("stop");
            var stopping = f.Window.ToggleRecordingAsync();
            try
            {
                await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
                Assert.Null(preview.Draft);
                Assert.Empty(sink.Copied);
                Assert.Empty(sink.Inserted);
            }
            finally { gate.Release.Set(); }
            await stopping;
            Assert.Equal(1, f.Transcription.SampleCalls);
            Assert.Equal(final, Assert.Single(sink.Copied));
            Assert.Equal(final, Assert.Single(sink.Inserted));
            Assert.Equal(0, session.Finishes);
        });

    [Theory]
    [InlineData("sensitive")]
    [InlineData("unknown")]
    [InlineData("readonly")]
    [InlineData("no-identity")]
    [InlineData("same-window-password")]
    [InlineData("password-during-pause")]
    [InlineData("another-field")]
    [InlineData("lost-focus")]
    [InlineData("cancel")]
    [InlineData("shutdown")]
    public Task Hidden_or_unconfirmed_editors_never_receive_a_preview(string scenario) =>
        dispatcher.RunAsync(async () =>
        {
            using var host = HiddenEditor();
            var sink = new Sink();
            var protectedDuringPause = false;
            await using var f = await CreateWindowAsync(host, sink, (_, focus, _, stage, _) =>
            {
                var field = scenario switch
                {
                    "sensitive" => new(FieldAccess.Sensitive),
                    "unknown" => default,
                    "readonly" => new(FieldAccess.ReadOnly, focus, [1]),
                    "no-identity" => new(FieldAccess.Writable),
                    "same-window-password" when stage == FieldProbeStage.Return => new(FieldAccess.Sensitive),
                    "password-during-pause" when protectedDuringPause => new(FieldAccess.Sensitive),
                    "another-field" when stage == FieldProbeStage.Return => new(FieldAccess.Writable, focus, [2]),
                    _ => Editor(focus)
                };
                return Task.FromResult(field);
            });
            var opens = 0;
            var session = new LiveTestSession(_ => "Черновик");
            var preview = new LiveDictationPreview(() => { opens++; return session; },
                (_, offset) => offset == 0 ? [1] : null);
            SetPreview(f.Window, preview);
            await f.Window.ToggleRecordingAsync();
            Assert.Null(f.Window.FindName("LiveDraft"));
            if (scenario is "lost-focus" or "cancel" or "shutdown" or "password-during-pause")
            {
                await LiveTestSession.WaitUntilAsync(() => preview.Draft == "Черновик");
                if (scenario == "lost-focus") f.Foreground = 0;
                else if (scenario == "password-during-pause") protectedDuringPause = true;
                else if (scenario == "shutdown") await f.Window.ShutdownAsync();
                else await f.CancelAsync();
            }
            var waiting = scenario is "unknown" or "readonly" or "no-identity" or "lost-focus";
            if (waiting)
            {
                // До следующего клика локальный поток держит контекст, но
                // ни в чужое поле, ни в буфер, ни в капсулу ничего не отдаёт.
                await LiveTestSession.WaitUntilAsync(() => preview.Draft == "Черновик");
                await Task.Delay(110);
                Assert.True(f.Window.IsRecording);
                Assert.Equal("Черновик", preview.Draft);
                Assert.Empty(sink.Copied);
                Assert.Empty(sink.Inserted);
                await f.CancelAsync();
            }
            await LiveTestSession.WaitUntilAsync(() => typeof(MainWindow)
                .GetField("_liveTake", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(f.Window) is null);
            Assert.Null(preview.Draft);
            Assert.Empty(sink.Copied);
            Assert.Empty(sink.Inserted);
            if (scenario == "sensitive") Assert.Equal(0, opens);
            else Assert.Equal(1, opens);
            if (f.Window.IsRecording) await f.CancelAsync();
        });

    private static DictationField Editor(nint focus) =>
        new(FieldAccess.Writable, focus, [1]) { ProviderProcess = (uint)Environment.ProcessId };

    private static HwndSource HiddenEditor() => new(new HwndSourceParameters
    {
        WindowStyle = unchecked((int)0x80000000), Width = 1, Height = 1
    });

    private static async Task<WindowFixture> CreateWindowAsync(HwndSource host, Sink sink, FieldInspector inspect)
    {
        var f = new WindowFixture(c => c.ReturnSpeech = true, initialReducedMotion: true,
            delivery: new DictationDeliveryService(sink, sink) { ReadInputTick = () => 11 }, inspect: inspect);
        f.Window.Opacity = 0;
        f.Foreground = host.Handle;
        await f.ReadyAsync();
        return f;
    }

    private static void SetPreview(MainWindow window, LiveDictationPreview preview) =>
        typeof(MainWindow).GetField("_livePreview", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(window, preview);

    private sealed class Sink : IClipboardService, ITextInsertionService
    {
        internal List<string> Copied { get; } = [];
        internal List<string> Inserted { get; } = [];
        public Task CopyAsync(string text, CancellationToken token)
        {
            Copied.Add(text);
            return Task.CompletedTask;
        }
        public Task InsertAsync(string text, nint target, CancellationToken token)
        {
            Inserted.Add(text);
            return Task.CompletedTask;
        }
    }
}
