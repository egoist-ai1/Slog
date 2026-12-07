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
            if (await CheckPasswordFieldAsync(take.TargetWindow, token))
                return new(DictationDeliveryStatus.SuppressedForSensitiveTarget);
            if (_interactionHooks.CaptureForegroundTarget() != take.TargetWindow)
                return await _delivery.CopyWithoutInsertionAsync(text, take.TargetWindow, token);
        }
        return await _delivery.DeliverAsync(text, take.TargetWindow, token);
    }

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
