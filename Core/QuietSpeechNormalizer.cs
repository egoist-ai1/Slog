using System.Numerics;

namespace Egoist.Voice.Core;

/// <summary>
/// Статический подъём громкости только для очень тихих записей. GigaAM считает признаки с фиксированным
/// полом энергии, поэтому на тихой речи первыми пропадают слабые согласные и окончания. Нормальная речь
/// не затрагивается: один коэффициент на всю запись и только при пике ниже порога. Это не AGC и не
/// обрезка по тишине — оба варианта на корпусе владельца ухудшали результат.
/// </summary>
public static class QuietSpeechNormalizer
{
    /// <summary>Обычная речь владельца даёт пик около −14 dBFS; ниже −24 запись считается тихой.</summary>
    public const double QuietPeakThresholdDb = -24;
    public const double TargetPeakDb = -6;
    private const double PhrasePeakDb = -14;
    public const double MaximumGainDb = 30;
    /// <summary>Ниже этого пика в записи только шум: усиливать нечего.</summary>
    public const double NoisePeakDb = -70;

    // 10^(-24/20) с округлением вверх на 1 ULP, чтобы 20*log10(x) >= -24 выполнялось строго в double.
    private static readonly float QuietPeakThresholdLinear = MathF.BitIncrement((float)Math.Pow(10, QuietPeakThresholdDb / 20d));

    /// <summary>Возвращает тот же массив, если подъём не нужен, иначе масштабированную копию.</summary>
    public static float[] Apply(float[] samples)
    {
        ArgumentNullException.ThrowIfNull(samples);
        return AmplifyIfQuiet(samples) ?? samples;
    }

    // Файловый декодер получает срез с запасом под следующее окно.
    // Не копируем его целиком ради измерения пика.
    internal static ReadOnlyMemory<float> ApplyToChunk(ReadOnlyMemory<float> samples) =>
        AmplifyIfQuiet(samples.Span) is { } amplified ? amplified : samples;

    private static float[]? AmplifyIfQuiet(ReadOnlySpan<float> samples)
    {
        var peak = MeasureRobustPeak(samples);

        if (peak <= 0f) return null;
        var peakDb = 20 * Math.Log10(peak);
        if (peakDb >= QuietPeakThresholdDb || peakDb < NoisePeakDb) return null;

        // Для короткого слова сохраняем прежний подъём. По мере накопления
        // 20–50 окон даём акцентам запас над 98-м перцентилем. Вся фраза
        // усиливается одним коэффициентом, без скачка на границе длительности.
        var weight = Math.Clamp((samples.Length - 6_400) / 9_600d, 0d, 1d);
        var target = TargetPeakDb + (PhrasePeakDb - TargetPeakDb) * weight;
        var gainDb = Math.Min(target - peakDb, MaximumGainDb);
        var gain = (float)Math.Pow(10, gainDb / 20);
        var result = new float[samples.Length];
        ScaleAndClamp(samples, result, gain);
        return result;
    }

    // Для записей >= 0.4 с используем 98-й перцентиль 20-мс оконных пиков, чтобы одиночный щелчок
    // мыши/клавиши в тихой диктовке не отключал подъём громкости. Для коротких фрагментов — точный пик.
    private static float MeasureRobustPeak(ReadOnlySpan<float> samples)
    {
        const int frameSize = 320; // 20 мс при 16 кГц
        var frameCount = samples.Length / frameSize;
        if (frameCount < 20)
            return MaxAbs(samples);

        var percentileIndex = Math.Clamp((int)Math.Floor((frameCount - 1) * 0.98), 0, frameCount - 1);
        // Если число кадров с пиком >= порога строго превышает хвост выше 98-го перцентиля,
        // то 98-й перцентиль гарантированно >= порога и подъём не нужен: выходим без сортировки.
        var loudNeededForEarlyExit = frameCount - percentileIndex;
        var loudCount = 0;
        var threshold = QuietPeakThresholdLinear;

        // Для записей <= 10.2 с пишем пики на стек за один проход (0 heap-аллокаций даже на тихой речи).
        if (frameCount <= 512)
        {
            Span<float> stackPeaks = stackalloc float[frameCount];
            for (var frame = 0; frame < frameCount; frame++)
            {
                var framePeak = MaxAbs(samples.Slice(frame * frameSize, frameSize));
                if (framePeak >= threshold && ++loudCount >= loudNeededForEarlyExit)
                    return 1f;
                stackPeaks[frame] = framePeak;
            }
            stackPeaks.Sort();
            return stackPeaks[percentileIndex];
        }

        // Для длинных записей (> 10.2 с) сначала пробуем ранний выход без аренды массива.
        for (var frame = 0; frame < frameCount; frame++)
        {
            if (MaxAbs(samples.Slice(frame * frameSize, frameSize)) >= threshold &&
                ++loudCount >= loudNeededForEarlyExit)
            {
                return 1f;
            }
        }

        var peaks = System.Buffers.ArrayPool<float>.Shared.Rent(frameCount);
        try
        {
            for (var frame = 0; frame < frameCount; frame++)
                peaks[frame] = MaxAbs(samples.Slice(frame * frameSize, frameSize));
            Array.Sort(peaks, 0, frameCount);
            // Пропускаем не более 1–2% самых громких кадров (щелчки), оставаясь в верху речевой энергии.
            return peaks[percentileIndex];
        }
        finally
        {
            System.Buffers.ArrayPool<float>.Shared.Return(peaks);
        }
    }

    private static float MaxAbs(ReadOnlySpan<float> span)
    {
        var i = 0;
        var max = 0f;
        if (Vector.IsHardwareAccelerated && span.Length >= Vector<float>.Count)
        {
            var vmax = Vector<float>.Zero;
            var limit = span.Length - Vector<float>.Count;
            for (; i <= limit; i += Vector<float>.Count)
            {
                var abs = Vector.Abs(new Vector<float>(span.Slice(i, Vector<float>.Count)));
                // GreaterThan возвращает false для NaN — полная эквивалентность скаляру (magnitude > max).
                vmax = Vector.ConditionalSelect(Vector.GreaterThan(abs, vmax), abs, vmax);
            }
            for (var lane = 0; lane < Vector<float>.Count; lane++)
            {
                if (vmax[lane] > max) max = vmax[lane];
            }
        }
        for (; i < span.Length; i++)
        {
            var magnitude = MathF.Abs(span[i]);
            if (magnitude > max) max = magnitude;
        }
        return max;
    }

    private static void ScaleAndClamp(ReadOnlySpan<float> source, float[] destination, float gain)
    {
        var i = 0;
        if (Vector.IsHardwareAccelerated && source.Length >= Vector<float>.Count)
        {
            var vgain = new Vector<float>(gain);
            var vmin = new Vector<float>(-1f);
            var vmax = Vector<float>.One;
            var stride = Vector<float>.Count;
            var limit = source.Length - stride;
            for (; i <= limit; i += stride)
            {
                var scaled = new Vector<float>(source[i..]) * vgain;
                // При отсутствии NaN (99.9999% случаев) ограничиваем векторно; на NaN откатываемся на Math.Clamp.
                if (Vector.EqualsAll(scaled, scaled))
                {
                    Vector.Min(Vector.Max(scaled, vmin), vmax).CopyTo(destination, i);
                }
                else
                {
                    for (var lane = 0; lane < stride; lane++)
                        destination[i + lane] = Math.Clamp(source[i + lane] * gain, -1f, 1f);
                }
            }
        }
        for (; i < source.Length; i++)
            destination[i] = Math.Clamp(source[i] * gain, -1f, 1f);
    }
}
