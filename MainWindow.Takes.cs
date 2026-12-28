using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using Egoist.Voice.Core;
using Egoist.Voice.Services;

namespace Egoist.Voice;

/// <summary>
/// Жизненный цикл записей. Каждая запись (take) живёт в своём <see cref="TakeContext"/>: новое
/// нажатие разрешено, пока предыдущая фраза распознаётся; текст вставляется строго по порядку
/// отпускания, каждый — в своё окно-цель. Капсулой управляет самая новая активная запись, прежние
/// дорабатывают тихо.
/// </summary>
public partial class MainWindow
{
    private readonly List<TakeContext> _activeTakes = [];
    private readonly TakeSequencer _sequencer = new();
    private TakeContext? _latestTake;
    private long _takeCounter;
    private int _processingTakes;
    private bool _auxProcessing;
    private bool _isFinishingTail;
    private TakeContext? _modelAwaiter;

    /// <summary>Распознаётся хотя бы одна запись либо идёт служебная обработка (редактор текста).</summary>
    private bool _isProcessing
    {
        get => _auxProcessing || _processingTakes > 0;
        set => _auxProcessing = value;
    }

    internal nint CurrentTargetWindow => _latestTake?.TargetWindow ?? 0;
    internal int ActiveTakeCount => _activeTakes.Count;
    internal CapsuleVisualStateKind? CurrentVisualKind => _lastVisualStateKind;
    internal string? CurrentVisualLabel => _lastVisualLayout?.Label;
    internal double CapsuleWidth => CapsuleBody.Width;
    internal double CapsuleWidthTarget => _capsuleWidthTarget;

    private IEnumerable<Task?> PendingTakeTasks() =>
        _activeTakes.SelectMany(take => new[] { take.StartTask, take.StopTask });

    /// <summary>Капсулу показывает только самая новая активная запись.</summary>
    private bool OwnsCapsule(TakeContext take) =>
        !_disposed && _activeTakes.Count > 0 && ReferenceEquals(_activeTakes[^1], take);

    public async Task ToggleRecordingAsync()
    {
        if (_disposed || _isCancellingCapture || _isChangingCapture) return;
        if (_isRecording || _isStartingCapture) await EndRecordingAsync(Stopwatch.GetTimestamp());
        else if (CanStartRecording) await StartRecordingAsync(Stopwatch.GetTimestamp());
    }

    private Task StartRecordingAsync(long pressTimestamp, PressTarget? target = null)
    {
        StopLiveDictation();
        _recoveryClick = null;
        _unsent.StopAutomatic();
        var clicked = RememberClicks ? LatestClick() : null;
        // Окно-цель фиксируется один раз, до любых асинхронных операций с устройством.
        var take = new TakeContext(++_takeCounter, pressTimestamp,
            clicked?.Window ?? target?.Window ?? _interactionHooks.CaptureForegroundTarget(), _lifetimeCancellation.Token)
        {
            StartedUtc = DateTime.UtcNow,
            PrivateOrigin = clicked?.Field.Access == FieldAccess.Sensitive
        };
        if (VoiceRuntimeProfile.ModelName == "TinyASR" && _currentTextSettings.TranslateToEnglish)
            take.Translation = new(_offlineTranslation, take.Token);
        if (clicked is not null)
        {
            target?.QueueWatch?.HandOffToRecording();
            take.QueueFocus = target?.QueueWatch;
            take.Clicked = clicked;
            AttachClickWatch(take, clicked);
            take.InitialFieldCheck = Task.FromResult(clicked.Field);
        }
        else if (_interactionHooks.InspectField is { } inspect)
            take.InitialFieldCheck = InspectInitialFieldAsync(take, inspect, target);
        if (_activeTakes.Count != 0 && take.InputWatch is { } input)
            input.IncludePendingInputs(_activeTakes.Select(other => other.InputWatch).OfType<FieldFocusWatch>().ToArray());
        _activeTakes.Add(take);
        _latestTake = take;
        if (RememberClicks && _clickProbe is { } pending)
            take.Routing = FollowClickAsync(take, pending, take.Routing);
        if (target is { QueueWatch: null } && _keyboardShortcut is { } shortcut)
        {
            take.HeldModifiers = shortcut.Modifiers;
            take.RecordingFocus?.TrackHeldShortcut(shortcut.VirtualKey);
        }
        return take.StartTask = StartTakeAsync(take);
    }

