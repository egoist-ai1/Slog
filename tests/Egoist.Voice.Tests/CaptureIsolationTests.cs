using System.Runtime.InteropServices;
using Egoist.Voice.Services;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Egoist.Voice.Tests;

public sealed class CaptureIsolationTests
{
    [Fact]
    public async Task Cancelling_a_waiting_tail_discards_its_audio_and_allows_a_new_take()
    {
        var endpoint = new SyntheticEndpoint();
        var now = System.Diagnostics.Stopwatch.Frequency * 10;
        using var service = new AudioCaptureService(new Catalog(), true, false, null, false,
            _ => new(endpoint, null, "synthetic"), () => now);
        var published = 0;
        service.SamplesAvailable += (_, _) => published++;
        service.Start(now);
        endpoint.Push(Enumerable.Repeat(0.2f, 1920).ToArray());
        using var cancellation = new CancellationTokenSource();
        var stop = service.StopAsync(now, cancellation.Token);
        var early = service.WaitForSettledSpeechAsync(now, stop, default, guardLateOnset: true);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stop);
        Assert.False(await early.WaitAsync(TimeSpan.FromSeconds(1)));
        Assert.Null(service.TryCopySettledSpeech(now));
        Assert.Equal(0, published);

        service.Start(now);
        now += System.Diagnostics.Stopwatch.Frequency / 50;
        service.CapTail(now);
        endpoint.Push(new float[1920]);
        var result = await service.StopAsync(now, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(320, result.Samples.Length);
        Assert.All(result.Samples, sample => Assert.Equal(0, sample));
        Assert.Equal(1, published);
    }

    [Fact]
    public void Stereo_meter_ignores_nonfinite_channels_and_spectrum_clips_before_downmix()
    {
        var stereo = new float[] { float.NaN, 2, -2, float.PositiveInfinity, 0.5f, -0.25f, float.NaN, float.NaN };
        var bytes = MemoryMarshal.AsBytes(stereo.AsSpan()).ToArray();
        var format = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
        var mono = WaveFormat.CreateIeeeFloatWaveFormat(48000, 1);
        var reference = MemoryMarshal.AsBytes(new float[] { 2, -2, 0.125f }.AsSpan()).ToArray();
        Assert.True(PcmLevelMeter.TryMeasureTimbre(bytes, bytes.Length, format,
            out var rms, out var peak, out var bass, out var mid, out var treble));
        Assert.True(PcmLevelMeter.TryMeasureTimbre(reference, reference.Length, mono,
            out var expectedRms, out var expectedPeak, out var expectedBass, out var expectedMid, out var expectedTreble));
        Assert.Equal((expectedRms, expectedPeak, expectedBass, expectedMid, expectedTreble),
            (rms, peak, bass, mid, treble));
        var clipped = MemoryMarshal.AsBytes(new float[] { 0.5f, -0.5f, 0.125f, 0 }.AsSpan()).ToArray();
        var expected = new VoiceSpectrumAnalyzer();
        var actual = new VoiceSpectrumAnalyzer();
        for (var i = 0; i < 300; i++)
            Assert.Equal(expected.Measure(clipped, clipped.Length, mono), actual.Measure(bytes, bytes.Length, format));
    }

