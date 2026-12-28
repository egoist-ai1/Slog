using System.Windows.Automation;
using Egoist.Voice.Core;
using Egoist.Voice.Services;
using FocusSnapshot = Egoist.Voice.MainWindow.FocusSnapshot;

namespace Egoist.Voice.Tests;

public sealed class FieldRoutingTests
{
    private static readonly FocusSnapshot Page = new(17, [2, 1], ControlType.Document, false, false);
    private static readonly FocusSnapshot Editor = new(17, [2, 2], ControlType.Edit, false, true);
    private static readonly DictationField Field = new(FieldAccess.Unknown, 11, [2, 2])
    {
        ProviderProcess = 17, ControlTypeId = ControlType.Edit.Id, ClickConfirmed = true
    };

    [Theory]
    [InlineData("provider")]
    [InlineData("timeout")]
    public async Task Recovery_after_a_failed_probe_requires_the_original_editor(string failure)
    {
        var address = new ClickedField(7, Field, null);
        var limiter = new FieldProbeLimiter();
        using var resume = new ManualResetEventSlim();
        try
        {
            var result = await limiter.RunAsync(17, () =>
            {
                if (failure == "provider") throw new ElementNotAvailableException();
                resume.Wait(TimeSpan.FromSeconds(3));
                return Field with { Access = FieldAccess.Writable };
            }, CancellationToken.None, FieldProbeStage.Click);
            Assert.Equal(failure == "timeout", result.ProbeTimedOut);
            var pending = address.Confirm(result, 50);
            Assert.Same(address, pending);
            var ready = Field with { Access = FieldAccess.Writable };
            foreach (var different in new[] { ready with { RuntimeId = [2, 3] }, ready with { Focus = 12 },
                ready with { ProviderProcess = 18 }, ready with { ProcessFromWindow = true },
                ready with { ControlTypeId = ControlType.Document.Id }, ready with { Access = FieldAccess.ReadOnly } })
                Assert.Same(address, pending.Confirm(different, 100));
            var confirmed = pending.Confirm(ready, 101);
            Assert.False(confirmed.AwaitingConfirmation);
            Assert.Equal(FieldAccess.Writable, confirmed.Field.Access);
            Assert.False(confirmed.KnownAtRelease(100));
            Assert.True(confirmed.KnownAtRelease(101));
            Assert.True(confirmed.KnownAtRelease(0));
            Assert.False(pending.SameSelection(confirmed, 0, 0));
            Assert.True(confirmed.SameSelection(confirmed, 0, 0));
            Assert.False(confirmed.SameSelection(confirmed, 0, 2));
        }
        finally { resume.Set(); }
    }

    [Fact]
    public void A_late_answer_requires_a_physical_click_inside_this_take_and_a_verified_field()
    {
        var ms = System.Diagnostics.Stopwatch.Frequency / 1000;
        var ready = new ClickedField(7, Field with { Access = FieldAccess.Writable, ObservedAt = 150 * ms }, null);
        ClickedField Final(ClickedField f, long click) => f.ForFinalClick(10 * ms, click * ms, 100 * ms);
        Assert.True(Final(ready, 97).CanTransfer(100 * ms));
        Assert.False(ready.KnownAtRelease(100 * ms));
        foreach (var click in new long[] { 0, 5, 101 })
            Assert.False(Final(ready, click).CanTransfer(100 * ms));
        foreach (var blocked in new[] { ready.Field with { ClickConfirmed = false },
            ready.Field with { ObservedAt = 550 * ms }, ready.Field with { RuntimeId = null },
            ready.Field with { DigitsOnly = true }, ready.Field with { Access = FieldAccess.Sensitive },
            ready.Field with { ProviderProcess = 0 }, ready.Field with { AccessibleEditor = new object() } })
            Assert.False(Final(ready with { Field = blocked }, 97).CanTransfer(100 * ms));
    }

