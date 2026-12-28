using System.ComponentModel;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using Egoist.Voice.Services;
using Forms = System.Windows.Forms;

namespace Egoist.Voice.Tests;

public sealed class PinnedFieldTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Only_a_clicked_editor_accepts_background_revisions(bool rich) => OnPrivateDesktop(() =>
    {
        using var first = new Forms.Form();
        using Forms.TextBoxBase edit = rich ? new Forms.RichTextBox() : new Forms.TextBox();
        edit.Parent = first;
        edit.Text = "до  после";
        first.Show();
        Assert.True(edit.Focus());
        edit.Select(3, 0);
        var point = edit.PointToScreen(new System.Drawing.Point(5, 5));
        Assert.Null(PinnedField.Capture(point.X, point.Y));
        Assert.Null(NativeLiveEditTarget.Find(first.Handle));
        var pin = Assert.IsType<PinnedField>(PinnedField.Capture(point.X, point.Y, GetActiveWindow));
        Assert.Equal(first.Handle, pin.Window);
        Assert.Equal(edit.Handle, pin.Field.Focus);
        Assert.Equal(rich, pin.RichEdit);
        using var second = new Forms.Form();
        using var other = new Forms.TextBox { Parent = second };
        second.Show();
        Assert.True(other.Focus());
        var session = Assert.IsType<LiveEditSession>(pin.Open(() => true));
        Assert.True(session.Update("три слова"));
        Assert.True(session.Update("три фразы", final: true));
        Assert.Equal("до три фразы после", edit.Text);
        Assert.Empty(other.Text);
        Assert.Equal(second.Handle, GetActiveWindow());
        Assert.True(other.Focused);
    });

    [Fact]
    public void A_new_click_must_land_on_the_active_editor_and_changes_the_target() => OnPrivateDesktop(() =>
    {
        using var form = new Forms.Form();
        using var left = new Forms.TextBox { Parent = form };
        using var right = new Forms.TextBox { Parent = form, Top = 50 };
        form.Show();
        var first = Click(left);
        Assert.Null(AtPoint(right));
        var current = first;
        var session = Assert.IsType<LiveEditSession>(first.Open(() => current == first));
        current = Click(right);
        Assert.False(session.Update("запоздавший текст", final: true));
        Assert.Null(first.Open(() => false));
        var second = Assert.IsType<LiveEditSession>(current.Open(() => true));
        Assert.True(second.Update("готово", final: true));
        Assert.Empty(left.Text);
        Assert.Equal("готово", right.Text);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Cancellation_only_confirms_the_original_text_and_selection(bool rich) => OnPrivateDesktop(() =>
    {
        using var form = new Forms.Form();
        using Forms.TextBoxBase edit = rich ? new Forms.RichTextBox() : new Forms.TextBox();
        edit.Parent = form;
        using var other = new Forms.TextBox { Parent = form, Top = 120 };
        form.Show();
        var pin = Click(edit);
        edit.Text = "до старое после";
        edit.Select(3, 6);
        if (rich)
        {
            // Без снимка RTF безопасная отмена форматированного выделения невозможна.
            Assert.Null(pin.Open(() => true));
            edit.Select(3, 0);
        }
        var session = Assert.IsType<LiveEditSession>(pin.Open(() => true));
        Assert.True(session.Update("новое"));
        Assert.True(other.Focus());
        Assert.True(session.Update("новое слово"));
        session.RollBack();
        Assert.True(session.Restored);
        Assert.Equal("до старое после", edit.Text);
        Assert.Equal((3, rich ? 0 : 6), (edit.SelectionStart, edit.SelectionLength));
        Assert.True(other.Focused);
        Assert.Empty(other.Text);
    });

    [Theory]
    [InlineData("caret")]
    [InlineData("text")]
    [InlineData("read-only")]
    [InlineData("password")]
    [InlineData("hidden")]
    [InlineData("disabled")]
    [InlineData("closed")]
    public void Neither_revision_nor_rollback_overwrites_a_changed_field(string change) => OnPrivateDesktop(() =>
    {
        using var form = new Forms.Form();
        using var edit = new Forms.TextBox { Parent = form };
        form.Show();
        var pin = Click(edit);
        var session = Assert.IsType<LiveEditSession>(pin.Open(() => true));
        Assert.True(session.Update("текст"));
        switch (change)
        {
            case "caret": edit.Select(0, 0); break;
            case "text": edit.Text = "слово"; edit.Select(5, 0); break;
            case "read-only": edit.ReadOnly = true; break;
            case "password": edit.PasswordChar = '*'; break;
            case "hidden": form.Hide(); break;
            case "disabled": form.Enabled = false; break;
            case "closed": edit.Dispose(); break;
        }
        Assert.False(session.Update("редакция", final: true));
        session.RollBack();
        Assert.False(session.Restored);
        if (!edit.IsDisposed) Assert.Equal(change == "text" ? "слово" : "текст", edit.Text);
        if (change is not ("caret" or "text")) Assert.Null(pin.Open(() => true));
    });

    [Fact]
    public void Protected_and_numeric_clicks_displace_a_pin_without_becoming_one() => OnPrivateDesktop(() =>
    {
        using var form = new Forms.Form();
        using var password = new Forms.TextBox { Parent = form, UseSystemPasswordChar = true };
        using var number = new NumberBox { Parent = form, Top = 40 };
        using var readOnly = new Forms.TextBox { Parent = form, Top = 80, ReadOnly = true };
        using var button = new Forms.Button { Parent = form, Top = 120 };
        form.Show();
        foreach (var edit in new[] { password, number, readOnly })
        {
            Assert.True(edit.Focus());
            var point = edit.PointToScreen(new System.Drawing.Point(5, 5));
            Assert.True(PinnedField.IsEditableClick(point.X, point.Y));
            Assert.Null(AtPoint(edit));
        }
        var other = button.PointToScreen(new System.Drawing.Point(5, 5));
        Assert.False(PinnedField.IsEditableClick(other.X, other.Y));
    });

    [Fact]
    public void Capture_and_revalidation_do_not_read_the_value_or_selection() => OnPrivateDesktop(() =>
    {
        using var form = new Forms.Form();
        using var edit = new WatchedEdit { Parent = form };
        form.Show();
        Assert.True(edit.Focus());
        edit.Reads = 0;
        var pin = Assert.IsType<PinnedField>(AtPoint(edit));
        Assert.True(pin.IsValid);
        Assert.Equal(0, edit.Reads);
        edit.Mask = true;
        Assert.Null(AtPoint(edit));
        Assert.Null(pin.Open(() => true));
        Assert.Equal(0, edit.Reads);
        edit.Mask = false;
        Assert.NotNull(pin.Open(() => true));
        Assert.True(edit.Reads > 0);
    });

    [Fact]
    public void Rollback_checks_the_guard_again_after_selecting_the_draft() => OnPrivateDesktop(() =>
    {
        using var form = new Forms.Form();
        using var edit = new WatchedEdit { Parent = form };
        form.Show();
        var unchanged = true;
        var session = Assert.IsType<LiveEditSession>(Click(edit).Open(() => unchanged));
        Assert.True(session.Update("черновик"));
        edit.OnSelection = () => unchanged = false;
        session.RollBack();
        Assert.False(unchanged);
        Assert.False(session.Restored);
        Assert.Equal("черновик", edit.Text);
    });

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void A_restored_value_alone_does_not_allow_retargeting(bool acknowledged, bool selected)
    {
        var original = new LiveEditState("старое", 0, 6);
        var target = new SelectionTarget(original, acknowledged, selected);
        var session = new LiveEditSession(target, original);
        Assert.True(session.Update("новое"));
        session.RollBack();
        Assert.Equal(original.Text, target.Read()?.Text);
        Assert.False(session.Restored);
    }

    private sealed class SelectionTarget(LiveEditState state, bool acknowledged, bool selected) : ILiveEditTarget
    {
        public LiveEditState? Read() => state;

        public bool Replace(LiveEditState expected, int start, int end, string text, CancellationToken cancellationToken,
            Func<bool> tryBeginWrite, bool restoring = false)
        {
            if (state != expected || !tryBeginWrite()) return false;
            state = new LiveEditState(text, text.Length, text.Length);
            return true;
        }

        public bool Select(LiveEditState expected, int start, int end, CancellationToken cancellationToken)
        {
            if (selected) state = state with { Start = start, End = end };
            return acknowledged;
        }
    }

    private sealed class WatchedEdit : Forms.TextBox
    {
        internal int Reads { get; set; }
        internal bool Mask { get; set; }
        internal Action? OnSelection { get; set; }

        protected override void WndProc(ref Forms.Message message)
        {
            if (message.Msg is 0x000D or 0x000E or 0x00B0) Reads++; // WM_GETTEXT, WM_GETTEXTLENGTH, EM_GETSEL
            if (Mask && message.Msg == 0x00D2) { message.Result = '*'; return; }
            base.WndProc(ref message);
            if (message.Msg == 0x00B1) OnSelection?.Invoke(); // EM_SETSEL
        }
    }

    private sealed class NumberBox : Forms.TextBox
    {
        protected override Forms.CreateParams CreateParams
        {
            get
            {
                var result = base.CreateParams;
                result.Style |= 0x2000; // ES_NUMBER
                return result;
            }
        }
    }

    private static PinnedField Click(Forms.TextBoxBase edit)
    {
        Assert.True(edit.Focus());
        return Assert.IsType<PinnedField>(AtPoint(edit));
    }

    private static PinnedField? AtPoint(Forms.TextBoxBase edit)
    {
        // На неактивном рабочем столе глобальный foreground отсутствует,
        // но у тестового потока есть своё активное окно, фокус и HWND под точкой.
        var point = edit.PointToScreen(new System.Drawing.Point(5, 5));
        return PinnedField.Capture(point.X, point.Y, GetActiveWindow);
    }

    // Новый поток привязывается к собственному рабочему столу до создания
    // первого HWND. Рабочий стол ввода пользователя не переключаем.
    private static void OnPrivateDesktop(Action test)
    {
        var desktop = CreateDesktop($"SlogFields-{Guid.NewGuid():N}", 0, 0, 0, 0x83, 0);
        if (desktop == 0) throw new Win32Exception();
        ExceptionDispatchInfo? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                if (!SetThreadDesktop(desktop)) throw new Win32Exception();
                test();
            }
            catch (Exception ex) { error = ExceptionDispatchInfo.Capture(ex); }
        }) { IsBackground = true };
        try
        {
            thread.Start();
            Assert.True(thread.Join(TimeSpan.FromSeconds(10)));
            error?.Throw();
        }
        finally { CloseDesktop(desktop); }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateDesktop(string name, nint device, nint mode, uint flags, uint access, nint security);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetThreadDesktop(nint desktop);

    [DllImport("user32.dll")]
    private static extern bool CloseDesktop(nint desktop);

    [DllImport("user32.dll")]
    private static extern nint GetActiveWindow();
}
