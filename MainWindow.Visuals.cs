using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;
using System.Windows.Media;
using Egoist.Voice.Core;
using Egoist.Voice.Controls;
using Egoist.Voice.Services;

namespace Egoist.Voice;

public partial class MainWindow
{
    private readonly object _spectrumFrameGate = new();
    private VoiceSpectrum _spectrumFrame;
    private readonly CapsuleAnimationCadence _waveCadence = new();
    private CapsuleAnimationSubscription? _waveSubscription;
    private bool _capsuleMotionVisible;
    private CapsuleVisualState? _lastVisualLayout;
    private bool _processingIsIndeterminate;
    private ModelTransferStage? _lastTransferStage;
    private int _lastDisplayedRecordingSecond = -1;
    private void BuildWaveform()
    {
        Waveform.HighContrast = EffectiveTheme == EffectiveAppTheme.HighContrast;
        if (_waveSubscription is not null) return;
        _waveSubscription = new CapsuleAnimationSubscription(
            () =>
            {
                _waveCadence.Reset();
                CompositionTarget.Rendering += OnWaveformRendering;
                _waveRendering = true;
            },
            () =>
            {
                CompositionTarget.Rendering -= OnWaveformRendering;
                _waveRendering = false;
                _waveCadence.Reset();
            });
        Loaded += OnWaveformLoadedOrUnloaded;
        Unloaded += OnWaveformLoadedOrUnloaded;
        IsVisibleChanged += OnWaveformVisibilityChanged;
        StateChanged += OnWaveformWindowStateChanged;
        Waveform.IsVisibleChanged += OnWaveformVisibilityChanged;
        Closed += (_, _) => _waveSubscription?.Stop();
    }

    private bool CanRenderWaveform => !_disposed && (_isRecording || _isFinishingTail) && IsLoaded && IsVisible &&
        WindowState != WindowState.Minimized && Waveform.IsVisible;

    private bool CanRenderCapsuleMotion => !_disposed && IsLoaded && IsVisible &&
        WindowState != WindowState.Minimized;

    private void OnWaveformLoadedOrUnloaded(object sender, RoutedEventArgs args) =>
        RefreshCapsuleAnimationEligibility();

    private void OnWaveformVisibilityChanged(object sender, DependencyPropertyChangedEventArgs args) =>
        RefreshCapsuleAnimationEligibility();

    private void OnWaveformWindowStateChanged(object? sender, EventArgs args) =>
        RefreshCapsuleAnimationEligibility();

    private void RefreshCapsuleAnimationEligibility()
    {
        _waveSubscription?.Refresh(CanRenderWaveform);
        var visible = CanRenderCapsuleMotion;
        if (_capsuleMotionVisible == visible) return;
        _capsuleMotionVisible = visible;
        if (!visible)
        {
            StopStateAnimations();
            ((Storyboard)Resources["StateTransitionStoryboard"]).Stop(this);
            ((Storyboard)Resources["EnterStoryboard"]).Stop(this);
            RestoreShellRest();
            CenterContent.Opacity = 1;
            StateContentTranslate.X = 0;
            // A pending finite exit still completes its existing hide contract.
            return;
        }
        switch (_lastVisualStateKind)
        {
            case CapsuleVisualStateKind.Recognizing when _processingIsIndeterminate:
                BeginStateStoryboard("ProcessingStoryboard");
                break;
            case CapsuleVisualStateKind.Downloading when _lastTransferStage == ModelTransferStage.Downloading:
                BeginStateStoryboard("DownloadStoryboard");
                break;
            case CapsuleVisualStateKind.Downloading when _lastTransferStage is ModelTransferStage.Verifying or ModelTransferStage.Loading:
                BeginStateStoryboard("SpinStoryboard");
                break;
            case CapsuleVisualStateKind.Success:
            case CapsuleVisualStateKind.Clipboard:
                BeginStateStoryboard("SuccessStoryboard");
                break;
            case CapsuleVisualStateKind.Error:
                BeginStateStoryboard("ErrorStoryboard");
                break;
        }
    }

    private void OnAudioLevelChanged(object? sender, float level)
    {
        _audioLevelTarget = Math.Clamp(level, 0, 1);
    }

    private void OnAudioTimbreChanged(object? sender, VoiceTimbreLevel timbre)
    {
        if (_isRecording || _isFinishingTail)
        {
            lock (_spectrumFrameGate) _spectrumFrame = timbre.Spectrum;
            _timbreBassTarget = Math.Clamp(timbre.Bass, 0, 1);
            _timbreTrebleTarget = Math.Clamp(timbre.Treble, 0, 1);
        }
        _audioLevelTarget = Math.Clamp(timbre.Overall, 0, 1);
    }

