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
        Assert.Equal(length, SpokenGameEnding.CandidateLength(raw, formatted));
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
        Assert.Equal(expected, SpokenGameEnding.CandidateLength("вчера играл в гт пять", other));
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
