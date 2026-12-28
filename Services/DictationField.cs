using System.Diagnostics;

namespace Egoist.Voice.Services;

internal enum FieldAccess { Unknown, Sensitive, ReadOnly, Writable }
internal enum FieldProbeStage { Confirmation, Initial, Return, Click }

// Зависший провайдер не должен занять все рабочие потоки. После тайм-аута
// слот остаётся за вызовом до его фактического завершения.
internal sealed class FieldProbeLimiter
{
    internal static readonly TimeSpan NormalBudget = TimeSpan.FromMilliseconds(160);
    // Один уже начатый поиск под указателем вместо параллельных попыток
    // на перестраивающемся дереве. Подтверждение перед записью не удлиняем.
    internal static readonly TimeSpan ClickBudget = TimeSpan.FromMilliseconds(320);
    private static readonly TimeSpan ColdStartBudget = TimeSpan.FromSeconds(1);
    private readonly Dictionary<uint, int> _inFlight = [];

    internal async Task<DictationField> RunAsync(uint process, Func<DictationField> inspect, CancellationToken token,
        FieldProbeStage stage = FieldProbeStage.Confirmation, Func<DictationField, bool, ValueTask<bool>>? confirmInitial = null,
        FieldFocusWatch? recording = null)
    {
        token.ThrowIfCancellationRequested();
        var started = Stopwatch.GetTimestamp();
        var initial = stage == FieldProbeStage.Initial;
        lock (_inFlight)
        {
            // Необязательная проверка возврата не должна занять последний
            // слот, даже если предыдущий вызов UIA пережил свой тайм-аут.
            if (stage == FieldProbeStage.Return && _inFlight.Count != 0) return default;
            var count = _inFlight.GetValueOrDefault(process);
            if (process == 0 || count >= 2 || _inFlight.Values.Sum() >= 4)
            {
                AppLog.Write($"Field probe unavailable: stage={stage}, reason=capacity");
                return default;
            }
            _inFlight[process] = count + 1;
        }

        void ReleaseSlot()
        {
            lock (_inFlight)
                if (--_inFlight[process] == 0) _inFlight.Remove(process);
        }

        DictationField Query()
        {
            try
            {
                // Дополнительное время даём ответу уже запущенного провайдера. Нельзя
                // заново искать поле через секунду, когда в том же окне мог смениться чат.
                if (token.IsCancellationRequested || Stopwatch.GetElapsedTime(started) > NormalBudget)
                    return default;
                var field = inspect();
                if (!initial) return field;
                field = field with { ObservedAt = Stopwatch.GetTimestamp() };
                recording?.NoteSample(field);
                return field;
            }
            catch (Exception error)
            {
                // Сообщение исключения COM может содержать текст редактора.
                var cause = error switch
                {
                    System.Windows.Automation.ElementNotAvailableException => "stale",
                    System.Runtime.InteropServices.COMException => "com",
                    UnauthorizedAccessException => "denied",
                    InvalidOperationException => "invalid-state",
                    _ => "other"
                };
                AppLog.Write($"Field probe unavailable: stage={stage}, reason=provider, cause={cause}");
                return default;
            }
            finally
            {
                ReleaseSlot();
            }
        }

        // Синхронный UIA-вызов может зависнуть, а очередь пула под нагрузкой
        // израсходовать бюджет ещё до первого обращения к провайдеру.
        // Отдельный фоновый поток занимает уже зарезервированный слот.
        Task<DictationField> query;
        try
        {
            query = Task.Factory.StartNew(Query, CancellationToken.None, TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
        }
        catch (TaskSchedulerException)
        {
            ReleaseSlot();
            AppLog.Write($"Field probe unavailable: stage={stage}, reason=scheduler");
            return default;
        }
        var watch = initial && confirmInitial is not null;
        try
        {
            var budget = watch ? ColdStartBudget : stage == FieldProbeStage.Click ? ClickBudget : NormalBudget;
            var field = await query.WaitAsync(budget, token).ConfigureAwait(watch);
            if (initial && field.Access is FieldAccess.Writable or FieldAccess.ReadOnly)
            {
                var delayed = Stopwatch.GetElapsedTime(started, field.ObservedAt) > NormalBudget;
                if (confirmInitial is null ? delayed : !await confirmInitial(field, delayed))
                {
                    AppLog.Write("Field probe unavailable: stage=Initial, reason=focus-unconfirmed");
                    return default;
                }
            }
            return field;
        }
        catch (TimeoutException)
        {
            AppLog.Write($"Field probe unavailable: stage={stage}, reason=timeout");
            return DictationField.TimedOut;
        }
    }
}

// Только метаданные. HWND различает нативные поля, RuntimeId — поля внутри одного окна WPF/Chromium.
internal readonly record struct DictationField(
    FieldAccess Access, nint Focus = 0, int[]? RuntimeId = null, bool SingleLine = false,
    bool NativeMultiline = false, bool DigitsOnly = false)
{
    internal long ObservedAt { get; init; }
    internal uint? FocusSampleTick { get; init; }
    internal bool ClickConfirmed { get; init; }
    internal nint Monitor { get; init; }
    internal System.Windows.Rect HighlightBounds { get; init; }
    internal uint ProviderProcess { get; init; }
    internal object? AccessibleEditor { get; init; }
    internal bool ProbeTimedOut { get; private init; }
    internal static DictationField TimedOut => new(FieldAccess.Unknown) { ProbeTimedOut = true };
    internal int ControlTypeId { get; init; }
    internal bool ProcessFromWindow { get; init; }
    // Отличаем неответивший EDIT от заполненного. Обе ситуации запрещают вставку.
    internal const int CapacityUnavailable = -1;
    internal int? RemainingCharacters { get; init; }

    internal bool Accepts(string prepared) =>
        prepared.Length > 0 && !(prepared.Length > RemainingCharacters) &&
        (!DigitsOnly || !prepared.AsSpan().ContainsAnyExceptInRange('0', '9'));

    internal bool IsSameField(DictationField other) =>
        ReferenceEquals(AccessibleEditor, other.AccessibleEditor) &&
        ProviderProcess == other.ProviderProcess && ProcessFromWindow == other.ProcessFromWindow &&
        ControlTypeId == other.ControlTypeId && Focus == other.Focus &&
        (Focus != 0 || RuntimeId is { Length: > 0 }) &&
        RuntimeId.AsSpan().SequenceEqual(other.RuntimeId);

    // Во время перерисовки Chromium UIA на несколько кадров показывает
    // оболочку вместо редактора. Это повод дождаться его, но не цель вставки.
    internal bool IsTransientContainerFor(DictationField origin) =>
        Access == FieldAccess.ReadOnly && origin.Access == FieldAccess.Writable &&
        (ControlTypeId == System.Windows.Automation.ControlType.Group.Id ||
         ControlTypeId == System.Windows.Automation.ControlType.Document.Id) &&
        (origin.ControlTypeId == System.Windows.Automation.ControlType.Edit.Id ||
         origin.ControlTypeId == System.Windows.Automation.ControlType.Document.Id) &&
        origin.RuntimeId is { Length: > 0 } && origin.FocusSampleTick.HasValue && origin.ObservedAt > 0 &&
        origin.ProviderProcess != 0 && ProviderProcess == origin.ProviderProcess &&
        origin.Focus != 0 && Focus == origin.Focus && !origin.IsSameField(this);

    internal string PrepareText(string text)
    {
        if (DigitsOnly)
        {
            // Распознаватель может закончить предложение точкой. Не склеиваем группы
            // цифр и не отбрасываем знак, единицы измерения или дробную часть.
            var value = text.AsSpan().Trim(' ');
            if (value.EndsWith(".")) value = value[..^1];
            return value.Length == text.Length ? text : value.ToString();
        }
        const string breaks = "\r\n\v\f\u0085\u2028\u2029";
        if (NativeMultiline) return text.ReplaceLineEndings("\r\n");
        if (!SingleLine || text.AsSpan().IndexOfAny(breaks.AsSpan()) < 0) return text;

        // Каждый добавленный пробел заменяет хотя бы один перенос.
        Span<char> result = text.Length <= 512 ? stackalloc char[text.Length] : new char[text.Length];
        var length = 0;
        var pendingSpace = false;
        foreach (var ch in text)
        {
            if (breaks.Contains(ch))
            {
                while (length > 0 && result[length - 1] is ' ' or '\t') length--;
                pendingSpace = length > 0;
                continue;
            }
            if (pendingSpace)
            {
                if (ch is ' ' or '\t') continue;
                if (result[length - 1] is not ('«' or '(' or '[' or '{') &&
                    ch is not (',' or '.' or ';' or ':' or '!' or '?' or ')' or ']' or '}' or '»'))
                    result[length++] = ' ';
                pendingSpace = false;
            }
            result[length++] = ch;
        }
        return new string(result[..length]);
    }
}
