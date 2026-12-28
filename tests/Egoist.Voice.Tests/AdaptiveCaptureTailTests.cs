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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Optional_decode_skips_a_busy_engine_and_releases_it_after_failure(bool busy)
    {
        using var feed = new TimedCapture();
        using var service = feed.CreateService();
        using var models = new FakeWindowModels();
        using var speech = new RussianSpeechQualityService(new GigaAmV4TranscriptionService(models));
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        // Имитируем потерю уже прогретой модели. Путь не обращается к файлам или сети.
        typeof(RussianSpeechQualityService).GetField("_primaryReady", flags)!.SetValue(speech, true);
        var gate = Assert.IsType<SemaphoreSlim>(
            typeof(RussianSpeechQualityService).GetField("_operation", flags)!.GetValue(speech));
        if (busy) Assert.True(await gate.WaitAsync(0));
        feed.Push(0, 25);
        StartTake(feed, service);
        feed.Push(ClearSpeech, 40);
        var release = feed.Now;
        var stop = service.StopAsync(release, default);
        Assert.Null(await speech.PrepareDuringTailAsync(service, release, stop, default, TailPreparationMode.Never));
        Assert.Equal(TailPreparationDecision.Disabled, speech.LastTailDecision);
        var early = speech.PrepareDuringTailAsync(service, release, stop, default, TailPreparationMode.Always);
        feed.Push(0, 10);
        Assert.Null(await early.WaitAsync(TimeSpan.FromSeconds(1)));
        Assert.Equal(busy ? TailPreparationDecision.Busy : TailPreparationDecision.Failed, speech.LastTailDecision);
        if (busy) gate.Release();
        Assert.Equal(1, gate.CurrentCount);
        feed.Push(0, 5);
        Assert.True((await stop.WaitAsync(TimeSpan.FromSeconds(1))).HasSpeech);
    }

    [Fact]
    public async Task Adaptive_preparation_keeps_the_attempt_for_a_late_consonant()
    {
        using var feed = new TimedCapture();
        using var service = feed.CreateService();
        feed.Push(0, 25);
        StartTake(feed, service);
        feed.Push(ClearSpeech, 40);
        var release = feed.Now;
        var stop = service.StopAsync(release, default);
        var ready = service.WaitForSettledSpeechAsync(release, stop, default, guardLateOnset: true);
        var signal = PreparationSignal(service);
        feed.Push(0, 10);
        Assert.False(signal.IsCompleted);
        feed.Push(0, secondHalf: 0.003f);
        feed.Push(ClearSpeech, 3);
        feed.Push(0, 8);
        Assert.True(await ready.WaitAsync(TimeSpan.FromSeconds(1)));
        using var prepared = new PreparedDecode(
            Assert.IsType<float[]>(service.TryCopySettledSpeech(release)), true, true, ("raw", "formatted"));
        feed.Push(0, 4);
        var result = await stop.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.True(prepared.Matches(result.Samples, true, true));
    }

    [Fact]
    public async Task Quiet_release_keeps_the_single_preparation_for_a_resumed_word()
    {
        using var feed = new TimedCapture();
        using var service = feed.CreateService();
        feed.Push(0, 25); // 500 ms of pre-roll, as in a warm microphone session.
        StartTake(feed, service);
        feed.Push(ClearSpeech, 40);
        feed.Push(0.001f, 2);
        var release = feed.Now;
        var stop = service.StopAsync(release, CancellationToken.None);
        var ready = service.WaitForSettledSpeechAsync(release, stop, CancellationToken.None);
        var signal = PreparationSignal(service);
        feed.Push(0, 10);
        // The notification itself is synchronous. Its continuation may be queued.
        Assert.False(signal.IsCompleted);
        feed.Push(ClearSpeech, 5);
        feed.Push(0, 7);
        Assert.True(await ready.WaitAsync(TimeSpan.FromSeconds(1)));
        using var prepared = new PreparedDecode(
            Assert.IsType<float[]>(service.TryCopySettledSpeech(release)), true, false, ("", ""));
        feed.Push(0, 4);
        var result = await stop.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.True(prepared.Matches(result.Samples, true, false));
    }

    [Theory]
    [InlineData(8192)]
    [InlineData(8448)]
    [InlineData(11200)]
    public void A_fading_nonzero_tail_waits_for_the_actual_model_padding(int count)
    {
        using var converter = new StreamingCaptureConverter(WaveFormat.CreateIeeeFloatWaveFormat(16000, 1));
        var audio = new float[count];
        const int lead = 6000; // Enough left padding for a stable model window.
        audio.AsSpan(lead, count - lead - 1920).Fill(ClearSpeech);
        audio.AsSpan(count - 1920).Fill(1f / 32768);
        converter.Append(MemoryMarshal.AsBytes(audio.AsSpan()));
        Assert.Null(converter.TryCopyQuietPrefix());
        var tail = new float[640];
        Array.Fill(tail, -1f / 32768);
        converter.Append(MemoryMarshal.AsBytes(tail.AsSpan()));
        using var prepared = new PreparedDecode(Assert.IsType<float[]>(converter.TryCopyQuietPrefix()),
            false, true, ("", ""));
        converter.Append(MemoryMarshal.AsBytes(new float[960].AsSpan()));
        Assert.True(prepared.Matches(converter.Complete(), false, true));
    }

    [Fact]
    public async Task Preparation_follows_the_actual_pause_after_a_late_word()
    {
        using var feed = new TimedCapture();
        using var service = feed.CreateService();
        StartTake(feed, service);
        feed.Push(ClearSpeech, 40);
        var release = feed.Now;
        var stop = service.StopAsync(release, CancellationToken.None);
        var ready = service.WaitForSettledSpeechAsync(release, stop, default);
        feed.Push(ClearSpeech, 13);
        Assert.False(ready.IsCompleted);
        feed.Push(0, 7);
        Assert.True(await ready.WaitAsync(TimeSpan.FromSeconds(1)));
        Assert.False(stop.IsCompleted);
        Assert.NotNull(service.TryCopySettledSpeech(release));
        feed.Push(0, 4);
        Assert.True((await stop.WaitAsync(TimeSpan.FromSeconds(1))).HasSpeech);
    }

    [Fact]
    public async Task Cancelling_preparation_preserves_audio_and_releases_the_waiter()
    {
        using var feed = new TimedCapture();
        using var service = feed.CreateService();
        StartTake(feed, service);
        feed.Push(ClearSpeech, 40);
        var release = feed.Now;
        using var cancel = new CancellationTokenSource();
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = service.WaitForSettledSpeechAsync(release, stopped.Task, cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ready);
        var next = service.WaitForSettledSpeechAsync(release, stopped.Task, default);
        var stop = service.StopAsync(release, CancellationToken.None);
        feed.Push(0, 9);
        Assert.True(await next.WaitAsync(TimeSpan.FromSeconds(1)));
        feed.Push(0, 5);
        Assert.True((await stop).HasSpeech);
        stopped.TrySetResult();
    }

    [Theory]
    [InlineData(16000)]
    [InlineData(44100)]
    [InlineData(48000)]
    public void Speculation_does_not_flush_resampler_or_change_the_final_audio(int rate)
    {
        var format = WaveFormat.CreateIeeeFloatWaveFormat(rate, 1);
        var data = new float[rate * 2];
        data.AsSpan(rate / 2, rate).Fill(ClearSpeech);
        var raw = MemoryMarshal.AsBytes(data.AsSpan()).ToArray();
        using var converter = new StreamingCaptureConverter(format);
        var split = (int)(rate * 1.73) * sizeof(float);
        converter.Append(raw.AsSpan(0, split));
        var preview = converter.TryCopyQuietPrefix();
        if (rate != 44100) Assert.NotNull(preview);
        converter.Append(raw.AsSpan(split));
        var final = converter.Complete();
        Assert.Equal(AudioCaptureService.ConvertToMono16Khz(raw, format), final);
        if (preview is null) return;
        using var first = new PreparedDecode(preview, true, true, ("raw", "formatted"));
        Assert.True(first.Matches(final, true, true));
    }

    [Theory]
    [InlineData(8192)]
    [InlineData(8400)]
    [InlineData(9200)]
    public void Noise_across_pool_blocks_prevents_an_unnecessary_decode(int count)
    {
        using var converter = new StreamingCaptureConverter(WaveFormat.CreateIeeeFloatWaveFormat(16000, 1));
        var audio = new float[count];
        audio[count - 950] = Background;
        converter.Append(MemoryMarshal.AsBytes(audio.AsSpan()));
        Assert.Null(converter.TryCopyQuietPrefix());
        Assert.Equal(audio, converter.Complete());
    }

    [Fact]
    public async Task Confirmed_end_tolerates_small_jitter_but_not_a_missing_packet()
    {
        using var feed = new TimedCapture();
        using var service = feed.CreateService();
        StartTake(feed, service);
        feed.Push(ClearSpeech, packets: 14);
        feed.Push(Background, packets: 4);
        var stop = service.StopAsync(feed.Now, CancellationToken.None);
        var tail = TailSignal(service);
        for (var i = 0; i < 5; i++)
        {
            feed.AdvanceByMilliseconds(-2);
            feed.Push(Background);
            feed.AdvanceByMilliseconds(2);
            feed.Push(Background);
        }
        Assert.False(tail.IsCompleted);
        feed.Push(Background);
        Assert.True(tail.IsCompletedSuccessfully);
        Assert.True((await stop).HasSpeech);
    }

    [Fact]
    public async Task Early_decode_is_invalidated_by_a_late_consonant_and_resumed_word()
    {
        using var feed = new TimedCapture();
        using var service = feed.CreateService();
        StartTake(feed, service);
        feed.Push(ClearSpeech, 40);
        var release = feed.Now;
        var stop = service.StopAsync(release, CancellationToken.None);
        var tail = TailSignal(service);
        feed.Push(0, 9);
        Assert.Null(service.TryCopySettledSpeech(release - 1));
        var pcm = Assert.IsType<float[]>(service.TryCopySettledSpeech(release));
        using var first = new PreparedDecode(pcm, true, true, ("raw", "formatted"));
        feed.Push(0);
        feed.Push(0, secondHalf: 0.003f);
        Assert.False(tail.IsCompleted);
        feed.Push(ClearSpeech, 5);
        feed.Push(0, 10);
        var final = await stop.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.False(first.Matches(final.Samples, true, true));
        Assert.Equal(ClearSpeech, final.Samples[^ (11 * PacketSamples)]);
        Assert.Null(service.TryCopySettledSpeech(release));
    }

    [Fact]
    public void Only_identical_model_input_and_settings_can_reuse_a_prepared_decode()
    {
        var audio = new float[24000];
        audio.AsSpan(6500, 10000).Fill(ClearSpeech);
        Assert.True(PreparedDecode.HasStableTrim(audio));
        Assert.False(PreparedDecode.HasStableTrim(audio[6100..]));
        var final = audio[..22000];
        using (var first = new PreparedDecode(audio, true, false, ("raw", "formatted")))
        {
            Assert.True(first.Matches(final, true, false));
            Assert.False(first.Matches(final, true, true));
            Assert.False(first.Matches(final, false, false));
            final[14700] = float.BitIncrement(final[14700]);
            Assert.False(first.Matches(final, true, false));
        }
        Assert.All(audio, value => Assert.Equal(0f, value));
    }

    [Theory]
    [InlineData(0, false, 260)]
    [InlineData(2, false, 220)]
    [InlineData(2, true, 420)]
    public async Task A_queued_stop_preserves_the_next_onset_after_the_first_complete_pause(
        int pauseBeforeRelease, bool lateConsonant, int tailMilliseconds)
    {
        using var feed = new TimedCapture();
        using var service = feed.CreateService();
        StartTake(feed, service);
        feed.Push(ClearSpeech, 10);
        feed.Push(Background, pauseBeforeRelease);
        var release = feed.Now;
        if (lateConsonant)
        {
            feed.Push(Background, 10);
            feed.Push(Background, secondHalf: 0.003f); // +210 мс
            feed.Push(Background, 10);
        }
        else
        {
            feed.Push(Background, tailMilliseconds / 20);
        }

        const float onset = 0.02f;
        feed.Push(onset, 4); // Первые 80 мс второй фразы до следующего нажатия.
        var next = feed.Now;
        service.CapTail(next);
        var first = await service.StopAsync(release, default).WaitAsync(TimeSpan.FromSeconds(1));

        service.Start(next);
        feed.Push(ClearSpeech, 10);
        var stop = service.StopAsync(feed.Now, default);
        feed.Push(Background, 13);
        var second = await stop.WaitAsync(TimeSpan.FromSeconds(1));
        var held = (11 + pauseBeforeRelease) * PacketSamples;
        Assert.Equal(held + tailMilliseconds * 16, first.Samples.Length);
        if (lateConsonant) Assert.Equal(0.003f, first.Samples[held + 210 * 16]);
        Assert.Equal((4 + 10 + 13) * PacketSamples, second.Samples.Length);
        Assert.Equal(onset, second.Samples[0]);
        Assert.Equal(-onset, second.Samples[4 * PacketSamples - 1]);
    }

    [Theory]
    [InlineData(54)]  // 1090 мс от отпускания
    [InlineData(160)] // Отметка +900 мс уже вытеснена из кольца.
    public async Task A_queued_stop_caps_continuous_sound_at_900_ms_even_between_packets(int packets)
    {
        using var feed = new TimedCapture();
        using var service = feed.CreateService();
        StartTake(feed, service);
        feed.Push(ClearSpeech, 10);
        var release = feed.Now - Stopwatch.Frequency / 100;
        feed.Push(ClearSpeech, packets);
        var result = await service.StopAsync(release, default).WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(11 * PacketSamples + (900 - 10) * 16, result.Samples.Length);
        Assert.Equal(-ClearSpeech, result.Samples[^1]);
    }

    [Fact]
    public async Task A_delayed_start_does_not_trim_unmeasured_audio_from_the_ring()
    {
        using var feed = new TimedCapture();
        using var service = feed.CreateService();
        service.EmitIdleLevels = false;
        feed.Push(Background);
        var press = feed.Now;
        feed.Push(ClearSpeech, 10);
        var release = feed.Now;
        feed.Push(Background, 13);
        feed.Push(ClearSpeech, 4);
        service.Start(press);
        var result = await service.StopAsync(release, default).WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(28 * PacketSamples, result.Samples.Length);
        Assert.Equal(-ClearSpeech, result.Samples[^1]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_packet_ending_on_the_next_press_closes_the_take_even_with_callback_jitter(bool latePress)
    {
        using var feed = new TimedCapture();
        using var service = feed.CreateService();
        StartTake(feed, service);
        feed.Push(ClearSpeech, 10);
        var release = feed.Now;
        var next = release + Stopwatch.Frequency / 50;
        if (!latePress) service.CapTail(next);
        feed.Push(Background);
        feed.AdvanceByMilliseconds(-2);
        feed.Push(0.5f);
        if (latePress) service.CapTail(next);
        var first = await service.StopAsync(release, default).WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(12 * PacketSamples, first.Samples.Length);
        Assert.Equal(-Background, first.Samples[^1]);
        service.Start(next);
        var stop = service.StopAsync(feed.Now, default);
        feed.Push(Background, 13);
        var second = await stop.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(14 * PacketSamples, second.Samples.Length);
        Assert.Equal(0.5f, second.Samples[0]);
    }

    [Theory]
    [InlineData(16000)]
    [InlineData(44100)]
    [InlineData(48000)]
    public void Sealing_a_tail_keeps_later_callbacks_out_of_the_completed_pcm(int rate)
    {
        var format = WaveFormat.CreateIeeeFloatWaveFormat(rate, 1);
        var buffer = new CaptureSessionBuffer(format.AverageBytesPerSecond * 2, format.BlockAlign, format);
        var release = 5 * Stopwatch.Frequency;
        var packet = new float[rate / 50];
        buffer.Begin(4096, release - Stopwatch.Frequency / 5, TimeSpan.Zero);
        for (var i = -9; i <= 17; i++)
        {
            bool silent = i is > 0 and <= 13;
            Array.Fill(packet, silent ? 0 : i <= 0 ? ClearSpeech : 0.5f);
            buffer.Append(MemoryMarshal.AsBytes(packet.AsSpan()), release + i * Stopwatch.Frequency / 50,
                silent, clearSpeech: !silent);
        }
        Assert.True(buffer.TrySealTail(release));
        buffer.Append(MemoryMarshal.AsBytes(packet.AsSpan()), release + 18 * Stopwatch.Frequency / 50, false);
        using var completed = buffer.Complete();
        var expected = new float[23 * packet.Length];
        expected.AsSpan(0, 10 * packet.Length).Fill(ClearSpeech);
        var reference = AudioCaptureService.ConvertToMono16Khz(MemoryMarshal.AsBytes(expected.AsSpan()).ToArray(), format);
        Assert.Equal(reference, completed.Convert(format));
    }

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
    public async Task A_long_pause_before_release_still_finishes_at_220_ms_on_stable_background()
    {
        using var feed = new TimedCapture();
        using var service = feed.CreateService();
        StartTake(feed, service);
        feed.Push(ClearSpeech, packets: 10);
        feed.Push(Background, packets: 5);
        var stop = service.StopAsync(feed.Now, CancellationToken.None);
        var tail = TailSignal(service);
        feed.Push(Background, packets: 10);
        Assert.False(tail.IsCompleted);
        feed.Push(Background);
        Assert.True(tail.IsCompletedSuccessfully);
        var result = await stop.WaitAsync(TimeSpan.FromMilliseconds(500));
        Assert.Equal(27 * PacketSamples, result.Samples.Length);
    }

    [Fact]
    public async Task Fluctuating_background_does_not_keep_the_tail_open_until_the_maximum()
    {
        using var feed = new TimedCapture();
        using var service = feed.CreateService();
        StartTake(feed, service);
        feed.Push(ClearSpeech, packets: 10);
        feed.Push(Background, packets: 5);
        var stop = service.StopAsync(feed.Now, CancellationToken.None);
        var tail = TailSignal(service);
        for (var i = 0; i < 16; i++)
            feed.Push(i % 2 == 0 ? 0.00013f : Background);
        Assert.True(tail.IsCompletedSuccessfully);
        await stop.WaitAsync(TimeSpan.FromMilliseconds(500));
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
    [InlineData(2, 0.000101f)]
    [InlineData(5, 0.00011f)]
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

    [Theory]
    [InlineData(0, 12, 0)] // No pause before release, onset at +250 ms.
    [InlineData(1, 10, 2)] // The quiet onset at +210 ms continues through the normal minimum.
    [InlineData(1, 10, 3)] // The vowel follows three quiet packets, after +280 ms.
    [InlineData(1, 10, 4)] // A longer consonant reaches +300 ms.
    [InlineData(5, 10, 4)]
    [InlineData(0, 11, 2)] // The first packet crosses +230 ms without a pre-release pause.
    [InlineData(5, 10, 2)] // A longer pause before release and a quiet continuation.
    public async Task A_quiet_onset_near_the_normal_minimum_keeps_the_late_word(
        int pausePackets, int quietPackets, int continuationPackets)
    {
        using var feed = new TimedCapture();
        using var service = feed.CreateService();
        StartTake(feed, service);
        feed.Push(ClearSpeech, packets: 10);
        feed.Push(Background, packets: pausePackets);
        var stop = service.StopAsync(feed.Now, CancellationToken.None);
        var tail = TailSignal(service);
        feed.Push(Background, packets: quietPackets);
        feed.Push(Background, secondHalf: 0.00013f);
        feed.Push(0.00013f, packets: continuationPackets);
        Assert.False(tail.IsCompleted);
        feed.Push(0.003f, packets: 3);
        feed.Push(Background, packets: 10);
        Assert.True(tail.IsCompletedSuccessfully);
        var result = await stop.WaitAsync(TimeSpan.FromMilliseconds(500));
        var wordStart = 12 + pausePackets + quietPackets + continuationPackets;
        Assert.Equal((wordStart + 13) * PacketSamples, result.Samples.Length);
        Assert.Equal(0.003f, result.Samples[wordStart * PacketSamples]);
    }

    // Packets advance a synthetic clock. Check the synchronous signal at each boundary.
    // Waiting for a thread-pool continuation here can trigger the real microphone stall timeout.
    private static Task TailSignal(AudioCaptureService service)
    {
        var field = typeof(AudioCaptureService).GetField("_tailWait", BindingFlags.Instance | BindingFlags.NonPublic);
        return Assert.IsType<TaskCompletionSource>(field?.GetValue(service)).Task;
    }

    private static Task PreparationSignal(AudioCaptureService service)
    {
        var field = typeof(AudioCaptureService).GetField("_settledWait", BindingFlags.Instance | BindingFlags.NonPublic);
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
        internal void AdvanceByMilliseconds(int delta) => Now += delta * Stopwatch.Frequency / 1000;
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
                // Обычная PCM-тишина состоит из +0. Знак нулевого
                // отсчёта проверяем отдельно в тесте побитовой сверки.
                samples[i] = value == 0 || i % 2 == 0 ? value : -value;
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
