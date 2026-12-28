using Egoist.Voice.Services;
using System.Windows.Automation;
using System.Windows.Automation.Text;

namespace Egoist.Voice.Tests;

[Collection("Actual capture window")]
public sealed class LiveEditSessionTests(CaptureWindowDispatcher dispatcher)
{
    [Theory]
    [InlineData("Сообщение", "", true)]
    [InlineData("Сообщение", "Сообщение", false)]
    [InlineData("Сообщение", null, false)]
    [InlineData("\n", "\n", true)]
    [InlineData("\r\n", "\r\n", true)]
    [InlineData(" \n", " \n", false)]
    [InlineData("\n\n", "\n\n", false)]
    public void Chromium_marker_requires_an_empty_value_or_single_break_at_the_origin(
        string text, string? value, bool expected)
    {
        Assert.Equal(expected, AutomationLiveEditTarget.IsEmptyMarker(new(text, 0, 0), value));
        Assert.False(AutomationLiveEditTarget.IsEmptyMarker(new(text, 0, 1), value));
        Assert.False(AutomationLiveEditTarget.IsEmptyMarker(new(text, 1, 1), value));
    }

    [Theory]
    [InlineData("Текст сообщения", true)]
    [InlineData("\n", true)]
    [InlineData("\n", false)]
    public void Chromium_keeps_typing_after_the_first_word_and_preserves_a_real_break(string original, bool disappears)
    {
        var initial = new LiveEditState(original, 0, 0);
        var edit = new FakeEdit(initial) { EmptyMarker = disappears ? original : null };
        var session = new LiveEditSession(edit, initial, emptyMarker: true);
        Assert.True(session.Update("Привет"));
        Assert.True(session.Update("Привет как"));
        Assert.Equal((6, 6, " как"), edit.LastReplace);
        Assert.True(session.Update("Привет, как дела"));
        Assert.Equal((11, 11, " дела"), edit.LastReplace);
        Assert.True(session.Update("Привет, как дела сегодня"));
        Assert.True(session.Update("Привет, как дела сегодня?", final: true));
        Assert.Equal((24, 24, "?"), edit.LastReplace);
        Assert.Equal("Привет, как дела сегодня?" + (disappears ? "" : original), edit.State.Text);
    }

    [Fact]
    public void An_empty_marker_never_allows_erasing_a_manual_edit()
    {
        var edit = new FakeEdit(new("Напишите", 0, 0)) { EmptyMarker = "Напишите" };
        var session = new LiveEditSession(edit, edit.State, emptyMarker: true);
        Assert.True(session.Update("Привет"));
        edit.State = new("Привет!", 6, 6);
        Assert.False(session.Update("Привет, как дела?"));
        session.RollBack();
        Assert.Equal("Привет!", edit.State.Text);
    }

    [Fact]
    public void A_retained_line_break_must_be_present_after_rollback()
    {
        var edit = new FakeEdit(new("\n", 0, 0));
        var session = new LiveEditSession(edit, edit.State, emptyMarker: true);
        Assert.True(session.Update("Привет"));
        Assert.Equal("Привет\n", edit.State.Text);
        edit.OnRead = () =>
        {
            if (edit.State.Text == "\n") edit.State = new("", 0, 0);
        };
        session.RollBack();
        Assert.False(session.Restored);
    }

    [Fact]
    public void An_empty_marker_may_return_after_cancellation()
    {
        var edit = new FakeEdit(new("Введите текст", 0, 0)) { EmptyMarker = "Введите текст" };
        var session = new LiveEditSession(edit, edit.State, emptyMarker: true);
        Assert.True(session.Update("Привет"));
        Assert.True(session.Update("Привет, мир"));
        session.RollBack();
        Assert.True(session.Restored);
        Assert.Equal(new LiveEditState("Введите текст", 0, 0), edit.State);
    }

