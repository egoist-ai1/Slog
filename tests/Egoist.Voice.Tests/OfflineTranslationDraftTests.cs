using Egoist.Voice.Services;

namespace Egoist.Voice.Tests;

public sealed class OfflineTranslationDraftTests
{
    [Fact]
    public async Task A_late_negation_inside_the_shown_translation_cannot_be_reported_as_success()
    {
        var calls = new List<string>();
        var drafts = new OfflineTranslationDrafts((text, _) =>
        {
            calls.Add(text);
            return Task.FromResult(VoiceTranslationOutcome.Success("We agree."));
        });
        var shown = await drafts.PreviewAsync("Мы согласны", default);
        var result = await drafts.FinishAsync("Мы не согласны.", shown.Text, default);
        Assert.Equal(TranslationFailureKind.Failed, result.Failure);
        Assert.Null(result.Text);
        Assert.Equal(["Мы согласны"], calls);
    }

    [Theory]
    [InlineData("Мы готовы. И вы?", "И вы?", "We are ready. And you?")]
    [InlineData("Мы готовы! И вы?", "И вы?", "We are ready! And you?")]
    [InlineData("Мы готовы и вы?", "и вы?", "We are ready and you?")]
    public async Task Final_sentence_boundary_after_a_pause_is_preserved_without_retranslating_the_prefix(
        string final, string tail, string expected)
    {
        var calls = new List<string>();
        var drafts = new OfflineTranslationDrafts((text, _) =>
        {
            calls.Add(text);
            return Task.FromResult(VoiceTranslationOutcome.Success(text == "Мы готовы" ? "We are ready." : "And you?"));
        });
        var shown = await drafts.PreviewAsync("Мы готовы", default);
        var result = await drafts.FinishAsync(final, shown.Text, default);
        Assert.Equal(expected, result.Text);
        Assert.Equal(["Мы готовы", tail], calls);
    }

    [Theory]
    [InlineData("Привет. Старая. Лишняя.")]
    [InlineData("Привет. Новая.")]
    public async Task Only_the_latest_hypothesis_is_continued_even_when_asr_returns_to_the_original(string initial)
    {
        var calls = new List<string>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new TaskCompletionSource<VoiceTranslationOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var live = new LiveTranslation((text, _, _) =>
        {
            calls.Add(text);
            entered.TrySetResult();
            return calls.Count == 1 ? first.Task :
                Task.FromResult(VoiceTranslationOutcome.Success(text == "Новая." ? "New." : "Old."));
        }, "English", default, local: true);
        live.Post(initial);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        live.Post("Промежуточная.");
        live.Post("Привет. Новая.");
        first.SetResult(VoiceTranslationOutcome.Success("Hello."));
        await LiveTestSession.WaitUntilAsync(() => live.Draft == "Hello. New.");
        Assert.Equal("Hello. New.", (await live.FinishAsync("Привет. Новая.", live.Draft)).Text);
        Assert.Equal(["Привет.", "Новая."], calls);
    }

    [Fact]
    public async Task Repeated_hypotheses_and_complete_sentences_are_reused_within_one_take()
    {
        var calls = new List<string>();
        var drafts = new OfflineTranslationDrafts((source, _) =>
        {
            calls.Add(source);
            return Task.FromResult(VoiceTranslationOutcome.Success(source switch
            {
                "Привет." => "Hello.",
                "Как" => "How?",
                "Как ты" => "How are you?",
                _ => throw new InvalidOperationException()
            }));
        });
        Assert.Equal("Hello. How", (await drafts.PreviewAsync("Привет. Как", default)).Text);
        await drafts.PreviewAsync("Привет. Как ты", default);
        await drafts.PreviewAsync("Привет. Как", default);
        await drafts.PreviewAsync("Привет. Как ты", default);
        Assert.Equal("Hello. How are you?", (await drafts.FinishAsync("Привет. Как ты?", "Hello. How", default)).Text);
        Assert.Equal(["Привет.", "Как", "Как ты"], calls);
    }

