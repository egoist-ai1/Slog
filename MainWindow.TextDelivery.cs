using System.Runtime.InteropServices;
using System.Windows.Automation;
using Egoist.Voice.Core;
using Egoist.Voice.Services;

namespace Egoist.Voice;

public partial class MainWindow
{
    // Ограничиваем число одновременных UIA-вызовов, но не блокируем все будущие диктовки,
    // если одно целевое окно зависло и ушло за бюджет.
    private static int _inFlightPasswordChecks;
    private const int MaxInFlightPasswordChecks = 4;
    private static readonly TimeSpan PasswordCheckBudget = TimeSpan.FromMilliseconds(160);

    private async Task<DictationDeliveryResult> DeliverTakeAsync(TakeContext take, string text, CancellationToken token)
    {
        if (take.InitialPasswordCheck is { } initialCheck)
        {
            if (await initialCheck.WaitAsync(token))
                return new(DictationDeliveryStatus.SuppressedForSensitiveTarget);
            if (_interactionHooks.CaptureForegroundTarget() != take.TargetWindow)
                return await _delivery.CopyWithoutInsertionAsync(text, take.TargetWindow, token);

            // Переиспользуем параллельную проверку пароля (выполненную во время инференса) ТОЛЬКО если:
            // 1) не прошло больше 300 мс, 2) пользователь не делал никакого ввода (Tab/клик) по GetLastInputInfo,
            // 3) дочерний hwndFocus (если доступен) не изменился. Это исключает обход в Chromium/Electron/WPF/UWP.
            var lastInputNow = TryGetLastInputTick(out var currentInputTick);
            var canReusePreflight = take.DeliveryPasswordCheck is not null
                && take.DeliveryCheckStartedTimestamp != 0
                && System.Diagnostics.Stopwatch.GetElapsedTime(take.DeliveryCheckStartedTimestamp) < TimeSpan.FromMilliseconds(300)
                && lastInputNow && currentInputTick == take.DeliveryCheckLastInputTick
                && GetFocusedChildWindow(take.TargetWindow) == take.DeliveryFocusWindow;
            var secondCheck = canReusePreflight
                ? await take.DeliveryPasswordCheck!.WaitAsync(token)
                : await CheckPasswordFieldAsync(take.TargetWindow, token);
            if (secondCheck)
                return new(DictationDeliveryStatus.SuppressedForSensitiveTarget);
            if (_interactionHooks.CaptureForegroundTarget() != take.TargetWindow)
                return await _delivery.CopyWithoutInsertionAsync(text, take.TargetWindow, token);
        }
        return await _delivery.DeliverAsync(text, take.TargetWindow, token);
    }

    internal static bool TryGetLastInputTick(out uint tick)
    {
        var info = new LastInputInfo { CbSize = (uint)Marshal.SizeOf<LastInputInfo>() };
        if (GetLastInputInfo(ref info))
        {
            tick = info.DwTime;
            return true;
        }
        tick = 0;
        return false;
    }

    internal static nint GetFocusedChildWindow(nint targetWindow)
    {
        if (targetWindow == 0) return 0;
        var threadId = GameForegroundPolicy.GetWindowThreadProcessId(targetWindow, out _);
        if (threadId == 0) return 0;
        var info = new GuiThreadInfo { CbSize = (uint)Marshal.SizeOf<GuiThreadInfo>() };
        return GetGUIThreadInfo(threadId, ref info) ? info.HwndFocus : 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint CbSize;
        public uint DwTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        public uint CbSize;
        public uint Flags;
        public nint HwndActive;
        public nint HwndFocus;
        public nint HwndCapture;
        public nint HwndMenuOwner;
        public nint HwndMoveSize;
        public nint HwndCaret;
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLastInputInfo(ref LastInputInfo plii);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetGUIThreadInfo(uint idThread, ref GuiThreadInfo lpgui);

    // UI Automation нужен только для проверки парольных полей. Текст и выделение не читаются.
    private static async Task<bool> CheckPasswordFieldAsync(nint targetWindow, CancellationToken token)
    {
        if (NativeLiveEditTarget.IsPasswordField(targetWindow)) return true;
        if (token.IsCancellationRequested || NativeMethods.GetForegroundWindow() != targetWindow) return false;
        if (Interlocked.Increment(ref _inFlightPasswordChecks) > MaxInFlightPasswordChecks)
        {
            Interlocked.Decrement(ref _inFlightPasswordChecks);
            return false;
        }

        var query = Task.Run(() =>
        {
            try
            {
                return !token.IsCancellationRequested && NativeMethods.GetForegroundWindow() == targetWindow &&
                    AutomationElement.FocusedElement?.GetCurrentPropertyValue(AutomationElement.IsPasswordProperty, true) is true &&
                    NativeMethods.GetForegroundWindow() == targetWindow;
            }
            catch (Exception) { return false; }
            finally { Interlocked.Decrement(ref _inFlightPasswordChecks); }
        });
        try { return await query.WaitAsync(PasswordCheckBudget, token); }
        catch (TimeoutException) { return false; }
    }
}