    private async Task StartTakeAsync(TakeContext take)
    {
        AppLog.Write($"StartRecording requested capsuleVisible={IsVisible} kind={_lastVisualStateKind}");
        _recentRecordings.StopPlayback();
        _forceHideAfterCancellation = false;
        _hideTimer.Stop();
        _idleMemoryTimer.Stop();
        _idleWorkingSetTimer.Stop();
        _recordingStartedUtc = take.StartedUtc;
        _isRecording = true;
        _cancelKey?.TrackPointer(take.InputWatch, watchClicks: _mouseHotkey is null);
        _mouseHotkey?.TrackKeyboardTake(take.QueueFocus is null ? take.RecordingFocus : null);
        _interactionHooks.ArmCancel();
        var started = false;
        var shown = false;
        try
        {
            // Первый Show может надолго занять поток WPF. Запуск микрофона уже
            // должен стоять в очереди, пока создаётся и размещается капсула.
            var start = StartCaptureWhenReadyAsync();
            try
            {
                ShowStartingTake(take);
                shown = true;
            }
            finally
            {
                // Даже при ошибке показа дождаться результата фонового Start,
                // чтобы не оставить запись без владельца.
                await start;
            }
            // Пока WPF создавал окно, в очередь могло прийти отпускание Mouse 5.
            // Обрабатываем его до сигнала готовности для уже закончившегося тапа.
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Normal);
            take.Token.ThrowIfCancellationRequested();
            if (_disposed) return;
            take.Phase = TakePhase.Recording;
            AppLog.Write($"Audio capture started, target=0x{take.TargetWindow:X}");
            OnCaptureStarted(take);
        }
        catch (OperationCanceledException) when (!started || take.IsCancellationRequested)
        {
            if (ReferenceEquals(_latestTake, take)) _isRecording = false;
            var hide = shown && !take.IsCancellationRequested && OwnsCapsule(take);
            FinalizeTake(take);
            if (hide)
            {
                _pushToTalk.Reset();
                HideOrShowRemaining(take);
            }
        }
        catch (Exception exception)
        {
            if (started) TryDelete(await CancelCaptureAsync());
            // При отмене захвата пользователь уже мог начать следующую фразу.
            if (ReferenceEquals(_latestTake, take))
            {
                _isRecording = false;
                _pushToTalk.Reset();
            }
            AppLog.Write("StartRecording failed", exception);
            try
            {
                if (OwnsCapsule(take))
                {
                    if (shown) ShowError(GetMicrophoneError(exception));
                    else if (IsVisible) Hide();
                }
            }
            catch (Exception displayError) { AppLog.Write("Could not show capture error", displayError); }
            finally { FinalizeTake(take); }
        }