    [Fact]
    public async Task Only_the_unseen_tail_is_translated_even_if_the_latest_draft_changed_word_order()
    {
        var calls = new List<string>();
        using var live = new LiveTranslation((source, _, _) =>
        {
            calls.Add(source);
            var translated = source switch
            {
                "поедем" => "Let's go.",
                "поедем вместе" => "Together we will go.",
                "вместе завтра." => "together tomorrow.",
                _ => throw new InvalidOperationException()
            };
            return Task.FromResult(VoiceTranslationOutcome.Success(translated));
        }, "English", default, local: true);
        live.Post("поедем");
        await LiveTestSession.WaitUntilAsync(() => live.Draft == "Let's go");
        live.Post("поедем вместе");
        await LiveTestSession.WaitUntilAsync(() => live.Draft == "Together we will go");
        live.StopDrafts();
        Assert.Null(live.Draft);
        var completion = live.FinishAsync("Поедем вместе завтра.", "Let's go");
        Assert.Same(completion, live.FinishAsync("повтор"));
        Assert.Equal("Let's go together tomorrow.", (await completion).Text);
        Assert.Equal(["поедем", "поедем вместе", "вместе завтра."], calls);
    }

    [Fact]
    public async Task Long_take_preserves_unchanged_segments_and_only_revises_while_held()
    {
        var calls = new List<string>();
        var drafts = new OfflineTranslationDrafts((source, _) =>
        {
            calls.Add(source);
            var output = source switch
            {
                "один два три четыре пять шесть семь" => "One to seven.",
                "ноль два три четыре пять шесть семь" => "Zero to seven.",
                "и ещё" => "And more.",
                "и ещё раз" => "And once more.",
                "сегодня." => "today.",
                _ => throw new InvalidOperationException()
            };
            return Task.FromResult(VoiceTranslationOutcome.Success(output));
        });
        const string first = "один два три четыре пять шесть семь и ещё";
        const string revised = "ноль два три четыре пять шесть семь и ещё раз";
        await drafts.PreviewAsync(first, default);
        await drafts.PreviewAsync(first + " раз", default);
        var shown = (await drafts.PreviewAsync(revised, default)).Text;
        Assert.Equal("Zero to seven and once more", shown);
        var final = await drafts.FinishAsync(revised + " сегодня.", shown, default);
        Assert.Equal(shown + " today.", final.Text);
        Assert.Equal(["один два три четыре пять шесть семь", "и ещё", "и ещё раз",
            "ноль два три четыре пять шесть семь", "сегодня."], calls);
    }

