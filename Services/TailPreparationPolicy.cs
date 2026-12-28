using System.Diagnostics;

namespace Egoist.Voice.Services;

// Always и Never нужны для сравнения на стенде. Приложение работает в Adaptive.
internal enum TailPreparationMode { Adaptive, Always, Never }

internal enum TailPreparationDecision
{
    NotReady, Disabled, NoPause, NoMeasurement, HighLoad, Busy, UnstableInput,
    QuietGain, Prepared, Cancelled, Failed
}

/// <summary>Решение принимается до захвата движка. На уже начатый проход оно не влияет.</summary>
internal sealed class TailPreparationPolicy
{
    private readonly object _sync = new();
    private long _lastSample;
    private bool _conserve;

    internal static double? Sample(RecognitionDiagnostics.Snapshot start, RecognitionDiagnostics.Snapshot end)
    {
        // Короткий интервал чувствителен к дискретности GetSystemTimes,
        // длинный — к паузе планировщика или остановке устройства.
        if (start.Timestamp <= 0 || end.Timestamp <= start.Timestamp ||
            Stopwatch.GetElapsedTime(start.Timestamp, end.Timestamp).TotalMilliseconds is < 80 or > 900)
            return null;
        return RecognitionDiagnostics.SystemBusyPercent(start, end);
    }

    // В экономном режиме пропускаем первую паузу. Если пришло продолжение
    // и уже записан весь защитный интервал модели, расчёт можно совместить
    // с оставшейся частью ожидания. Никакого дополнительного таймера нет.
    internal bool Defer(double busyPercent, long release, long timestamp)
    {
        lock (_sync)
        {
            // Повторное нажатие может опередить продолжение предыдущей задачи.
            if (timestamp <= _lastSample || timestamp <= release) return true;
            if (Stopwatch.GetElapsedTime(_lastSample, timestamp) > TimeSpan.FromSeconds(3))
                _conserve = false;
            _lastSample = timestamp;
            if (busyPercent >= 80) _conserve = true;
            else if (busyPercent <= 65) _conserve = false;
            return _conserve && Stopwatch.GetElapsedTime(release, timestamp).TotalMilliseconds < 310;
        }
    }
}
