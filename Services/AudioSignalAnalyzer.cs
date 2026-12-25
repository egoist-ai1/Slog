using System.Runtime.InteropServices;
using NAudio.Wave;

namespace Egoist.Voice.Services;

internal static class AudioSignalAnalyzer
{
    internal static double? EstimateNoiseFloorDb(float[] samples, int preRollSamples, int sampleRate)
    {
        preRollSamples = Math.Clamp(preRollSamples, 0, samples.Length);
        return EstimateNoiseFloorDb(samples.AsSpan(0, preRollSamples), sampleRate);
    }

    internal static double? EstimateNoiseFloorDb(ReadOnlySpan<float> samples, int sampleRate)
    {
        var frameSize = Math.Max(1, sampleRate / 100);
        if (samples.Length < frameSize * 4)
        {
            return null;
        }

        var levels = new List<double>(samples.Length / frameSize);
        for (var offset = 0; offset + frameSize <= samples.Length; offset += frameSize)
        {
            double sum = 0;
            for (var index = 0; index < frameSize; index++)
            {
                var sample = samples[offset + index];
                sum += sample * sample;
            }
            levels.Add(SpeechActivityDetector.AmplitudeToDecibels(Math.Sqrt(sum / frameSize)));
        }
        levels.Sort();
        return levels[Math.Min(levels.Count - 1, (int)Math.Floor(levels.Count * 0.25))];
    }
}

internal static class PcmLevelMeter
{
    internal static bool TryMeasure(byte[] buffer, int bytesRecorded, WaveFormat format, out double rms, out double peak) =>
        TryMeasureTimbre(buffer, bytesRecorded, format, out rms, out peak, out _, out _, out _, measureBands: false);

