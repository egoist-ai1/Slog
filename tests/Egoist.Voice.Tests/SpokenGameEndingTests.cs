using Egoist.Voice.Core;
using Egoist.Voice.Services;

namespace Egoist.Voice.Tests;

public sealed class SpokenGameEndingTests
{
    [Theory]
    [InlineData("сейчас играю в киберпанк две тысячи семьдесят семь и пять", "Сейчас играю в Киберпанк 2077 и 5.", 4)]
    [InlineData("сейчас играю в киберпанк две тысячи семьдесят семь и гт пять", "Сейчас играю в Киберпанк 2077 и 5.", 7)]
    [InlineData("играю в майнкрафт и пять", "Играю в Майнкрафт и пять!", 4)]
    [InlineData("осталось четыре и пять", "Осталось 4 и 5.", 0)]
    [InlineData("некиберпанк и пять", "Некиберпанк и 5.", 0)]
    [InlineData("майнкрафт и пять минут", "Майнкрафт и 5 минут.", 0)]
    [InlineData("путь / майнкрафт и пять", "Путь / Майнкрафт и 5.", 0)]
    [InlineData("форза и гт пять", "Forza и GT 5.", 0)]
    [InlineData("форза и опять", "Forza и 5.", 5)]
    [InlineData("форза и опять", "Forza и опять.", 0)]
    [InlineData("форза и пять", "Forza и 5/2.", 0)]
    [InlineData("форза и пять", "", 0)]
    [InlineData("форза и гта пять", "Forza и GTA 5.", 0)]
    public void Only_consider_ambiguous_game_endings(string raw, string formatted, int length)
    {
        var candidate = SpokenGameEnding.FindCandidate(raw, formatted);
        Assert.Equal(length, candidate.Length);
        Assert.False(candidate.CheckEarlierWindow);
        Assert.Same(formatted, candidate.CorrectFormatted(formatted));
    }

    [Theory]
    [InlineData("включи форзу и гт пять", "Включи Forza и гадь.", "включи форзу и GTA пять", "Включи Forza и GTA 5.")]
    [InlineData("люблю майнкрафт и гт пять", "Люблю Minecraft и где-то 5!", "люблю майнкрафт и GTA пять", "Люблю Minecraft и GTA 5!")]
    [InlineData("играю в роблокс иг пять", "Играю в Roblox иг это опять?", "играю в роблокс и GTA пять", "Играю в Roblox и GTA 5?")]
    public void Recover_decoder_disagreements_after_game_titles(string raw, string formatted, string expectedRaw,
        string expectedFormatted)
    {
        var candidate = SpokenGameEnding.FindCandidate(raw, formatted);
        Assert.True(candidate.CheckEarlierWindow);
        Assert.Equal(expectedRaw, string.Concat(raw.AsSpan(0, raw.Length - candidate.Length), candidate.Replacement));
        Assert.Equal(expectedFormatted, candidate.CorrectFormatted(formatted));
    }

    [Theory]
    [InlineData("форза и гт пять", "Forza и GT 5.")]
    [InlineData("форза и гт пять", "Четыре и где-то 5.")]
    [InlineData("четыре и гт пять", "Forza и гадь.")]
    [InlineData("форза и где то пять", "Forza и где-то 5.")]
    [InlineData("форза и пять", "Forza и гадь.")]
    [InlineData("форза и опять", "Forza иг это опять.")]
    [InlineData("форза иг пять", "Forza и опять.")]
    [InlineData("путь / форза и гт пять", "Forza и гадь.")]
    [InlineData("форза и гт пять", "Путь / Forza и где-то 5.")]
    public void Reject_unrelated_disagreements_and_codes(string raw, string formatted)
    {
        Assert.Equal(0, SpokenGameEnding.FindCandidate(raw, formatted).Length);
    }

