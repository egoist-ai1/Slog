namespace Egoist.Voice.Core;

// Only for the pinned GigaAM v4 INT8 encoder (SHA-256 4cc7dd3e...). Recalibrate
// when changing that graph. The two decoded strings alone cannot distinguish
// a dropped «гэ-тэ-а» from a literal «и пять».
internal static class SpokenGameEnding
{
    private const int Width = 320;
    private const int Lookback = 26;
    private const int FinalFrames = 8;
    private const string EncoderSha256 = "4cc7dd3e2a5f1503239df920976d419287f67df87f1849fff0c34ce4b3d58e20";

    private static readonly string[] Titles =
    [
        "киберпанк", "киберпанк 2077", "киберпанк две тысячи семьдесят семь", "cyberpunk 2077",
        "доту два", "дота два", "доту 2", "dota 2", "майнкрафт", "minecraft", "форза", "форзу", "forza",
        "роблокс", "roblox", "фортнайт", "fortnite", "кс два", "cs2", "ведьмака три", "rdr 2",
        "ред дед редемпшен два", "скайрим", "skyrim", "варкрафт", "valorant", "валорант"
    ];

    private static bool HasExplicitTitle(string raw, string formatted)
    {
        const string shortTitle = "гт пять";
        if (!raw.EndsWith(" " + shortTitle, StringComparison.Ordinal) ||
            raw.AsSpan().IndexOfAny("/\\`[]") >= 0) return false;
        var prefix = raw.AsSpan(0, raw.Length - shortTitle.Length);
        var other = formatted.AsSpan().TrimEnd(".!?");
        if (!other.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        var title = other[prefix.Length..];
        return title.Equals("GTA 5", StringComparison.OrdinalIgnoreCase) ||
               title.Equals("ГТА 5", StringComparison.OrdinalIgnoreCase);
    }

    internal static int CandidateLength(string raw, string formatted)
    {
        if (!raw.EndsWith("пять", StringComparison.Ordinal) || formatted.Length < 4) return 0;
        if (HasExplicitTitle(raw, formatted)) return "гт пять".Length;
        var tail = formatted.AsSpan().TrimEnd(".!?");
        if (!tail.EndsWith(" и 5", StringComparison.OrdinalIgnoreCase) &&
            !tail.EndsWith(" и пять", StringComparison.OrdinalIgnoreCase) &&
            !tail.EndsWith(" и GTA 5", StringComparison.OrdinalIgnoreCase) &&
            !tail.EndsWith(" и ГТА 5", StringComparison.OrdinalIgnoreCase)) return 0;

        int replace = raw.EndsWith(" и пять", StringComparison.Ordinal) ? "пять".Length :
            raw.EndsWith(" и опять", StringComparison.Ordinal) && tail.EndsWith(" и 5", StringComparison.OrdinalIgnoreCase)
                ? "опять".Length :
            raw.EndsWith(" и гт пять", StringComparison.Ordinal) ? "гт пять".Length : 0;
        if (replace == 0 || raw.AsSpan().IndexOfAny("/\\`[]") >= 0) return 0;
        var before = raw.AsSpan(0, raw.Length - replace - " и ".Length);
        foreach (var title in Titles)
        {
            if (before.EndsWith(title, StringComparison.OrdinalIgnoreCase) &&
                (before.Length == title.Length || before[^(title.Length + 1)] == ' ')) return replace;
        }
        return 0;
    }

    // Sparse linear classifier over the existing [head, 1, frame, channel] tensor.
    // Columns 0..319 are the formatting head, 320..639 the literal one. Pool
    // 18 frames preceding «пять» (40 ms/frame), without copying the tensor.
    private readonly record struct Feature(int Channel, bool Minimum, float Weight);
    private static readonly Feature[] Features =
    [
        new(375, true, -0.1984485f), new(15, false, -0.2499835f),
        new(309, true, -0.1566032f), new(512, false, 0.0875803f),
        new(365, true, 0.0748927f), new(156, false, 0.1583573f),
        new(601, true, 0.1350937f), new(161, false, -0.1569063f),
        new(418, false, -0.0907796f), new(105, true, -0.1142472f),
        new(179, true, 0.1106779f), new(251, true, -0.2176673f),
        new(214, true, 0.1138534f), new(536, false, 0.1021234f),
        new(341, true, -0.1222526f), new(176, true, 0.0717408f),
        new(195, true, 0.1532668f), new(329, true, -0.0808493f),
        new(632, false, -0.0396331f), new(468, true, 0.0703367f)
    ];

    // Steady background noise can hide the trailing pause from the ordinary
    // silence trimmer. Align just the feature window, never trim audio here.
    internal static int NoiseTailOffset(ReadOnlySpan<float> samples)
    {
        const int step = 640; // 40 ms at 16 kHz
        if (samples.Length < 8 * step) return 0;
        static float Energy(ReadOnlySpan<float> block)
        {
            float sum = 0;
            foreach (var value in block) sum += value * value;
            return sum;
        }

        float floor = Energy(samples[^step..]);
        if (!(floor > 0.000064f)) return 0; // below −70 dBFS
        int limit = Math.Min(25, samples.Length / step);
        for (int i = 1; i < limit; i++)
        {
            float energy = Energy(samples.Slice(samples.Length - (i + 1) * step, step));
            if (energy > 2 * floor) return Math.Max(0, i - 6); // keep 160 ms plus speech decay
            if (energy < floor / 2) return 0;
        }
        return 0;
    }

    internal static bool Confirmed(ReadOnlySpan<float> projected, long frames, ReadOnlySpan<float> samples = default)
    {
        if (GigaAmV4Models.Encoder.Sha256 != EncoderSha256 ||
            frames < Lookback || frames > int.MaxValue / (2 * Width) ||
            projected.Length != frames * 2 * Width) return false;

        int shift = NoiseTailOffset(samples);
        if (frames < Lookback + shift) return false;
        float score = -0.134467f;
        foreach (var feature in Features)
        {
            int offset = ((feature.Channel / Width + 1) * (int)frames - Lookback - shift) * Width +
                         feature.Channel % Width;
            float extremum = projected[offset];
            for (int frame = 1; frame < Lookback - FinalFrames; frame++)
            {
                float value = projected[offset + frame * Width];
                extremum = feature.Minimum ? MathF.Min(extremum, value) : MathF.Max(extremum, value);
            }
            score += feature.Weight * extremum;
        }
        // Leave a margin above the ambiguous range. Prefer a missed title to
        // inventing a game when the speaker actually said «и пять».
        return float.IsFinite(score) && score >= 0.60f;
    }
}
