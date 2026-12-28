using System.Windows.Automation;
using Egoist.Voice.Services;
using FocusSnapshot = Egoist.Voice.MainWindow.FocusSnapshot;

namespace Egoist.Voice.Tests;

public sealed class ClickedFieldRecoveryTests
{
    private static readonly FocusSnapshot Page = new(17, [2, 1], ControlType.Document, false, false);
    private static readonly FocusSnapshot Editor = new(17, [2, 2], ControlType.Edit, false, true);
    private static readonly DictationField Field = new(FieldAccess.Writable, 11, [2, 2])
    {
        ProviderProcess = 17, ControlTypeId = ControlType.Edit.Id, ClickConfirmed = true, ObservedAt = 100
    };

    [Theory]
    [InlineData("same", FieldAccess.Writable)]
    [InlineData("different", FieldAccess.Unknown)]
    [InlineData("password", FieldAccess.Sensitive)]
    [InlineData("stale", FieldAccess.Unknown)]
    public void Rebuilt_document_must_still_confirm_the_same_editor(string scenario, object expected)
    {
        var searches = 0;
        var refreshes = 0;
        var replacement = scenario switch
        {
            "different" => Editor with { Id = [2, 9] },
            "password" => Editor with { Password = true },
            _ => Editor
        };
        var access = MainWindow.FindDocumentEditor(Page, () => true,
            () => (1, ++searches == 1 ? Editor : replacement), () => Page, () =>
            {
                if (++refreshes == 1 || scenario == "stale") throw new ElementNotAvailableException();
                return replacement;
            });
        Assert.Equal((FieldAccess)expected, access);
        Assert.Equal(2, searches);
    }

    [Fact]
    public void Selection_must_be_known_at_both_ends_before_physical_release()
    {
        var start = new ClickedField(7, Field with { ObservedAt = 120 }, null);
        var end = new ClickedField(7, Field, null);
        var pin = Assert.IsType<ClickedField>(ClickedField.Selection(start, end));
        Assert.False(pin.CanTransfer(110));
        Assert.True(pin.CanTransfer(120));
        Assert.False(pin.CanTransfer(120, previousEdited: true));
        Assert.True(pin.CanTransfer(0, previousEdited: true));
    }

    [Theory]
    [InlineData("delayed", 3)]
    [InlineData("released", 1)]
    [InlineData("new-click", 1)]
    [InlineData("password", 1)]
    [InlineData("other-field", 1)]
    public async Task First_press_waits_only_for_the_editor_under_the_click(string scenario, int expectedCalls)
    {
        var pending = new ClickedField(7, Field with { Access = FieldAccess.Unknown }, null);
        var calls = 0;
        var held = true;
        var sameClick = true;
        Task<DictationField> Inspect()
        {
            calls++;
            if (scenario == "released") held = false;
            if (scenario == "new-click") sameClick = false;
            return Task.FromResult(scenario switch
            {
                "password" => new DictationField(FieldAccess.Sensitive),
                "other-field" => Field with { RuntimeId = [2, 7] },
                _ when calls == 1 => DictationField.TimedOut,
                _ when calls == 2 => default,
                _ => Field
            });
        }
        var pin = await pending.ConfirmWhileHeldAsync(() => held && sameClick, Inspect, default);
        Assert.Equal(expectedCalls, calls);
        Assert.Equal(scenario == "delayed", pin.CanTransfer(0));
        if (scenario == "delayed")
        {
            Assert.True(pin.Field.IsSameField(Field));
            Assert.False(pin.CanTransfer(pin.Field.ObservedAt - 1));
        }
        if (scenario == "password") Assert.Same(ClickedField.Protected, pin);
    }

    [Theory]
    [InlineData("provider", FieldAccess.Writable)]
    [InlineData("brief-blur", FieldAccess.Writable)]
    [InlineData("interrupted", FieldAccess.Unknown)]
    [InlineData("sensitive", FieldAccess.Sensitive)]
    public async Task Transient_failure_does_not_ask_the_user_to_return(string scenario, object expected)
    {
        var windows = 0;
        var probes = 0;
        var prompts = 0;
        var unchanged = true;
        var access = await ClickedField.WaitForFocusAsync(() => unchanged,
            () => ++windows > 1 || scenario != "brief-blur",
            () =>
            {
                probes++;
                if (scenario == "interrupted") unchanged = false;
                return Task.FromResult(scenario switch
                {
                    "provider" when probes == 1 => DictationField.TimedOut,
                    "sensitive" => new DictationField(FieldAccess.Sensitive),
                    _ => Field
                });
            }, () => true, () => prompts++, default);
        Assert.Equal((FieldAccess)expected, access);
        Assert.Equal(0, prompts);
        Assert.Equal(scenario == "provider" ? 2 : 1, probes);
    }

    [Theory]
    [InlineData("stale", 2, true)]
    [InlineData("missing", 1, true)]
    [InlineData("changed", 1, false)]
    [InlineData("sensitive", 1, false)]
    [InlineData("interrupted", 0, false)]
    [InlineData("never", 3, false)]
    [InlineData("between-frames", 2, true)]
    public void A_stale_text_pattern_is_renewed_only_after_a_fresh_identity_check(
        string scenario, int expectedReads, bool success)
    {
        var checks = 0;
        var reads = 0;
        var expected = new LiveEditState("abc", 3, 3);
        LiveFieldFocus Check() => (++checks, scenario) switch
        {
            (1, "missing") => LiveFieldFocus.Unknown,
            (2, "changed") => LiveFieldFocus.Changed,
            (2, "sensitive") => LiveFieldFocus.Sensitive,
            (1, "interrupted") => LiveFieldFocus.Changed,
            _ => LiveFieldFocus.Same
        };
        var actual = AutomationLiveEditTarget.ReadVerified(Check, renew =>
        {
            reads++;
            if (scenario == "between-frames" && reads == 1) return null;
            if (scenario == "never" || scenario == "stale" && reads == 1)
                throw new ElementNotAvailableException();
            if (success) Assert.True(renew);
            return expected;
        });
        Assert.Equal(success ? expected : (LiveEditState?)null, actual);
        Assert.Equal(expectedReads, reads);
    }
}