    [Fact]
    public void A_click_after_mouse_up_cannot_move_the_last_words_during_debounce()
    {
        using var pointer = new FieldFocusWatch(0, 0, () => 1);
        var take = new TakeContext(1, 1, 123, default) { QueueFocus = pointer };
        try
        {
            var second = new ClickedField(7, Field with { Access = FieldAccess.Writable, ObservedAt = 150 }, null);
            pointer.SetPhysicalRelease(100);
            Assert.Equal(0, take.ReleaseTimestamp);
            Assert.False(second.CanTransfer(take.RoutingCutoff));
            pointer.SetPhysicalRelease(0);
            Assert.True(second.CanTransfer(take.RoutingCutoff));
            take.ReleaseTimestamp = 149;
            Assert.False(second.CanTransfer(take.RoutingCutoff));
        }
        finally { take.Dispose(); }
    }

    [Fact]
    public void A_drag_needs_two_matching_writable_endpoints_and_a_valid_release_time()
    {
        var left = new ClickedField(7, Field with { Access = FieldAccess.Writable, ObservedAt = 50 }, null);
        var right = left with { Field = left.Field with { ObservedAt = 52 } };
        Assert.Same(right, ClickedField.Selection(left, right));
        Assert.Null(ClickedField.Selection(null, null));
        Assert.True(right.CanTransfer(52));
        Assert.False(right.CanTransfer(51));
        foreach (var mismatch in new ClickedField?[] { null, ClickedField.Blocked,
            left with { Field = Field }, left with { Window = 8 },
            left with { Field = left.Field with { Access = FieldAccess.Sensitive } },
            left with { Field = left.Field with { RuntimeId = [2, 8] } } })
        {
            var denied = mismatch?.Field.Access == FieldAccess.Sensitive ? ClickedField.Protected : ClickedField.Blocked;
            Assert.Same(denied, ClickedField.Selection(left, mismatch));
            Assert.Same(denied, ClickedField.Selection(mismatch, right));
        }
        Assert.False(ClickedField.Blocked.CanTransfer(0));
        Assert.False(new ClickedField(7, Field, null).CanTransfer(0));
    }

    [Fact]
    public void A_missing_address_or_sensitive_editor_cannot_be_replaced_by_current_focus()
    {
        var ready = Field with { Access = FieldAccess.Writable };
        foreach (var missing in new[] { Field with { RuntimeId = null }, Field with { ProviderProcess = 0 },
            Field with { Focus = 0 }, Field with { ClickConfirmed = false } })
            Assert.Same(ClickedField.Blocked, new ClickedField(7, missing, null).Confirm(ready, 100));
        var password = new ClickedField(7, Field, null).Confirm(ready with { Access = FieldAccess.Sensitive }, 100);
        Assert.Same(ClickedField.Protected, password);
        Assert.Same(ClickedField.Protected, password.Confirm(ready, 101));
    }

    [Theory]
    [InlineData("edit", FieldAccess.Writable)]
    [InlineData("combo", FieldAccess.Writable)]
    [InlineData("document", FieldAccess.Writable)]
    [InlineData("button", FieldAccess.Unknown)]
    [InlineData("password-unknown", FieldAccess.Unknown)]
    [InlineData("page-unknown", FieldAccess.Unknown)]
    [InlineData("changed", FieldAccess.Unknown)]
    public void Only_one_focused_editor_in_the_same_verified_document_can_be_used(string scenario, object expected)
    {
        var type = scenario switch
        {
            "combo" => ControlType.ComboBox,
            "document" => ControlType.Document,
            "button" => ControlType.Button,
            _ => ControlType.Edit
        };
        var candidate = Editor with { Type = type };
        var latest = scenario == "password-unknown" ? Page with { Password = null } : Page;
        var initial = scenario == "page-unknown" ? Page with { Password = null } : Page;
        var refreshed = scenario == "changed" ? candidate with { Id = [2, 3] } : candidate;
        Assert.Equal((FieldAccess)expected, MainWindow.FindDocumentEditor(initial, () => true, () => (1, candidate),
            () => latest, () => refreshed));
    }
}
