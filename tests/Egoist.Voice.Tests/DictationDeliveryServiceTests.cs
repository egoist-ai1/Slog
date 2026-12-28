using Egoist.Voice.Services;

namespace Egoist.Voice.Tests;

[Collection("Timed services")]
public sealed class DictationDeliveryServiceTests
{
    [Fact]
    public async Task Copies_and_inserts_transcript()
    {
        var clipboard = new FakeClipboard();
        var insertion = new FakeInsertion();
        var service = new DictationDeliveryService(clipboard, insertion);

        var result = await service.DeliverAsync("Привет, мир!", 42, CancellationToken.None);

        Assert.Equal(DictationDeliveryStatus.Inserted, result.Status);
        Assert.Equal(["Привет, мир!"], clipboard.Values);
        Assert.Equal(clipboard.Values, insertion.Values);
    }

    [Fact]
    public async Task Keeps_clipboard_ready_when_active_window_is_lost()
    {
        var clipboard = new FakeClipboard();
        var insertion = new FakeInsertion { Fail = true };
        var service = new DictationDeliveryService(clipboard, insertion);

        var result = await service.DeliverAsync("Текст", 42, CancellationToken.None);

        Assert.Equal(DictationDeliveryStatus.ClipboardFallback, result.Status);
        Assert.Equal(["Текст"], clipboard.Values);
    }

    [Fact]
    public async Task Never_inserts_when_clipboard_copy_failed()
    {
        var clipboard = new FakeClipboard { Fail = true };
        var insertion = new FakeInsertion();
        var service = new DictationDeliveryService(clipboard, insertion);

        var result = await service.DeliverAsync("Текст", 42, CancellationToken.None);

        Assert.Equal(DictationDeliveryStatus.ClipboardFailed, result.Status);
        Assert.Empty(insertion.Values);
    }

    [Theory]
    [InlineData(true, "Один два, три")]
    [InlineData(false, "Один \r\n \n два\u2028, три")]
    public async Task Only_confirmed_single_line_field_flattens_paragraphs(bool single, string expected)
    {
        var clipboard = new FakeClipboard();
        var insertion = new FakeInsertion();
        var service = new DictationDeliveryService(clipboard, insertion);
        var field = new DictationField(FieldAccess.Writable, 7, SingleLine: single);
        var result = await service.DeliverToFieldAsync("Один \r\n \n два\u2028, три", 42,
            field, () => true, CancellationToken.None, _ => Task.FromResult(field));
        Assert.Equal(DictationDeliveryStatus.Inserted, result.Status);
        Assert.Equal(expected, Assert.Single(clipboard.Values));
        Assert.Equal(expected, Assert.Single(insertion.Values));
    }

    [Theory]
    [InlineData("Слово\n«\r\n \tтекст\u2028»\nдальше", "Слово «текст» дальше")]
    [InlineData("Срок\n(\vдва\t\n дня\f)\nистёк", "Срок (два дня) истёк")]
    [InlineData("Метка\u0085[\nодин\u2029]\nготова", "Метка [один] готова")]
    [InlineData("Поле \r{\r\nключ \n}\n, ответ\n!", "Поле {ключ}, ответ!")]
    [InlineData("А  Б\n \t\n В\n.\n;\n:\n?", "А  Б В.;:?")]
    [InlineData("\n\tА\r\n", "\tА")]
    [InlineData("\r\n \t\n", "")]
    public void Native_single_line_edit_preserves_spacing_at_line_boundaries(string input, string expected)
    {
        using var host = new System.Windows.Forms.Form();
        using var box = new System.Windows.Forms.TextBox { Parent = host, Text = "АБ" };
        var field = NativeLiveEditTarget.InspectNativeField(box.Handle);
        box.Select(1, 0);
        box.SelectedText = field.PrepareText(input);
        Assert.Equal("А" + expected + "Б", box.Text);
    }

    [Fact]
    public void Single_line_keeps_unbroken_input_and_long_unicode_text()
    {
        var field = new DictationField(FieldAccess.Writable, 7, SingleLine: true);
        var prefix = new string('я', 1000) + "  😀";
        Assert.Same(prefix, field.PrepareText(prefix));
        Assert.Equal(prefix + " «пример»", field.PrepareText(prefix + "\n«\nпример\n»"));
    }

