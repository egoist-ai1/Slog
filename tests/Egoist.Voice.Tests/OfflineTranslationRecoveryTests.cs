using Egoist.Voice.Services;

namespace Egoist.Voice.Tests;

public sealed class OfflineTranslationRecoveryTests
{
    // 99 продолжает предыдущее слово, ноль завершает входную последовательность.
    private static readonly long[] Source = [2, 3, 4, 5, 99, 6, 7, 8, 9, 0];

    [Fact]
    public void Only_the_failed_sentence_is_split_and_every_token_survives()
    {
        var calls = new List<long[]>();
        var result = OfflineTranslationModel.TranslateComplete(Source, id => id != 99, part =>
        {
            calls.Add(part);
            return calls.Count switch { 1 => null, 2 => "First", _ => "second." };
        }, default);
        Assert.Equal("First second.", result);
        Assert.Equal(3, calls.Count);
        Assert.Equal([2L, 3, 4, 5, 99, 0], calls[1]);
        Assert.Equal([6L, 7, 8, 9, 0], calls[2]);
    }

    [Fact]
    public void Missing_part_never_publishes_a_partial_result()
    {
        var n = 0;
        Assert.Null(OfflineTranslationModel.TranslateComplete(Source, id => id != 99,
            _ => ++n == 2 ? "First" : null, default));
        Assert.Equal(3, n);
        Assert.Equal("OK", OfflineTranslationModel.TranslateComplete(Source, _ => throw new Exception(),
            _ => "OK", default));
        Assert.Null(OfflineTranslationModel.TranslateComplete([2, 3, 0], _ => true, _ => null, default));
    }

    [Fact]
    public void Cancellation_before_second_part_stops_the_decoder()
    {
        using var cts = new CancellationTokenSource();
        int calls = 0;
        Assert.Throws<OperationCanceledException>(() =>
            OfflineTranslationModel.TranslateComplete(Source, id => id != 99, _ =>
            {
                if (++calls == 1) return null;
                cts.Cancel();
                return "First";
            }, cts.Token));
        Assert.Equal(2, calls);
    }
}
