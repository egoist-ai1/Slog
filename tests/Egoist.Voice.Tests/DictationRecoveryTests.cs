using Egoist.Voice.Services;

namespace Egoist.Voice.Tests;

[Collection("Actual capture window")]
public sealed class DictationRecoveryTests(CaptureWindowDispatcher dispatcher)
{
    private const string Final = "Привет, как дела?";
    private static readonly ClickedField Address = new(11,
        new DictationField(FieldAccess.Writable, 7, [11, 42]) { ProviderProcess = 70 }, null);

    [Theory]
    [InlineData(29_999, true, true)]
    [InlineData(30_000, false, true)]
    [InlineData(209_999, false, true)]
    [InlineData(210_000, false, false)]
    public Task Auto_then_manual_expiration(long elapsed, bool automatic, bool manual) =>
        dispatcher.RunAsync(() =>
        {
            long tick = 13;
            var recovery = new UnsentDictation(() => tick);
            recovery.Keep(Final, 120);
            tick += elapsed;
            Assert.False(recovery.CanRestore(120));
            Assert.False(recovery.CanRestore(119));
            Assert.Equal(automatic, recovery.CanRestore(121));
            Assert.Equal(manual, recovery.Copy(s => Assert.Equal(Final, s)));
            Assert.False(recovery.CanRestore(122));
            recovery.Clear();
            return Task.CompletedTask;
        });

    [Theory]
    [InlineData("missing")]
    [InlineData("password")]
    [InlineData("selection")]
    [InlineData("expired-click")]
    [InlineData("wrong-focus")]
    public Task Two_misses_do_not_consume_the_first_verified_click(string kind) =>
        dispatcher.RunAsync(async () =>
        {
            var recovery = new UnsentDictation();
            var editor = new TestEditor();
            recovery.Keep(Final, 100);
            for (int attempt = 0; attempt < 2; attempt++)
            {
                if (kind == "selection") editor.State = new("ручной ввод", 0, 3);
                var field = kind == "password" ? ClickedField.Protected : Address;
                Assert.False(await recovery.DeliverAsync(field, kind == "expired-click" ? 99 : 101 + attempt,
                    () => kind != "wrong-focus", kind == "missing" ? (_, _, _, _, _) => default : editor.Open, default));
                Assert.True(recovery.Available);
                Assert.Equal(0, editor.Writes);
            }
            editor.State = new("", 0, 0);
            Assert.True(await recovery.DeliverAsync(Address, 110, () => true, editor.Open, default));
            Assert.False(await recovery.DeliverAsync(Address, 111, () => true, editor.Open, default));
            Assert.Equal(Final, editor.State.Text);
            Assert.Equal(1, editor.Writes);
        });

    [Theory]
    [InlineData("same")]
    [InlineData("neighbor")]
    [InlineData("empty")]
    [InlineData("manual")]
    [InlineData("inflight")]
    [InlineData("accepted-late")]
    [InlineData("partial-by-hand")]
    [InlineData("own-line")]
    [InlineData("unexpected-suffix")]
    [InlineData("other-selection")]
    [InlineData("completed-by-hand")]
    [InlineData("no-overlap")]
    public Task Full_transcript_in_another_field_and_only_suffix_in_original(string scenario) =>
        dispatcher.RunAsync(async () =>
        {
            var old = new TestEditor { State = new("Привет", 1, 1) };
            var other = new TestEditor();
            var trail = new DictationTrail();
            var pending = scenario is "inflight" or "accepted-late" ? "Привет, как" : null;
            trail.Remember(Address, new(0, "Привет", pending));
            if (scenario is "empty" or "inflight") old.State = new("", 0, 0);
            if (scenario == "manual") old.State = new("Ручной ввод", 4, 4);
            if (scenario == "accepted-late") old.State = new("Привет, как", 0, 0);
            if (scenario == "partial-by-hand") old.State = new("Привет, как", 11, 11);
            if (scenario == "own-line") old.State = new("Привет", 0, 6);
            if (scenario == "unexpected-suffix") old.State = new("Привет, Иван", 12, 12);
            if (scenario == "other-selection") old.State = new("Привет", 0, 2);
            if (scenario == "completed-by-hand") old.State = new(Final, 0, 0);
            var next = scenario == "neighbor" ? Address with { Field = Address.Field with { RuntimeId = [11, 43] } } : Address;
            var target = scenario == "neighbor" ? other : old;
            var recovery = new UnsentDictation();
            var full = scenario == "no-overlap" ? "Добрый день, встретимся завтра." : Final;
            recovery.Keep(full, 100, trail);
            bool sent = await recovery.DeliverAsync(next, 123, () => true, target.Open, default);
            if (scenario is "manual" or "inflight" or "no-overlap" or "unexpected-suffix" or "other-selection")
            {
                Assert.False(sent);
                Assert.Equal(0, target.Writes);
                Assert.True(recovery.Copy(s => Assert.Equal(full, s)));
                return;
            }
            Assert.True(sent);
            Assert.Equal(Final, target.State.Text);
            if (scenario == "completed-by-hand") { Assert.Equal(0, target.Writes); return; }
            if (scenario == "neighbor") Assert.Equal("Привет", old.State.Text);
            Assert.Equal(scenario switch
            {
                "same" or "own-line" => ", как дела?",
                "accepted-late" or "partial-by-hand" => " дела?",
                _ => Final
            }, target.Last);
        });