    private void AnimateWaveformFrame(double deltaSeconds = 1d / 60d)
    {
        if (!_isRecording && !_isFinishingTail)
        {
            return;
        }

        // После отпускания волна гаснет: хвост ещё пишется, но уровень на экране тянем к нулю.
        var fading = _isFinishingTail && !_isRecording;
        _audioLevelCurrent = CapsuleWaveformProfile.SmoothLevel(_audioLevelCurrent, fading ? 0 : _audioLevelTarget, deltaSeconds);
        _timbreBassCurrent = CapsuleWaveformProfile.SmoothLevel(_timbreBassCurrent, fading ? 0 : _timbreBassTarget, deltaSeconds);
        _timbreTrebleCurrent = CapsuleWaveformProfile.SmoothLevel(_timbreTrebleCurrent, fading ? 0 : _timbreTrebleTarget, deltaSeconds);
        var frameFactor = Math.Clamp(deltaSeconds * 60, 0.25, 3);
        _wavePhase += (0.09 + (_audioLevelCurrent * 0.14) + (_timbreTrebleCurrent * 0.05)) * frameFactor;
        VoiceSpectrum spectrum;
        lock (_spectrumFrameGate) spectrum = _spectrumFrame;
        Waveform.Advance(_audioLevelCurrent, _wavePhase, deltaSeconds, IsReducedMotion,
            _timbreBassCurrent, 0, _timbreTrebleCurrent, spectrum);
        if (_isRecording && _recordingStartedUtc != default)
        {
            var elapsedSeconds = Math.Max(0, (int)(DateTime.UtcNow - _recordingStartedUtc).TotalSeconds);
            if (elapsedSeconds != _lastDisplayedRecordingSecond)
            {
                _lastDisplayedRecordingSecond = elapsedSeconds;
                if (elapsedSeconds >= 10)
                {
                    RecordingTimerText.Text = $"{elapsedSeconds / 60}:{elapsedSeconds % 60:00}";
                    if (RecordingTimerText.Visibility != Visibility.Visible)
                    {
                        AnimateCapsuleWidth(TimedWidth);
                        RecordingTimerText.Visibility = Visibility.Visible;
                    }
                }
                else if (RecordingTimerText.Visibility != Visibility.Collapsed)
                {
                    RecordingTimerText.Visibility = Visibility.Collapsed;
                }
            }
        }
        EnforceRecordingDurationLimit();
    }

    /// <summary>Нажатие принято. Отмена доступна уже при открытии микрофона.</summary>
    private void SetArmingState()
    {
        _isFinishingTail = false;
        TailArc.Visibility = Visibility.Collapsed;
        ApplyVisualStateLayout(new CapsuleVisualState(CapsuleVisualStateKind.Arming, CanCancel: true));
        StopWaveformAnimation();
        SetStateDisc(System.Windows.Media.Brushes.Transparent);
        SetStateBorder(IdleBorderBrush);
        StopStateAnimations();
    }

    /// <summary>«Можно говорить»: от диска расходится одно кольцо (ширина раскрывается в layout).</summary>
    private void PlayReadyToSpeakAnimation() => BeginStateStoryboard("StartRingStoryboard");

    /// <summary>Хвост ещё пишется: волна гаснет, вокруг диска сжимается дуга.</summary>
    private void BeginFinishingVisual()
    {
        _isFinishingTail = true;
        if (IsReducedMotion || !CanRenderCapsuleMotion) return;
        TailArc.Visibility = Visibility.Visible;
        BeginStateStoryboard("TailArcStoryboard");
    }

    private void EndFinishingVisual()
    {
        _isFinishingTail = false;
        TailArc.Visibility = Visibility.Collapsed;
        ((Storyboard)Resources["TailArcStoryboard"]).Stop(this);
    }

    private void SetReadyState()
    {
        ApplyVisualStateLayout(new CapsuleVisualState(CapsuleVisualStateKind.Ready, "Готово"));
        StopWaveformAnimation();
        SetStateDisc(System.Windows.Media.Brushes.Transparent);
        SetStateBorder(IdleBorderBrush);
        StopStateAnimations();
    }

    private void SetListeningState()
    {
        _lastDisplayedRecordingSecond = -1;
        RecordingTimerText.Text = string.Empty;
        RecordingTimerText.Visibility = Visibility.Collapsed;
        ApplyVisualStateLayout(new CapsuleVisualState(CapsuleVisualStateKind.Listening, CanCancel: true));
        SetStateDisc(ActiveDiscBrush);
        SetStateBorder(ActiveBorderBrush);
        SetWaveform(CapsuleWaveformProfile.MinimumScale);
        StopStateAnimations();
        _audioLevelCurrent = 0;
        _audioLevelTarget = 0;
        _timbreBassCurrent = 0;
        _timbreBassTarget = 0;
        _timbreTrebleCurrent = 0;
        _timbreTrebleTarget = 0;
        lock (_spectrumFrameGate) _spectrumFrame = default;
        StartWaveformAnimation();
    }

    private void SetProcessingState(string label, double? percentage)
    {
        var alreadyProcessing = _lastVisualStateKind == CapsuleVisualStateKind.Recognizing;
        ApplyVisualStateLayout(new CapsuleVisualState(CapsuleVisualStateKind.Recognizing, label, percentage, CanCancel: true));
        var indeterminate = percentage is null;
        if (!alreadyProcessing)
        {
            StopWaveformAnimation();
            SetStateDisc(ActiveDiscBrush);
            SetStateBorder(ActiveBorderBrush);
            StopStateAnimations();
            ShowCapsule();
        }
        // Progress updates keep the existing clock. Only a change of progress mode needs motion.
        if (!alreadyProcessing || _processingIsIndeterminate != indeterminate)
        {
            ((Storyboard)Resources["ProcessingStoryboard"]).Stop(this);
            if (indeterminate) BeginStateStoryboard("ProcessingStoryboard");
        }
        _processingIsIndeterminate = indeterminate;
    }

    private void ShowSuccess(string label = "Вставлено")
    {
        PlayFeedback(FeedbackSound.TextInserted);
        ApplyVisualStateLayout(new CapsuleVisualState(CapsuleVisualStateKind.Success, label));
        _isFinishingTail = false;
        StopWaveformAnimation();
        SetStateDisc(SuccessDiscBrush);
        SetStateBorder(IdleBorderBrush);
        StopStateAnimations();
        BeginStateStoryboard("SuccessStoryboard");
        ShowCapsule();
        // Предупреждения оставляем дольше обычного подтверждения.
        ScheduleHide(label == "Вставлено" ? SuccessHoldDelay : TimeSpan.FromSeconds(2.2));
    }

