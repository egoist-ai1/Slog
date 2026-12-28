using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Text.Json;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Automation.Text;
using System.Windows.Interop;
using System.Windows.Threading;
using Wpf = System.Windows;
using Controls = System.Windows.Controls;

internal sealed partial class FieldChecks
{
    private const string Prefix = "До ";
    private const string Selected = "старое";
    private const string Suffix = " после";
    private const string Original = Prefix + Selected + Suffix;
    private sealed record Status(bool Focused, int Lost, int Deactivated, int Clicks, int Changes,
        int Other, int Start, int Length, string Text);

    internal static int RunEditor(string channel)
    {
        Program.CheckDesktop();
        using var pipe = new NamedPipeClientStream(".", channel, PipeDirection.InOut);
        pipe.Connect(10000);
        using var reader = new StreamReader(pipe);
        using var writer = new StreamWriter(pipe) { AutoFlush = true };
        var field = new Controls.TextBox { Height = 48, FontSize = 18 };
        var other = new Controls.TextBox { Height = 48 };
        var panel = new Controls.StackPanel();
        panel.Children.Add(field);
        panel.Children.Add(other);
        var editor = new Wpf.Window
        {
            Title = "WPF test", Content = panel, Top = 48, Left = 48, Width = 620, Height = 220,
            WindowStartupLocation = Wpf.WindowStartupLocation.Manual
        };
        int lost = 0, deactivated = 0, changes = 0, clicks = 0;
        editor.Deactivated += (_, _) => deactivated++;
        field.LostKeyboardFocus += (_, _) => lost++;
        field.TextChanged += (_, _) => changes++;
        field.PreviewMouseLeftButtonDown += (_, _) => clicks++;
        editor.Show();
        var hwnd = new WindowInteropHelper(editor).Handle;
        var point = field.PointToScreen(new Wpf.Point(30, 18));
        writer.WriteLine($"{hwnd}|{(int)point.X}|{(int)point.Y}");
        _ = Task.Run(() =>
        {
            try
            {
                while (reader.ReadLine() is { } command && command != "exit")
                {
                    var reply = editor.Dispatcher.Invoke(() =>
                    {
                        if (command.StartsWith("peer", StringComparison.Ordinal))
                        {
                            try { return PeerCommand(field, command); }
                            catch (Exception ex) { return $"error-{ex.GetType().Name}-0x{ex.HResult:X8}"; }
                        }
                        switch (command)
                        {
                            case "reset":
                                other.Focus();
                                field.Clear();
                                lost = deactivated = clicks = changes = 0;
                                break;
                            case "select":
                                field.Text = Original;
                                field.Select(Prefix.Length, Selected.Length);
                                changes = 0;
                                break;
                            case "status": break;
                            default: throw new InvalidOperationException("Unexpected editor command.");
                        }
                        return JsonSerializer.Serialize(new Status(field.IsKeyboardFocused, lost, deactivated,
                            clicks, changes, other.Text.Length, field.SelectionStart, field.SelectionLength, field.Text));
                    });
                    writer.WriteLine(reply);
                }
            }
            catch (IOException) { }
            finally { editor.Dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
        });
        Dispatcher.Run();
        return 0;
    }

    // Только для -Peer. Используем настоящий TextPattern редактора через провайдер WPF.
    // Поле сообщает текст и выделение отдельно от проверок свойств самого TextBox.
    private static string PeerCommand(Controls.TextBox field, string command)
    {
        if (!field.IsKeyboardFocused || field.IsReadOnly ||
            UIElementAutomationPeer.CreatePeerForElement(field) is not TextBoxAutomationPeer peer ||
            !peer.HasKeyboardFocus() || peer.IsPassword() || !peer.IsEnabled()) return "unknown";
        if (command == "peer-id")
        {
            var method = typeof(AutomationPeer).GetMethod("GetRuntimeId",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;
            return JsonSerializer.Serialize((int[])method.Invoke(peer, null)!);
        }
        if (peer.GetPattern(PatternInterface.Text) is not ITextProvider pattern) return "no-pattern";
        var document = pattern.DocumentRange;
        var text = document.GetText(-1);
        if (command.Split(' ') is ["peer-select", var from, var to])
        {
            var start = int.Parse(from);
            var end = int.Parse(to);
            var selection = document.Clone();
            selection.MoveEndpointByRange(TextPatternRangeEndpoint.End, document, TextPatternRangeEndpoint.Start);
            if (start < 0 || start > end || end > text.Length ||
                selection.MoveEndpointByUnit(TextPatternRangeEndpoint.End, TextUnit.Character, end) != end ||
                selection.MoveEndpointByUnit(TextPatternRangeEndpoint.Start, TextUnit.Character, start) != start ||
                selection.GetText(-1) != text[start..end]) return "bad-selection";
            selection.Select();
        }
        if (pattern.GetSelection() is not [var range]) return "no-selection";
        int Offset(TextPatternRangeEndpoint side)
        {
            var prefix = document.Clone();
            prefix.MoveEndpointByRange(TextPatternRangeEndpoint.End, range, side);
            return prefix.GetText(-1).Length;
        }
        return JsonSerializer.Serialize(new Egoist.Voice.Services.LiveEditState(text,
            Offset(TextPatternRangeEndpoint.Start), Offset(TextPatternRangeEndpoint.End)));
    }
}
