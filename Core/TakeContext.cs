using Egoist.Voice.Services;

namespace Egoist.Voice.Core;

/// <summary>Стадии одной записи (take) от нажатия до конца обработки.</summary>
internal enum TakePhase
{
    /// <summary>Нажатие принято, захват ещё открывается.</summary>
    Starting,

    /// <summary>Захват идёт, можно говорить.</summary>
    Recording,

    /// <summary>Кнопка отпущена, дописывается хвост (StopAsync ещё не вернулся).</summary>
    Finishing,

    /// <summary>Звук получен: распознавание, оформление, ожидание очереди доставки.</summary>
    Recognizing,

    /// <summary>Запись завершена или отменена, ресурсы освобождены.</summary>
    Done
}

/// <summary>
/// Всё, что принадлежит одной записи: токен отмены, окно-цель вставки, время нажатия, трейс.
/// Раньше это были общие поля окна, поэтому новое нажатие во время распознавания предыдущей фразы
/// освобождало чужой токен и перезаписывало чужое окно-цель. Теперь у каждой записи свой набор.
/// </summary>
internal sealed class TakeContext
{
    private readonly CancellationTokenSource _cancellation;
    private CancellationTokenSource? _initialProbe;
    private int _disposed;

    internal TakeContext(long id, long pressTimestamp, nint targetWindow, CancellationToken lifetime)
    {
        Id = id;
        PressTimestamp = pressTimestamp;
        TargetWindow = targetWindow;
        _cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        // Токен кешируется: после Dispose источника обращение к .Token бросает исключение.
        Token = _cancellation.Token;
    }

    internal long Id { get; }

    /// <summary>Stopwatch.GetTimestamp момента нажатия (нужен захвату для pre-roll).</summary>
    internal long PressTimestamp { get; }

    /// <summary>Окно, в которое попадёт текст этой записи; фиксируется один раз при нажатии.</summary>
    internal nint TargetWindow { get; }

    internal DateTime StartedUtc { get; set; }

    /// <summary>Момент отпускания; 0, пока кнопка не отпущена.</summary>
    internal long ReleaseTimestamp { get; set; }
    // Mouse Up известен хуку раньше, чем WPF подтвердит конец удержания.
    internal long RoutingCutoff => ReleaseTimestamp != 0 ? ReleaseTimestamp : QueueFocus?.PhysicalRelease ?? 0;

    internal DictationTrace Trace { get; set; } = new();

    internal TakePhase Phase { get; set; } = TakePhase.Starting;

    internal Task? StartTask { get; set; }

    internal Task? StopTask { get; set; }

    internal Task<DictationField>? InitialFieldCheck { get; set; }
    internal InlineDictation? Inline { get; set; }
    internal LiveSpeechTail? LiveTail { get; set; }
    internal LiveTranslation? Translation { get; set; }
    internal ClickedField? Clicked { get; set; }
    internal FieldFocusWatch? ClickWatch { get; set; }
    internal volatile int ClickInputVersion;
    internal DictationTrail Trail { get; private set; } = new();
    internal ClickedField? Address => Clicked ??
        (InitialFieldCheck is { IsCompletedSuccessfully: true, Result.Access: FieldAccess.Writable } initial
            ? new ClickedField(TargetWindow, initial.Result, null) : null);
    internal bool PrivateOrigin { get; set; }
    internal bool WaitingForClick { get; set; }
    internal int OpenRetries;
    internal long LastOpen;
    // EVENT_OBJECT_FOCUS бывает и при перерисовке того же редактора.
    // Реальную цель проверяют по HWND и RuntimeId перед каждым изменением.
    // Ручное действие может разрешить только новый явно выбранный адрес.
    internal bool CurrentClickVersion => ClickWatch is { Available: true } &&
        InputWatch?.ActionVersion == ClickInputVersion;
    // GetLastInputInfo иногда опережает событие собственного Unicode-ввода.
    // Исключение только для уже открытого UIA-сеанса с подтверждённым текстом.
    // Повторное открытие, буфер и первая правка требуют строгой версии.
    internal bool CanContinueClick => CurrentClickVersion ||
        ClickWatch is { Available: true } && ClickInputVersion == 0 &&
        Clicked is { Native: null, Field.RuntimeId.Length: > 0 } &&
        Inline is { VisibleText.Length: > 0 } &&
        InputWatch is { FirstAction: FieldInputAction.UnmatchedInput, ActionVersion: 1 };
    internal Task Routing { get; set; } = Task.CompletedTask;
    internal bool RouteFailed { get; set; }
    internal HotkeyModifiers HeldModifiers { get; set; }
    internal FieldFocusWatch? RecordingFocus { get; set; }
    // Владелец этой подписки — поток мыши. После отпускания финальный флаг остаётся доступен.
    internal FieldFocusWatch? QueueFocus { get; set; }
    internal FieldFocusWatch? InputWatch => QueueFocus ?? RecordingFocus;

    // У нативного EDIT идентификатор окна не меняется при клике в другую
    // позицию. Запрещаем вставку после нового ввода и для него, и для UIA.
    internal bool OriginUninterrupted => QueueFocus?.InterveningInput != true &&
        RecordingFocus is not { Changed: true } and not { InterveningInput: true };

