using System.Runtime.InteropServices;

namespace Egoist.Voice.Services;

internal static class IdleWorkingSet
{
    // В простое (через 15 с без записи и при скрытом окне настроек) мягко возвращаем ОС холодные
    // страницы весов ONNX и WPF (flags=0, без жёсткого лимита), снижая Working Set до ~155–175 МБ.
    // При старте следующей диктовки Windows мгновенно отдаёт страницы обратно без перепрогрева модели.
    private const long ReclaimThresholdBytes = 240_000_000;
    private const int ResidentTargetBytes = 155_000_000;
    private const uint HardMaximumEnabled = 0x4;

    internal static bool TryReduce()
    {
        var before = Environment.WorkingSet;
        if (before < ReclaimThresholdBytes)
            return false;

        // Лёгкая неблокирующая сборка мусора перед триммингом освобождает временные буферы Gen2.
        GC.Collect(2, GCCollectionMode.Optimized, blocking: false);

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
