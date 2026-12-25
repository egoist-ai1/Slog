using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using Egoist.Voice.Services;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Egoist.Voice.Tests;

public sealed class AdaptiveCaptureTailTests
{
    private const int PacketSamples = 320;
    private const float Background = 0.0001f;
    private const float ClearSpeech = 0.08f;

    [Fact]
    public async Task Clear_speech_with_one_quiet_packet_before_release_finishes_at_220_ms()
    {
        using var feed = new TimedCapture();
        using var service = feed.CreateService();
        StartTake(feed, service);
        feed.Push(ClearSpeech, packets: 10);
        feed.Push(Background);
        var release = feed.Now;
        feed.Push(Background, packets: 11);

        var result = await service.StopAsync(release, CancellationToken.None)
            .WaitAsync(TimeSpan.FromMilliseconds(500));

        Assert.Equal(23 * PacketSamples, result.Samples.Length);
        Assert.Equal(ClearSpeech, result.Samples[PacketSamples]);
    }

    [Theory]
    [InlineData(0.0001f, 10)] // Stationary noise
    [InlineData(0.0002f, 10)] // Quiet signal near the noise floor
    [InlineData(ClearSpeech, 1)] // Click
    public async Task Ambiguous_signal_keeps_the_normal_minimum(float amplitude, int packets)
    {
        using var feed = new TimedCapture();
        using var service = feed.CreateService();
        StartTake(feed, service);
        feed.Push(amplitude, packets);
        feed.Push(Background);
        var stop = service.StopAsync(feed.Now, CancellationToken.None);
        var tail = TailSignal(service);
        feed.Push(Background, packets: 12);

        Assert.False(tail.IsCompleted);
        feed.Push(Background);
        Assert.True(tail.IsCompletedSuccessfully);
        var result = await stop.WaitAsync(TimeSpan.FromMilliseconds(500));

        Assert.Equal((packets + 15) * PacketSamples, result.Samples.Length);
    }

    [Fact]
    public async Task The_short_pause_does_not_cut_a_weak_consonant_starting_at_210_ms()
    {
        using var feed = new TimedCapture();
        using var service = feed.CreateService();
        StartTake(feed, service);
        feed.Push(ClearSpeech, packets: 10);
        feed.Push(Background);
        var stop = service.StopAsync(feed.Now, CancellationToken.None);
        var tail = TailSignal(service);
        feed.Push(Background, packets: 10);
        feed.Push(Background, secondHalf: 0.003f);
        feed.Push(Background, packets: 9);

        Assert.False(tail.IsCompleted);
        feed.Push(Background);
        Assert.True(tail.IsCompletedSuccessfully);
        var result = await stop.WaitAsync(TimeSpan.FromMilliseconds(500));

        Assert.Equal(33 * PacketSamples, result.Samples.Length);
        Assert.Equal(0.003f, result.Samples[22 * PacketSamples + PacketSamples / 2]);
    }

    [Fact]
    public async Task Next_press_during_the_short_tail_splits_the_crossing_packet()
    {
        using var feed = new TimedCapture();
        using var service = feed.CreateService();
        StartTake(feed, service);
        feed.Push(ClearSpeech, packets: 10);
        feed.Push(Background);
        var stop = service.StopAsync(feed.Now, CancellationToken.None);
        feed.Push(Background, packets: 6);
        var nextPress = feed.Now + Stopwatch.Frequency / 100;
        service.CapTail(nextPress);
        const float nextSpeech = 0.05f;
        feed.Push(Background, secondHalf: nextSpeech);
        var first = await stop.WaitAsync(TimeSpan.FromMilliseconds(500));

        service.Start(nextPress);
        feed.Push(nextSpeech, packets: 10);
        var secondStop = service.StopAsync(feed.Now, CancellationToken.None);
        feed.Push(Background, packets: 13);
        var second = await secondStop.WaitAsync(TimeSpan.FromMilliseconds(500));

        Assert.Equal(18 * PacketSamples + PacketSamples / 2, first.Samples.Length);
        Assert.Equal(-Background, first.Samples[^1]);
        Assert.Equal(23 * PacketSamples + PacketSamples / 2, second.Samples.Length);
        Assert.Equal(nextSpeech, second.Samples[0]);
    }

