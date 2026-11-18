using Egoist.Voice.Services;

namespace Egoist.Voice.Tests;

public sealed class LiveEditSessionTests
{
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

    private sealed class FakeEdit(LiveEditState initial) : ILiveEditTarget
    {
        internal LiveEditState State { get; set; } = initial;
        internal (int, int, string)? LastReplace { get; private set; }
        internal bool ReturnFailure { get; init; }
        internal bool IgnoreAcknowledgment { get; set; }
        internal Action? BeforeWrite { get; init; }

        public LiveEditState? Read() => State;

        public bool Replace(LiveEditState expected, int start, int end, string text, CancellationToken cancellationToken,
            Func<bool> tryBeginWrite, bool restoring = false)
        {
            if (State != expected || ReturnFailure || cancellationToken.IsCancellationRequested) return false;
            BeforeWrite?.Invoke();
            if (!tryBeginWrite()) return false;
            LastReplace = (start, end, text);
            var caret = start + text.Length;
            State = new LiveEditState(State.Text[..start] + text + State.Text[end..], caret, caret);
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
