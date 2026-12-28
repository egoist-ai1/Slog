using System.Threading.Channels;
#if !TINY_ASR
using Egoist.Translation.Client;
using Egoist.Translation.Contracts;
#endif
using Egoist.Voice.Services;

namespace Egoist.Voice.Tests;

public sealed class LiveTranslationTests
{
    [Fact]
    public async Task Continuous_speech_publishes_completed_translations_and_keeps_only_the_latest_phrase()
    {
        var engine = new Engine();
        using var live = new LiveTranslation(engine.TranslateAsync, "English", default);
        live.Post("один");
        var first = await engine.NextAsync();
        Assert.Equal("один", first.Text);
        Assert.Equal("English", first.Language);
        for (var i = 2; i < 100; i++) live.Post($"один {i}");
        live.Post("один два");
        Assert.Null(live.Draft);
        Assert.False(first.Token.IsCancellationRequested);
        first.Succeed("one");

        var second = await engine.NextAsync();
        Assert.Equal("один два", second.Text);
        Assert.Equal("one", live.Draft);
        live.Post("один два три");
        second.Succeed("one two");

        var third = await engine.NextAsync();
        Assert.Equal("один два три", third.Text);
        Assert.Equal("one two", live.Draft);
        third.Succeed("one two three");
        await LiveTestSession.WaitUntilAsync(() => live.Draft == "one two three");
        Assert.False(engine.Overlapped);
    }

    [Fact]
    public async Task Repeated_preview_ticks_do_not_repeat_inference_but_the_final_pass_is_independent()
    {
        var engine = new Engine();
        using var live = new LiveTranslation(engine.TranslateAsync, "German", default);
        live.Post(" ");
        live.Post("да");
        var first = await engine.NextAsync();
        for (var i = 0; i < 100; i++) live.Post("да");
        first.Succeed("ja");
        await LiveTestSession.WaitUntilAsync(() => live.Draft == "ja");
        live.Post("да");
        live.Post("нет");
        var second = await engine.NextAsync();
        Assert.Equal("нет", second.Text);
        second.Succeed("nein");
        await LiveTestSession.WaitUntilAsync(() => live.Draft == "nein");

        var finish = live.FinishAsync("нет");
        Assert.Same(finish, live.FinishAsync("повтор"));
        Assert.Null(live.Draft);
        var final = await engine.NextAsync();
        Assert.Equal("нет", final.Text);
        Assert.Equal("German", final.Language);
        final.Succeed("Nein.");
        Assert.Equal("Nein.", (await finish).Text);
    }

    [Fact]
    public async Task Stop_cancels_in_flight_discards_pending_and_waits_for_the_engine_before_final()
    {
        var engine = new Engine();
        using var live = new LiveTranslation(engine.TranslateAsync, "English", default);
        live.Post("раз");
        var slow = await engine.NextAsync();
        live.Post("раз два");
        live.StopDrafts();
        live.Post("раз два три");
        var finish = live.FinishAsync("итог");
        Assert.True(slow.Token.IsCancellationRequested);
        Assert.False(finish.IsCompleted);
        slow.Succeed("stale");

        var final = await engine.NextAsync();
        Assert.False(engine.Overlapped);
        Assert.Null(live.Draft);
        Assert.Equal("итог", final.Text);
        live.StopDrafts();
        Assert.False(final.Token.IsCancellationRequested);
        final.Succeed("final");
        Assert.Equal("final", (await finish).Text);
        Assert.Null(live.Draft);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cancellation_or_disposal_rejects_late_final_and_stops_new_drafts(bool dispose)
    {
        using var cancellation = new CancellationTokenSource();
        var engine = new Engine();
        using var live = new LiveTranslation(engine.TranslateAsync, "English", cancellation.Token);
        var finish = live.FinishAsync("да");
        var final = await engine.NextAsync();
        if (dispose) live.Dispose();
        else cancellation.Cancel();
        Assert.True(final.Token.IsCancellationRequested);
        final.Succeed("yes");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => finish);
        live.Post("нет");
        Assert.Null(live.Draft);
    }