    [Fact]
    public void Delayed_acknowledgement_retries_only_reads_and_stops_on_interruption()
    {
        var expected = new LiveEditState("Привет", 6, 6);
        var reads = 0;
        LiveEditState? Read() => ++reads switch
        {
            1 => throw new ElementNotAvailableException(),
            2 => null,
            3 => expected with { Start = 0, End = 0 },
            _ => expected
        };
        Assert.Equal(expected, AutomationLiveEditTarget.AwaitAcknowledgement(expected, null, Read, () => true, default));
        Assert.Equal(4, reads);
        reads = 0;
        Assert.Null(AutomationLiveEditTarget.AwaitAcknowledgement(expected, null, Read, () => reads == 0, default));
        Assert.Equal(1, reads);
    }

    [Theory]
    [InlineData("ещё")]
    [InlineData("ещё слово")]
    public void Cancellation_during_confirmation_does_not_commit_the_draft(string final)
    {
        var original = new LiveEditState("тут ", 4, 4);
        var edit = new FakeEdit(original);
        var session = new LiveEditSession(edit, original);
        Assert.True(session.Update("ещё"));
        using var cancellation = new CancellationTokenSource();
        edit.OnRead = cancellation.Cancel;
        Assert.False(session.Update(final, final: true, cancellation.Token));
        Assert.False(session.IsCommitted);
        session.RollBack();
        Assert.Equal(original, edit.State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Cancellation_only_recovers_a_selection_made_by_the_target(bool ownSelection)
    {
        var original = new LiveEditState("до старое после", 3, 9);
        var edit = new FakeEdit(original);
        var session = new LiveEditSession(edit, original);
        Assert.True(session.Update("три слова"));
        edit.StopAfterSelection = ownSelection;
        if (!ownSelection) edit.State = edit.State with { Start = 7 };
        Assert.False(session.Update("три фразы"));
        var interrupted = new LiveEditState("до три слова после", 7, 12);
        Assert.Equal(interrupted, edit.State);
        session.RollBack();
        Assert.Equal(ownSelection ? original : interrupted, edit.State);
    }

    [Fact]
    public void Multiline_RichEdit_offsets_count_one_character_per_break()
    {
        const string text = "до\r\n🙂!";
        const int selection = (5 << 16) | 3;
        var state = new LiveEditState("до\r🙂!", 3, 5);
        Assert.Equal(state, NativeLiveEditTarget.FromNativeText(text, text.Length, selection, true));
        Assert.Equal(state, NativeLiveEditTarget.FromNativeText(text, 6, selection, true));
        Assert.Null(NativeLiveEditTarget.FromNativeText(text, 5, selection, true));
        Assert.Null(NativeLiveEditTarget.FromNativeText(text, text.Length, selection, false));
        Assert.Null(NativeLiveEditTarget.FromNativeText(text, text.Length, -1, true));
    }

    [Fact]
    public Task Hidden_editor_allows_verifying_automation_offsets_without_selecting_or_typing() =>
        dispatcher.RunAsync(async () =>
    {
        using var host = new System.Windows.Forms.Form();
        _ = host.Handle;
        using var edit = new System.Windows.Forms.TextBox { Parent = host, Text = "до 🙂 после" };
        var handle = edit.Handle;
        var original = edit.Text;
        // Реальный HWND принадлежит потоку с обработкой Windows-сообщений.
        // Клиент UIA, как в приложении, обращается из другого потока.
        await Task.Run(() =>
        {
            var element = AutomationElement.FromHandle(handle);
            var pattern = (TextPattern)element.GetCurrentPattern(TextPattern.Pattern);
            var document = pattern.DocumentRange;
            var text = document.GetText(-1);
            Assert.Equal(original, text);
            var range = AutomationLiveEditTarget.RangeAt(document, text, 5);
            Assert.NotNull(range);
            range.MoveEndpointByRange(TextPatternRangeEndpoint.Start, document, TextPatternRangeEndpoint.Start);
            Assert.Equal("до 🙂", range.GetText(-1));
            Assert.Null(AutomationLiveEditTarget.RangeAt(document, "то 🙂 после", 5));
        });
        Assert.False(host.Visible);
    });

    [Fact]
    public void Oversized_revisions_can_be_rejected_without_losing_the_previous_draft()
    {
        var original = new LiveEditState(new string('x', LiveEditSession.MaximumFieldLength), 0, 2);
        var edit = new FakeEdit(original);
        var session = new LiveEditSession(edit, original);
        Assert.True(session.Update("🙂"));
        Assert.False(session.Update("🙂!"));
        session.RollBack();
        Assert.Equal(original, edit.State);
    }

    [Fact]
    public void The_user_can_change_text_without_moving_the_caret()
    {
        var edit = new FakeEdit(new LiveEditState("до ", 3, 3));
        var session = new LiveEditSession(edit, edit.State);
        Assert.True(session.Update("слова"));
        edit.State = edit.State with { Text = "то слова" };
        Assert.False(session.Update("слова", final: true));
        session.RollBack();
        Assert.Equal("то слова", edit.State.Text);
    }

    [Fact]
    public void Empty_hypotheses_never_erase_the_selection_or_a_confirmed_draft()
    {
        var original = new LiveEditState("мой текст", 0, 3);
        var edit = new FakeEdit(original);
        var session = new LiveEditSession(edit, original);

        Assert.False(session.Update(""));
        Assert.False(session.HasEdited);
        Assert.Equal(original, edit.State);
        Assert.True(session.Update("твой"));
        Assert.False(session.Update("   "));
        Assert.Equal("твой текст", edit.State.Text);
        session.RollBack();
        Assert.Equal(original, edit.State);
    }

    [Fact]
    public void Invalid_utf16_and_partial_selections_cannot_start_a_write()
    {
        var edit = new FakeEdit(new LiveEditState("🙂", 0, 0));
        var session = new LiveEditSession(edit, edit.State);
        Assert.False(session.Update("\ud800"));
        Assert.False(session.Update("а\0б"));
        Assert.False(session.Update("\udc00"));
        edit.State = edit.State with { End = 1 };
        Assert.False(new LiveEditSession(edit, edit.State).Update("текст"));
        Assert.Null(edit.LastReplace);
    }

    [Theory]
    [InlineData("🙂", "🙃")]
    [InlineData("е\u0301", "е\u0300")]
    [InlineData("👨‍🚀", "👨‍🔬")]
    public void Changed_suffix_starts_at_a_whole_text_element(string first, string second)
    {
        var edit = new FakeEdit(new LiveEditState("новое: ", 7, 7));
        var session = new LiveEditSession(edit, edit.State);
        Assert.True(session.Update("я " + first));
        Assert.True(session.Update("я " + second));
        Assert.Equal((9, 9 + first.Length, second), edit.LastReplace);
    }

    [Fact]
    public void A_lost_provider_cannot_trigger_a_blind_retry()
    {
        var original = new LiveEditState("текст", 0, 5);
        var edit = new FakeEdit(original) { ThrowOnRead = true };
        var session = new LiveEditSession(edit, original);
        Assert.False(session.Update("замена"));
        Assert.True(session.HasEdited);
        Assert.False(session.CloseIfUnwritten());
        edit.ThrowOnRead = false;
        Assert.False(session.Update("другой текст", final: true));
        session.RollBack();
        Assert.Equal(original, edit.State);
    }

    [Fact]
    public void Rolling_back_closes_an_unwritten_session()
    {
        var edit = new FakeEdit(new LiveEditState("До", 2, 2));
        var session = new LiveEditSession(edit, edit.State);
        session.RollBack();
        Assert.False(session.Update("после"));
        Assert.Null(edit.LastReplace);
    }

    [Fact]
    public void Revises_only_the_words_it_inserted_and_finalizes_once()
    {
        var edit = new FakeEdit(new LiveEditState("До старое после", 3, 9));
        var session = new LiveEditSession(edit, edit.State);

        Assert.True(session.Update("Я приду"));
        Assert.Equal("До Я приду после", edit.State.Text);
        Assert.True(session.Update("Я приду, если"));
        Assert.Equal((10, 10, ", если"), edit.LastReplace);
        Assert.True(session.Update("Я приду, если успею.", final: true));
        Assert.Equal("До Я приду, если успею. после", edit.State.Text);
        Assert.True(session.IsCommitted);
        Assert.False(session.Update("Поздний черновик"));
        session.RollBack();
        Assert.Equal("До Я приду, если успею. после", edit.State.Text);
    }

    [Fact]
    public void A_cancelled_edit_request_cannot_change_the_target()
    {
        var edit = new FakeEdit(new LiveEditState("Останется", 0, 0));
        var session = new LiveEditSession(edit, edit.State);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        Assert.False(session.Update("Новый текст", cancellationToken: cancelled.Token));
        Assert.False(session.HasEdited);
        Assert.Null(edit.LastReplace);
        Assert.Equal("Останется", edit.State.Text);
    }

    [Fact]
    public void Cancellation_restores_the_original_selection_and_text()
    {
        var original = new LiveEditState("До старое после", 3, 9);
        var edit = new FakeEdit(original);
        var session = new LiveEditSession(edit, original);

        Assert.True(session.Update("Новая фраза"));
        session.RollBack();

        Assert.Equal(original, edit.State);
    }

    [Fact]
    public void Moving_the_caret_invalidates_the_dictation_range()
    {
        var edit = new FakeEdit(new LiveEditState("До. ", 4, 4));
        var session = new LiveEditSession(edit, edit.State);
        Assert.True(session.Update("Привет"));
        edit.State = edit.State with { Start = 0, End = 0 };

        Assert.False(session.Update("Привет, мир.", final: true));
        session.RollBack();
        Assert.Equal(new LiveEditState("До. Привет", 0, 0), edit.State);
    }

    [Fact]
    public void Cancellation_recovers_when_a_write_timed_out_but_its_exact_result_is_visible()
    {
        var original = new LiveEditState("До старое после", 3, 9);
        var edit = new FakeEdit(original) { IgnoreAcknowledgment = true };
        var session = new LiveEditSession(edit, original);

        Assert.False(session.Update("Новая фраза"));
        Assert.True(session.HasEdited);
        Assert.False(session.CloseIfUnwritten());
        Assert.Equal("До Новая фраза после", edit.State.Text);
        edit.IgnoreAcknowledgment = false;
        session.RollBack();

        Assert.Equal(original, edit.State);
    }

    [Fact]
    public void User_edits_and_failed_delivery_are_never_overwritten_by_a_later_revision()
    {
        var edit = new FakeEdit(new LiveEditState("", 0, 0)) { ReturnFailure = true };
        var session = new LiveEditSession(edit, edit.State);
        Assert.False(session.Update("Привет"));
        Assert.False(session.HasEdited);
        Assert.True(session.CloseIfUnwritten());
        edit.State = new LiveEditState("Ручной ввод", 11, 11);

        session.RollBack();
        Assert.False(session.Update("Готово.", final: true));
        Assert.Equal("Ручной ввод", edit.State.Text);
    }

    [Fact]
    public async Task Finishing_without_live_text_blocks_a_late_preview_write()
    {
        using var atWriteBoundary = new ManualResetEventSlim();
        using var allowWrite = new ManualResetEventSlim();
        var edit = new FakeEdit(new LiveEditState("", 0, 0))
        {
            BeforeWrite = () =>
            {
                atWriteBoundary.Set();
                if (!allowWrite.Wait(TimeSpan.FromSeconds(3))) throw new TimeoutException();
            }
        };
        var session = new LiveEditSession(edit, edit.State);
        var preview = Task.Run(() => session.Update("Черновик"));
        try
        {
            Assert.True(atWriteBoundary.Wait(TimeSpan.FromSeconds(3)));
            Assert.True(session.CloseIfUnwritten());
        }
        finally { allowWrite.Set(); }
        Assert.False(await preview);
        Assert.False(session.HasEdited);
        Assert.Null(edit.LastReplace);
    }

    [Fact]
    public void Local_revisions_keep_a_long_repeated_span_and_restore_the_insertion_point()
    {
        var edit = new FakeEdit(new("до старое после", 3, 9));
        var session = new LiveEditSession(edit, edit.State);
        var keep = string.Concat(Enumerable.Repeat(" слово", 130));
        Assert.True(session.Update("привет мир" + keep + " утром здесь"));
        edit.Writes.Clear();
        var final = "Привет, мир" + keep + " днём здесь";
        Assert.True(session.Update(final, true));
        var end = 3 + final.Length;
        Assert.Equal(new LiveEditState("до " + final + " после", end, end), edit.State);
        Assert.Equal(["П", ",", "днё"], edit.Writes.Select(x => x.Text));
        Assert.Equal(5, edit.Writes.Sum(x => x.End - x.Start));
    }

    [Fact]
    public void Rollback_after_a_partial_revision_uses_the_entire_owned_span_not_the_current_caret()
    {
        var original = new LiveEditState("до старое после", 3, 9);
        var edit = new FakeEdit(original);
        var session = new LiveEditSession(edit, original);
        Assert.True(session.Update("Привет как дела"));
        using var cancel = new CancellationTokenSource();
        edit.OnRead = cancel.Cancel;
        Assert.False(session.Update("Привет, как дела?", true, cancel.Token));
        Assert.Equal("до Привет, как дела после", edit.State.Text);
        session.RollBack();
        Assert.True(session.Restored);
        Assert.Equal(original, edit.State);
    }

    private sealed class FakeEdit(LiveEditState initial) : ILiveEditTarget
    {
        internal string? EmptyMarker { get; init; }
        internal LiveEditState State { get; set; } = initial;
        internal (int, int, string)? LastReplace { get; private set; }
        internal List<(int Start, int End, string Text)> Writes { get; } = [];
        internal bool ReturnFailure { get; init; }
        internal bool IgnoreAcknowledgment { get; set; }
        internal Action? BeforeWrite { get; init; }
        internal bool StopAfterSelection { get; set; }
        public LiveEditState? PendingSelection { get; private set; }

        internal bool ThrowOnRead { get; set; }
        internal Action? OnRead { get; set; }
        public LiveEditState? Read()
        {
            OnRead?.Invoke();
            return ThrowOnRead ? throw new InvalidOperationException() : State;
        }

        public bool Replace(LiveEditState expected, int start, int end, string text, CancellationToken cancellationToken,
            Func<bool> tryBeginWrite, bool restoring = false)
        {
            if (State != expected || ReturnFailure || cancellationToken.IsCancellationRequested) return false;
            if (!restoring && StopAfterSelection)
            {
                State = State with { Start = start, End = end };
                PendingSelection = State;
                return false;
            }
            BeforeWrite?.Invoke();
            if (!tryBeginWrite()) return false;
            LastReplace = (start, end, text);
            Writes.Add((start, end, text));
            var caret = start + text.Length;
            var value = State.Text == EmptyMarker && start == 0 && end == 0
                ? text : State.Text[..start] + text + State.Text[end..];
            State = new LiveEditState(value.Length == 0 && EmptyMarker is not null ? EmptyMarker : value, caret, caret);
            return !IgnoreAcknowledgment;
        }

        public bool Select(LiveEditState expected, int start, int end, CancellationToken cancellationToken)
        {
            if (State != expected || cancellationToken.IsCancellationRequested) return false;
            State = State with { Start = start, End = end };
            return true;
        }
    }
}