        async Task StartCaptureWhenReadyAsync()
        {
            // Первичный опрос устройств уже стоит первым в той же FIFO-очереди.
            // Его продолжение на WPF только обновляет интерфейс и может ждать Show.
            await WaitForEarlierCaptureAsync(take);
            await RunCaptureOperationAsync(() =>
            {
                if (CurrentAudioCaptureState.IsUserPaused) throw new OperationCanceledException(take.Token);
                _audioCapture.Start(take.PressTimestamp);
                // Обновление списка устройств после успешного Start тоже может дать ошибку.
                started = true;
            }, take.Token);
        }
    }

    private void ShowStartingTake(TakeContext take)
    {
        var previousMonitor = _capsuleMonitor;
        _capsuleMonitor = NativeLiveEditTarget.MonitorForField(take.TargetWindow);
        var movedWhileVisible = IsVisible && _capsuleMonitor != previousMonitor;
        SetArmingState();
        ShowCapsule();
        if (movedWhileVisible) ApplyMotionFrameRate();
        if (take.InitialFieldCheck is { } check) _ = FollowVerifiedFieldAsync(take, check);
        MeasureFirstFrame(take.PressTimestamp);
        _ = ShowConnectingIfSlowAsync(take, Stopwatch.GetTimestamp());
        if (_modelWarmupTask is not { IsCompleted: false } && !AreRecognitionModelsReady)
            BeginWarmUp(showProgress: false, announceModelDownloads: _announceModelDownloads);
    }

    /// <summary>
    /// Start новой записи ставится в очередь только после того, как прежние записи отдали устройство:
    /// у отпущенной записи Stop появляется в очереди лишь после окончания её старта.
    /// </summary>
    private async Task WaitForEarlierCaptureAsync(TakeContext take)
    {
        foreach (var earlier in _activeTakes.TakeWhile(other => !ReferenceEquals(other, take)).ToArray())
            await earlier.CaptureReleased.Task.WaitAsync(take.Token);
    }

    /// <summary>Сигнал «можно говорить»: анимация и звук строго после успешного старта захвата.</summary>
    private void OnCaptureStarted(TakeContext take)
    {
        if (!OwnsCapsule(take)) return;
        // Тап короче порога: без сигнала и анимации, капсулу скроет конвейер остановки.
        if (take.ReleaseTimestamp != 0 && take.IsShortTapAt(take.ReleaseTimestamp)) return;
        SetListeningState();
        PlayReadyToSpeakAnimation();
        RefreshCapsuleAnimationEligibility();
        if (_livePreview is not null && take.IsHeld && take.InitialFieldCheck is not null)
        {
            BeginLiveDictation(take);
        }
        // Спекулятивно снимаем буфер обмена во время речи, чтобы тяжёлые форматы (Bitmap)
        // не тормозили вставку текста после отпускания кнопки.
        if (take.Clicked is null && take.Translation is null)
            _ = _delivery.PrepareClipboardSnapshotAsync(take.Token);
        // Звук старта — только если пользователь ждал («Подключаю») и ещё не говорит. При быстром
        // старте он говорит сразу, и сигнал попал бы в начало записи.
        if (take.ConnectingShown) PlayFeedback(FeedbackSound.RecordingStarted);
    }

    private async Task ShowConnectingIfSlowAsync(TakeContext take, long startRequested)
    {
        try
        {
            // Task.Delay может сработать на несколько мс раньше по Stopwatch — доживаем до порога.
            while (Stopwatch.GetElapsedTime(startRequested) < ConnectingIndicatorPolicy.Threshold)
                await Task.Delay(ConnectingIndicatorPolicy.Threshold - Stopwatch.GetElapsedTime(startRequested)
                    + TimeSpan.FromMilliseconds(1), take.Token);
        }
        catch (OperationCanceledException) { return; }
        var stillPending = take.Phase == TakePhase.Starting && !_disposed && OwnsCapsule(take);
        if (ConnectingIndicatorPolicy.ShouldShow(Stopwatch.GetElapsedTime(startRequested), stillPending))
        {
            take.ConnectingShown = true;
            SetProcessingState("Подключаю", null);
        }
    }

    /// <summary>Пишет в лог время от нажатия до первого кадра капсулы; только число, без текста речи.</summary>
    private void MeasureFirstFrame(long pressTimestamp)
    {
        if (pressTimestamp == 0) return;
        EventHandler? handler = null;
        handler = (_, _) =>
        {
            CompositionTarget.Rendering -= handler;
            AppLog.Write($"Capsule first frame: {PushToTalkTiming.ElapsedMs(pressTimestamp, Stopwatch.GetTimestamp()):0}ms width={CapsuleBody.ActualWidth:0}/{_capsuleWidthTarget:0}");
        };
        CompositionTarget.Rendering += handler;
    }

    private Task EndRecordingAsync(long releaseTimestamp)
    {
        var take = _latestTake;
        if (take is null || (!_isRecording && !_isStartingCapture)) return Task.CompletedTask;
        take.Release(releaseTimestamp);
        if (ReferenceEquals(_liveTake, take) && take.Inline is { HasEdited: true } &&
            _transcription is RussianSpeechQualityService { SupportsLivePreview: true })
            take.LiveTail = _livePreview?.Detach();
        StopLiveDictation();
        return take.StopTask ??= FinishPendingRecordingAsync(take);
    }

    private async Task FinishPendingRecordingAsync(TakeContext take)
    {
        if (take.StartTask is { } starting) await starting;
        if (!_disposed && take.Phase == TakePhase.Recording && !take.IsCancellationRequested)
            await StopAndTranscribeAsync(take, take.ReleaseTimestamp);
        else
            await FinalizeCancelledTakeAsync(take);
    }

    private async Task StopAndTranscribeAsync(TakeContext take, long releaseTimestamp)
    {
        var heldMs = PushToTalkTiming.ElapsedMs(take.PressTimestamp, releaseTimestamp);
        var shortTap = take.IsShortTapAt(releaseTimestamp);
        AppLog.Write($"StopAndTranscribe requested, held={heldMs / 1000:0.00}s");
        take.Phase = TakePhase.Finishing;
        take.Trace = new DictationTrace(releaseTimestamp);
        take.Turn = _sequencer.Enter();
        take.CountedAsProcessing = true;
        _processingTakes++;
        if (ReferenceEquals(_latestTake, take)) _isRecording = false;
        // Пока хвост ещё пишется, капсула показывает сжимающуюся дугу; тап — без неё.
        if (OwnsCapsule(take) && !shortTap) BeginFinishingVisual();
        var cancellationToken = take.Token;
        var trace = take.Trace;
        var textSettings = _currentTextSettings;
        var processor = _postProcessor;
        trace.Mark(DictationStage.CaptureStarted);
        string? audioPath = null;
        AudioCaptureResult? completedCapture = null;
        var recordingStatus = RecentRecordingStatus.ProcessingFailed;
        var sensitiveTarget = false;
        Task<PreparedDecode?>? early = null;

        try
        {
            AudioCaptureResult capture;
            try
            {
                var stopping = RunCaptureOperationAsync(
                    () => _audioCapture.StopAsync(releaseTimestamp, cancellationToken), cancellationToken);
                if (!shortTap && take.LiveTail is null && _audioCapture is AudioCaptureService live &&
                    _transcription is RussianSpeechQualityService speech && speech.PrimaryAvailable)
                    early = speech.PrepareDuringTailAsync(live, releaseTimestamp, stopping, cancellationToken);
                capture = await stopping;
            }
            finally { take.CaptureReleased.TrySetResult(); }
            completedCapture = capture;
            take.Phase = TakePhase.Recognizing;
            trace.Mark(DictationStage.CaptureStopped);
            if (OwnsCapsule(take))
            {
                EndFinishingVisual();
                if (!shortTap) PlayFeedback(FeedbackSound.RecordingStopped);
            }
            audioPath = capture.Path;
            AppLog.Write(
                $"Audio capture stopped: samples={capture.Samples.Length}, " +
                $"duration={capture.Duration.TotalSeconds:0.00}s, speech={capture.DetectedSpeech.TotalSeconds:0.00}s, " +
                $"peak={capture.PeakDecibels:0.0}dBFS");
            trace.Mark(DictationStage.SpeechChecked);
            if (!capture.HasSpeech)
            {
                AppLog.Write($"No speech detected ({capture.RejectionMessage ?? "unspecified"}); delivery skipped");
                EndProcessing(take);
                if (OwnsCapsule(take))
                {
                    // Короткий тап без речи — не ошибка: капсула тихо уходит.
                    if (!shortTap && capture.RejectionMessage is { Length: > 0 } reason) ShowError(reason);
                    else HideOrShowRemaining(take);
                }
                return;
            }
            if (OwnsCapsule(take)) SetProcessingState("Распознаю", null);
            await EnsureRecognitionReadyAsync(take);
            var progress = new Progress<ModelProgress>(value =>
            {
                if (!cancellationToken.IsCancellationRequested && OwnsCapsule(take) &&
                    RecognitionProgressPolicy.ShouldRenderEngineProgress(value.Label))
                {
                    // Recognition already owns a continuous orbit state. Chunk
                    // counts and percentages are engine details; repainting the
                    // state for every long-form chunk also restarts its motion.
                    SetProcessingState(value.Label, value.Percentage);
                }
            });
            var streamed = take.LiveTail is null ? null :
                await take.LiveTail.CompleteAsync(capture.Samples, capture.SampleRate,
                    textSettings.FormatSpeechPunctuation, textSettings.ContextualTerms, cancellationToken);
            if (take.LiveTail is not null)
                AppLog.Write(streamed is null ? "Live decode fallback" : "Live decode continued");
            var result = streamed ?? (early is not null && _transcription is RussianSpeechQualityService russian
                ? await russian.TranscribeSamplesAsync(capture.Samples, capture.SampleRate, cancellationToken, await early)
                : _transcription is ISampleTranscriptionService sampleTranscription
                ? await sampleTranscription.TranscribeSamplesAsync(
                    capture.Samples, capture.SampleRate, cancellationToken)
                : audioPath is not null
                    ? await _transcription.TranscribeAsync(audioPath, progress, cancellationToken)
                    : throw new NotSupportedException("Движок не поддерживает распознавание из памяти."));
            trace.Mark(DictationStage.PrimaryDecoded);
            var entityProfile = EntityProfilePolicy.ResolveForWindow(
                take.TargetWindow,
                result.Text,
                false, out var allowStructure);
            var text = processor.ProcessBeforeCorrections(result.Text, entityProfile, allowStructure);
            trace.Mark(DictationStage.TextFormatted);
            AppLog.Write($"Transcription complete: characters={text.Length}, elapsed={result.Elapsed.TotalSeconds:0.00}s");

            if (string.IsNullOrWhiteSpace(text))
            {
                if (OwnsCapsule(take)) ShowError("Не услышал");
                return;
            }
            recordingStatus = RecentRecordingStatus.Recognized;

            // В TinyASR команды используют тот же OPUS-MT, что и живой перевод.
            // В других сборках проверяем current-user Engine Host. При ошибке
            // ничего не вставляем: оригинал нельзя выдавать за успешный перевод.
            var directive = textSettings.PreserveSpokenWords || take.Translation is not null ? null : TranslateCommandParser.TryParse(text);
            if (take.Translation is { } liveTranslation)
            {
                if (OwnsCapsule(take)) SetProcessingState("Перевожу", null);
                var translated = await liveTranslation.FinishAsync(text, take.Inline?.VisibleText);
                if (!translated.Succeeded)
                {
                    if (OwnsCapsule(take)) ShowError(translated.UserMessage);
                    return;
                }
                text = translated.Text!;
            }
            else if (directive is not null)
            {
                AppLog.Write($"Команда перевода: → {directive.TargetLanguage}, {directive.Payload.Length} симв.");
                if (OwnsCapsule(take)) SetProcessingState("Перевожу", null);
                var translation = await _translator.TranslateAsync(
                    directive.Payload,
                    directive.TargetLanguage,
                    label => Dispatcher.Invoke(() => { if (OwnsCapsule(take)) SetProcessingState(label, null); }),
                    cancellationToken);

                if (translation.Succeeded)
                {
                    text = translation.Text!;
                    AppLog.Write($"Перевод готов: {text.Length} симв.");
                }
                else
                {
                    AppLog.Write($"Перевод не вставлен: {translation.Failure}");
                    if (OwnsCapsule(take)) ShowError(translation.UserMessage);
                    return;
                }
            }

            var audioFormattingUnavailable = result.AudioFormatting == AudioFormattingStatus.Unavailable;
            string? formattingMessage = null;
            if (take.Translation is null && directive is null && textSettings.FormatWithQwen && !textSettings.PreserveSpokenWords)
            {
                if (OwnsCapsule(take)) SetProcessingState("Оформляю", null);
                var budget = double.IsFinite(textSettings.FormatBudgetSeconds)
                    ? Math.Clamp(textSettings.FormatBudgetSeconds, 0.5, 5) : 2;
                var formatted = await FormatTextWithHostAsync(text, textSettings.TextModelEndpoint,
                    textSettings.TextModelId, TimeSpan.FromSeconds(budget), allowWordCorrection: false, cancellationToken);
                text = formatted.Text;
                formattingMessage = formatted.Message;
                AppLog.Write($"Text formatting status={formatted.Status}; elapsedMs={formatted.Elapsed.TotalMilliseconds:0}; characters={text.Length}");
                trace.Mark(DictationStage.TextEnhanced);
            }
            cancellationToken.ThrowIfCancellationRequested();
            // Личные замены не передаются переводчику или текстовой модели.
            if (take.Translation is null && directive is null) text = processor.Corrections.Apply(text);
            // Доставка строго по порядку отпускания: ждём все более ранние записи.
            trace.Mark(DictationStage.DeliveryQueued);
            await take.Turn!.WaitForTurnAsync(cancellationToken);
            trace.Mark(DictationStage.DeliveryReady);
            var deliveryResult = await DeliverTakeAsync(take, text, cancellationToken);
            // Проверка поля могла закончиться до вызова FinishAsync с текстом.
            // В таком случае finally не должен отменять уже введённую диктовку.
            if (deliveryResult.Status is DictationDeliveryStatus.UnverifiedTarget or
                DictationDeliveryStatus.SuppressedForSensitiveTarget)
                take.Inline?.Reject(deliveryResult.Status == DictationDeliveryStatus.SuppressedForSensitiveTarget);
            trace.Mark(DictationStage.Delivered);
            AppLog.Write($"Dictation delivery: {deliveryResult.Status}");
            LastOperationSummary = $"От отпускания до результата: {trace.ElapsedFrom(releaseTimestamp).TotalSeconds:0.00} с" +
                (textSettings.PreserveSpokenWords ? " · дословно" :
                    formattingMessage is null ? " · быстрое оформление" : " · " + formattingMessage);
            if (audioFormattingUnavailable)
                LastOperationSummary += " · оформление временно недоступно";
            AppLog.Write($"Dictation timing: {trace.Format()}");
            var owns = OwnsCapsule(take);
            switch (deliveryResult.Status)
            {
                case DictationDeliveryStatus.Inserted:
                    if (owns) ShowSuccess(audioFormattingUnavailable ? "Вставлено без оформления" : "Вставлено");
                    break;
                case DictationDeliveryStatus.ClipboardFallback:
                    if (owns && !deliveryResult.MayHaveWritten && await RememberUnsentAsync(take, text))
                        ShowRecoveryHint(take);
                    else if (OwnsCapsule(take)) ShowClipboardFallback(deliveryResult.ManualCause);
                    break;
                case DictationDeliveryStatus.ClipboardFailed:
                    if (owns && await RememberUnsentAsync(take, text, deliveryResult.MayHaveWritten))
                        ShowRecoveryHint(take);
                    else if (OwnsCapsule(take)) ShowError("Буфер занят");
                    break;

                // Без этой ветки капсула оставалась в состоянии «Распознаю» навсегда: ни один из
                // показов не вызывался, а значит не вызывался и ScheduleHide. Пользователь при
                // этом вообще не узнавал, почему текст не появился.
                case DictationDeliveryStatus.SuppressedForSensitiveTarget:
                    sensitiveTarget = true;
                    if (owns) ShowError("Не вставляю в пароли");
                    break;
                case DictationDeliveryStatus.UnverifiedTarget:
                    sensitiveTarget = true;
                    if (owns && await RememberUnsentAsync(take, text, deliveryResult.MayHaveWritten))
                        ShowRecoveryHint(take);
                    else if (OwnsCapsule(take)) ShowError("Не удалось проверить поле");
                    break;

                default:
                    AppLog.Write($"Unhandled delivery status: {deliveryResult.Status}");
                    if (owns) ShowError("Ошибка");
                    break;
            }
        }
        catch (OperationCanceledException)
        {
            AppLog.Write("Recording operation cancelled");
            if (!_disposed && OwnsCapsule(take)) { EndFinishingVisual(); SetReadyState(); ScheduleHide(); }
        }
        catch (Exception exception)
        {
            // Ошибка одной записи не ломает следующую: очередь освобождается в finally.
            AppLog.Write("StopAndTranscribe failed", exception);
            if (!_disposed && OwnsCapsule(take)) { EndFinishingVisual(); ShowError("Ошибка"); }
        }
        finally
        {
            // Сбой ASR или перевода после отпускания не означает Esc.
            if (take.Inline is { } inline)
            {
                if (take.IsCancellationRequested) await inline.FinishAsync();
                else await inline.PreserveAsync();
            }
            take.Turn?.Complete();
            if (early is not null) (await early)?.Dispose();
            EndProcessing(take);

            // Persistence is deliberately queued only after capture has completed and speech has
            // been accepted. Escape/pause cancellation never reaches this branch, and Media
            // Foundation work runs on the bounded history worker rather than the UI/WASAPI thread.
            if (!sensitiveTarget && take.HasVerifiedOrigin && RecentRecordingPersistencePolicy.ShouldQueue(
                    completedCapture,
                    cancellationToken.IsCancellationRequested,
                    _saveRecentRecordings) &&
                completedCapture is { } accepted)
            {
                _recentRecordings.TryQueue(
                    accepted.Samples,
                    accepted.SampleRate,
                    accepted.Duration,
                    recordingStatus);
            }

            // Diagnostic/corpus mode can still return an explicit temporary WAV. Нормальная диктовка
            // идёт из памяти; сброс захвата нужен, только если остановка не завершилась, и только
            // пока новая запись не заняла устройство.
            if (completedCapture is null && audioPath is null && ReferenceEquals(take, _latestTake) &&
                !_isRecording && !_isStartingCapture && _captureCancelTask is not { IsCompleted: false })
                audioPath = await TryResolveDiscardedRecordingAsync();
            if (audioPath is not null)
            {
                TryDelete(audioPath);
            }
            if (completedCapture is { Samples.Length: >= 240_000 } && !_disposed)
            {
                _ = Task.Run(RussianSpeechQualityService.CompactLargeObjectHeap);
            }
            FinalizeTake(take);
        }
    }

    private void EndProcessing(TakeContext take)
    {
        if (!take.CountedAsProcessing) return;
        take.CountedAsProcessing = false;
        _processingTakes--;
    }

    /// <summary>Закрывает запись: снимает учёт, освобождает очередь доставки и токен.</summary>
    private void FinalizeTake(TakeContext take)
    {
        if (take.Phase == TakePhase.Done) return;
        StopTrackingCancelArea(take);
        if (ReferenceEquals(_liveTake, take)) StopLiveDictation();
        take.Cancel();
        take.Phase = TakePhase.Done;
        take.CaptureReleased.TrySetResult();
        EndProcessing(take);
        _activeTakes.Remove(take);
        if (_activeTakes.Count == 0) AppLog.Write("All dictations finished");
        take.Turn?.Complete();
        take.Dispose();
        if (_activeTakes.Count == 0)
        {
            // Старшая запись может закончиться, пока следующая уже отпущена
            // и ждёт доставки. До последней вставки сохраняем защиту от Tab.
            _interactionHooks.DisarmCancel();
            _mouseHotkey?.TrackKeyboardTake(null);
            _delivery.ClearPreparedClipboardSnapshot();
            RefreshIdleMemoryTimer();
            TryRecoverClick();
        }
    }

    private void CancelTake(TakeContext take)
    {
        take.Cancel(preserve: true);
        if (take.StopTask is null && take.StartTask is { IsCompleted: true })
            take.StopTask = FinalizeCancelledTakeAsync(take);
    }

    private async Task FinalizeCancelledTakeAsync(TakeContext take)
    {
        if (ReferenceEquals(_liveTake, take)) StopLiveDictation();
        if (take.Inline is { } inline) await inline.FinishAsync();
        FinalizeTake(take);
    }

    /// <summary>
    /// Запись закончилась без результата: если другая фраза ещё распознаётся, капсула возвращается
    /// к ней, иначе тихо уходит.
    /// </summary>
    private void HideOrShowRemaining(TakeContext finished)
    {
        if (_activeTakes.Any(other => !ReferenceEquals(other, finished) &&
                                      other.Phase is TakePhase.Finishing or TakePhase.Recognizing))
            SetProcessingState("Распознаю", null);
        else
            HideCapsuleAnimated();
    }

    private async Task<string?> TryResolveDiscardedRecordingAsync()
    {
        try
        {
            return await RunCaptureOperationAsync(_audioCapture.CancelAsync, cleanup: true);
        }
        catch (Exception exception)
        {
            AppLog.Write("Could not resolve discarded recording path", exception);
            return null;
        }
    }

    private async void CloseButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (_activeTakes.Count == 0 && _unsent.Available)
        {
            _unsent.Clear();
            Hide();
            return;
        }
        await CancelRecordingOrAllAsync();
    }

    private async void OnCancelKeyPressed(object? sender, EventArgs e)
    {
        AppLog.Write("Dictation cancelled with the cancel key");
        await CancelRecordingOrAllAsync();
    }

    /// <summary>Esc и крестик отменяют идущую запись; если её нет — все распознающиеся.</summary>
    private Task CancelRecordingOrAllAsync() => RequestCancel(all: !(_isRecording || _isStartingCapture));

    /// <summary>Явная отмена всех активных записей.</summary>
    private Task CancelDictationAsync() => RequestCancel(all: true);

    private Task RequestCancel(bool all, bool preserve = false) =>
        _captureCancelTask is { IsCompleted: false } ? _captureCancelTask :
            _captureCancelTask = CancelDictationCoreAsync(all, preserve);

    private async Task CancelDictationCoreAsync(bool all, bool preserve)
    {
        // При отмене новой записи старые могут ещё распознаваться. После
        // отключения наблюдения гарантировать прежнюю позицию курсора нельзя.
        if (!all)
            foreach (var older in _activeTakes)
                if (older != _latestTake) older.InputWatch?.NoteAction(FieldInputAction.UnmatchedInput);
        var recording = _isRecording || _isStartingCapture;
        var targets = all
            ? _activeTakes.ToArray()
            : _latestTake is { } latest && _activeTakes.Contains(latest) ? [latest] : Array.Empty<TakeContext>();
        foreach (var target in targets) target.Cancel(preserve);
        if (targets.All(take => take.Inline is null)) _interactionHooks.DisarmCancel();
        _pushToTalk.Reset();
        _isCancellingCapture = true;
        var hadCapture = recording || targets.Any(target => target.Phase == TakePhase.Finishing);
        _isRecording = false;
        _isFinishingTail = false;
        StopWaveformAnimation();
        if (!_disposed)
        {
            var othersRunning = _activeTakes.Any(other => !targets.Contains(other) &&
                                                          other.Phase is TakePhase.Finishing or TakePhase.Recognizing);
            if (othersRunning) SetProcessingState("Распознаю", null);
            else HideCapsuleAnimated(forceAfterCancellation: true);
        }
        try
        {
            // Start cannot be interrupted inside the driver's synchronous call. Once it returns,
            // this same owned queue clears its buffer before any later Start/device operation.
            foreach (var target in targets)
                if (target.StartTask is { } starting) await starting;
            if (hadCapture) TryDelete(await CancelCaptureAsync());
            foreach (var target in targets)
            {
                if (target.StopTask is { } stopping) await stopping;
                else await FinalizeCancelledTakeAsync(target);
            }
        }
        finally { _isCancellingCapture = false; }
    }

    private async Task<string?> CancelCaptureAsync()
    {
        try
        {
            return await RunCaptureOperationAsync(_audioCapture.CancelAsync, cleanup: true);
        }
        catch (Exception exception)
        {
            AppLog.Write("Cancel of the active capture failed", exception);
            return null;
        }
    }
}