    internal static bool TryMeasureTimbre(
        byte[] buffer,
        int bytesRecorded,
        WaveFormat format,
        out double rms,
        out double peak,
        out double bass,
        out double mid,
        out double treble,
        bool measureBands = true)
    {
        rms = 0;
        peak = 0;
        bass = 0;
        mid = 0;
        treble = 0;
        var readable = format.AsStandardWaveFormat();
        var bytesPerSample = readable.BitsPerSample / 8;
        if (bytesPerSample <= 0 || bytesRecorded < bytesPerSample)
        {
            return false;
        }

        var sampleRate = readable.SampleRate > 0 ? readable.SampleRate : 16000;
        var channels = Math.Max(1, readable.Channels);
        var frameBytes = bytesPerSample * channels;
        if (bytesRecorded < frameBytes)
        {
            return false;
        }

        // 1-pole low-pass cutoff at ~300 Hz
        var alphaLow = Math.Clamp(2 * Math.PI * 300 / sampleRate, 0.01, 0.4);
        // 1-pole high-pass cutoff at ~2800 Hz
        var alphaHigh = Math.Clamp(2 * Math.PI * 2800 / sampleRate, 0.1, 0.85);

        double lowState = 0;
        double highState = 0;
        double sum = 0;
        double bassSum = 0;
        double midSum = 0;
        double trebleSum = 0;
        var count = 0;

        var isFloat32 = readable.Encoding == WaveFormatEncoding.IeeeFloat && readable.BitsPerSample == 32;
        var isPcm16 = readable.Encoding == WaveFormatEncoding.Pcm && readable.BitsPerSample == 16;
        var isPcm24 = readable.Encoding == WaveFormatEncoding.Pcm && readable.BitsPerSample == 24;
        var isPcm32 = readable.Encoding == WaveFormatEncoding.Pcm && readable.BitsPerSample == 32;
        if (!isFloat32 && !isPcm16 && !isPcm24 && !isPcm32)
        {
            return false;
        }

        var invChannels = 1d / channels;

        if (isFloat32)
        {
            var floatSamples = MemoryMarshal.Cast<byte, float>(buffer.AsSpan(0, bytesRecorded - (bytesRecorded % frameBytes)));
            var frameCount = floatSamples.Length / channels;
            for (var frame = 0; frame < frameCount; frame++)
            {
                double sample;
                if (channels == 1)
                {
                    sample = floatSamples[frame];
                }
                else if (channels == 2)
                {
                    var left = floatSamples[frame * 2];
                    var right = floatSamples[frame * 2 + 1];
                    if (float.IsFinite(left))
                        sample = float.IsFinite(right) ? ((double)left + right) * 0.5 : left;
                    else
                        sample = right;
                }
                else
                {
                    double acc = 0;
                    var valid = 0;
                    var baseIdx = frame * channels;
                    for (var ch = 0; ch < channels; ch++)
                    {
                        var v = floatSamples[baseIdx + ch];
                        if (float.IsFinite(v)) { acc += v; valid++; }
                    }
                    if (valid == 0) continue;
                    sample = valid == channels ? acc * invChannels : acc / valid;
                }
                if (!double.IsFinite(sample)) continue;
                AccumulateTimbre(sample, alphaLow, alphaHigh, measureBands, ref lowState, ref highState, ref sum, ref bassSum, ref midSum, ref trebleSum, ref peak);
                count++;
            }
        }
        else if (isPcm16)
        {
            var shortSamples = MemoryMarshal.Cast<byte, short>(buffer.AsSpan(0, bytesRecorded - (bytesRecorded % frameBytes)));
            var frameCount = shortSamples.Length / channels;
            for (var frame = 0; frame < frameCount; frame++)
            {
                double acc = 0;
                var baseIdx = frame * channels;
                for (var ch = 0; ch < channels; ch++) acc += shortSamples[baseIdx + ch];
                var sample = acc * (invChannels / 32768d);
                AccumulateTimbre(sample, alphaLow, alphaHigh, measureBands, ref lowState, ref highState, ref sum, ref bassSum, ref midSum, ref trebleSum, ref peak);
                count++;
            }
        }
        else if (isPcm24)
        {
            for (var offset = 0; offset + frameBytes <= bytesRecorded; offset += frameBytes)
            {
                double acc = 0;
                for (var ch = 0; ch < channels; ch++)
                {
                    var at = offset + ch * 3;
                    var value = buffer[at] | (buffer[at + 1] << 8) | (buffer[at + 2] << 16);
                    if ((value & 0x800000) != 0) value |= unchecked((int)0xFF000000);
                    acc += value;
                }
                var sample = acc * (invChannels / 8388608d);
                AccumulateTimbre(sample, alphaLow, alphaHigh, measureBands, ref lowState, ref highState, ref sum, ref bassSum, ref midSum, ref trebleSum, ref peak);
                count++;
            }
        }
        else
        {
            var intSamples = MemoryMarshal.Cast<byte, int>(buffer.AsSpan(0, bytesRecorded - (bytesRecorded % frameBytes)));
            var frameCount = intSamples.Length / channels;
            for (var frame = 0; frame < frameCount; frame++)
            {
                double acc = 0;
                var baseIdx = frame * channels;
                for (var ch = 0; ch < channels; ch++) acc += intSamples[baseIdx + ch];
                var sample = acc * (invChannels / 2147483648d);
                AccumulateTimbre(sample, alphaLow, alphaHigh, measureBands, ref lowState, ref highState, ref sum, ref bassSum, ref midSum, ref trebleSum, ref peak);
                count++;
            }
        }

        if (count == 0)
        {
            return false;
        }
        rms = Math.Sqrt(sum / count);
        bass = Math.Sqrt(bassSum / count);
        mid = Math.Sqrt(midSum / count);
        treble = Math.Sqrt(trebleSum / count);
        return true;
    }

    private static void AccumulateTimbre(
        double sample,
        double alphaLow,
        double alphaHigh,
        bool measureBands,
        ref double lowState,
        ref double highState,
        ref double sum,
        ref double bassSum,
        ref double midSum,
        ref double trebleSum,
        ref double peak)
    {
        highState += alphaHigh * (sample - highState);
        var highSample = sample - highState;
        if (measureBands)
        {
            lowState += alphaLow * (sample - lowState);
            var midSample = highState - lowState;
            bassSum += lowState * lowState;
            midSum += midSample * midSample;
        }

        sum += sample * sample;
        trebleSum += highSample * highSample;
        var abs = Math.Abs(sample);
        if (abs > peak) peak = abs;
    }
}