    [Fact]
    public Task A_slow_editor_cannot_start_writing_after_the_automatic_deadline() =>
        dispatcher.RunAsync(async () =>
        {
            long clock = 0;
            var pending = new UnsentDictation(() => Interlocked.Read(ref clock));
            pending.Keep(Final, 10);
            Interlocked.Exchange(ref clock, 29999);
            var editor = new TestEditor();
            var result = await pending.DeliverAsync(Address, 11, () => true, (h, f, verify, keys, token) =>
            {
                Interlocked.Exchange(ref clock, 30000);
                return editor.Open(h, f, verify, keys, token);
            }, default);
            Assert.False(result);
            Assert.Equal(0, editor.Writes);
            Assert.True(pending.Copy(text => Assert.Equal(Final, text)));
        });

    [Fact]
    public async Task Preserving_after_a_password_probe_cannot_downgrade_the_rejection()
    {
        var inline = new InlineDictation(Address.Window, Address.Field, () => true, default, default,
            (_, _, _, _, _) => new(null, IsSensitive: true), requireDirect: true);
        await inline.Worker;
        await inline.PreserveAsync();
        Assert.True(inline.SensitiveRejected);
        Assert.Equal(DictationDeliveryStatus.SuppressedForSensitiveTarget, (await inline.FinishAsync(Final))?.Status);
    }

    [Fact]
    public void An_unrelated_long_final_cannot_confirm_an_incomplete_draft()
    {
        var field = new TestEditor();
        var live = new LiveEditSession(field, field.State);
        Assert.True(live.Update("Привет"));
        Assert.False(live.Complete("Добрый день, встретимся завтра.", default));
        Assert.False(live.IsCommitted);
        Assert.Equal("Привет", field.State.Text);
        Assert.Equal(1, field.Writes);
    }

    [Theory]
    [InlineData("Мы уже дома и скоро вернёмся", "Мы уже.", "Мы уже дома и скоро вернёмся")]
    [InlineData("Я жду звон", "Я, жду звонка вечером.", "Я жду звонка вечером.")]
    [InlineData("Завтра буду там утром", "Завтра, буду тут утром рано.", "Завтра буду там утром рано.")]
    public void Covered_words_and_unambiguous_continuations_still_commit(string draft, string final, string expected)
    {
        var field = new TestEditor();
        var live = new LiveEditSession(field, field.State);
        Assert.True(live.Update(draft));
        Assert.True(live.Complete(final, default));
        Assert.Equal(expected, field.State.Text);
        Assert.Equal(draft == expected ? 1 : 2, field.Writes);
    }

    [Theory]
    [InlineData("Новая версия", "Другая фраза")]
    [InlineData("Открыть документ", "Отмена")]
    [InlineData("Я согласен", "Я против.")]
    [InlineData("Нужно отправить", "Нужно отменить заказ.")]
    [InlineData("…", "Доброе утро.")]
    [InlineData("Отправляй", "Не отправляй письмо.")]
    [InlineData("Буду дома", "Не буду дома завтра.")]
    [InlineData("Сегодня можно идти", "Сегодня можно не идти домой.")]
    public Task Incompatible_final_keeps_the_full_phrase_for_another_field_without_polling(
        string draft, string final) =>
        dispatcher.RunAsync(async () =>
        {
            var editor = new TestEditor();
            var inline = new InlineDictation(Address.Window, Address.Field, () => true, default, default,
                editor.Open, requireDirect: true);
            inline.Post(draft);
            await LiveTestSession.WaitUntilAsync(() => inline.VisibleText == draft);
            var reads = editor.Reads;
            var writes = editor.Writes;
            Assert.Equal(DictationDeliveryStatus.UnverifiedTarget, (await inline.FinishAsync(final))?.Status);
            Assert.Equal(reads, editor.Reads);
            var trail = new DictationTrail();
            trail.Remember(Address, inline.Mark);
            var pending = new UnsentDictation();
            pending.Keep(final, 100, trail);
            Assert.False(await pending.DeliverAsync(Address, 101, () => true, editor.Open, default));
            Assert.Equal(writes, editor.Writes);
            Assert.Equal(draft, editor.State.Text);
            var other = new TestEditor();
            var next = Address with { Field = Address.Field with { RuntimeId = [11, 43] } };
            Assert.True(await pending.DeliverAsync(next, 102, () => true, other.Open, default));
            Assert.Equal(final, other.State.Text);
            Assert.Equal(1, other.Writes);
            Assert.False(pending.Available);
        });

    [Fact]
    public Task A_new_recording_disarms_the_pending_automatic_delivery() =>
        dispatcher.RunAsync(() =>
        {
            var pending = new UnsentDictation();
            pending.Keep(Final, 10);
            pending.StopAutomatic();
            Assert.False(pending.CanRestore(11));
            Assert.True(pending.Copy(t => Assert.Equal(Final, t)));
            return Task.CompletedTask;
        });

    private sealed class TestEditor : ILiveEditTarget
    {
        public LiveEditState State = new("", 0, 0);
        public int Writes, Reads;
        public string? Last;
        public LiveFieldProbe Open(nint w, DictationField f, Func<bool> unchanged, HotkeyModifiers modifiers,
            CancellationToken token) => new(new LiveEditSession(this, State), false);
        public LiveEditState? Read()
        {
            Reads++;
            return State;
        }
        public bool Select(LiveEditState expected, int start, int end, CancellationToken token)
        {
            if (State != expected || token.IsCancellationRequested) return false;
            State = expected with { Start = start, End = end };
            return true;
        }
        public bool Replace(LiveEditState expected, int start, int end, string text, CancellationToken token,
            Func<bool> begin, bool restoring = false)
        {
            if (State != expected || token.IsCancellationRequested || !begin()) return false;
            Writes++;
            Last = text;
            State = new(expected.Text[..start] + text + expected.Text[end..], start + text.Length, start + text.Length);
            return true;
        }
    }
}
