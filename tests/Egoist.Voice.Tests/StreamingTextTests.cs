using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Egoist.Voice.Services;

namespace Egoist.Voice.Tests;

public sealed class StreamingTextTests
{
    [Theory]
    [InlineData("", "Привет", "Привет")]
    [InlineData("Уже здесь", "Здесь", "Уже здесь")]
    [InlineData("всё так", "Все так, верно?", "всё так, верно?")]
    [InlineData("Очень очень", "Очень, очень хорошо.", "Очень очень хорошо.")]
    [InlineData("Это очень", "Это очень очень важно.", "Это очень очень важно.")]
    [InlineData("Да, да!", "да да, продолжай", "Да, да! продолжай")]
    [InlineData("Новая версия", "Другая фраза", "Новая версия")]
    [InlineData("How are you", "How ARE you today?", "How are you today?")]
    [InlineData("Едем зав", "Едем завтра.", "Едем завтра.")]
    [InlineData("Начало уже здесь", "Начало было здесь всегда.", "Начало уже здесь всегда.")]
    public void Completion_keeps_every_confirmed_character(string visible, string final, string expected) =>
        Assert.Equal(expected, StreamingText.Complete(visible, final));

    [Theory]
    [InlineData("Сегодня можно идти", "Сегодня можно не идти домой.")]
    [InlineData("Нужно заказать билеты", "Нужно заказать по льготной цене билеты завтра.")]
    [InlineData("Нужно заказать билеты", "Нужно заказать новые билеты билеты завтра.")]
    [InlineData("Сегодня можно идти домой", "Сегодня можно не идти домой завтра.")]
    public void Late_insertions_inside_confirmed_text_require_the_full_version(string visible, string final)
    {
        Assert.Equal(visible, StreamingText.Complete(visible, final, out var conflict));
        Assert.True(conflict);
    }

    [Theory]
    [InlineData("same")]
    [InlineData("different")]
    [InlineData("shorter")]
    [InlineData("rate")]
    [InlineData("cancel")]
    public async Task Decoder_continues_only_with_the_exact_audio_prefix(string scenario)
    {
        var fake = new FakeSession();
        float[] pcm = [1f, 2f, 3f, 4f];
        using (var tail = new LiveSpeechTail())
        {
            Assert.True(tail.Offer(fake, 2, SHA256.HashData(MemoryMarshal.AsBytes(pcm.AsSpan(0, 2)))));
            if (scenario == "different") pcm[0] = -1;
            if (scenario == "shorter") pcm = [1f];
            if (scenario == "cancel")
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    tail.CompleteAsync(pcm, 16000, true, true, new CancellationToken(true)));
            else
            {
                var result = await tail.CompleteAsync(pcm, scenario == "rate" ? 48000 : 16000, true, true, default);
                Assert.Equal(scenario == "same", result != null);
            }
        }
        Assert.Equal(scenario == "same" ? 1 : 0, fake.Finishes);
        Assert.Equal(1, fake.Disposals);
    }

    private sealed class FakeSession : ITinyAsrSession
    {
        public int Finishes, Disposals;
        public string Push(float[] samples) { Assert.Equal([3f, 4f], samples); return "Тест"; }
        public string Finish() { Finishes++; return "Тест."; }
        public void Dispose() => Disposals++;
    }
}