    internal bool HasVerifiedOrigin =>
        InitialFieldCheck is { IsCompletedSuccessfully: true } check &&
        check.Result.Access is FieldAccess.Writable or FieldAccess.ReadOnly &&
        (ReleaseTimestamp == 0 || check.Result.ObservedAt <= ReleaseTimestamp) &&
        QueueFocus?.RejectsOrigin(check.Result) != true &&
        (check.Result.RuntimeId is not { Length: > 0 } || RecordingFocus is not { Available: false });

    internal CancellationToken InitialProbeToken =>
        (_initialProbe ??= CancellationTokenSource.CreateLinkedTokenSource(Token)).Token;

    internal void Release(long timestamp)
    {
        if (ReleaseTimestamp != 0) return;
        ReleaseTimestamp = timestamp;
        RecordingFocus?.NoteRelease(timestamp);
        // Остановить отложенный запрос, не отменяя распознавание самой фразы.
        if (InitialFieldCheck is not { IsCompleted: false }) return;
        // Mouse Up (Send) может опередить подтверждение уже снятого поля
        // (Background). Новый запрос после отпускания никогда не запускаем.
        if (RecordingFocus?.SampleReadyBy(timestamp) == true) return;
        InitialFieldCheck = Task.FromResult(default(DictationField));
        _initialProbe?.Cancel();
        AppLog.Write("Field probe unavailable: stage=Initial, reason=released");
    }

    /// <summary>Место этой записи в очереди доставки; задаётся при отпускании.</summary>
    internal TakeTurn? Turn { get; set; }

    /// <summary>Запись учтена в счётчике распознаваний окна (чтобы снять его ровно один раз).</summary>
    internal bool CountedAsProcessing { get; set; }

    /// <summary>
    /// Устройство захвата освобождено этой записью: StopAsync вернулся либо запись закрыта без него.
    /// Следующая запись не ставит Start в очередь раньше: иначе Start(B) оказался бы в очереди
    /// перед Stop(A), который появляется только после окончания старта A.
    /// </summary>
    internal TaskCompletionSource CaptureReleased { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Пользователю показали «Подключаю»: он ждёт и ещё не говорит.</summary>
    internal bool ConnectingShown { get; set; }

    /// <summary>Кнопка записи сейчас удерживается: старт идёт или запись идёт, отпускания не было.</summary>
    internal bool IsHeld => Phase is TakePhase.Starting or TakePhase.Recording && ReleaseTimestamp == 0;

    internal CancellationToken Token { get; }

    internal bool IsCancellationRequested => Token.IsCancellationRequested;

    internal void Cancel(bool preserve = false)
    {
        if (preserve && Inline is { } active) _ = active.PreserveAsync();
        try { _cancellation.Cancel(); }
        catch (ObjectDisposedException) { }
        // Не ждём драйвера микрофона: он может ещё долго завершать захват.
        if (Inline is { } inline) _ = inline.FinishAsync();
    }

    /// <summary>Нажатие короче порога «короткого тапа» (по метке отпускания).</summary>
    internal bool IsShortTapAt(long releaseTimestamp) =>
        releaseTimestamp != 0 &&
        PushToTalkTiming.ElapsedMs(PressTimestamp, releaseTimestamp) < PushToTalkTiming.ShortTapMs;

    internal void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        InputWatch?.FinishPointer();
        Translation?.Dispose();
        LiveTail?.Dispose();
        ClickWatch?.Dispose();
        Trail = new();
        Clicked = null;
        Inline = null;
        RecordingFocus?.Dispose();
        _initialProbe?.Dispose();
        _cancellation.Dispose();
    }
}

/// <summary>
/// Последовательная очередь доставки: запись получает «очередь» в порядке отпускания и вставляет
/// текст только после того, как завершились все более ранние записи — успешно, с ошибкой или отменой.
/// Распознавание при этом идёт параллельно.
/// </summary>
internal sealed class TakeSequencer
{
    private readonly object _gate = new();
    private Task _tail = Task.CompletedTask;

    internal TakeTurn Enter()
    {
        lock (_gate)
        {
            // Обрываем ссылку на уже завершённый хвост, чтобы Task.WhenAll не копил цепочку через весь аптайм.
            var previous = _tail.IsCompleted ? Task.CompletedTask : _tail;
            var turn = new TakeTurn(previous);
            _tail = turn.Completion;
            return turn;
        }
    }
}

internal sealed class TakeTurn
{
    private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _previous;

    internal TakeTurn(Task previous)
    {
        _previous = previous;
        // Очередь освобождается, только когда завершились и эта запись, и все более ранние: запись,
        // вышедшая без доставки (нет речи, ошибка), не должна пускать следующих вперёд предыдущих.
        Completion = Task.WhenAll(previous, _done.Task);
    }

    internal Task Completion { get; }

    /// <summary>Ждёт завершения всех более ранних записей. Отмена своей записи прерывает ожидание.</summary>
    internal Task WaitForTurnAsync(CancellationToken cancellationToken) => _previous.WaitAsync(cancellationToken);

    /// <summary>Освобождает очередь следующим записям. Безопасно вызывать повторно.</summary>
    internal void Complete() => _done.TrySetResult();
}

/// <summary>Когда показывать «Подключаю»: только если открытие захвата затянулось.</summary>
internal static class ConnectingIndicatorPolicy
{
    internal static readonly TimeSpan Threshold = TimeSpan.FromMilliseconds(150);

    internal static bool ShouldShow(TimeSpan startElapsed, bool startStillPending) =>
        startStillPending && startElapsed >= Threshold;
}
