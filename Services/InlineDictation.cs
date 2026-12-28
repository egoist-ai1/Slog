using System.Diagnostics;

namespace Egoist.Voice.Services;

// Один исполнитель на запись. COM-провайдер и редактор никогда не вызываются
// из WPF. Пока они заняты, ждёт только самая свежая подтверждённая гипотеза.
internal sealed class InlineDictation
{
    internal delegate LiveFieldProbe OpenField(nint window, DictationField field, Func<bool> unchanged,
        HotkeyModifiers modifiers, CancellationToken token);

    internal static LiveFieldProbe Open(nint window, DictationField field, Func<bool> unchanged,
        HotkeyModifiers modifiers, CancellationToken token)
    {
        if (token.IsCancellationRequested || !unchanged()) return default;
        if (NativeLiveEditTarget.IsPasswordField(window)) return new(null, IsSensitive: true);
        if (field.RuntimeId is { Length: > 0 })
            return AutomationLiveEditTarget.OpenForGesture(window, token, unchanged, expected: field, allowedModifiers: modifiers);
        return new(NativeLiveEditTarget.Find(window)?.Open(field, unchanged), IsSensitive: false);
    }

    private static readonly DictationDeliveryResult Refused = new(DictationDeliveryStatus.UnverifiedTarget);
    private static readonly DictationDeliveryResult Sensitive = new(DictationDeliveryStatus.SuppressedForSensitiveTarget);
    private readonly object _gate = new();
    private readonly Func<bool> _sameField;
    private readonly Task<DictationDeliveryResult?> _worker;
    private Task<DictationDeliveryResult?>? _completion;
    private volatile DictationDeliveryResult? _rejection;
    private string? _pending;
    private int _discarded;
    private bool _stopped;
    private bool _finishing;
    private volatile bool _restoreRequested;
    private volatile LiveFieldIdentity? _identity;
    private volatile bool _preserve;
    private readonly Func<bool>? _released;
    private volatile LiveEditSession? _session;
    private volatile string? _visibleText;
    internal string? VisibleText => _visibleText;
    internal bool HasEdited => _session?.HasEdited == true;
    internal bool SensitiveRejected => _rejection == Sensitive || _identity?.Sensitive == true;
    internal bool Unconfirmed => _session?.AwaitingWriteConfirmation == true;
    internal DictationMark? Mark => _worker.IsCompleted ? _session?.Mark : null;
    private long _lastConfirmed;
    private readonly bool _requireDirect;
    internal bool SafeToRetarget { get; private set; }
    internal bool NoSession { get; private set; }