    private static readonly TimeSpan SuccessHoldDelay = TimeSpan.FromMilliseconds(560);
    private static readonly TimeSpan ErrorHoldDelay = TimeSpan.FromSeconds(2.5);

    private void ShowClipboardFallback(ManualPasteCause cause = ManualPasteCause.Copied)
    {
        var label = cause switch
        {
            ManualPasteCause.FocusChanged => "Поле изменилось",
            ManualPasteCause.UserInput => "Ввод продолжен",
            ManualPasteCause.ReadOnly => "Только чтение",
            ManualPasteCause.FieldLimit => "Ограничение поля",
            ManualPasteCause.CheckResult => "Проверьте вставку",
            _ => "Скопировано"
        };
        ApplyVisualStateLayout(new CapsuleVisualState(CapsuleVisualStateKind.Clipboard, label,
            ShowPasteShortcut: cause != ManualPasteCause.CheckResult));
        StopWaveformAnimation();
        SetStateDisc(SuccessDiscBrush);
        SetStateBorder(IdleBorderBrush);
        StopStateAnimations();
        BeginStateStoryboard("SuccessStoryboard");
        ShowCapsule();
        ScheduleHide(TimeSpan.FromSeconds(4));
    }

    private void SetModelTransferState(ModelTransferProgress progress)
    {
        var stageChanged = _lastVisualStateKind != CapsuleVisualStateKind.Downloading || _lastTransferStage != progress.Stage;
        _lastTransferStage = progress.Stage;
        ApplyVisualStateLayout(new CapsuleVisualState(CapsuleVisualStateKind.Downloading, ModelProgressFormatter.Capsule(progress), progress.Percentage));
        StopWaveformAnimation();
        CheckIcon.Visibility = progress.Stage == ModelTransferStage.Ready ? Visibility.Visible : Visibility.Collapsed;
        var downloading = progress.Stage == ModelTransferStage.Downloading;
        SpinnerIcon.Visibility = progress.Stage is ModelTransferStage.Verifying or ModelTransferStage.Loading
            ? Visibility.Visible
            : Visibility.Collapsed;
        DownloadIcon.Visibility = downloading ? Visibility.Visible : Visibility.Collapsed;
        ErrorIcon.Visibility = progress.Stage == ModelTransferStage.Failed ? Visibility.Visible : Visibility.Collapsed;
        DownloadProgress.Visibility = progress.Stage is ModelTransferStage.Downloading or ModelTransferStage.Verifying or ModelTransferStage.Loading
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (!stageChanged) return;
        ApplyThemeToCapsule();
        SetStateDisc(progress.Stage == ModelTransferStage.Ready ? SuccessDiscBrush : System.Windows.Media.Brushes.Transparent);
        SetStateBorder(progress.Stage == ModelTransferStage.Failed ? ErrorBrush : IdleBorderBrush);
        StopStateAnimations();
        if (downloading)
        {
            BeginStateStoryboard("DownloadStoryboard");
        }
        else if (progress.Stage is ModelTransferStage.Verifying or ModelTransferStage.Loading)
        {
            BeginStateStoryboard("SpinStoryboard");
        }
    }

    private void ShowModelsReady()
    {
        ShowSuccess("Модель готова");
        ScheduleHide(TimeSpan.FromSeconds(3));
    }

    private void ShowError(string title)
    {
        PlayFeedback(FeedbackSound.Error);
        ApplyVisualStateLayout(new CapsuleVisualState(CapsuleVisualStateKind.Error, title));
        _isFinishingTail = false;
        StopWaveformAnimation();
        SetStateDisc(SuccessDiscBrush);

        // Recording uses a filled microphone disc; failures use a scarlet outline and error icon.
        SetStateBorder(ErrorBrush);
        StopStateAnimations();
        BeginStateStoryboard("ErrorStoryboard");
        ShowCapsule();
        ScheduleHide(ErrorHoldDelay);
    }

    private void SetCancelActionVisible(bool visible)
    {
        CloseButton.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        CloseButton.Opacity = visible ? 1 : 0;
    }

    /// <summary>Останавливает запись при застрявшей кнопке, чтобы ограничить расход памяти.</summary>
    private void EnforceRecordingDurationLimit()
    {
        if (!_isRecording || _recordingStartedUtc == default)
        {
            return;
        }

        var elapsed = DateTime.UtcNow - _recordingStartedUtc;

        // A hard ceiling on how long one dictation may run. Nothing legitimate reaches it; what
        // does is a trigger stuck in the "pressed" state, and without a stop the recording grows
        // until memory or disk runs out. Stopping normally means the audio is still transcribed.
        if (elapsed > MaximumRecordingDuration)
        {
            AppLog.Write($"Recording exceeded {MaximumRecordingDuration.TotalMinutes:0} minutes; stopping");
            _pushToTalk.Reset();
            _ = EndRecordingAsync(Stopwatch.GetTimestamp());
            return;
        }
    }

    /// Thirty minutes accommodates long uninterrupted dictations without overflowing memory.
    private static readonly TimeSpan MaximumRecordingDuration = TimeSpan.FromMinutes(30);

    private void BeginStateStoryboard(string resourceKey)
    {
        if (!IsReducedMotion && CanRenderCapsuleMotion)
        {
            var animation = (Storyboard)Resources[resourceKey];
            if (resourceKey == "ProcessingStoryboard" && !animation.IsFrozen)
                Timeline.SetDesiredFrameRate(animation, Math.Min(_motionFrameRate, 60));
            animation.Begin(this, true);
        }
    }