    [Theory]
    [InlineData(1, 0.00013f)]
    [InlineData(2, 0.00013f)]
    [InlineData(1, 0.00011f)]
    [InlineData(1, 0.000101f)]
    public async Task A_subthreshold_onset_at_210_ms_keeps_the_following_word(int pausePackets, float onset)
    {
        using var feed = new TimedCapture();
        using var service = feed.CreateService();
        StartTake(feed, service);
        feed.Push(ClearSpeech, packets: 10);
        feed.Push(Background, packets: pausePackets);
        var stop = service.StopAsync(feed.Now, CancellationToken.None);
        var tail = TailSignal(service);
        feed.Push(Background, packets: 10);
        feed.Push(Background, secondHalf: onset);
        Assert.False(tail.IsCompleted);
        feed.Push(0.003f);
        feed.Push(Background, packets: 10);
        Assert.True(tail.IsCompletedSuccessfully);
        var result = await stop.WaitAsync(TimeSpan.FromMilliseconds(500));
        Assert.Equal((33 + pausePackets) * PacketSamples, result.Samples.Length);
        Assert.Equal(0.003f, result.Samples[(22 + pausePackets) * PacketSamples]);
    }

    // Packets advance a synthetic clock. Check the synchronous signal at each boundary.
    // Waiting for a thread-pool continuation here can trigger the real microphone stall timeout.
    private static Task TailSignal(AudioCaptureService service)
    {
        var field = typeof(AudioCaptureService).GetField("_tailWait", BindingFlags.Instance | BindingFlags.NonPublic);
        return Assert.IsType<TaskCompletionSource>(field?.GetValue(service)).Task;
    }

    private static void StartTake(TimedCapture feed, AudioCaptureService service)
    {
        feed.Push(Background);
        service.Start(feed.Now);
        // The first packet establishes the background, and belongs to pre-roll.
    }

    private sealed class TimedCapture : IWaveIn, IMicrophoneDeviceCatalog
    {
        internal long Now { get; private set; } = 5 * Stopwatch.Frequency;
        public WaveFormat WaveFormat { get; set; } = WaveFormat.CreateIeeeFloatWaveFormat(16_000, 1);
        public event EventHandler<WaveInEventArgs>? DataAvailable;
        public event EventHandler<StoppedEventArgs>? RecordingStopped { add { } remove { } }
        public event EventHandler? DevicesChanged { add { } remove { } }

        internal AudioCaptureService CreateService() =>
            new(this, ownsDeviceCatalog: false, persistCompletedTake: false, captureDeviceId: null,
                startPaused: false, _ => new(this, null, "synthetic"), () => Now);

        internal void Push(float amplitude, int packets = 1, float? secondHalf = null)
        {
            var samples = new float[PacketSamples];
            for (var i = 0; i < samples.Length; i++)
            {
                var value = i < samples.Length / 2 ? amplitude : secondHalf ?? amplitude;
                samples[i] = i % 2 == 0 ? value : -value;
            }
            var bytes = MemoryMarshal.AsBytes(samples.AsSpan()).ToArray();
            for (var packet = 0; packet < packets; packet++)
            {
                Now += Stopwatch.Frequency / 50;
                DataAvailable?.Invoke(this, new(bytes, bytes.Length));
            }
        }

        public IReadOnlyList<MicrophoneDeviceInfo> GetActiveDevices() => [new("synthetic", "Synthetic", true)];
        public MMDevice OpenCaptureDevice(string? deviceId) => throw new NotSupportedException();
        public void StartRecording() { }
        public void StopRecording() { }
        public void Dispose() { }
    }
}