    internal InlineDictation(nint window, DictationField field, Func<bool> sameField, HotkeyModifiers modifiers,
        CancellationToken token, OpenField open, bool requireDirect = false, Func<bool>? released = null,
        DictationMark? mark = null, string? recoveryText = null)
    {
        _released = released;
        _requireDirect = requireDirect;
        _sameField = sameField;
        _worker = Task.Factory.StartNew(() => Run(window, field, modifiers, token, open, mark, recoveryText),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    internal Task Worker => _worker;

    internal void Post(string draft)
    {
        lock (_gate)
        {
            if (_stopped || _worker.IsCompleted || string.IsNullOrWhiteSpace(draft)) return;
            _pending = draft;
            Monitor.Pulse(_gate);
        }
    }

    internal void Reject(bool sensitive = false)
    {
        lock (_gate)
            if (!SensitiveRejected) _rejection = sensitive ? Sensitive : Refused;
    }

    internal void DiscardPendingDraft()
    {
        lock (_gate)
        {
            if (_finishing) return;
            _pending = null;
            _discarded++;
        }
    }

    internal void StopDrafts()
    {
        lock (_gate)
        {
            if (_stopped) return;
            _stopped = true;
            _pending = null;
        }
    }

    // null в ответе разрешает штатную доставку. После начала хотя бы одной
    // записи (даже неподтверждённой) такой ответ исключён.
    internal Task PreserveAsync()
    {
        _preserve = true;
        lock (_gate)
        {
            if (_completion is not null) return _completion;
            Reject();
            return FinishAsync();
        }
    }

    internal Task<DictationDeliveryResult?> FinishAsync(string? final = null)
    {
        lock (_gate)
        {
            if (_completion is not null) return _completion;
            _stopped = _finishing = true;
            _restoreRequested = final is null;
            _pending = final;
            Monitor.Pulse(_gate);
            return _completion = WaitForWorkerAsync();
        }
    }

    private async Task<DictationDeliveryResult?> WaitForWorkerAsync()
    {
        try
        {
            var started = Stopwatch.GetTimestamp();
            while (true)
            {
                // Продлеваем ожидание только после подтверждённой правки поля.
                // Даже при постоянном прогрессе ограничиваем время завершения.
                var progress = Math.Max(started, Interlocked.Read(ref _lastConfirmed));
                var remaining = Math.Min(750 - Stopwatch.GetElapsedTime(progress).TotalMilliseconds,
                    4500 - Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                if (remaining <= 0) break;
                try
                {
                    var result = await _worker.WaitAsync(TimeSpan.FromMilliseconds(Math.Ceiling(remaining)))
                        .ConfigureAwait(false);
                    return _rejection ?? result;
                }
                catch (TimeoutException) { }
            }
            // Запрещаем запоздавшую запись и откат после тайм-аута.
            Reject();
            return Refused;
        }
        finally
        {
            lock (_gate) _pending = null;
        }
    }

    private bool Unchanged() => _rejection is null && _sameField();

    private DictationDeliveryResult? Run(nint window, DictationField field, HotkeyModifiers modifiers,
        CancellationToken token, OpenField open, DictationMark? mark, string? recoveryText)
    {
        var recovery = recoveryText is not null;
        LiveEditSession? session = null;
        try
        {
            if (token.IsCancellationRequested || !Unchanged())
            {
                NoSession = true;
                return Refused;
            }
            var probe = open(window, field, Unchanged, modifiers, token);
            _identity = probe.Identity;
            if (probe.IsSensitive)
            {
                Reject(sensitive: true);
                return Sensitive;
            }
            session = probe.Session;
            if (session is null)
            {
                NoSession = true;
                return !_requireDirect && Unchanged() ? null : Refused;
            }
            if (mark is not null || recovery)
            {
                session = session.Rejoin(mark, recovery, token, recoveryText);
                if (session is null)
                {
                    NoSession = true;
                    return Refused;
                }
                _visibleText = session.VisibleText;
            }
            _session = session;
            session.CanRevise = () => !Volatile.Read(ref _stopped) && _released?.Invoke() != true && Unchanged();
            session.ConfirmedWrite = () =>
            {
                _visibleText = session.VisibleText;
                Interlocked.Exchange(ref _lastConfirmed, Stopwatch.GetTimestamp());
            };
            int shownWords = session.VisibleText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
            var recoverable = _requireDirect && field.RuntimeId is { Length: > 0 };
            var paused = false;
            bool Apply(string text, bool final)
            {
                // Не теряем сессию после одного сбоя. Новая гипотеза придёт
                // лишь после сверки адреса. На финале ждём в рамках лимита доставки.
                var started = Stopwatch.GetTimestamp();
                do
                {
                    if (token.IsCancellationRequested || _rejection is not null) return false;
                    if (Unchanged() && (!paused || session.ResumeVerified(token)))
                    {
                        if (paused) AppLog.Write("Inline field resumed");
                        paused = false;
                        if (final)
                        {
                            if (session.Complete(text, token, out var incompatible)) return true;
                            // Повторное чтение поля не устранит расхождение двух версий фразы.
                            if (incompatible) return false;
                        }
                        else if (session.Update(text, false, token)) return true;
                    }
                    if (!recoverable) return false;
                    if (!paused) AppLog.Write("Inline field paused");
                    paused = true;
                    if (!final) return true;
                } while (Stopwatch.GetElapsedTime(started).TotalMilliseconds < 520 &&
                    !token.WaitHandle.WaitOne(32));
                return false;
            }
            while (true)
            {
                string? text;
                bool final;
                int generation;
                lock (_gate)
                {
                    while (!_finishing && _pending is null) Monitor.Wait(_gate);
                    final = _finishing;
                    generation = _discarded;
                    text = _pending;
                    _pending = null;
                }
                if (_rejection is not null || token.IsCancellationRequested || string.IsNullOrWhiteSpace(text))
                    return Refused;
                if (final && !_requireDirect && session.CloseIfUnwritten()) return null;
                // Только многострочный Win32 Edit меняет диапазон без клавиатуры.
                // В UIA переносы и табуляция не должны вызвать отправку или смену фокуса.
                text = field.NativeMultiline && field.RuntimeId is not { Length: > 0 }
                    ? field.PrepareText(text)
                    : (field with { SingleLine = true, NativeMultiline = false }).PrepareText(text.Replace('\t', ' '));
                if (string.IsNullOrWhiteSpace(text)) return Refused;
                if (final)
                    return Apply(text, true) ? new(DictationDeliveryStatus.Inserted) : Refused;

                // TinyASR иногда отдаёт сразу несколько новых слов. Уже видимую
                // часть исправляем точечно, новые слова отдаём по очереди.
                // Не ставим таймеров между словами и не копим очередь старых версий.
                var started = Stopwatch.GetTimestamp();
                var words = 0;
                var interrupted = false;
                for (var i = 0; i < text.Length; i++)
                {
                    if (char.IsWhiteSpace(text[i]) || (i + 1 < text.Length && !char.IsWhiteSpace(text[i + 1]))) continue;
                    words++;
                    if (words <= shownWords || i + 1 == text.Length) continue;
                    lock (_gate)
                        interrupted = _stopped || generation != _discarded || _pending is not null;
                    if (interrupted) break;
                    // При медленном провайдере или возврате в поле догоняем
                    // последнюю гипотезу одной правкой.
                    if (Stopwatch.GetElapsedTime(started).TotalMilliseconds >= 80) continue;
                    if (!Apply(text[..(i + 1)], false)) return Refused;
                    if (paused) { interrupted = true; break; }
                    shownWords = words;
                }
                lock (_gate)
                    if (interrupted || _stopped || generation != _discarded || _pending is not null) continue;
                if (!Apply(text, false)) return Refused;
                if (paused) continue;
                shownWords = words;
            }
        }
        catch (Exception)
        {
            // Текст ошибок внешнего редактора может содержать черновик.
            return Refused;
        }
        finally
        {
            // Сбой редактора не равен отмене. Уже принятые слова оставляем на месте.
            if (!recovery && !_preserve && (_restoreRequested || token.IsCancellationRequested) &&
                session is { HasEdited: true, IsCommitted: false } && Unchanged())
            {
                try
                {
                    session.RollBack();
                }
                catch (Exception) { }
            }
            SafeToRetarget = session is not { HasEdited: true } || session.Restored;
        }
    }
}