    [Fact]
    public async Task Cancelling_the_recording_immediately_hides_a_published_draft_and_prevents_final_translation()
    {
        using var cancellation = new CancellationTokenSource();
        var engine = new Engine();
        using var live = new LiveTranslation(engine.TranslateAsync, "English", cancellation.Token);
        live.Post("слово");
        (await engine.NextAsync()).Succeed("word");
        await LiveTestSession.WaitUntilAsync(() => live.Draft == "word");
        cancellation.Cancel();
        Assert.Null(live.Draft);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => live.FinishAsync("слово"));
    }

    [Theory]
    [InlineData("привет мир")]
    [InlineData("  «Привет,   МИР!» ")]
    [InlineData(" ")]
    public async Task Echo_or_empty_response_never_reaches_the_field(string response)
    {
        var engine = new Engine();
        using var live = new LiveTranslation(engine.TranslateAsync, "English", default);
        live.Post("привет мир");
        var first = await engine.NextAsync();
        live.Post("привет мир снова");
        first.Succeed(response);
        var next = await engine.NextAsync();
        Assert.Null(live.Draft);
        next.Succeed("hello again");
        await LiveTestSession.WaitUntilAsync(() => live.Draft == "hello again");
        var finish = live.FinishAsync("Привет, мир!");
        (await engine.NextAsync()).Succeed(response);
        var result = await finish;
        Assert.Equal(TranslationFailureKind.Failed, result.Failure);
        Assert.Null(result.Text);
    }

    [Fact]
    public async Task Draft_failure_never_prevents_final_and_engine_exceptions_do_not_leak_the_source()
    {
        var engine = new Engine();
        using var live = new LiveTranslation(engine.TranslateAsync, "English", default);
        live.Post("раз");
        var first = await engine.NextAsync();
        live.Post("раз два");
        first.Reply.SetException(new InvalidOperationException(first.Text));
        var second = await engine.NextAsync();
        Assert.Null(live.Draft);
        second.Succeed("one two");
        await LiveTestSession.WaitUntilAsync(() => live.Draft == "one two");
        var finish = live.FinishAsync("секрет");
        (await engine.NextAsync()).Reply.SetException(new InvalidOperationException("секрет"));
        var result = await finish;
        Assert.Null(result.Text);
        Assert.Equal(TranslationFailureKind.Failed, result.Failure);
        Assert.DoesNotContain("секрет", result.UserMessage, StringComparison.Ordinal);
    }

#if TINY_ASR
    [Fact]
    public async Task Standalone_commands_reject_other_languages_without_loading_the_model()
    {
        using var client = new TranslatorClient();
        var result = await client.TranslateAsync("Привет", "German", _ => { }, default);
        Assert.False(client.Offline.IsLoaded);
        Assert.Equal(TranslationFailureKind.UnsupportedLanguage, result.Failure);
        Assert.Null(result.Text);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.TranslateAsync("Привет", "English", _ => { }, new CancellationToken(true)));
    }
#else
    [Theory]
    [InlineData("English", true, TranslationFailureKind.EngineBusy)]
    [InlineData("English", false, TranslationFailureKind.ModelInvalid)]
    [InlineData("Russian", true, TranslationFailureKind.UnsupportedLanguage)]
    [InlineData("en", true, TranslationFailureKind.UnsupportedLanguage)]
    public async Task Local_client_checks_identity_and_target_before_framing_and_uses_explicit_Russian(
        string language, bool trusted, TranslationFailureKind failure)
    {
        var gateway = new Gateway(trusted);
        using var client = new TranslatorClient(gateway);
        using var live = new LiveTranslation(client, language, default);
        var result = await live.FinishAsync("слово");
        Assert.Equal(failure, result.Failure);
        Assert.Null(result.Text);
        Assert.Same(TranslationEngineHealth.Initial, client.CurrentHealth);
        if (failure == TranslationFailureKind.EngineBusy)
        {
            Assert.Equal("слово", gateway.Request?.SourceText);
            Assert.Equal("ru", gateway.Request?.SourceLanguage);
            Assert.Equal("en", gateway.Request?.TargetLanguage);
            Assert.Equal(RequestPriority.Interactive, gateway.Request?.Priority);
        }
        else Assert.Null(gateway.Request);
    }

#endif
    private sealed record Call(string Text, string Language, CancellationToken Token)
    {
        internal TaskCompletionSource<VoiceTranslationOutcome> Reply { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal void Succeed(string text) => Reply.SetResult(VoiceTranslationOutcome.Success(text));
    }

    // Имитируем нативный вызов, который не выходит сразу после запроса отмены.
    private sealed class Engine
    {
        private readonly Channel<Call> _calls = Channel.CreateUnbounded<Call>();
        private int _active;
        internal bool Overlapped { get; private set; }

        internal Task<Call> NextAsync() => _calls.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(4));

        internal async Task<VoiceTranslationOutcome> TranslateAsync(string text, string language, CancellationToken token)
        {
            if (Interlocked.Increment(ref _active) != 1) Overlapped = true;
            var call = new Call(text, language, token);
            _calls.Writer.TryWrite(call);
            try { return await call.Reply.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
            finally { Interlocked.Decrement(ref _active); }
        }
    }

#if !TINY_ASR
    private sealed class Gateway(bool trusted) : ITranslationEngineGateway
    {
        internal TranslationRequest? Request { get; private set; }

        public Task<EngineStatusSnapshot> EnsureAvailableAsync(CancellationToken cancellationToken)
        {
            if (!trusted) throw Error(ProtocolErrorCode.ModelMismatch);
            return Task.FromResult(new EngineStatusSnapshot
            {
                State = EngineState.Ready, OfflineReady = true, Message = "ready", QueueDepth = 0, CacheEntries = 0
            });
        }

        public Task<TranslationResult> TranslateAsync(TranslationRequest request, CancellationToken cancellationToken)
        {
            Request = request;
            throw Error(ProtocolErrorCode.EngineBusy);
        }

        private static TranslationEngineException Error(ProtocolErrorCode code) =>
            new(new ProtocolError { Code = code, Message = "synthetic", Retryable = false });

        public void Dispose() { }
    }
#endif
}