    [Fact]
    public async Task Changed_child_or_virtual_field_and_read_only_targets_keep_original_for_manual_paste()
    {
        var original = new DictationField(FieldAccess.Writable, 7, [1, 2]);
        foreach (var current in new[]
        {
            original with { Focus = 8 }, original with { RuntimeId = [1, 3] },
            original with { Access = FieldAccess.ReadOnly }, original with { RuntimeId = null },
            original with { ProviderProcess = 777 }
        })
        {
            var clipboard = new FakeClipboard();
            var insertion = new FakeInsertion();
            var service = new DictationDeliveryService(clipboard, insertion);
            var result = await service.DeliverToFieldAsync("А\nБ", 42, original,
                () => true, CancellationToken.None, _ => Task.FromResult(current with { SingleLine = true }));
            Assert.Equal(DictationDeliveryStatus.ClipboardFallback, result.Status);
            Assert.Equal("А\nБ", Assert.Single(clipboard.Values));
            Assert.Empty(insertion.Values);
        }
    }

    [Theory]
    [InlineData(1, "return", true)]
    [InlineData(2, "return", true)]
    [InlineData(2, "different", false)]
    [InlineData(2, "input", false)]
    [InlineData(2, "input-tick", false)]
    [InlineData(2, "readonly", false)]
    [InlineData(2, "password", false)]
    [InlineData(2, "unknown", false)]
    public async Task Editor_can_return_after_a_transient_container_only_with_the_original_identity(
        int transientAt, string outcome, bool insert)
    {
        var clipboard = new FakeClipboard();
        var insertion = new FakeInsertion();
        uint tick = 42;
        var service = new DictationDeliveryService(clipboard, insertion)
            { ReadInputTick = () => tick };
        var origin = new DictationField(FieldAccess.Writable, 7, [3, 4])
            { ControlTypeId = 50004, ProviderProcess = 123, FocusSampleTick = 5, ObservedAt = 10 };
        var group = origin with { Access = FieldAccess.ReadOnly, RuntimeId = [3, 1], ControlTypeId = 50026 };
        var probes = 0;
        var active = true;
        var result = await service.DeliverToFieldAsync("Проверка", 42, origin,
            () => active, CancellationToken.None, _ =>
            {
                probes++;
                if (probes < transientAt) return Task.FromResult(origin);
                if (probes == transientAt)
                {
                    if (outcome == "input-tick") tick++;
                    return Task.FromResult(group);
                }
                if (outcome == "input") active = false;
                return Task.FromResult(outcome switch
                {
                    "password" => new DictationField(FieldAccess.Sensitive),
                    "unknown" => default,
                    "different" => origin with { RuntimeId = [3, 6] },
                    "readonly" => group,
                    _ => origin
                });
            });
        Assert.Equal(insert, result.Status == DictationDeliveryStatus.Inserted);
        Assert.Equal(insert ? 1 : 0, insertion.Values.Count);
        Assert.Single(clipboard.Values);
        if (outcome == "input-tick") Assert.Equal(transientAt, probes);
        if (outcome == "password") Assert.Equal(DictationDeliveryStatus.SuppressedForSensitiveTarget, result.Status);
        if (outcome == "unknown") Assert.Equal(DictationDeliveryStatus.UnverifiedTarget, result.Status);
    }

    [Fact]
    public async Task A_confirmed_container_with_no_retry_time_preserves_manual_paste()
    {
        var clipboard = new FakeClipboard();
        var insertion = new FakeInsertion();
        var service = new DictationDeliveryService(clipboard, insertion);
        var origin = new DictationField(FieldAccess.Writable, 7, [3, 4])
            { ControlTypeId = 50004, ProviderProcess = 123, FocusSampleTick = 5, ObservedAt = 10 };
        var calls = 0;
        var result = await service.DeliverToFieldAsync("Проверка", 42, origin,
            () => true, CancellationToken.None, async ct =>
            {
                if (++calls > 1) return origin;
                await Task.Delay(150, ct);
                return origin with { Access = FieldAccess.ReadOnly, ControlTypeId = 50026 };
            });
        Assert.Equal(DictationDeliveryStatus.ClipboardFallback, result.Status);
        Assert.Single(clipboard.Values);
        Assert.Empty(insertion.Values);
    }

