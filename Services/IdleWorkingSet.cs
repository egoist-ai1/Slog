using System.Runtime.InteropServices;

namespace Egoist.Voice.Services;

internal static class IdleWorkingSet
{
    // Слог 3.5.4 в простое держит ~430 МБ Working Set (веса ONNX + WPF).
    // Порог 340 МБ с мягким лимитом 220 МБ (flags=0) реально возвращает ОС ~150–200 МБ холодных страниц,
    // не выгружая модель и не мешая мгновенно забрать страницы обратно при диктовке.
    private const long ReclaimThresholdBytes = 340_000_000;
    private const int ResidentTargetBytes = 220_000_000;
    private const uint HardMaximumEnabled = 0x4;

    internal static bool TryReduce()
    {
        var before = Environment.WorkingSet;
        if (before < ReclaimThresholdBytes)
            return false;

        var process = GetCurrentProcess();
        if (!GetProcessWorkingSetSizeEx(process, out var minimum, out _, out var flags)
            || minimum > ResidentTargetBytes || (flags & HardMaximumEnabled) != 0)
            return false;

        // Мягкий предел позволяет Windows вернуть холодные страницы и снова дать память при записи.
        if (!SetProcessWorkingSetSizeEx(process, minimum, ResidentTargetBytes, 0))
        {
            AppLog.Write($"Idle working set adjustment failed: Win32 {Marshal.GetLastPInvokeError()}");
            return false;
        }

        AppLog.Write($"Idle working set adjusted: {before} -> {Environment.WorkingSet} bytes");
        return true;
    }

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessWorkingSetSizeEx(nint process, out nuint minimum, out nuint maximum, out uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessWorkingSetSizeEx(nint process, nuint minimum, nuint maximum, uint flags);
}
