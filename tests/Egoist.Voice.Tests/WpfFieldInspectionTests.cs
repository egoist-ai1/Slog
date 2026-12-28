using System.Windows.Automation;
using System.Windows.Interop;
using Egoist.Voice.Services;
using WpfControls = System.Windows.Controls;

namespace Egoist.Voice.Tests;

[Collection("Actual capture window")]
public sealed class WpfFieldInspectionTests(CaptureWindowDispatcher dispatcher)
{
    private sealed class LocalSink(WpfControls.TextBox editor) : IClipboardService, ITextInsertionService
    {
        public int Writes { get; private set; }
        public Task CopyAsync(string text, CancellationToken token) => Task.CompletedTask;
        public Task InsertAsync(string text, nint target, CancellationToken token) =>
            editor.Dispatcher.InvokeAsync(() =>
            {
                Writes++;
                editor.SelectedText = text;
            }).Task;
    }

    [Theory]
    [InlineData("original")]
    [InlineData("movement")]
    [InlineData("switch")]
    [InlineData("reset")]
    [InlineData("overlay")]
    public Task Hidden_WPF_controls_use_real_UIA_identity_and_scripted_focus_events(string scenario) =>
        dispatcher.RunAsync(async () =>
        {
            // Never activate the window. Only focus and input timestamps are simulated.
            using var host = new HwndSource(new HwndSourceParameters
            {
                WindowStyle = unchecked((int)0x80000000), Width = 320, Height = 200
            });
            var panel = new WpfControls.StackPanel();
            var first = new WpfControls.TextBox { Height = 40 };
            var second = new WpfControls.TextBox { Height = 40 };
            panel.Children.Add(first);
            panel.Children.Add(second);
            host.RootVisual = panel;
            panel.UpdateLayout();
            var handle = host.Handle;
            var pid = (uint)Environment.ProcessId;
            uint input = 101;
            using var pointer = new FieldFocusWatch(pid, handle, () => input);
            using var watch = new FieldFocusWatch(pid, handle, () => input, trackForeground: true, pointer: pointer);
            Task<DictationField> Probe(int index) => Task.Run(() =>
            {
                var root = AutomationElement.FromHandle(handle);
                var match = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit);
                return MainWindow.InspectAutomationField(() => root.FindAll(TreeScope.Descendants, match)[index],
                    handle, PasteMethod.ControlV, true);
            });
            var now = unchecked((uint)Environment.TickCount);
            var initial = (await Probe(0)) with { FocusSampleTick = now - 950, ObservedAt = 1 };
            Assert.Equal(FieldAccess.Writable, initial.Access);
            watch.NoteSample(initial);
            watch.NoteReleaseAt(now - 600);
            if (scenario == "movement") pointer.NoteMovement(++input);
            if (scenario == "reset")
            {
                watch.ObserveFocusChange(now - 175, true);
                watch.ObserveFocusChange(now - 140, true);
                Assert.True(watch.Changed);
            }
            if (scenario == "overlay")
            {
                watch.ObserveForeground(false, now - 550, 123);
                watch.ObserveForeground(true, now - 190);
                watch.ObserveFocusChange(now - 170, true);
                Assert.True(watch.HasPassiveOverlay);
                Assert.Equal(FieldAccess.Writable,
                    await watch.VerifyReturnedEditorAsync(initial, () => Probe(0), CancellationToken.None));
            }
            var destination = scenario == "switch" ? 1 : 0;
            var sink = new LocalSink(destination == 1 ? second : first);
            var service = new DictationDeliveryService(sink, sink) { RestoreClipboard = false };
            const string sample = "Слог 42 — проверка";
            var result = await service.DeliverToFieldAsync(sample, handle, initial, () => watch.CanResume(initial),
                CancellationToken.None, _ => Probe(destination), pointer: pointer);
            Assert.Equal(destination == 1 ? DictationDeliveryStatus.ClipboardFallback : DictationDeliveryStatus.Inserted, result.Status);
            Assert.Equal(destination == 1 ? 0 : 1, sink.Writes);
            Assert.Equal(destination == 1 ? "" : sample, first.Text);
            Assert.Empty(second.Text);
        });

    [Fact]
    public Task Wpf_editors_in_one_hidden_window_have_distinct_identities_and_protect_passwords() =>
        dispatcher.RunAsync(async () =>
        {
            using var host = new HwndSource(new HwndSourceParameters
            {
                WindowStyle = unchecked((int)0x80000000), Width = 320, Height = 220
            });
            var panel = new WpfControls.StackPanel();
            panel.Children.Add(new WpfControls.TextBox { Height = 40 });
            panel.Children.Add(new WpfControls.TextBox { Height = 40 });
            panel.Children.Add(new WpfControls.TextBox { Height = 40, IsReadOnly = true });
            panel.Children.Add(new WpfControls.PasswordBox { Height = 40 });
            host.RootVisual = panel;
            panel.UpdateLayout();
            var handle = host.Handle;
            await Task.Run(() =>
            {
                var parent = AutomationElement.FromHandle(handle);
                var condition = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit);
                var elements = parent.FindAll(TreeScope.Descendants, condition);
                Assert.Equal(4, elements.Count);
                DictationField Inspect(int i) => MainWindow.InspectAutomationField(
                    () => parent.FindAll(TreeScope.Descendants, condition)[i], handle, PasteMethod.ControlV, true);
                var first = Inspect(0);
                var second = Inspect(1);
                Assert.Equal(FieldAccess.Writable, first.Access);
                Assert.Equal(FieldAccess.Writable, second.Access);
                Assert.Equal((uint)Environment.ProcessId, first.ProviderProcess);
                Assert.False(first.IsSameField(second));
                Assert.True(first.IsSameField(Inspect(0)));
                Assert.Equal(FieldAccess.ReadOnly, Inspect(2).Access);
                Assert.Equal(FieldAccess.Sensitive, Inspect(3).Access);
            }).WaitAsync(TimeSpan.FromSeconds(8));
        });
}