    [Fact]
    public async Task Browser_can_report_a_readonly_document_for_two_frames_before_the_same_editor_returns()
    {
        var clipboard = new FakeClipboard();
        var insertion = new FakeInsertion();
        var service = new DictationDeliveryService(clipboard, insertion) { ReadInputTick = () => 45 };
        var origin = new DictationField(FieldAccess.Writable, 7, [3, 4])
            { ControlTypeId = 50004, ProviderProcess = 123, FocusSampleTick = 5, ObservedAt = 10 };
        var container = origin with { Access = FieldAccess.ReadOnly, RuntimeId = [3, 1], ControlTypeId = 50030 };
        var probes = 0;
        var result = await service.DeliverToFieldAsync("Проверка", 42, origin,
            () => true, CancellationToken.None, _ => Task.FromResult(++probes <= 2 ? container : origin));
        Assert.Equal(DictationDeliveryStatus.Inserted, result.Status);
        Assert.Equal(4, probes);
        Assert.Single(clipboard.Values);
        Assert.Single(insertion.Values);
    }

    [Fact]
    public async Task A_delayed_container_does_not_grant_another_full_timeout()
    {
        var clipboard = new FakeClipboard();
        var insertion = new FakeInsertion();
        var service = new DictationDeliveryService(clipboard, insertion) { ReadInputTick = () => 42 };
        var origin = new DictationField(FieldAccess.Writable, 7, [3, 4])
            { ControlTypeId = 50004, ProviderProcess = 123, FocusSampleTick = 5, ObservedAt = 10 };
        var calls = 0;
        var result = await service.DeliverToFieldAsync("Проверка", 42, origin,
            () => true, CancellationToken.None, async ct =>
            {
                await Task.Delay(calls == 0 ? 60 : 125, ct);
                return ++calls == 1 ? origin with { Access = FieldAccess.ReadOnly, ControlTypeId = 50026 } : origin;
            });
        Assert.Equal(DictationDeliveryStatus.UnverifiedTarget, result.Status);
        Assert.Empty(clipboard.Values);
        Assert.Empty(insertion.Values);
    }

    [Fact]
    public async Task No_paste_after_focus_changes_during_clipboard_write()
    {
        var active = true;
        var clipboard = new FakeClipboard { Copied = () => active = false };
        var insertion = new FakeInsertion();
        var service = new DictationDeliveryService(clipboard, insertion);
        var field = new DictationField(FieldAccess.Writable, 7, [3, 4]);
        var result = await service.DeliverToFieldAsync("Текст", 42, field,
            () => active, CancellationToken.None, _ => Task.FromResult(field with { RuntimeId = [3, 4] }));
        Assert.Equal(DictationDeliveryStatus.ClipboardFallback, result.Status);
        Assert.Equal("Текст", Assert.Single(clipboard.Values));
        Assert.Empty(insertion.Values);
    }