    private void PlayFeedback(FeedbackSound sound, bool preview = false)
    {
        // Сигнал старта играется только при «Подключаю» (см. OnCaptureStarted): пользователь ждёт и не
        // говорит, поэтому захват подавляет весь CaptureExclusionWindow, а речь не страдает.
        if (preview)
        {
            _sounds.Preview(sound);
        }
        else
        {
            _sounds.Play(sound);
        }
    }

    /// <summary>
    /// Publishes the capsule's state to assistive technology.
    /// </summary>
    /// <remarks>
    /// The window is <c>WS_EX_NOACTIVATE</c> and non-focusable by design — it must never steal
    /// focus from what the user is dictating into — which also means a screen reader will never
    /// land on it by navigation. A polite live region is therefore the only channel: the state is
    /// announced where the user already is, without moving them.
    /// </remarks>
    private void AnnounceState(CapsuleVisualState state, bool english)
    {
        var announcement = state.Kind switch
        {
            CapsuleVisualStateKind.Listening when english => "Запись идёт. Перевод на английский",
            CapsuleVisualStateKind.Listening => "Запись идёт",
            CapsuleVisualStateKind.Arming => "Подготовка записи",
            CapsuleVisualStateKind.Recognizing when english && state.Label == "Перевожу" => "Перевожу на английский",
            CapsuleVisualStateKind.Recognizing => state.Progress is null
                ? state.Label ?? "Распознавание"
                : $"{state.Label} {state.Progress:0} процентов",
            CapsuleVisualStateKind.Success => state.Label is null or "Вставлено" ? "Текст вставлен" : state.Label,
            CapsuleVisualStateKind.Clipboard => state.ShowPasteShortcut
                ? $"{state.Label}. Текст в буфере. Выберите поле и нажмите Ctrl+V"
                : "Проверьте, появился ли текст. Копия осталась в буфере",
            CapsuleVisualStateKind.Error => $"Ошибка: {state.Label}",
            CapsuleVisualStateKind.Downloading => state.Label ?? "Загрузка модели",
            _ => "Готово"
        };

        if (_lastAnnouncement == announcement)
        {
            return;
        }

        _lastAnnouncement = announcement;
        System.Windows.Automation.AutomationProperties.SetName(CapsuleShell, announcement);
        // Не инициализируем UIA-провайдер в процессе, пока нет активного слушателя (скринридера).
        if (!System.Windows.Automation.Peers.AutomationPeer.ListenerExists(
                System.Windows.Automation.Peers.AutomationEvents.LiveRegionChanged))
        {
            return;
        }
        var peer = System.Windows.Automation.Peers.UIElementAutomationPeer.FromElement(CapsuleShell)
            ?? System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(CapsuleShell);
        peer?.RaiseAutomationEvent(
            System.Windows.Automation.Peers.AutomationEvents.LiveRegionChanged);
    }

