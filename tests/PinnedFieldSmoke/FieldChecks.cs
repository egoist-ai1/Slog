using System.IO;
using System.Runtime.InteropServices;
using Egoist.Voice;
using Egoist.Voice.Services;

// Только в Windows Sandbox. За проверку окружения и запуск процессов на общем
// тестовом рабочем столе отвечает тот же Program, что и у FieldSmoke.
internal sealed class FieldChecks
{
    internal FieldChecks(MousePushToTalkService _) { }

    internal static int RunEditor(string kind)
    {
        using var form = new Form { StartPosition = FormStartPosition.Manual, Location = new(60, 60) };
        using TextBoxBase edit = kind == "RichEdit" ? new RichTextBox() : new TextBox();
        edit.Parent = form;
        edit.Text = kind == "RichEdit" ? "до  после" : "до старое после";
        form.Shown += (_, _) =>
        {
            edit.Focus();
            edit.Select(3, kind == "RichEdit" ? 0 : 6);
        };
        var result = 1;
        form.FormClosing += (_, _) => result = edit.Text == "до Новая, верная фраза после" &&
            edit.SelectionStart == "до Новая, верная фраза".Length && edit.SelectionLength == 0 ? 0 : 1;
        Application.Run(form);
        return result;
    }

    internal async Task<int> RunAsync()
    {
        foreach (var kind in new[] { "Edit", "RichEdit" })
        {
            using var editor = Program.Launch(Environment.ProcessPath!, "--editor", kind);
            for (var i = 0; i < 100 && editor.MainWindowHandle == 0; i++)
            {
                await Task.Delay(50);
                editor.Refresh();
            }
            var window = editor.MainWindowHandle;
            if (window == 0 || GameForegroundPolicy.GetWindowThreadProcessId(window, out var pid) == 0 || pid != editor.Id)
                throw new InvalidOperationException("No editor");
            NativeMethods.SetForegroundWindow(window);
            await Task.Delay(150);
            var control = NativeLiveEditTarget.ActiveFocusForWindow(window);
            var point = new System.Drawing.Point(8, 8);
            if (control == 0 || !ClientToScreen(control, ref point)) throw new InvalidOperationException("No focus");
            var pin = await Task.Run(() => PinnedField.Capture(point.X, point.Y));
            if (pin is null || pin.Field.ProviderProcess != pid || pin.Field.Focus != control ||
                pin.Window != window || pin.RichEdit != (kind == "RichEdit"))
                throw new InvalidOperationException("Capture failed");

            var game = new ClickedField(pin.Window, pin.Field, pin) { GameChat = true };
            if (!game.Usable || !game.MatchesGameChat(new(window, pid, control)) ||
                game.MatchesGameChat(new(window, pid, window)) || game.MatchesGameChat(new(window, 0, control)))
                throw new InvalidOperationException("Game chat identity");
            using var other = new Form();
            using var untouched = new TextBox { Parent = other };
            other.Show();
            other.Activate();
            untouched.Focus();
            await Task.Delay(100);
            if (NativeMethods.GetForegroundWindow() != other.Handle) throw new InvalidOperationException("No switch");
            if (game.Usable) throw new InvalidOperationException("Background chat");
            var cancelled = pin.Open(() => true);
            if (cancelled?.Update("черновик") != true) throw new InvalidOperationException("Draft failed");
            cancelled.RollBack();
            if (!cancelled.Restored) throw new InvalidOperationException("Cancellation failed");
            var address = new ClickedField(pin.Window, pin.Field, pin);
            InlineDictation Begin(ClickedField field) =>
                new(field.Window, field.Field, () => field.Usable, default, default, field.Open, requireDirect: true);
            var draft = Begin(address);
            draft.Post("черновик");
            await Task.Delay(180);
            var secondPoint = new System.Drawing.Point(8, 8);
            if (!ClientToScreen(untouched.Handle, ref secondPoint)) throw new InvalidOperationException("No point");
            var second = await Task.Run(() => PinnedField.Capture(secondPoint.X, secondPoint.Y));
            if (second is null || second.Field.Focus != untouched.Handle) throw new InvalidOperationException("No second");
            await draft.FinishAsync();
            if (!draft.SafeToRetarget || draft.NoSession) throw new InvalidOperationException("Handoff failed");
            var shortTake = Begin(new(second.Window, second.Field, second));
            var delivered = await shortTake.FinishAsync("one");
            if (delivered?.Status != DictationDeliveryStatus.Inserted || untouched.Text != "one" ||
                NativeMethods.GetForegroundWindow() != other.Handle) throw new InvalidOperationException("Short input");
            untouched.Clear();
            var edited = Begin(new(second.Window, second.Field, second));
            edited.Post("начало");
            for (var i = 0; i < 50 && untouched.Text.Length == 0; i++) await Task.Delay(20);
            if (untouched.Text != "начало") throw new InvalidOperationException("No inline text");
            untouched.Text = "вручную";
            await edited.FinishAsync();
            if (edited.SafeToRetarget || untouched.Text != "вручную") throw new InvalidOperationException("Manual edit");
            untouched.Clear();
            var next = pin.Open(() => true);
            if (next?.Update("новая старая фраза") != true) throw new InvalidOperationException("Second draft failed");
            NativeMethods.SetForegroundWindow(window);
            await Task.Delay(100);
            if (NativeMethods.GetForegroundWindow() != window) throw new InvalidOperationException("No return");
            other.Activate();
            await Task.Delay(100);
            if (NativeMethods.GetForegroundWindow() != other.Handle || !next.Update("Новая, верная фраза", final: true) ||
                NativeMethods.GetForegroundWindow() != other.Handle || !untouched.Focused || untouched.Text.Length != 0)
                throw new InvalidOperationException("Background revision failed");
            if (!editor.CloseMainWindow()) throw new InvalidOperationException("Close failed");
            await editor.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            if (editor.ExitCode != 0 || pin.IsValid || pin.Open(() => true) is not null)
                throw new InvalidOperationException("Invalid result or stale window");
            Console.WriteLine($"{kind} passed");
        }
        File.WriteAllText(@"C:\DevLabOut\passed.txt", "passed=2");
        return 0;
    }

    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(nint window, ref System.Drawing.Point point);
}
