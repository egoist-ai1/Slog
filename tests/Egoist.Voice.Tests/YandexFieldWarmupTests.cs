using Egoist.Voice.Services;
using System.Windows.Automation;
using FocusSnapshot = Egoist.Voice.MainWindow.FocusSnapshot;

namespace Egoist.Voice.Tests;

public sealed class YandexFieldWarmupTests
{
    private static readonly FocusSnapshot Page = new(42, [3, 1], ControlType.Document, false, false);
    private static readonly FocusSnapshot Editor = new(42, [3, 2], ControlType.Edit, false, true);

    [Theory]
    [InlineData("rendering", 2, FieldAccess.Writable)]
    [InlineData("still-group", 2, FieldAccess.Unknown)]
    [InlineData("protected", 1, FieldAccess.Sensitive)]
    [InlineData("interrupted", 1, FieldAccess.Unknown)]
    [InlineData("other-edit", 1, FieldAccess.Unknown)]
    [InlineData("readonly", 1, FieldAccess.ReadOnly)]
    public void Only_a_transient_group_at_the_original_click_can_be_retried(
        string scenario, int attempts, object expected)
    {
        int calls = 0;
        var field = ChromiumAccessibleFocus.ResolveClick(11, 42,
            () => calls == 0 || scenario != "interrupted", () =>
            {
                calls++;
                return scenario switch
                {
                    "protected" => (new object(), 20, 0x20000000),
                    "other-edit" => (new object(), 42, 0x100000),
                    "readonly" => (new object(), 42, 0x100044),
                    _ when calls == 1 || scenario == "still-group" => (new object(), 20, 0),
                    _ => (new object(), 42, 0x100004)
                };
            });
        Assert.Equal(attempts, calls);
        Assert.Equal((FieldAccess)expected, field.Access);
    }

    [Theory]
    [InlineData(-100, -50, true)]
    [InlineData(99, 49, true)]
    [InlineData(100, 49, false)]
    [InlineData(0, 50, false)]
    [InlineData(-101, 0, false)]
    public void Recent_click_must_belong_to_the_focused_accessible_editor(int x, int y, bool inside)
    {
        var click = new PressClick(x, y, 100, 150);
        Assert.Equal(inside, ChromiumAccessibleFocus.Contains(click, -100, -50, 200, 100));
        Assert.False(ChromiumAccessibleFocus.Contains(click, x, y, 0, 50));
    }

    [Theory]
    [InlineData(42, 0x100004, FieldAccess.Writable)]
    [InlineData(42, 0x20100004, FieldAccess.Sensitive)]
    [InlineData(42, 0x100044, FieldAccess.ReadOnly)]
    [InlineData(42, 0x100005, FieldAccess.Unknown)]
    [InlineData(42, 0x108004, FieldAccess.Unknown)]
    [InlineData(42, 0x110004, FieldAccess.Unknown)]
    [InlineData(42, 0x100000, FieldAccess.Unknown)]
    [InlineData(15, 0x100004, FieldAccess.Unknown)]
    public void Accessible_editor_requires_focused_visible_edit(int role, int state, object expected)
    {
        var field = ChromiumAccessibleFocus.FromEditor(11, 42, new object(), role, state);
        Assert.Equal((FieldAccess)expected, field.Access);
    }

    [Fact]
    public void Switching_accessible_editors_never_inherits_the_previous_target()
    {
        var editor = new object();
        var first = ChromiumAccessibleFocus.FromEditor(11, 42, editor, 42, 0x100004);
        var same = ChromiumAccessibleFocus.FromEditor(11, 42, editor, 42, 0x100004);
        Assert.True(first.IsSameField(same));
        Assert.False(first.IsSameField(first with { AccessibleEditor = new object() }));
        Assert.False(first.IsSameField(first with { AccessibleEditor = null }));
        Assert.True(ChromiumAccessibleFocus.SameContext(first, same));
        Assert.False(ChromiumAccessibleFocus.SameContext(first, same with { ProviderProcess = 43 }));
        Assert.False(ChromiumAccessibleFocus.SameContext(first, same with { Focus = 12 }));
        Assert.False(ChromiumAccessibleFocus.SameContext(first, same with { Access = FieldAccess.ReadOnly }));
        Assert.False(ChromiumAccessibleFocus.SameContext(first, same with { ControlTypeId = ControlType.Document.Id }));
        Assert.Equal(FieldAccess.Unknown, ChromiumAccessibleFocus.Confirm(first, same).Access);
    }

    [Theory]
    [InlineData("ready", 1)]
    [InlineData("empty", 2)]
    [InlineData("stale", 2)]
    [InlineData("direct", 1)]
    public void A_unique_focused_editor_is_confirmed_inside_the_same_document(string scenario, int attempts)
    {
        var calls = 0;
        var result = MainWindow.FindDocumentEditor(Page, () => true, () =>
        {
            if (++calls == 1 && scenario == "empty") return (0, default);
            if (calls == 1 && scenario == "stale") throw new ElementNotAvailableException();
            return (1, Editor);
        }, () => scenario == "direct" ? Editor : Page, () => Editor);
        Assert.Equal(FieldAccess.Writable, result);
        Assert.Equal(attempts, calls);
    }