    [Fact]
    public async Task Busy_clipboard_rechecks_password_before_retry_even_for_manual_copy()
    {
        foreach (var manual in new[] { false, true })
        {
            var clipboard = new FakeClipboard { BusyOnce = true };
            var insertion = new FakeInsertion();
            var service = new DictationDeliveryService(clipboard, insertion);
            var field = new DictationField(FieldAccess.Writable, 7, [1, 2]);
            var current = manual ? field with { Access = FieldAccess.ReadOnly } : field;
            var result = await service.DeliverToFieldAsync("Текст", 42, field, () => true,
                CancellationToken.None, _ => Task.FromResult(clipboard.Attempts == 0
                    ? current : field with { Access = FieldAccess.Sensitive }));
            Assert.Equal(DictationDeliveryStatus.SuppressedForSensitiveTarget, result.Status);
            Assert.Equal(1, clipboard.Attempts);
            Assert.Empty(clipboard.Values);
            Assert.Empty(insertion.Values);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Late_field_change_preserves_paragraphs_or_a_new_user_copy(bool userCopied, bool busy)
    {
        var clipboard = new FakeClipboard { UserCopied = userCopied, ReplacementBusyOnce = busy };
        var insertion = new FakeInsertion();
        var service = new DictationDeliveryService(clipboard, insertion) { RestoreClipboard = false };
        var field = new DictationField(FieldAccess.Writable, 7, [1, 2], SingleLine: true);
        var result = await service.DeliverToFieldAsync("А\nБ", 42, field, () => true,
            CancellationToken.None, _ => Task.FromResult(clipboard.Attempts == 0
                ? field : field with { RuntimeId = [1, 3], SingleLine = false }));
        Assert.Equal(userCopied ? DictationDeliveryStatus.ClipboardFailed : DictationDeliveryStatus.ClipboardFallback,
            result.Status);
        Assert.Equal(userCopied ? "Другое" : "А\nБ", clipboard.Values.Last());
        Assert.Empty(insertion.Values);
    }

    [Fact]
    public async Task Overlay_recheck_is_limited_to_unpublished_or_rolled_back_input()
    {
        using var pointer = new FieldFocusWatch(0, 0);
        var field = new DictationField(FieldAccess.Writable, 7, [1, 2]);
        foreach (var scenario in new[] { "initial", "final", "sensitive", "restore-failed" })
        {
            var clipboard = new FakeClipboard { RestoreFailed = scenario == "restore-failed" };
            var insertion = new FakeInsertion();
            var service = new DictationDeliveryService(clipboard, insertion);
            var checks = 0;
            var result = await service.DeliverToFieldAsync("Текст", 42, field, () => true,
                CancellationToken.None, _ => Task.FromResult(++checks == 1 && scenario != "initial" ? field :
                    field with { Access = scenario == "sensitive" ? FieldAccess.Sensitive : FieldAccess.Unknown }),
                pointer: pointer);
            Assert.Equal(scenario is "initial" or "final", result.MayReconfirm);
            Assert.Equal(scenario == "initial" ? 0 : 1, clipboard.Rollbacks);
            Assert.Empty(insertion.Values);
        }
    }

    [Fact]
    public async Task Partial_keyboard_input_asks_to_check_the_editor_without_sending_again()
    {
        var clipboard = new FakeClipboard();
        var calls = 0;
        var insertion = new FakeInsertion { Inserting = () => { calls++; throw new PartialPasteException(0); } };
        var service = new DictationDeliveryService(clipboard, insertion);
        var field = new DictationField(FieldAccess.Writable, 7, [1, 2]);
        var result = await service.DeliverToFieldAsync("Точная фраза", 42, field, () => true,
            CancellationToken.None, _ => Task.FromResult(field));
        Assert.Equal(1, calls);
        Assert.Equal(DictationDeliveryStatus.ClipboardFallback, result.Status);
        Assert.Equal(ManualPasteCause.CheckResult, result.ManualCause);
        Assert.False(result.MayReconfirm);
        Assert.Equal("Точная фраза", Assert.Single(clipboard.Values));
    }

    [Theory]
    [InlineData("before", 3, 1)]
    [InlineData("final", 3, 1)]
    [InlineData("repeat", 2, 0)]
    [InlineData("lost", 1, 0)]
    [InlineData("after", 3, 1)]
    public async Task Only_one_provider_timeout_before_input_can_be_rechecked(string scenario, int count, int writes)
    {
        var editor = ChromiumAccessibleFocus.FromEditor(7, 42, new object(), 42, 0x100004);
        var checks = 0;
        var attempted = 0;
        var clipboard = new FakeClipboard();
        var insertion = new FakeInsertion { Inserting = () => attempted++, Fail = scenario == "after" };
        var service = new DictationDeliveryService(clipboard, insertion)
        {
            RestoreClipboard = false, ReadInputTick = () => 123u
        };
        var when = scenario == "after" ? 3 : scenario == "final" ? 2 : 1;
        var result = await service.DeliverToFieldAsync("Фраза", 42, editor, () => scenario != "lost",
            CancellationToken.None, _ => Task.FromResult(++checks == when || scenario == "repeat"
                ? DictationField.TimedOut : editor));
        Assert.Equal(count, checks);
        Assert.Equal(writes, attempted);
        Assert.Equal(scenario is "before" or "final", result.Status == DictationDeliveryStatus.Inserted);
    }

    [Fact]
    public async Task A_failed_insertion_cannot_republish_to_a_new_password_or_unknown_field()
    {
        using var pointer = new FieldFocusWatch(0, 0);
        foreach (var access in new[] { FieldAccess.Sensitive, FieldAccess.Unknown })
        {
            var field = new DictationField(FieldAccess.Writable, 7, [1, 2], SingleLine: true);
            var current = field;
            var clipboard = new FakeClipboard();
            var insertion = new FakeInsertion { Fail = true, Inserting = () => current = field with { Access = access } };
            var service = new DictationDeliveryService(clipboard, insertion);
            var result = await service.DeliverToFieldAsync("А\nБ", 42, field, () => true,
                CancellationToken.None, _ => Task.FromResult(current), pointer: pointer);
            Assert.False(result.MayReconfirm);
            Assert.Equal(access == FieldAccess.Sensitive ? DictationDeliveryStatus.SuppressedForSensitiveTarget
                : DictationDeliveryStatus.UnverifiedTarget, result.Status);
            Assert.Equal("А Б", Assert.Single(clipboard.Values));
            Assert.Equal(1, clipboard.Rollbacks);
        }
    }

    [Fact]
    public async Task Password_and_unverified_fields_never_touch_clipboard_or_input()
    {
        var clipboard = new FakeClipboard();
        var insertion = new FakeInsertion();
        var service = new DictationDeliveryService(clipboard, insertion);
        var field = new DictationField(FieldAccess.Writable, 7);
        foreach (var access in new[] { FieldAccess.Unknown, FieldAccess.Sensitive })
        {
            var blocked = field with { Access = access };
            foreach (var (first, last) in new[] { (blocked, field), (field, blocked) })
            {
                var result = await service.DeliverToFieldAsync("Текст", 42,
                    first, () => true, CancellationToken.None, _ => Task.FromResult(last));
                Assert.Equal(access == FieldAccess.Unknown ? DictationDeliveryStatus.UnverifiedTarget
                    : DictationDeliveryStatus.SuppressedForSensitiveTarget, result.Status);
            }
        }
        Assert.Empty(clipboard.Values);
        Assert.Empty(insertion.Values);
    }

    [Fact]
    public async Task Cancelled_initial_probes_hold_their_slots_until_the_provider_returns()
    {
        var limiter = new FieldProbeLimiter();
        using var cancel = new CancellationTokenSource();
        using var resume = new ManualResetEventSlim();
        var calls = 0;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        DictationField Slow()
        {
            if (Interlocked.Increment(ref calls) == 1) entered.TrySetResult();
            resume.Wait(TimeSpan.FromSeconds(4));
            exited.TrySetResult();
            return new(FieldAccess.Writable, 10);
        }
        try
        {
            var pending = limiter.RunAsync(1, Slow, cancel.Token, FieldProbeStage.Initial, (_, _) => ValueTask.FromResult(true));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
            var other = limiter.RunAsync(1, Slow, CancellationToken.None, FieldProbeStage.Initial, (_, _) => ValueTask.FromResult(true));
            var denied = await limiter.RunAsync(1, () => new(FieldAccess.Writable, 3),
                CancellationToken.None, FieldProbeStage.Initial);
            Assert.Equal(FieldAccess.Unknown, denied.Access);
            resume.Set();
            await exited.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(FieldAccess.Writable, (await other).Access);
        }
        finally { resume.Set(); }
    }

    [Fact]
    public async Task Stalled_provider_cannot_exhaust_slots_for_another_application()
    {
        var limiter = new FieldProbeLimiter();
        using var unblock = new ManualResetEventSlim();
        DictationField Slow()
        {
            unblock.Wait(TimeSpan.FromSeconds(5));
            return new(FieldAccess.Writable, 1);
        }
        try
        {
            var a = limiter.RunAsync(1, Slow, CancellationToken.None);
            var b = limiter.RunAsync(1, Slow, CancellationToken.None);
            var first = await a;
            var second = await b;
            Assert.Equal(FieldAccess.Unknown, first.Access);
            Assert.True(first.ProbeTimedOut);
            Assert.Equal(FieldAccess.Unknown, second.Access);
            Assert.True(second.ProbeTimedOut);
            var denied = await limiter.RunAsync(1, Slow, CancellationToken.None);
            Assert.Equal(FieldAccess.Unknown, denied.Access);
            Assert.False(denied.ProbeTimedOut);
            var other = await limiter.RunAsync(2, () => new(FieldAccess.Writable, 2), CancellationToken.None);
            Assert.Equal(FieldAccess.Writable, other.Access);
        }
        finally { unblock.Set(); }
    }

    [Fact]
    public async Task Native_edit_uses_windows_line_breaks_and_numeric_fields_do_not_swallow_words()
    {
        using var host = new System.Windows.Forms.Form();
        using var multi = new System.Windows.Forms.TextBox { Parent = host, Multiline = true };
        var field = NativeLiveEditTarget.InspectNativeField(multi.Handle);
        Assert.Equal("А\r\nБ\r\n\r\nВ", field.PrepareText("А\nБ\r\n\u2028В"));
        using var number = new NumberBox { Parent = host };
        var digits = NativeLiveEditTarget.InspectNativeField(number.Handle);
        var clipboard = new FakeClipboard();
        var insertion = new FakeInsertion();
        var service = new DictationDeliveryService(clipboard, insertion);
        foreach (var phrase in new[] { "00123", "12 рублей", "2,5", "1\n2", "−5" })
        {
            var result = await service.DeliverToFieldAsync(phrase, 42, digits, () => true,
                CancellationToken.None, _ => Task.FromResult(digits));
            Assert.Equal(phrase == "00123" ? DictationDeliveryStatus.Inserted :
                DictationDeliveryStatus.ClipboardFallback, result.Status);
            Assert.Equal(phrase, clipboard.Values.Last());
        }
        Assert.Equal("00123", Assert.Single(insertion.Values));
    }

    private sealed class NumberBox : System.Windows.Forms.TextBox
    {
        protected override System.Windows.Forms.CreateParams CreateParams
        {
            get
            {
                var parameters = base.CreateParams;
                parameters.Style |= 0x2000;
                return parameters;
            }
        }
    }

    [Theory]
    [InlineData("123.", "123")]
    [InlineData(" 00123. ", "00123")]
    [InlineData("1.2", null)]
    [InlineData("1 2", null)]
    [InlineData("1\n2.", null)]
    [InlineData("-5.", null)]
    [InlineData("5 %.", null)]
    [InlineData("12..", null)]
    public async Task Number_field_accepts_a_dictated_integer_with_a_sentence_stop_only(
        string phrase, string? digits)
    {
        using var host = new System.Windows.Forms.Form();
        using var number = new NumberBox { Parent = host };
        var field = NativeLiveEditTarget.InspectNativeField(number.Handle);
        var clipboard = new FakeClipboard();
        var insertion = new FakeInsertion();
        var service = new DictationDeliveryService(clipboard, insertion);
        var result = await service.DeliverToFieldAsync(phrase, 42, field, () => true,
            CancellationToken.None, _ => Task.FromResult(field));
        Assert.Equal(digits is null ? DictationDeliveryStatus.ClipboardFallback : DictationDeliveryStatus.Inserted, result.Status);
        Assert.Equal(digits ?? phrase, Assert.Single(clipboard.Values));
        Assert.Equal(digits, insertion.Values.SingleOrDefault());
    }

    [Theory]
    [InlineData(0, "12", true)]
    [InlineData(0, "123", false)]
    [InlineData(2, "1234", true)]
    [InlineData(1, "1234", false)]
    public async Task Native_limited_field_never_silently_truncates_a_paste(int selection, string input, bool fits)
    {
        using var host = new System.Windows.Forms.Form();
        using var box = new System.Windows.Forms.TextBox { Parent = host, MaxLength = 4, Text = "ab" };
        _ = box.Handle;
        box.Select(0, selection);
        var field = NativeLiveEditTarget.InspectNativeField(box.Handle);
        var clipboard = new FakeClipboard();
        var insertion = new FakeInsertion();
        var service = new DictationDeliveryService(clipboard, insertion);
        var result = await service.DeliverToFieldAsync(input, 42, field, () => true,
            CancellationToken.None, _ => Task.FromResult(field));
        Assert.Equal(fits ? DictationDeliveryStatus.Inserted : DictationDeliveryStatus.ClipboardFallback, result.Status);
        Assert.Equal(input, Assert.Single(clipboard.Values));
        Assert.Equal(fits ? 1 : 0, insertion.Values.Count);
    }

    [Fact]
    public void Rich_edit_limit_accounts_for_the_selection()
    {
        using var host = new System.Windows.Forms.Form();
        using var box = new System.Windows.Forms.RichTextBox { Parent = host, MaxLength = 4, Text = "ab" };
        _ = box.Handle;
        box.Select(0, 0);
        Assert.False(NativeLiveEditTarget.InspectNativeField(box.Handle).Accepts("123"));
        box.Select(0, 1);
        Assert.True(NativeLiveEditTarget.InspectNativeField(box.Handle).Accepts("123"));
    }

    [Fact]
    public async Task Missing_native_capacity_is_rechecked_before_writing_and_again_before_inserting()
    {
        var field = new DictationField(FieldAccess.Writable, 7) { ProviderProcess = 17 };
        var clipboard = new FakeClipboard();
        var insertion = new FakeInsertion();
        var service = new DictationDeliveryService(clipboard, insertion) { ReadInputTick = () => 42 };
        var probes = 0;
        var missing = field with { RemainingCharacters = DictationField.CapacityUnavailable };
        Assert.False(missing.Accepts("123"));
        var result = await service.DeliverToFieldAsync("123", 42, field, () => true, CancellationToken.None,
            _ => Task.FromResult(++probes % 2 == 1 ? missing : field with { RemainingCharacters = 3 }));
        Assert.Equal(DictationDeliveryStatus.Inserted, result.Status);
        Assert.Equal(4, probes);
        Assert.Single(insertion.Values);
        Assert.Single(clipboard.Values);
    }

    [Fact]
    public async Task A_reduced_limit_after_copy_leaves_the_complete_original_for_manual_paste()
    {
        var field = new DictationField(FieldAccess.Writable, 7, SingleLine: true, DigitsOnly: true)
            { RemainingCharacters = 6 };
        var clipboard = new FakeClipboard();
        var insertion = new FakeInsertion();
        var service = new DictationDeliveryService(clipboard, insertion);
        var result = await service.DeliverToFieldAsync("000123.", 42, field, () => true, CancellationToken.None,
            _ => Task.FromResult(clipboard.Values.Count == 0 ? field : field with { RemainingCharacters = 4 }));
        Assert.Equal(DictationDeliveryStatus.ClipboardFallback, result.Status);
        Assert.Equal(["000123", "000123."], clipboard.Values);
        Assert.Empty(insertion.Values);
    }

    [Fact]
    public async Task Losing_focus_at_the_insertion_boundary_does_not_send_input()
    {
        var clipboard = new FakeClipboard();
        var insertion = new FakeInsertion();
        var service = new DictationDeliveryService(clipboard, insertion);
        var current = new DictationField(FieldAccess.Writable, 12, [7]);
        var checks = 0;
        var result = await service.DeliverToFieldAsync("Проверка", 42, current,
            () => ++checks < 3, CancellationToken.None, _ => Task.FromResult(current));
        Assert.Equal(DictationDeliveryStatus.ClipboardFallback, result.Status);
        Assert.Empty(insertion.Values);
        Assert.Equal(["Проверка"], clipboard.Values);
    }

    [Fact]
    public void Only_selected_browser_hosts_prepare_the_automation_tree()
    {
        Assert.True(ChromiumFieldWarmup.IsChromiumHost("msedge"));
        Assert.True(ChromiumFieldWarmup.IsChromiumHost("Chrome"));
        Assert.True(ChromiumFieldWarmup.IsChromiumHost("Codex"));
        Assert.True(ChromiumFieldWarmup.IsChromiumHost("ChatGPT"));
        Assert.True(ChromiumFieldWarmup.IsChromiumHost("discord"));
        Assert.True(ChromiumFieldWarmup.IsChromiumHost("Cursor"));
        Assert.True(ChromiumFieldWarmup.IsChromiumHost("Code"));
        Assert.True(ChromiumFieldWarmup.IsChromiumHost("Brave"));
        Assert.False(ChromiumFieldWarmup.IsChromiumHost("msedgewebview2"));
        Assert.False(ChromiumFieldWarmup.IsChromiumHost("KeePass"));
        Assert.False(ChromiumFieldWarmup.IsChromiumHost(""));
    }

    [Fact]
    public void Missing_automation_pid_requires_a_verified_ancestor_and_a_live_window()
    {
        using var host = new System.Windows.Forms.Form();
        using var edit = new System.Windows.Forms.TextBox { Parent = host };
        using var sibling = new System.Windows.Forms.TextBox { Parent = host };
        _ = host.Handle;
        var element = System.Windows.Automation.AutomationElement.FromHandle(edit.Handle);
        Assert.Equal((uint)Environment.ProcessId, MainWindow.ResolveFieldProcess(element, 0, host.Handle));
        Assert.Equal((uint)Environment.ProcessId, MainWindow.ResolveFieldProcess(element, 0, edit.Handle));
        Assert.Equal(0u, MainWindow.ResolveFieldProcess(element, 0, sibling.Handle));
        Assert.Equal(0u, MainWindow.ResolveFieldProcess(element, 0, 0));
        Assert.Equal(0u, MainWindow.ResolveFieldProcess(element, -1, edit.Handle));
        Assert.Equal(42u, MainWindow.ResolveFieldProcess(element, 42, edit.Handle));
    }

    [Fact]
    public void Hidden_windows_fields_expose_styles_without_reading_their_contents()
    {
        using var host = new System.Windows.Forms.Form();
        using var field = new System.Windows.Forms.TextBox { Parent = host };
        using var rich = new System.Windows.Forms.RichTextBox { Parent = host };
        var single = NativeLiveEditTarget.InspectNativeField(field.Handle);
        Assert.True(single.SingleLine);
        Assert.Equal(FieldAccess.Writable, single.Access);
        var handle = field.Handle;
        var automation = MainWindow.InspectAutomationField(
            () => System.Windows.Automation.AutomationElement.FromHandle(handle), handle, PasteMethod.ControlV);
        Assert.Equal(FieldAccess.Writable, automation.Access);
        Assert.Equal((uint)Environment.ProcessId, automation.ProviderProcess);
        Assert.NotEmpty(automation.RuntimeId!);
        field.ReadOnly = true;
        Assert.Equal(FieldAccess.ReadOnly, NativeLiveEditTarget.InspectNativeField(field.Handle).Access);
        field.ReadOnly = false;
        field.UseSystemPasswordChar = true;
        Assert.Equal(FieldAccess.Sensitive, NativeLiveEditTarget.InspectNativeField(field.Handle).Access);
        field.UseSystemPasswordChar = false;
        field.Multiline = true;
        Assert.False(NativeLiveEditTarget.InspectNativeField(field.Handle).SingleLine);
        var multiline = NativeLiveEditTarget.InspectNativeField(rich.Handle);
        Assert.False(multiline.SingleLine);
        Assert.Equal(FieldAccess.Writable, multiline.Access);
    }

    private sealed class FakeClipboard : IRestorableClipboardService
    {
        public List<string> Values { get; } = [];
        public Action? Copied { get; init; }
        public bool Fail { get; init; }
        public bool UserCopied { get; init; }
        public bool BusyOnce { get; init; }
        public bool ReplacementBusyOnce { get; set; }
        public int Attempts { get; private set; }
        public async Task<ClipboardSnapshot> CopyAsync(string text, bool captureSnapshot, CancellationToken token)
        {
            await CopyAsync(text, token);
            return new ClipboardSnapshot(null, "test", text);
        }
        public int Rollbacks { get; private set; }
        public bool RestoreFailed { get; init; }
        public Task<bool> TryRestoreAsync(ClipboardSnapshot snapshot, CancellationToken token)
        {
            Rollbacks++;
            return Task.FromResult(!RestoreFailed);
        }
        public Task<bool> TryReplaceAsync(ClipboardSnapshot snapshot, string text, CancellationToken token)
        {
            if (ReplacementBusyOnce)
            {
                ReplacementBusyOnce = false;
                throw new System.Runtime.InteropServices.ExternalException("busy");
            }
            if (UserCopied || snapshot.SessionId != "test" || snapshot.OwnText != Values.Last()) return Task.FromResult(false);
            Values.Add(text);
            return Task.FromResult(true);
        }
        public Task CopyAsync(string text, CancellationToken cancellationToken)
        {
            if (++Attempts == 1 && BusyOnce) throw new System.Runtime.InteropServices.ExternalException("busy");
            if (Fail) throw new InvalidOperationException("busy");
            Values.Add(text);
            if (UserCopied) Values.Add("Другое");
            Copied?.Invoke();
            return Task.CompletedTask;
        }
    }

    private sealed class FakeInsertion : ITextInsertionService
    {
        public List<string> Values { get; } = [];
        public bool Fail { get; init; }
        public Action? Inserting { get; init; }
        public Task InsertAsync(string text, nint targetWindow, CancellationToken cancellationToken)
        {
            Inserting?.Invoke();
            if (Fail) throw new InvalidOperationException("window lost");
            Values.Add(text);
            return Task.CompletedTask;
        }
    }
}