    [Fact]
    public async Task Pause_during_restart_purges_detached_audio_even_if_the_same_device_returns()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var first = new SyntheticEndpoint
        {
            OnDispose = () =>
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(5));
            }
        };
        var second = new SyntheticEndpoint();
        var endpoints = new Queue<SyntheticEndpoint>([first, second]);
        long now = System.Diagnostics.Stopwatch.Frequency * 10;
        var catalog = new Catalog();
        using var service = new AudioCaptureService(catalog, true, false, null, false,
            _ => new(endpoints.Dequeue(), null, "synthetic"), () => now);
        first.Push(new float[1920]);
        var restart = Task.Run(() => service.SelectCaptureDevice("synthetic"));
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            service.PauseMonitoring();
        }
        finally { release.Set(); }
        await restart.WaitAsync(TimeSpan.FromSeconds(5));
        service.ResumeMonitoring();
        service.Start(now);
        now += System.Diagnostics.Stopwatch.Frequency / 50;
        service.CapTail(now);
        second.Push(new float[1920]);
        var result = await service.StopAsync(now, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(320, result.Samples.Length);
    }

    [Fact]
    public void Failed_second_subscription_releases_first_subscription_and_endpoint()
    {
        var failed = new SyntheticEndpoint { FailSubscription = true };
        var replacement = new SyntheticEndpoint();
        var endpoints = new Queue<SyntheticEndpoint>([failed, replacement]);
        using var service = new AudioCaptureService(new Catalog(), true, false, null, false,
            _ => new(endpoints.Dequeue(), null, "synthetic"));
        Assert.Equal(1, failed.DisposalCount);
        Assert.False(failed.HasDataSubscriber);
        Assert.False(service.GetState().IsMonitoring);
        service.Start();
        Assert.True(service.GetState().IsMonitoring);
        Assert.True(replacement.HasDataSubscriber);
    }

    [Fact]
    public async Task Queued_cancellation_and_faults_preserve_order_and_release_ownership_once()
    {
        var capture = new ControlledCapture();
        var queue = new CaptureOperationQueue(capture);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = queue.RunAsync(async () =>
        {
            entered.SetResult();
            await release.Task;
            return 1;
        });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var source = new CancellationTokenSource();
        var calls = new List<int>();
        var skipped = queue.RunAsync(() => calls.Add(-1), source.Token);
        var failed = queue.RunAsync(() => throw new IOException("Synthetic failure"));
        var recovery = Enumerable.Range(0, 128)
            .Select(i => queue.RunAsync(() => calls.Add(i), cleanup: true)).ToArray();
        source.Cancel();
        var shutdown = queue.ShutdownAsync();
        Assert.Same(shutdown, queue.ShutdownAsync());
        Assert.Throws<ObjectDisposedException>(() => { _ = queue.RunAsync(() => calls.Add(-2)); });
        Assert.False(shutdown.IsCompleted);
        release.SetResult();
        Assert.Equal(1, await first);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => skipped);
        await Assert.ThrowsAsync<IOException>(() => failed);
        await Task.WhenAll(recovery).WaitAsync(TimeSpan.FromSeconds(5));
        await shutdown.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(Enumerable.Range(0, 128), calls);
        Assert.Equal(1, capture.DisposeCount);
    }

    [Theory]
    [InlineData(8000, 1)]
    [InlineData(16000, 2)]
    [InlineData(22050, 1)]
    [InlineData(44100, 2)]
    [InlineData(48000, 2)]
    [InlineData(96000, 1)]
    public void Short_flush_and_split_float_frames_match_the_reference_bit_for_bit(int rate, int channels)
    {
        var format = WaveFormat.CreateIeeeFloatWaveFormat(rate, channels);
        var random = new Random(45);
        var input = new float[Math.Max(16384, rate * 2 + 25) * channels];
        for (var i = 0; i < input.Length; i++)
            input[i] = (float)(random.NextDouble() * 2 - 1);
        var bytes = MemoryMarshal.AsBytes(input.AsSpan()).ToArray();
        int[] boundaries = [0, 1, 2, 3, 7, 31, 127, 4095, 4096, 4097, 8191, 8192, 8193, 16384];
        foreach (var frames in boundaries.Append(rate * 2 + 25))
        {
            var length = frames * format.BlockAlign;
            var expected = AudioCaptureService.ConvertToMono16Khz(bytes.AsMemory(0, length), format);
            using var converter = new StreamingCaptureConverter(format);
            for (var offset = 0; offset < length;)
            {
                var count = Math.Min(length - offset, random.Next(1, 5500) * format.BlockAlign);
                converter.Append(bytes.AsSpan(offset, count));
                offset += count;
            }
            var actual = converter.Complete();
            Assert.True(MemoryMarshal.AsBytes(expected.AsSpan()).SequenceEqual(MemoryMarshal.AsBytes(actual.AsSpan())),
                $"rate={rate}, channels={channels}, frames={frames}, expected={expected.Length}, actual={actual.Length}");
        }
    }

    private sealed class Catalog : IMicrophoneDeviceCatalog
    {
        public event EventHandler? DevicesChanged { add { } remove { } }
        public IReadOnlyList<MicrophoneDeviceInfo> GetActiveDevices() => [new("synthetic", "Synthetic", true)];
        public MMDevice OpenCaptureDevice(string? deviceId) => throw new InvalidOperationException();
        public void Dispose() { }
    }

    private sealed class SyntheticEndpoint : IWaveIn
    {
        public WaveFormat WaveFormat { get; set; } = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
        public event EventHandler<WaveInEventArgs>? DataAvailable;
        public event EventHandler<StoppedEventArgs>? RecordingStopped
        {
            add { if (FailSubscription) throw new InvalidOperationException("Synthetic subscription failure"); }
            remove { }
        }
        internal bool FailSubscription { get; init; }
        internal Action? OnDispose { get; init; }
        internal bool HasDataSubscriber => DataAvailable is not null;
        internal int DisposalCount { get; private set; }
        public void StartRecording() { }
        public void StopRecording() { }
        internal void Push(float[] samples)
        {
            var bytes = MemoryMarshal.AsBytes(samples.AsSpan()).ToArray();
            DataAvailable?.Invoke(this, new(bytes, bytes.Length));
        }
        public void Dispose()
        {
            DisposalCount++;
            OnDispose?.Invoke();
        }
    }
}