    [Fact]
    public void Require_evidence_before_the_number_in_the_correct_head()
    {
        const int frames = 60, width = 320;
        var tensor = new float[2 * frames * width];
        Assert.False(SpokenGameEnding.Confirmed(tensor, frames));
        tensor[(frames - 20) * width + 55] = -5;
        tensor[(2 * frames - 8) * width + 55] = -5;
        tensor[(2 * frames - 27) * width + 55] = -5;
        Assert.False(SpokenGameEnding.Confirmed(tensor, frames));
        int index = (2 * frames - 20) * width + 55;
        tensor[index] = -3;
        Assert.False(SpokenGameEnding.Confirmed(tensor, frames));
        tensor[index] = -5;
        Assert.True(SpokenGameEnding.Confirmed(tensor, frames));
        tensor[index] = float.NaN;
        Assert.False(SpokenGameEnding.Confirmed(tensor, frames));
    }

    [Fact]
    public void Check_an_earlier_window_only_for_decoder_disagreements()
    {
        const int frames = 60, width = 320;
        var tensor = new float[2 * frames * width];
        int earlier = (2 * frames - 28) * width + 55;
        tensor[earlier] = -3;
        Assert.False(SpokenGameEnding.Confirmed(tensor, frames, checkEarlierWindow: true));
        tensor[earlier] = -5;
        Assert.False(SpokenGameEnding.Confirmed(tensor, frames));
        Assert.True(SpokenGameEnding.Confirmed(tensor, frames, checkEarlierWindow: true));
        Assert.False(SpokenGameEnding.Confirmed(new float[29 * 640], 29, checkEarlierWindow: true));
    }

    [Fact]
    public void Align_only_a_steady_noise_tail_after_voice()
    {
        var samples = new float[640 * 24];
        Assert.Equal(0, SpokenGameEnding.NoiseTailOffset(samples));
        Array.Fill(samples, 0.01f);
        Assert.Equal(0, SpokenGameEnding.NoiseTailOffset(samples));
        samples.AsSpan(0, 640 * 8).Fill(0.1f);
        Assert.Equal(10, SpokenGameEnding.NoiseTailOffset(samples));
        samples.AsSpan(640 * 21, 640).Clear();
        Assert.Equal(0, SpokenGameEnding.NoiseTailOffset(samples));
    }

    [Theory]
    [InlineData("Вчера играл в GTA 5.", 7)]
    [InlineData("Вчера играл в ГТА 5!", 7)]
    [InlineData("Вчера играл в GT 5.", 0)]
    [InlineData("Завтра играю в GTA 5.", 0)]
    public void Check_explicit_game_name_against_audio_only_if_the_rest_matches(string other, int expected)
    {
        var candidate = SpokenGameEnding.FindCandidate("вчера играл в гт пять", other);
        Assert.Equal(expected, candidate.Length);
        Assert.False(candidate.CheckEarlierWindow);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(255)]
    [InlineData(256)]
    [InlineData(257)]
    [InlineData(1025)]
    public void Decoder_preserves_both_heads_at_buffer_boundaries(int length)
    {
        string[] vocabulary = ["<unk>", "▁я", "а", "▁б"];
        long[] tokens = [1, -1, .. Enumerable.Range(1, length - 1).SelectMany(_ => new long[] { 2, 1024 }), 3, 1, 0, 3];
        Assert.Equal("я" + new string('а', length - 1) + " б ", GigaAmV4Inference.DecodeHead(tokens, 0, vocabulary, " "));
        Assert.Equal("я б", GigaAmV4Inference.DecodeHead(tokens, 1, vocabulary, " "));
    }

    [Fact]
    public void Reject_incomplete_or_unexpected_projection()
    {
        Assert.False(SpokenGameEnding.Confirmed(new float[25 * 640], 25));
        Assert.False(SpokenGameEnding.Confirmed(new float[26 * 640 - 1], 26));
        Assert.False(SpokenGameEnding.Confirmed([], long.MaxValue));
    }
}