    private void ApplyVisualStateLayout(CapsuleVisualState state)
    {
        // Язык записи закрепляется при старте. В предпросмотре нет активной записи.
        var english = state.Kind is CapsuleVisualStateKind.Listening or CapsuleVisualStateKind.Recognizing &&
            (_activeTakes.Count > 0 ? _activeTakes[^1].Translation is not null : _currentTextSettings.TranslateToEnglish);
        var languageVisibility = english ? Visibility.Visible : Visibility.Collapsed;
        var languageChanged = TranslationLanguage.Visibility != languageVisibility;
        if (_lastVisualLayout == state && !languageChanged) return;
        _lastVisualLayout = state;
        var stateChanged = _lastVisualStateKind != state.Kind;
        _lastVisualStateKind = state.Kind;
        TranslationLanguage.Visibility = languageVisibility;
        MicIcon.Visibility = !english && state.Kind is (CapsuleVisualStateKind.Ready or CapsuleVisualStateKind.Arming
            or CapsuleVisualStateKind.Listening or CapsuleVisualStateKind.Recognizing)
            ? Visibility.Visible : Visibility.Collapsed;
        CheckIcon.Visibility = state.Kind == CapsuleVisualStateKind.Success
            ? Visibility.Visible : Visibility.Collapsed;
        ClipboardIcon.Visibility = state.Kind == CapsuleVisualStateKind.Clipboard
            ? Visibility.Visible : Visibility.Collapsed;
        SpinnerIcon.Visibility = Visibility.Collapsed;
        DownloadIcon.Visibility = Visibility.Collapsed;
        ErrorIcon.Visibility = state.Kind == CapsuleVisualStateKind.Error
            ? Visibility.Visible : Visibility.Collapsed;
        var showDots = state.Kind == CapsuleVisualStateKind.Recognizing && state.Progress is null;
        var hasCustomRecognizingLabel = state.Kind == CapsuleVisualStateKind.Recognizing &&
            state.Label is { Length: > 0 } recLabel &&
            !string.Equals(recLabel, "Распознаю", StringComparison.Ordinal);
        var labelText = state.Kind switch
        {
            CapsuleVisualStateKind.Ready or CapsuleVisualStateKind.Success or CapsuleVisualStateKind.Clipboard
                or CapsuleVisualStateKind.Error or CapsuleVisualStateKind.Downloading => state.Label,
            CapsuleVisualStateKind.Recognizing when hasCustomRecognizingLabel => state.Label,
            _ => null
        };
        var showLabel = !string.IsNullOrWhiteSpace(labelText);
        var translating = showDots && labelText == "Перевожу";
        StatusContent.Orientation = translating
            ? System.Windows.Controls.Orientation.Vertical : System.Windows.Controls.Orientation.Horizontal;
        ProcessingScale.ScaleX = translating ? 0.8 : 1;
        ProcessingScale.ScaleY = translating ? 0.55 : 1;
        StateLabel.FontSize = translating ? 12 : 13;
        StateLabel.Text = labelText ?? string.Empty;
        PasteShortcut.Visibility = state.ShowPasteShortcut ? Visibility.Visible : Visibility.Collapsed;
        StateLabel.Visibility = showLabel ? Visibility.Visible : Visibility.Collapsed;
        ProcessingDots.Visibility = showDots ? Visibility.Visible : Visibility.Collapsed;
        ProcessingDots.Margin = translating ? new Thickness(0, 3, 0, 3)
            : showLabel && showDots ? new Thickness(7, 1, 0, 0) : new Thickness(0);
        Waveform.Visibility = state.Kind == CapsuleVisualStateKind.Listening
            ? Visibility.Visible : Visibility.Collapsed;
        if (state.Kind != CapsuleVisualStateKind.Listening)
        {
            RecordingTimerText.Visibility = Visibility.Collapsed;
        }
        var showProgress = state.Progress is not null && state.Kind is CapsuleVisualStateKind.Recognizing or CapsuleVisualStateKind.Downloading;
        DownloadProgress.Visibility = showProgress ? Visibility.Visible : Visibility.Collapsed;
        StateLabel.Margin = showProgress ? new Thickness(0, 0, 0, 3) : new Thickness(0);
        if (state.Progress is not null)
        {
            DownloadProgress.Value = state.Progress.Value;
        }
        RootBorder.ToolTip = state.Label is { Length: > 0 } label
            ? label
            : "Перетащить (Двойной клик — настройки, правый клик — меню)";
        SetCancelActionVisible(state.CanCancel);
        AnnounceState(state, english);

        var thinking = showDots && !showLabel && !english;
        var glyphVisibility = thinking ? Visibility.Collapsed : Visibility.Visible;
        var glyphChanged = StateGlyph.Visibility != glyphVisibility || languageChanged;
        StateGlyph.Visibility = glyphVisibility;
        Grid.SetColumn(CenterContent, thinking ? 0 : 2);
        Grid.SetColumnSpan(CenterContent, thinking ? 3 : 1);
        ActionDividerColumn.Width = new GridLength(state.CanCancel ? 4 : 0);
        ActionColumn.Width = new GridLength(state.CanCancel ? 24 : 0);
        AnimateCapsuleWidth(WidthForState(state, showLabel, showDots, english, translating));

        if (stateChanged || glyphChanged) ApplyThemeToCapsule();

        if (stateChanged && CanRenderCapsuleMotion && !IsReducedMotion)
        {
            // У точек уже есть своя анимация. Второе затухание превращало
            // короткое распознавание в почти пустой кадр с одним крестиком.
            var transition = (Storyboard)Resources["StateTransitionStoryboard"];
            if (thinking) transition.Stop(this);
            else transition.Begin(this, true);
        }
    }