    [Theory]
    [InlineData("empty", 2)]
    [InlineData("ambiguous", 1)]
    [InlineData("foreign", 1)]
    [InlineData("missing-id", 1)]
    [InlineData("page-id", 1)]
    [InlineData("new-document", 1)]
    [InlineData("new-editor", 1)]
    [InlineData("focus-lost", 1)]
    [InlineData("unknown-password", 1)]
    [InlineData("button", 1)]
    [InlineData("interrupted", 1)]
    [InlineData("interrupted-retry", 1)]
    public void Unconfirmed_focus_cannot_authorize_insertion(string scenario, int attempts)
    {
        var calls = 0;
        var candidate = scenario switch
        {
            "foreign" => Editor with { Process = 43 },
            "missing-id" => Editor with { Id = null },
            "page-id" => Editor with { Id = Page.Id },
            "unknown-password" => Editor with { Password = null },
            "button" => Editor with { Type = ControlType.Button },
            _ => Editor
        };
        var latest = scenario == "new-document" ? Page with { Id = [3, 3] } : Page;
        var fresh = scenario switch
        {
            "new-editor" => Editor with { Id = [3, 3] },
            "focus-lost" => Editor with { KeyboardFocus = false },
            _ => candidate
        };
        var result = MainWindow.FindDocumentEditor(Page,
            () => calls == 0 || scenario is not ("interrupted" or "interrupted-retry"), () =>
            {
                calls++;
                return scenario switch
                {
                    "empty" or "interrupted-retry" => (0, default),
                    "ambiguous" => (2, default),
                    _ => (1, candidate)
                };
            }, () => latest, () => fresh);
        Assert.Equal(FieldAccess.Unknown, result);
        Assert.Equal(attempts, calls);
    }

    [Theory]
    [InlineData("candidate")]
    [InlineData("latest")]
    [InlineData("fresh")]
    public void A_password_at_any_point_stops_the_probe(string stage)
    {
        var password = Editor with { Password = true };
        var result = MainWindow.FindDocumentEditor(Page, () => true,
            () => (1, stage == "candidate" ? password : Editor),
            () => stage == "latest" ? password : Page,
            () => stage == "fresh" ? password : Editor);
        Assert.Equal(FieldAccess.Sensitive, result);
    }

    [Theory]
    [InlineData("browser", @"C:\Apps\YandexBrowserPersonal\Application\browser.exe", true)]
    [InlineData("BROWSER", @"D:\Yandex\YANDEXBROWSER\Application\Browser.exe", true)]
    [InlineData("browser", @"C:\Apps\YandexBrowserBeta\Application\browser.exe", true)]
    [InlineData("browser", @"C:\Apps\OtherYandexBrowser\Application\browser.exe", false)]
    [InlineData("browser", @"C:\Apps\YandexBrowser\Application\other.exe", false)]
    [InlineData("other", @"C:\Apps\YandexBrowser\Application\browser.exe", false)]
    [InlineData("browser", null, false)]
    public void Only_known_browser_paths_enable_warmup(string process, string? path, bool expected)
    {
        Assert.Equal(expected, ChromiumFieldWarmup.IsYandexBrowser(process, path));
        Assert.False(ChromiumFieldWarmup.IsChromiumHost("browser"));
    }

    [Fact]
    public void Warm_only_incomplete_metadata_and_never_a_password_or_another_process()
    {
        Assert.True(ChromiumFieldWarmup.NeedsSecondProbe(3, 3, ControlType.Document, false, true));
        Assert.True(ChromiumFieldWarmup.NeedsSecondProbe(3, 0, ControlType.Group, false, false));
        Assert.True(ChromiumFieldWarmup.NeedsSecondProbe(3, 3, ControlType.Edit, false, false));
        Assert.False(ChromiumFieldWarmup.NeedsSecondProbe(3, 3, ControlType.Edit, false, true));
        Assert.False(ChromiumFieldWarmup.NeedsSecondProbe(3, 4, ControlType.Document, false, false));
        Assert.False(ChromiumFieldWarmup.NeedsSecondProbe(3, 3, ControlType.Edit, true, false));
    }

    [Theory]
    [InlineData(true, true, 2)]
    [InlineData(true, false, 1)]
    [InlineData(false, true, 2)]
    [InlineData(false, false, 1)]
    public async Task Warmup_is_bounded_even_if_the_page_remains_a_container(
        bool leavingGame, bool container, int expected)
    {
        int calls = 0;
        await ChromiumFieldWarmup.PrepareAsync(leavingGame, () =>
        {
            Interlocked.Increment(ref calls);
            return container;
        });
        Assert.Equal(expected, calls);
    }
}