    [Fact]
    public async Task Earlier_recognition_changes_leave_the_translated_prefix_and_do_not_duplicate_repeated_words()
    {
        var calls = new List<string>();
        var drafts = new OfflineTranslationDrafts((text, _) =>
        {
            calls.Add(text);
            return Task.FromResult(VoiceTranslationOutcome.Success(text == "сейчас." ? "now." : "Repeat twice"));
        });
        var shown = await drafts.PreviewAsync("тогда повтори да да", default);
        var result = await drafts.FinishAsync("Пожалуйста, повтори да да сейчас.", shown.Text, default);
        Assert.Equal("Repeat twice now.", result.Text);
        Assert.Equal(["тогда повтори да да", "сейчас."], calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Unexpected_long_sentence_for_a_short_tail_is_retried_once_or_rejected(bool recovered)
    {
        var calls = new List<string>();
        var drafts = new OfflineTranslationDrafts((text, _) =>
        {
            calls.Add(text);
            var output = text == "работаем" ? "We work" : recovered && text == "вместе"
                ? "together" : "This sentence has no connection with the requested translation.";
            return Task.FromResult(VoiceTranslationOutcome.Success(output));
        });
        var shown = await drafts.PreviewAsync("работаем", default);
        var result = await drafts.FinishAsync("Работаем вместе.", shown.Text, default);
        Assert.Equal(recovered ? "We work together." : null, result.Text);
        Assert.Equal(["работаем", "вместе.", "вместе"], calls);
    }

    [Fact]
    public async Task Release_reuses_an_in_flight_word_without_publishing_after_stop()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<VoiceTranslationOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var live = new LiveTranslation((_, _, token) =>
        {
            Interlocked.Increment(ref calls);
            entered.TrySetResult();
            return response.Task.WaitAsync(token);
        }, "English", default, local: true);
        live.Post("спасибо");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        live.StopDrafts();
        live.Post("устарело");
        var completion = live.FinishAsync("Спасибо!");
        response.SetResult(VoiceTranslationOutcome.Success("Thank you."));
        Assert.Equal("Thank you!", (await completion.WaitAsync(TimeSpan.FromSeconds(3))).Text);
        Assert.Equal(1, calls);
        Assert.Null(live.Draft);
    }

    [Fact]
    public async Task Release_does_not_start_other_windows_of_a_stale_preview()
    {
        var calls = new List<string>();
        var first = new TaskCompletionSource<VoiceTranslationOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        var drafts = new OfflineTranslationDrafts((text, _) =>
        {
            calls.Add(text);
            return calls.Count == 1 ? first.Task : Task.FromResult(VoiceTranslationOutcome.Success("new."));
        });
        var pending = drafts.PreviewAsync("Раз два три четыре пять шесть семь старый хвост", default);
        drafts.StopDrafts();
        first.SetResult(VoiceTranslationOutcome.Success("One through seven."));
        await pending;
        var final = await drafts.FinishAsync("Раз два три четыре пять шесть семь новый.", "One through seven", default);
        Assert.Equal("One through seven new.", final.Text);
        Assert.Equal(["Раз два три четыре пять шесть семь", "новый."], calls);
    }

    [Fact]
    public async Task Cancellation_still_aborts_the_local_inference_after_release()
    {
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource();
        using var live = new LiveTranslation(async (_, _, token) =>
        {
            entered.SetResult(token);
            await Task.Delay(Timeout.Infinite, token);
            return VoiceTranslationOutcome.Success("stale");
        }, "English", cts.Token, local: true);
        live.Post("слово");
        var pending = await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var result = live.FinishAsync("слово");
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => result.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.True(pending.IsCancellationRequested);
        Assert.Null(live.Draft);
    }

    [Theory]
    [InlineData("Good", "Добрый вечер.", 2)]
    [InlineData("Go", "Добрый вечер.", 1)]
    [InlineData("Unconfirmed", "Добрый вечер.", 1)]
    public async Task Ambiguous_visible_text_or_failed_tail_never_returns_the_source(string shown, string final, int expected)
    {
        var calls = new List<string>();
        using var live = new LiveTranslation((s, _, _) =>
        {
            calls.Add(s);
            return Task.FromResult(VoiceTranslationOutcome.Success(s == "Добрый" ? "Good" : s));
        }, "English", default, local: true);
        live.Post("Добрый");
        await LiveTestSession.WaitUntilAsync(() => live.Draft == "Good");
        var result = await live.FinishAsync(final, shown);
        Assert.False(result.Succeeded);
        Assert.Null(result.Text);
        Assert.Equal(expected, calls.Count);
        Assert.DoesNotContain(final, calls);
    }

    [Fact]
    public async Task Without_a_visible_draft_the_ordinary_translation_is_still_available()
    {
        using var live = new LiveTranslation((source, _, _) =>
            Task.FromResult(VoiceTranslationOutcome.Success(source == "Привет!" ? "Hello!" : "")),
            "English", default, local: true);
        Assert.Equal("Hello!", (await live.FinishAsync("Привет!", null)).Text);
    }

    [Fact]
    public void Decoder_keeps_the_first_maximum_and_excludes_the_padding_token()
    {
        var random = new Random(310);
        var scores = new float[OfflineTranslationTokenizer.Start + 1];
        for (var trial = 0; trial < 12; trial++)
        {
            for (var i = 0; i < scores.Length; i++) scores[i] = random.NextSingle() - 0.9f;
            scores[^1] = float.PositiveInfinity;
            scores[^2] = 3;
            if (trial > 0) scores[trial * 4701] = 3;
            scores[100] = float.NaN;
            Assert.Equal(Array.IndexOf(scores, 3f), OfflineTranslationModel.BestToken(scores));
        }
    }

    [Fact]
    public void Switching_translation_preserves_other_settings_and_rejects_unreadable_files()
    {
        var root = Directory.CreateTempSubdirectory("slog-translate-");
        var settings = new DictationSettingsService(root.FullName);
        try
        {
            var expected = DictationSettings.Default with { RememberClickedField = false, Theme = AppTheme.Dark };
            settings.Save(expected);
            Assert.True(settings.TrySetEnglishTranslation(true));
            Assert.Equal(expected with { TranslateToEnglish = true }, settings.Load());
            Assert.True(settings.TrySetEnglishTranslation(false));
            Assert.Equal(expected, settings.Load());
            File.WriteAllText(settings.SettingsPath, "{");
            Assert.False(settings.TrySetEnglishTranslation(true));
            Assert.Equal("{", File.ReadAllText(settings.SettingsPath));
        }
        finally
        {
            File.Delete(settings.SettingsPath);
            root.Delete();
        }
    }
}