    private void OnCapsuleThemeChanged(object? sender, AppThemeChangedEventArgs args)
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(() => OnCapsuleThemeChanged(sender, args));
            return;
        }

        Waveform.HighContrast = args.EffectiveTheme == EffectiveAppTheme.HighContrast;
        _waveCadence.Reset();
        if (args.ReducedMotion)
        {
            ApplyReducedMotionImmediately();
        }
        else if (_lastVisualStateKind == CapsuleVisualStateKind.Recognizing && _processingIsIndeterminate)
        {
            BeginStateStoryboard("ProcessingStoryboard");
        }
        else if (_lastVisualStateKind == CapsuleVisualStateKind.Downloading)
        {
            if (_lastTransferStage == ModelTransferStage.Downloading) BeginStateStoryboard("DownloadStoryboard");
            else if (_lastTransferStage is ModelTransferStage.Verifying or ModelTransferStage.Loading) BeginStateStoryboard("SpinStoryboard");
        }
        ApplyThemeToCapsule();
    }

    private void ApplyReducedMotionImmediately()
    {
        StopStateAnimations();
        ((Storyboard)Resources["StateTransitionStoryboard"]).Stop(this);
        ((Storyboard)Resources["EnterStoryboard"]).Stop(this);
        ((Storyboard)Resources["EnterReducedStoryboard"]).Stop(this);
        _exitStoryboard.Stop(this);
        _exitReducedStoryboard.Stop(this);
        _isFinishingTail = false;
        TailArc.Visibility = Visibility.Collapsed;

        RestoreShellRest();
        StateDiscScale.ScaleX = 1;
        StateDiscScale.ScaleY = 1;
        StateContentTranslate.X = 0;
        CenterContent.Opacity = 1;
        StateDisc.Opacity = 1;
        SpinnerOrbitRotate.Angle = 0;
        DownloadArrowOffset.Y = 0;
        DownloadIcon.Opacity = 1;
        CheckScale.ScaleX = 1;
        CheckScale.ScaleY = 1;
        ProcessingDot1.Opacity = ProcessingDot2.Opacity = ProcessingDot3.Opacity = 1;
        ProcessingDot1Scale.ScaleX = ProcessingDot1Scale.ScaleY = 1;
        ProcessingDot2Scale.ScaleX = ProcessingDot2Scale.ScaleY = 1;
        ProcessingDot3Scale.ScaleX = ProcessingDot3Scale.ScaleY = 1;

        CapsuleBody.BeginAnimation(FrameworkElement.WidthProperty, null);
        CapsuleBody.Width = _capsuleWidthTarget;
        _capsuleWidthVersion++;

        if (_hideRequested)
        {
            _hideRequested = false;
            _forceHideAfterCancellation = false;
            _displayingBackgroundModelProgress = false;
            Hide();
        }
    }

    private void ApplyThemeToCapsule()
    {
        BuildWaveform();
        var foreground = EffectiveTheme == EffectiveAppTheme.HighContrast
            ? System.Windows.SystemColors.WindowTextBrush : PrimaryTextBrush;
        ProcessingDot1.Fill = ProcessingDot2.Fill = ProcessingDot3.Fill =
            EffectiveTheme != EffectiveAppTheme.HighContrast && StateGlyph.Visibility == Visibility.Collapsed
                ? AccentBrush : foreground;
        StartRing.Stroke = TailArc.Stroke = EffectiveTheme == EffectiveAppTheme.HighContrast
            ? System.Windows.SystemColors.WindowTextBrush : AccentBrush;
        SetStateDisc(_lastVisualStateKind switch
        {
            CapsuleVisualStateKind.Listening or CapsuleVisualStateKind.Recognizing => ActiveDiscBrush,
            CapsuleVisualStateKind.Success or CapsuleVisualStateKind.Clipboard or CapsuleVisualStateKind.Error => SuccessDiscBrush,
            CapsuleVisualStateKind.Downloading when _lastTransferStage == ModelTransferStage.Ready => SuccessDiscBrush,
            _ => System.Windows.Media.Brushes.Transparent
        });
        if (EffectiveTheme == EffectiveAppTheme.HighContrast)
        {
            RootBorder.PhysicalStroke = 1.6;
            RootBorder.Background = System.Windows.SystemColors.WindowBrush;
            CloseButton.Background = System.Windows.SystemColors.WindowBrush;
            TranslationLanguage.Foreground = System.Windows.SystemColors.HighlightTextBrush;
            CloseButton.Foreground = System.Windows.SystemColors.WindowTextBrush;
            RootBorder.BorderBrush = System.Windows.SystemColors.WindowTextBrush;
            SetMicStroke(_lastVisualStateKind is CapsuleVisualStateKind.Listening or CapsuleVisualStateKind.Recognizing
                ? System.Windows.SystemColors.HighlightTextBrush : System.Windows.SystemColors.WindowTextBrush);
            SetStroke(CheckIcon, System.Windows.SystemColors.WindowTextBrush);
            ClipboardIcon.Foreground = System.Windows.SystemColors.WindowTextBrush;
            PasteShortcut.Background = System.Windows.SystemColors.HighlightBrush;
            PasteKeys.Foreground = System.Windows.SystemColors.HighlightTextBrush;
            SpinnerOrbit.Stroke = System.Windows.SystemColors.WindowTextBrush;
            DownloadIcon.Foreground = System.Windows.SystemColors.WindowTextBrush;
            SetStroke(ErrorIcon, System.Windows.SystemColors.WindowTextBrush);
            DownloadProgress.Foreground = System.Windows.SystemColors.HighlightBrush;
            DownloadProgress.Background = System.Windows.SystemColors.ControlBrush;
            StateLabel.Foreground = System.Windows.SystemColors.WindowTextBrush;
            RecordingTimerText.Foreground = System.Windows.SystemColors.WindowTextBrush;
        }
        else
        {
            RootBorder.Background = SurfaceBrush;
            CloseButton.Background = CapsuleRimBrush;
            TranslationLanguage.Foreground = CapsuleInkBrush;
            RootBorder.BorderBrush = _lastVisualStateKind switch
            {
                CapsuleVisualStateKind.Listening or CapsuleVisualStateKind.Recognizing => ActiveBorderBrush,
                CapsuleVisualStateKind.Error => ErrorBrush,
                CapsuleVisualStateKind.Downloading when _lastTransferStage == ModelTransferStage.Failed => ErrorBrush,
                _ => IdleBorderBrush
            };
            SetMicStroke(_lastVisualStateKind is CapsuleVisualStateKind.Listening or CapsuleVisualStateKind.Recognizing
                ? CapsuleInkBrush : AccentBrush);
            CloseButton.Foreground = CapsuleMutedBrush;
            SetStroke(CheckIcon, AccentBrush);
            ClipboardIcon.Foreground = PrimaryTextBrush;
            PasteShortcut.Background = AccentBrush;
            PasteKeys.Foreground = CapsuleInkBrush;
            SpinnerOrbit.Stroke = AccentBrush;
            DownloadIcon.Foreground = AccentBrush;
            SetStroke(ErrorIcon, ErrorBrush);
            DownloadProgress.Foreground = AccentBrush;
            DownloadProgress.Background = ProgressTrackBrush;
            StateLabel.Foreground = _lastVisualStateKind == CapsuleVisualStateKind.Error ||
                (_lastVisualStateKind == CapsuleVisualStateKind.Downloading && _lastTransferStage == ModelTransferStage.Failed)
                ? ErrorBrush
                : PrimaryTextBrush;
            RecordingTimerText.Foreground = CapsuleMutedBrush;
            RootBorder.PhysicalStroke = 0;

        }
    }

    /// <summary>
    /// Recolours the vector microphone. It is a stroked path rather than a glyph now, so the colour
    /// lives on <c>Stroke</c> and has to be pushed down to the children.
    /// </summary>
    private void SetMicStroke(System.Windows.Media.Brush brush) => SetStroke(MicIcon, brush);

    private static void SetStroke(System.Windows.Controls.Canvas icon, System.Windows.Media.Brush brush)
    {
        foreach (var path in icon.Children.OfType<System.Windows.Shapes.Path>())
        {
            path.Stroke = brush;
        }
    }

    private void SetStateBorder(System.Windows.Media.Brush brush) =>
        RootBorder.BorderBrush = EffectiveTheme == EffectiveAppTheme.HighContrast ? System.Windows.SystemColors.WindowTextBrush : brush;

    private void SetStateDisc(System.Windows.Media.Brush brush) =>
        StateDisc.Background = EffectiveTheme == EffectiveAppTheme.HighContrast && brush is SolidColorBrush { Color.A: > 0 }
            ? System.Windows.SystemColors.HighlightBrush
            : brush;

    private const double ListeningWidth = 128;
    private const double ProcessingWidth = 76;
    private const double TimedWidth = 172;

    private double WidthForState(CapsuleVisualState state, bool showLabel, bool showDots, bool english, bool translating)
    {
        if (state.Kind == CapsuleVisualStateKind.Arming) return IsVisible ? ListeningWidth : ProcessingWidth;
        if (state.Kind == CapsuleVisualStateKind.Listening) return ListeningWidth;
        if (!showLabel && showDots) return english ? ListeningWidth : ProcessingWidth;
        if (state.Progress.HasValue) return 256;
        StateLabel.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
        PasteShortcut.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
        if (translating) return Math.Max(ListeningWidth, StateLabel.DesiredSize.Width + 68);
        if (state.Kind == CapsuleVisualStateKind.Success && state.Label == "Вставлено") return ListeningWidth;
        var content = StateLabel.DesiredSize.Width + PasteShortcut.DesiredSize.Width + (showDots ? 28 : 0);
        return Math.Clamp(Math.Ceiling(content + (state.CanCancel ? 76 : 52)), 96, 256);
    }

    /// <summary>Ширина меняется внутри окна без перемещения HWND.</summary>
    /// <remarks>
    /// The animation now runs on an element inside a fixed-size window. Animating
    /// <c>Window.Width</c> meant a HWND resize plus a separate, non-atomic <c>SetWindowPos</c> to
    /// re-centre it on every frame — at 144 Hz that is 144 resizes a second, each dragging a full
    /// layout pass and a re-rasterization of the supersampled chrome behind it. The window is
    /// simply large enough for the widest state now, and the body is centred inside it.
    /// </remarks>
    private double _capsuleWidthTarget = ListeningWidth;

    /// <summary>Номер последней запущенной анимации ширины: Completed вытесненной анимации игнорируется.</summary>
    private int _capsuleWidthVersion;

    private void AnimateCapsuleWidth(double targetWidth)
    {
        // Сравниваем с целью, а не с ActualWidth: ActualWidth отстаёт на такт и при нажатии во время
        // идущей анимации закрытия принимал старую ширину за «уже достигнуто».
        if (Math.Abs(_capsuleWidthTarget - targetWidth) < 0.1)
        {
            return;
        }

        _capsuleWidthTarget = targetWidth;
        var version = ++_capsuleWidthVersion;

        if (IsReducedMotion || !IsVisible)
        {
            CapsuleBody.BeginAnimation(FrameworkElement.WidthProperty, null);
            CapsuleBody.Width = targetWidth;
            return;
        }

        // Эффективная ширина с учётом идущей анимации (SnapshotAndReplace стартует с неё же).
        var currentWidth = CapsuleBody.Width;
        if (double.IsNaN(currentWidth) || currentWidth <= 0) currentWidth = CapsuleBody.ActualWidth;

        var animation = CreateCapsuleWidthAnimation(currentWidth, targetWidth);
        Timeline.SetDesiredFrameRate(animation, _motionFrameRate);
        animation.Completed += (_, _) => VerifyCapsuleWidth(version);
        CapsuleBody.BeginAnimation(
            FrameworkElement.WidthProperty,
            animation,
            HandoffBehavior.SnapshotAndReplace);
    }

    internal static DoubleAnimationUsingKeyFrames CreateCapsuleWidthAnimation(double currentWidth, double targetWidth)
    {
        // Во время короткого финала сразу показываем точки и удерживаем текущую ширину.
        // BeginTime с задержкой вернул бы базовую ширину WPF при прерывании раскрытия.
        var hold = targetWidth == ProcessingWidth && currentWidth > targetWidth
            ? Motion.Content.TimeSpan : TimeSpan.Zero;
        var animation = new DoubleAnimationUsingKeyFrames();
        animation.KeyFrames.Add(new DiscreteDoubleKeyFrame(currentWidth, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        if (hold > TimeSpan.Zero)
            animation.KeyFrames.Add(new DiscreteDoubleKeyFrame(currentWidth, KeyTime.FromTimeSpan(hold)));
        animation.KeyFrames.Add(new EasingDoubleKeyFrame(targetWidth,
            KeyTime.FromTimeSpan(hold + Motion.Disc.TimeSpan), hold > TimeSpan.Zero ? Motion.EaseInOut() : Motion.EaseOut()));
        return animation;
    }

    /// <summary>
    /// Страховка по завершении анимации ширины: если ширина не равна цели, лог и принудительная
    /// установка. Completed вытесненной (устаревшей по <paramref name="version"/>) анимации игнорируется.
    /// </summary>
    private void VerifyCapsuleWidth(int version)
    {
        if (version != _capsuleWidthVersion) return;
        if (Math.Abs(CapsuleBody.Width - _capsuleWidthTarget) <= 0.5) return;
        AppLog.Write($"Capsule width mismatch: width={CapsuleBody.Width:0}, target={_capsuleWidthTarget:0}, kind={_lastVisualStateKind}");
        CapsuleBody.BeginAnimation(FrameworkElement.WidthProperty, null);
        CapsuleBody.Width = _capsuleWidthTarget;
    }

    /// <summary>Снимает локальные анимации оболочки, чтобы базовые значения и Storyboard не перебивались.</summary>
    private void ClearShellLocalAnimations()
    {
        CapsuleShell.BeginAnimation(OpacityProperty, null);
        ShellScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        ShellScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        ShellTranslate.BeginAnimation(TranslateTransform.XProperty, null);
        ShellTranslate.BeginAnimation(TranslateTransform.YProperty, null);
    }

    /// <summary>Начальное состояние входа совпадает с EnterStoryboard.</summary>
    private void PrepareShellForEnter()
    {
        ClearShellLocalAnimations();
        CapsuleShell.Opacity = IsReducedMotion ? 1 : 0;
        ShellScale.ScaleX = ShellScale.ScaleY = 1;
        ShellTranslate.X = 0;
        ShellTranslate.Y = IsReducedMotion ? 0 : 4;
    }

    /// <summary>Состояние покоя оболочки; вызывается, когда вход завершён или остановлен.</summary>
    private void RestoreShellRest()
    {
        ClearShellLocalAnimations();
        CapsuleShell.Opacity = 1;
        ShellScale.ScaleX = ShellScale.ScaleY = 1;
        ShellTranslate.X = 0;
        ShellTranslate.Y = 0;
    }

    private void StartWaveformAnimation()
    {
        BuildWaveform();
        _waveSubscription!.Start(CanRenderWaveform);
    }

    private void StopWaveformAnimation()
    {
        _waveSubscription?.Stop();
        _audioLevelTarget = 0;
        _audioLevelCurrent = 0;
    }

    private void OnWaveformRendering(object? sender, EventArgs args)
    {
        if (args is not RenderingEventArgs rendering)
        {
            return;
        }

        if (!CanRenderWaveform)
        {
            // A defensive detach also covers visibility changes during event dispatch.
            _waveSubscription?.Refresh(eligible: false);
            return;
        }
        if (_waveCadence.TryAdvance(rendering.RenderingTime, IsReducedMotion, out var deltaSeconds))
        {
            AnimateWaveformFrame(deltaSeconds);
        }
    }

    /// <summary>Isolated CLI fixture; exercises only visual state, never capture or transcription.</summary>
    public async Task RenderWaveformLifecycleDiagnosticsAsync(string outputPath)
    {
        if (!_audioCapture.GetState().IsPaused)
            throw new InvalidOperationException("Visual diagnostics require paused capture.");
        var foreground = NativeMethods.GetForegroundWindow();
        var originalTheme = EffectiveTheme;
        var originalReducedMotion = IsReducedMotion;
        var observations = new List<object>();
        bool ProcessingMotionActive()
        {
            try
            {
                return ((Storyboard)Resources["ProcessingStoryboard"]).GetCurrentState(this) == ClockState.Active;
            }
            catch (InvalidOperationException) { return false; }
        }
        void Capture(string state) => observations.Add(new
        {
            state,
            requested = _waveSubscription?.IsRequested ?? false,
            subscribed = _waveRendering,
            visible = IsVisible,
            loaded = IsLoaded,
            minimized = WindowState == WindowState.Minimized,
            waveformVisible = Waveform.IsVisible,
            processingAnimationActive = ProcessingMotionActive(),
            reducedMotion = IsReducedMotion,
            foregroundUnchanged = NativeMethods.GetForegroundWindow() == foreground
        });
        Capture("constructed");
        try
        {
            foreach (var theme in new[] { EffectiveAppTheme.Dark, EffectiveAppTheme.HighContrast })
            {
                var label = theme == EffectiveAppTheme.Dark ? "dark" : "contrast";
                _themeService.ApplyDiagnostic(theme, reducedMotion: theme == EffectiveAppTheme.HighContrast);
                ShowListeningPreview();
                await Task.Delay(80);
                Capture(label + "-listening");
                Waveform.Visibility = Visibility.Collapsed;
                await Task.Delay(80);
                Capture(label + "-waveform-collapsed");
                Waveform.Visibility = Visibility.Visible;
                await Task.Delay(80);
                Capture(label + "-waveform-restored");
                Hide();
                await Task.Delay(80);
                Capture(label + "-hidden");
                Show();
                await Task.Delay(80);
                Capture(label + "-restored");
                WindowState = WindowState.Minimized;
                await Task.Delay(80);
                Capture(label + "-minimized");
                WindowState = WindowState.Normal;
                await Task.Delay(80);
                Capture(label + "-unminimized");
                _isRecording = false;
                ShowStatePreview("processing");
                await Task.Delay(80);
                Capture(label + "-processing");
                Hide();
                await Task.Delay(80);
                Capture(label + "-processing-hidden");
                Show();
                await Task.Delay(80);
                Capture(label + "-processing-restored");
                _isProcessing = false;
                SetReadyState();
                Hide();
                Show();
                await Task.Delay(80);
                Capture(label + "-stopped-restored");
            }
        }
        finally
        {
            _isRecording = false;
            _isProcessing = false;
            StopWaveformAnimation();
            _themeService.ApplyDiagnostic(originalTheme, originalReducedMotion);
        }
        Dispose();
        Capture("disposed");
        System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(outputPath))!);
        await System.IO.File.WriteAllTextAsync(outputPath, System.Text.Json.JsonSerializer.Serialize(
            new { schema = "egoist.voice.capsule-animation-lifecycle/v1", observations,
                noCaptureOrTranscription = true, diagnosticDelayMs = 80 },
            new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
    }
}
