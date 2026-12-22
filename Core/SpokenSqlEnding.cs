namespace Egoist.Voice.Core;

/// <summary>Corroborate a final SQL lost by the literal head. Only one narrow
/// disagreement can reach the signal check. Both heads use the same 16 kHz PCM.</summary>
internal static class SpokenSqlEnding
{
    private static readonly string[] QueryEndings =
        ["запрос на языке", "запроса на языке", "запросы на языке", "запросов на языке"];

    internal static string Reconcile(string raw, string formatted, ReadOnlyMemory<float> samples)
    {
        if (formatted.Length - raw.Length is not (4 or 5) ||
            !raw.EndsWith(" языке", StringComparison.OrdinalIgnoreCase)) return raw;
        var suffix = formatted.AsSpan(raw.Length);
        if (suffix is not (" SQL" or " SQL." or " SQL?" or " SQL!") ||
            !formatted.AsSpan(0, raw.Length).Equals(raw, StringComparison.OrdinalIgnoreCase)) return raw;

        foreach (var ending in QueryEndings)
        {
            if (!raw.EndsWith(ending, StringComparison.OrdinalIgnoreCase)) continue;
            var start = raw.Length - ending.Length;
            if (start != 0 && raw[start - 1] != ' ') return raw;
            foreach (var c in raw)
                if (c != ' ' && !char.IsLetter(c)) return raw;
            var decoded = Services.GigaAmV4Inference.TrimExcessOuterSilence(samples);
            if (HasSpokenEnding(decoded.Span)) return raw + " SQL";
        }
        return raw;
    }

    // «эс кью эл» has a sustained /s/ followed by voiced sound. Use the ratio
    // of first-difference energy to signal energy as a cheap high-frequency test.
    // The pattern alone never chooses a word. Silence, clicks and isolated hiss fail.
    private static bool HasSpokenEnding(ReadOnlySpan<float> samples)
    {
        const int frame = 320; // 20 ms
        const int limit = 100;
        var count = Math.Min(limit, samples.Length / frame);
        if (count < 20) return false;
        Span<float> power = stackalloc float[limit];
        Span<float> changes = stackalloc float[limit];
        float peak = 0;
        for (var i = 0; i < count; i++)
        {
            var block = samples.Slice(samples.Length - (count - i) * frame, frame);
            float energy = 0, difference = 0;
            var previous = block[0];
            foreach (var value in block)
            {
                var delta = value - previous;
                energy += value * value;
                difference += delta * delta;
                previous = value;
            }
            power[i] = energy;
            changes[i] = difference;
            peak = Math.Max(peak, energy);
        }
        if (peak < frame * 1e-6f) return false;
        int lastVoiced = -1, voiced = 0, run = 0, hiss = 0, strongHiss = 0;
        for (var i = count - 1; i >= 0; i--)
        {
            if (power[i] > peak * .06f && changes[i] < power[i] * .45f)
            {
                // Ignore short spikes in the background after the speaker stopped.
                if (lastVoiced >= 0) voiced++;
                else if (++run == 4)
                {
                    lastVoiced = i + run - 1;
                    voiced = run;
                }
            }
            else run = 0;
            if (lastVoiced < 0) continue;
            if (lastVoiced - i > 35) break;
            if (power[i] > peak * .005f && changes[i] > power[i])
            {
                if (changes[i] > power[i] * 1.8f) strongHiss++;
                if (++hiss >= 3 && strongHiss >= 2 && voiced >= 7)
                {
                    // A detached burst of noise followed by a tone is insufficient.
                    // Require vowel energy before the sibilant as well.
                    var before = 0;
                    for (var j = i - 1; j >= Math.Max(0, i - 12); j--)
                        if (power[j] > peak * .04f && changes[j] < power[j] * .45f && ++before >= 3)
                            return true;
                }
            }
            else hiss = strongHiss = 0;
        }
        return false;
    }
}
