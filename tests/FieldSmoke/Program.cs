using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using Egoist.Voice.Services;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (AppContext.BaseDirectory != @"C:\DevLabIn\" || !Directory.Exists(@"C:\DevLabOut") ||
            System.Diagnostics.Process.GetCurrentProcess().SessionId != 0 ||
            !File.Exists(@"C:\DevLabIn\_devlab_guest_runner.ps1") ||
            !File.Exists(@"C:\DevLabIn\origin.txt") ||
            File.ReadAllText(@"C:\DevLabIn\origin.txt").Trim() is not { Length: > 0 } origin ||
            string.Equals(origin, Environment.MachineName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Sandbox only");
        if (args.Length > 0) CheckDesktop();
        if (args is ["--desktop"]) return RunDesktop();
        if (args is ["--editor", var pipe]) return FieldChecks.RunEditor(pipe);
        var station = OpenWindowStation("WinSta0", false, 0x37f);
        if (station == 0 || !SetProcessWindowStation(station))
            throw new System.ComponentModel.Win32Exception();
        var prior = OpenInputDesktop(0, false, 0x0100);
        var desktop = CreateDesktop("SlogTest", null, 0, 0, 0x1ff, 0);
        if (desktop == 0) throw new System.ComponentModel.Win32Exception();
        Console.WriteLine($"desktop created={desktop}");
        try
        {
            if (!SwitchDesktop(desktop))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "SwitchDesktop");
            return StartChild();
        }
        finally
        {
            if (prior != 0) { SwitchDesktop(prior); CloseDesktop(prior); }
            CloseDesktop(desktop);
        }
    }

    private static int StartChild()
    {
        var startup = new StartupInfo
        {
            Size = Marshal.SizeOf<StartupInfo>(),
            Desktop = @"WinSta0\SlogTest",
            Flags = 0x100,
            Input = GetStdHandle(-10),
            Output = GetStdHandle(-11),
            Error = GetStdHandle(-12)
        };
        var path = Environment.ProcessPath!;
        if (!CreateProcess(path, new System.Text.StringBuilder($"\"{path}\" --desktop"), 0, 0, true, 0, 0,
            AppContext.BaseDirectory, ref startup, out var child))
            throw new System.ComponentModel.Win32Exception();
        try
        {
            if (WaitForSingleObject(child.Process, 145000) != 0)
            {
                using var test = System.Diagnostics.Process.GetProcessById(child.Id);
                if (!test.HasExited) test.Kill(entireProcessTree: true);
                test.WaitForExit(5000);
                return 2;
            }
            return GetExitCodeProcess(child.Process, out int code) ? code : 2;
        }
        finally { CloseHandle(child.Process); CloseHandle(child.Thread); }
    }

    // Child processes without an explicit desktop can end up on WinSta0\Default in session zero.
    internal static System.Diagnostics.Process Launch(string executable, params string[] args)
    {
        CheckDesktop();
        var startup = new StartupInfo
        {
            Size = Marshal.SizeOf<StartupInfo>(),
            Desktop = @"WinSta0\SlogTest"
        };
        var line = new System.Text.StringBuilder($"\"{executable}\"");
        foreach (var arg in args)
        {
            if (arg.Contains('"') || arg.EndsWith('\\')) throw new ArgumentException();
            line.Append($" \"{arg}\"");
        }
        if (!CreateProcess(executable, line, 0, 0, false, 0x08000000, 0,
            AppContext.BaseDirectory, ref startup, out var child))
            throw new System.ComponentModel.Win32Exception();
        try
        {
            var process = System.Diagnostics.Process.GetProcessById(child.Id);
            _ = process.Handle;
            return process;
        }
        finally { CloseHandle(child.Process); CloseHandle(child.Thread); }
    }

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(nint value);

    private static int RunDesktop()
    {
        var dispatcher = Dispatcher.CurrentDispatcher;
        int result = 1;
        dispatcher.InvokeAsync(async () =>
        {
            try
            {
                result = await RunAsync();
            }
            catch (Exception ex)
            {
                Console.WriteLine(ex);
            }
            finally
            {
                dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
            }
        });
        Dispatcher.Run();
        return result;
    }

    private static async Task<int> RunAsync()
    {
        Console.WriteLine($"session={System.Diagnostics.Process.GetCurrentProcess().SessionId} input={NativeMethods.LastInputTick()}");
        using var mouse = new MousePushToTalkService(MouseSideButton.Mouse4);
        return await new FieldChecks(mouse).RunAsync();
    }

    internal static void SendMouse(uint flags, uint data)
    {
        CheckDesktop();
        var input = new TextInsertionService.Input { Union = new() { Mouse = new() { Flags = flags, MouseData = data, X = flags == 1 ? 20 : 0 } } };
        if (SendInput(1, [input], Marshal.SizeOf<TextInsertionService.Input>()) != 1)
            throw new InvalidOperationException($"SendInput failed {Marshal.GetLastWin32Error()}");
    }

    internal static void CheckDesktop()
    {
        static string Name(nint obj)
        {
            var output = new System.Text.StringBuilder(128);
            if (!GetUserObjectInformation(obj, 2, output, 2 * output.Capacity, out _))
                throw new System.ComponentModel.Win32Exception();
            return output.ToString();
        }
        if (Name(GetProcessWindowStation()) != "WinSta0" ||
            Name(GetThreadDesktop(GetCurrentThreadId())) != "SlogTest")
            throw new InvalidOperationException("Isolated input desktop required");
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetUserObjectInformation(nint obj, int index, System.Text.StringBuilder buffer, int length, out int needed);
    [DllImport("user32.dll")]
    private static extern nint GetProcessWindowStation();
    [DllImport("user32.dll")]
    private static extern nint GetThreadDesktop(uint thread);
    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern nint OpenWindowStation(string name, bool inherit, uint access);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetProcessWindowStation(nint station);
    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern nint CreateDesktop(string name, string? device, nint mode, uint flags, uint access, nint security);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        internal int Size;
        internal string? Reserved, Desktop, Title;
        internal int X, Y, Width, Height, Columns, Rows, Fill, Flags;
        internal ushort Show, ReservedSize;
        internal nint ReservedData, Input, Output, Error;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo
    {
        internal nint Process, Thread;
        internal int Id, ThreadId;
    }

    [DllImport("kernel32.dll")]
    private static extern nint GetStdHandle(int handle);
    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(nint handle, uint ms);
    [DllImport("kernel32.dll")]
    private static extern bool GetExitCodeProcess(nint handle, out int code);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcess(string application, System.Text.StringBuilder command, nint processSecurity,
        nint threadSecurity, bool inherit, uint flags, nint environment, string directory,
        ref StartupInfo startup, out ProcessInfo process);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SwitchDesktop(nint desktop);
    [DllImport("user32.dll")]
    private static extern nint OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll")]
    private static extern bool CloseDesktop(nint desktop);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, TextInsertionService.Input[] inputs, int size);
}
