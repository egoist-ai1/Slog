using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Egoist.Voice.Controls;
using Egoist.Voice.Core;
using Egoist.Voice.Services;
using Microsoft.Win32;

namespace Egoist.Voice;

public partial class MainWindow : Window, IDisposable
{
    private static readonly SolidColorBrush ActiveDiscBrush = FrozenBrush("#D7FF3C");
    private static readonly SolidColorBrush SuccessDiscBrush = FrozenBrush("#00000000");
    private static readonly SolidColorBrush CapsuleInkBrush = FrozenBrush("#141416");
    private static readonly SolidColorBrush CapsuleRimBrush = FrozenBrush("#26262A");
    private static readonly SolidColorBrush CapsuleTextBrush = FrozenBrush("#F5F5F2");
    private SolidColorBrush IdleBorderBrush => CapsuleRimBrush;
    private System.Windows.Media.Brush ActiveBorderBrush => CapsuleRimBrush;
    private SolidColorBrush SurfaceBrush => CapsuleInkBrush;
    private SolidColorBrush PrimaryTextBrush => CapsuleTextBrush;
    private static readonly SolidColorBrush CapsuleMutedBrush = FrozenBrush("#B5B3AD");
    private SolidColorBrush AccentBrush => ActiveDiscBrush;
    // Капсула всегда чёрная, поэтому берём янтарь тёмной темы (значение AppWarningBrush из Themes/Dark.xaml):
    // контраст #F59E0B на #000000 = 9,8:1 (L = 0,439; (0,439 + 0,05) / (0 + 0,05)), порог 4,5:1.
    private static readonly SolidColorBrush CapsuleErrorBrush = FrozenBrush("#F59E0B");
    private SolidColorBrush ErrorBrush => CapsuleErrorBrush;
    private System.Windows.Media.Brush ErrorBorderBrush => CapsuleInkBrush;
    private SolidColorBrush ProgressTrackBrush => ThemeBrush("AppMeterTrackBrush");

    private readonly IAudioCaptureService _audioCapture;
    private readonly CaptureOperationQueue _captureOperations;
    private volatile AudioCaptureState _captureState = new(null, "Микрофон", false, false, false);
    private volatile IReadOnlyList<MicrophoneDeviceInfo> _captureDevices = Array.Empty<MicrophoneDeviceInfo>();
    private Task _captureInitializationTask = Task.CompletedTask;
    private Task? _captureRefreshTask;
    private Task? _inventoryNotificationTask;
    private Task? _captureCancelTask;
    private Task? _disposeTask;
    // Идёт старт хотя бы одной записи: считается по записям, а не общим флагом.
    private bool _isStartingCapture => _activeTakes.Any(take => take.Phase == TakePhase.Starting);
    private int _captureChangeCount;
    private bool _isChangingCapture => _captureChangeCount > 0;
    private bool _isCancellingCapture;
    private readonly ITranscriptionService _transcription;
    private readonly DictationDeliveryService _delivery;
    private readonly IModelManager _modelManager;
    private readonly CapsulePositionService _positionService = new();
    private nint _capsuleMonitor;
    private CapsuleAnchor? _manualAnchor;
    private readonly DictationSettingsService _settingsService;
    private readonly AppThemeService _themeService;
    private readonly RecentRecordingHistoryService _recentRecordings;
    private readonly FeedbackSoundService _sounds;
    private readonly CancelKeyWatcher? _cancelKey;
    private readonly MainWindowInteractionHooks _interactionHooks;
    private TranscriptPostProcessor _postProcessor = new();
    internal void UseCorrections(PersonalCorrections corrections) =>
        _postProcessor = _postProcessor.WithCorrections(corrections);
    private bool _saveRecentRecordings;

    // Голосовая команда «переведи …»: локальный переводчик EGOIST (HY-MT1.5).
    private readonly TranslatorClient _translator = new();
    private readonly ActivationSettingsService _activationSettings = new();
    private readonly DispatcherTimer _hideTimer = new();
    private readonly DispatcherTimer _idleMemoryTimer = new() { Interval = TimeSpan.FromMinutes(3) };
    private readonly DispatcherTimer _idleWorkingSetTimer = new(DispatcherPriority.ApplicationIdle)
        { Interval = TimeSpan.FromSeconds(15) };
    private readonly CancellationTokenSource _lifetimeCancellation = new();
    private Task? _translationWarmupTask;
    private readonly PushToTalkCoordinator _pushToTalk = new();
    private Storyboard _exitStoryboard = null!;
    private Storyboard _exitReducedStoryboard = null!;
    private GlobalHotkeyService? _hotkey;
    private KeyboardShortcut? _keyboardShortcut;
    private MousePushToTalkService? _mouseHotkey;
    private ForegroundApplicationMonitor? _keyboardForeground;
    private MouseActivationButtons _mouseButtons;
    private ActivationConfiguration _activationConfiguration = ActivationConfiguration.Default;
    private DateTime _recordingStartedUtc;
    private double _wavePhase;
    private double _audioLevelCurrent;
    private volatile float _audioLevelTarget;
    private double _timbreBassCurrent;
    private volatile float _timbreBassTarget;
    private double _timbreTrebleCurrent;
    private volatile float _timbreTrebleTarget;
    private bool _positionInitialized;
    private bool _hideRequested;
    private bool _forceHideAfterCancellation;
    private bool _isRecording;
    private bool _announceModelDownloads;
    private bool _backgroundDownloadAnnounced;
    private bool _displayingBackgroundModelProgress;
    private ModelTransferProgress? _lastModelProgress;
    private bool _disposed;
    private bool _waveRendering;
    private bool _activationCaptureActive;
    private CapsuleVisualStateKind? _lastVisualStateKind;
    private string? _lastAnnouncement;
    private bool IsReducedMotion => _themeService.ReducedMotion;

    /// <summary>Window width up to and including 1.6.5, used to re-centre positions saved back then.</summary>
    private const double LegacyWindowWidth = 242;

    public MainWindow(
        IAudioCaptureService audioCapture,
        ITranscriptionService transcription,
        DictationDeliveryService delivery,
        IModelManager modelManager,
        DictationSettingsService settingsService,
        RecentRecordingHistoryService recentRecordings,
        AppThemeService themeService)
        : this(audioCapture, transcription, delivery, modelManager, settingsService,
            recentRecordings, themeService, interactionHooks: null)
    {
    }

    internal MainWindow(
        IAudioCaptureService audioCapture,
        ITranscriptionService transcription,
        DictationDeliveryService delivery,
        IModelManager modelManager,
        DictationSettingsService settingsService,
        RecentRecordingHistoryService recentRecordings,
        AppThemeService themeService,
        MainWindowInteractionHooks? interactionHooks)
    {
        _cancelKey = interactionHooks is null ? new CancelKeyWatcher() : null;
        _interactionHooks = interactionHooks ?? new(
            NativeMethods.GetForegroundWindow, _cancelKey!.Arm, _cancelKey!.Disarm,
            () => System.Windows.MessageBox.Show(
                "Текущая диктовка будет отменена, а её аудиобуфер очищен. Сменить микрофон?",
                "Смена микрофона", MessageBoxButton.YesNo, MessageBoxImage.Warning,
                MessageBoxResult.No) == MessageBoxResult.Yes, InspectFieldAsync);
        InitializeComponent();
        _audioCapture = audioCapture;
        _captureOperations = new(audioCapture);
        _transcription = transcription;
        _delivery = delivery;
        _modelManager = modelManager;
        _settingsService = settingsService;
        _recentRecordings = recentRecordings;
        _themeService = themeService;
        _sounds = new FeedbackSoundService(_audioCapture.SuppressFeedbackAudio);
        _exitStoryboard = (Storyboard)Resources["ExitStoryboard"];
        _exitReducedStoryboard = (Storyboard)Resources["ExitReducedStoryboard"];
        _themeService.ThemeChanged += OnCapsuleThemeChanged;
        ApplyDictationSettings();

        BuildWaveform();
        InitializeMotionRate();
        _audioCapture.LevelChanged += OnAudioLevelChanged;
        _audioCapture.TimbreChanged += OnAudioTimbreChanged;
        _audioCapture.StateChanged += OnAudioCaptureStateChanged;
        if (_audioCapture is AudioCaptureService concreteCapture)
        {
            concreteCapture.EmitIdleLevels = false;
            if (_transcription is RussianSpeechQualityService { SupportsLivePreview: true } speech)
            {
                _livePreview = new(speech.OpenLiveSession, concreteCapture.ReadLiveSamples);
                OpenInlineField = InlineDictation.Open;
            }
        }
        var capturePreference = _settingsService.Load();
        _captureState = new(capturePreference.CaptureDeviceId, "Микрофон",
            capturePreference.IsCapturePaused, false, false);
        _pushToTalk.SetPaused(capturePreference.IsCapturePaused);
        _captureInitializationTask = InitializeCaptureSnapshotAsync();
        _modelManager.ProgressChanged += OnModelProgressChanged;
        ((Storyboard)Resources["EnterStoryboard"]).Completed += (_, _) => RestoreShellRest();
        ((Storyboard)Resources["EnterReducedStoryboard"]).Completed += (_, _) => RestoreShellRest();
        _exitStoryboard.Completed += OnExitStoryboardCompleted;
        _exitReducedStoryboard.Completed += OnExitStoryboardCompleted;
        _hideTimer.Tick += (_, _) =>
        {
            _hideTimer.Stop();
            if (!_isRecording && !_isProcessing)
            {
                HideCapsuleAnimated();
            }
        };
        _idleMemoryTimer.Tick += async (_, _) =>
        {
            _idleMemoryTimer.Stop();
            if (_disposed || _isRecording || _isProcessing || _activeTakes.Count > 0 ||
                !_currentTextSettings.UnloadFormatterOnIdle)
            {
                return;
            }
            if (_transcription is RussianSpeechQualityService quality)
            {
                await quality.UnloadFormatterIfIdleAsync(_lifetimeCancellation.Token);
            }
        };
        _idleWorkingSetTimer.Tick += (_, _) =>
        {
            _idleWorkingSetTimer.Stop();
            if (CanCheckIdleWorkingSet && !IsCaptureOperationPending
                && _modelWarmupTask is not { IsCompleted: false }
                && System.Windows.Application.Current?.Windows.OfType<SettingsWindow>()
                    .Any(window => window.IsVisible && window.WindowState != WindowState.Minimized) != true)
                IdleWorkingSet.TryReduce();
        };

        SourceInitialized += (_, _) =>
        {
            AppLog.Write("Capsule SourceInitialized");
            NativeMethods.MakeWindowNonActivating(new WindowInteropHelper(this).Handle);
            InitializeCapsulePosition();
        };

        // Without this the capsule stays on a monitor that no longer exists — the previous
        // clamp only ran on the next show, which may never come if the capsule is off-screen.
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        if (_cancelKey is not null) _cancelKey.Cancelled += OnCancelKeyPressed;
        Loaded += (_, _) =>
        {
            AppLog.Write("Capsule Loaded");
        };
    }

    public event EventHandler? ActivationBindingChanged;

    /// <summary>Почему запрошенная кнопка запуска не подключилась; null, если всё как выбрано. В настройки не пишется.</summary>
    public string? ActivationFallbackNotice { get; private set; }
    public event EventHandler<AudioCaptureStateChangedEventArgs>? AudioCaptureStateChanged;

    public event EventHandler<TranslationEngineHealthChangedEventArgs> TranslationEngineHealthChanged
    {
        add => _translator.HealthChanged += value;
        remove => _translator.HealthChanged -= value;
    }

    public event EventHandler<AppThemeChangedEventArgs> ThemeChanged
    {
        add => _themeService.ThemeChanged += value;
        remove => _themeService.ThemeChanged -= value;
    }

    internal ActivationConfiguration CurrentActivationConfiguration => _activationConfiguration;

    public ActivationBinding CurrentActivationBinding => _activationConfiguration.Binding;

    public KeyboardShortcut? CurrentCustomShortcut => _activationConfiguration.CustomShortcut;
    public MouseActivationButtons CurrentMouseButtons => ActivationBindingInfo.MouseButtons(_activationConfiguration);
    public bool HasKeyboardActivation => ActivationBindingInfo.Keyboard(_activationConfiguration) is not null;

    public string CurrentActivationDisplayName => ActivationBindingInfo.DisplayName(_activationConfiguration);

    public AudioCaptureState CurrentAudioCaptureState => _captureState;

    public bool IsCaptureOperationPending => _isStartingCapture || _isChangingCapture ||
        _isCancellingCapture || !_captureInitializationTask.IsCompleted || _disposed;

    public bool CanStartRecording => !_disposed && !CurrentAudioCaptureState.IsUserPaused &&
        !_isChangingCapture && !_isCancellingCapture && !_activeTakes.Any(take => take.IsHeld);

    public IReadOnlyList<MicrophoneDeviceInfo> CaptureDevices => _captureDevices;

    public float CurrentAudioLevel => _audioLevelTarget;

    /// <summary>Включает 50 Гц доставку уровня микрофона в простое, только пока открыта вкладка «Аудио».</summary>
    internal void SetAudioLevelMonitoringActive(bool active)
    {
        if (_audioCapture is AudioCaptureService concreteCapture)
        {
            concreteCapture.EmitIdleLevels = active;
        }
    }

    public bool IsRecording => _isRecording;

    public bool IsProcessing => _isProcessing;

    public bool AreRecognitionModelsReady => _transcription is RussianSpeechQualityService quality
        ? quality.PrimaryAvailable && (!quality.FormatSpeechPunctuation || quality.FormattingAvailable)
        : _modelManager.AreAllModelsReady;
    public bool IsPrimaryEngineLoaded => _transcription is RussianSpeechQualityService quality
        ? quality.PrimaryAvailable
        : _modelManager.AreAllModelsReady;
    public bool IsFormattingEngineLoaded => _transcription is RussianSpeechQualityService quality &&
        quality.FormattingAvailable;
    public bool CanUnloadSpeechFormatter => _transcription is RussianSpeechQualityService { CanUnloadFormatter: true };
    public bool IsFormattingParked => _transcription is RussianSpeechQualityService quality &&
        quality.FormattingParked;
    public bool IsRecognitionReadyForDisplay => AreRecognitionModelsReady ||
        (_transcription is RussianSpeechQualityService quality && quality.PrimaryAvailable && quality.FormattingParked);
    public bool IsSpeechFormattingUnavailable => _transcription is RussianSpeechQualityService quality &&
        quality.PrimaryAvailable && quality.FormatSpeechPunctuation && !quality.FormattingAvailable && !quality.FormattingParked;

    public async Task<bool> OptimizeMemoryAsync()
    {
        if (_disposed || _isRecording || _isProcessing || _activeTakes.Count > 0)
        {
            return false;
        }
        var unloaded = false;
        if (_transcription is RussianSpeechQualityService quality)
        {
            unloaded = await quality.UnloadFormatterIfIdleAsync(_lifetimeCancellation.Token);
        }
        await Task.Run(RussianSpeechQualityService.CompactLargeObjectHeap);
        return unloaded;
    }

    public ModelTransferProgress? RecognitionModelProgress =>
        !IsRecognitionReadyForDisplay && _tinyLoadProgress is not null ? _tinyLoadProgress : _modelManager.CurrentProgress;

    public TranslationEngineHealth CurrentTranslationEngineHealth => _translator.CurrentHealth;

    public RecentRecordingHistoryService RecentRecordings => _recentRecordings;

    public AppTheme ThemePreference => _themeService.Preference;

    public EffectiveAppTheme EffectiveTheme => _themeService.EffectiveTheme;

    public bool ReducedMotion => _themeService.ReducedMotion;

    public Task<TranslationEngineHealth> RefreshTranslationEngineAsync() =>
        _translator.EnsureReadyAsync(_lifetimeCancellation.Token);

    public void BeginTranslationEngineWarmup()
    {
        if (VoiceRuntimeProfile.IsPortable) return;
        _translationWarmupTask ??= WarmTranslationEngineAsync();
    }

    public void PreviewFeedbackSound() => PlayFeedback(FeedbackSound.RecordingStarted, preview: true);

    private async Task WarmTranslationEngineAsync()
    {
        try
        {
            _ = await _translator.EnsureReadyAsync(_lifetimeCancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_lifetimeCancellation.IsCancellationRequested)
        {
            // Normal application shutdown owns this cancellation.
        }
    }

    private void RefreshCaptureSnapshot()
    {
        // This method is called exclusively by the native-operation worker.
        _captureState = _audioCapture.GetState();
        _captureDevices = _audioCapture.GetCaptureDevices().ToArray();
    }

    private async Task InitializeCaptureSnapshotAsync()
    {
        try
        {
            await _captureOperations.RunAsync(RefreshCaptureSnapshot, _lifetimeCancellation.Token);
            if (!_disposed) _pushToTalk.SetPaused(_isChangingCapture || CurrentAudioCaptureState.IsUserPaused);
        }
        catch (OperationCanceledException) when (_lifetimeCancellation.IsCancellationRequested) { }
        catch (Exception exception) { AppLog.Write("Microphone inventory initialization failed", exception); }
    }

    public Task RefreshCaptureDevicesAsync()
    {
        if (_disposed) return Task.CompletedTask;
        return _captureRefreshTask is { IsCompleted: false } ? _captureRefreshTask :
            _captureRefreshTask = InitializeCaptureSnapshotAsync();
    }

    private Task RunCaptureOperationAsync(Action operation, CancellationToken cancellationToken = default) =>
        _captureOperations.RunAsync(() =>
        {
            try { operation(); }
            finally { RefreshCaptureSnapshot(); }
        }, cancellationToken);

    private Task<T> RunCaptureOperationAsync<T>(Func<Task<T>> operation,
        CancellationToken cancellationToken = default, bool cleanup = false) =>
        _captureOperations.RunAsync(async () =>
        {
            try { return await operation().ConfigureAwait(false); }
            finally { RefreshCaptureSnapshot(); }
        }, cancellationToken, cleanup);

    public async Task<bool> SelectMicrophoneAsync(string? deviceId)
    {
        if (_disposed) return false;
        if ((_isRecording || _isStartingCapture) && !_interactionHooks.ConfirmDeviceSwitch()) return false;
        _pushToTalk.SetPaused(true);
        _captureChangeCount++;
        try
        {
            if (_isRecording || _isStartingCapture || _isProcessing) await RequestCancel(all: true, preserve: true);
            await RunCaptureOperationAsync(() => _audioCapture.SelectCaptureDevice(deviceId), _lifetimeCancellation.Token);
            if (_disposed) return false;
            PersistAudioSettings();
            _pushToTalk.SetPaused(CurrentAudioCaptureState.IsUserPaused);
            return true;
        }
        finally
        {
            _captureChangeCount--;
            if (!_disposed) _pushToTalk.SetPaused(_isChangingCapture || CurrentAudioCaptureState.IsUserPaused);
        }
    }

    public async Task SetMicrophonePausedAsync(bool paused)
    {
        if (_disposed) return;
        _recentRecordings.StopPlayback();
        // Disable new intent immediately, rather than after a slow driver join/open.
        _pushToTalk.SetPaused(true);
        _captureChangeCount++;
        try
        {
            if (paused && (_isRecording || _isStartingCapture || _isProcessing)) await RequestCancel(all: true, preserve: true);
            await RunCaptureOperationAsync(paused ? _audioCapture.PauseMonitoring : _audioCapture.ResumeMonitoring,
                _lifetimeCancellation.Token);
            if (!_disposed) PersistAudioSettings();
        }
        finally
        {
            _captureChangeCount--;
            if (!_disposed) _pushToTalk.SetPaused(_isChangingCapture || CurrentAudioCaptureState.IsUserPaused);
        }
    }

    public void SetActivationCaptureActive(bool active)
    {
        _activationCaptureActive = active;
        if (active)
        {
            _pushToTalk.Reset();
        }
    }

    public void InitializeHotkey()
    {
        var handle = new WindowInteropHelper(this).EnsureHandle();
        AppLog.Write($"InitializeHotkey handle=0x{handle:X}");
        NativeMethods.MakeWindowNonActivating(handle);

        var requested = _activationSettings.Load();
        if (TryApplyActivationBinding(requested, persist: false, out var error))
        {
            return;
        }

        AppLog.Write($"Requested activation binding unavailable: {error}");
        // До fallback: событие ActivationBindingChanged срабатывает внутри TryApplyActivationBinding.
        ActivationFallbackNotice = ActivationBindingInfo.FallbackNotice(ActivationBindingInfo.DisplayName(requested), error);
        foreach (var fallback in new[] { ActivationBinding.Mouse5, ActivationBinding.Keyboard })
        {
            if (TryApplyActivationBinding(requested.WithBinding(fallback), persist: false, out _))
            {
                return;
            }
        }

        ActivationFallbackNotice = null;
        throw new InvalidOperationException("Не удалось подключить ни Mouse 5, ни Ctrl + Alt + Space.");
    }

    public bool TrySetActivationBinding(ActivationBinding binding, out string? error) =>
        TryApplyActivationBinding(_activationConfiguration.WithBinding(binding), persist: true, out error);

    public bool TrySetCustomShortcut(KeyboardShortcut shortcut, out string? error) =>
        TryApplyActivationBinding(
            _activationConfiguration with
            {
                Binding = _activationConfiguration.Binding == ActivationBinding.CustomMouse
                    ? ActivationBinding.CustomMouse : ActivationBinding.CustomKeyboard,
                CustomShortcut = shortcut
            },
            persist: true,
            out error);

    public bool TrySetMouseButtons(MouseActivationButtons buttons, bool keepKeyboard, out string? error) =>
        TryApplyActivationBinding(new ActivationConfiguration(ActivationBinding.CustomMouse,
            keepKeyboard ? ActivationBindingInfo.Keyboard(_activationConfiguration) ??
                _activationConfiguration.CustomShortcut ?? KeyboardShortcut.Default : null,
            buttons), persist: true, out error);

    private bool TryApplyActivationBinding(ActivationConfiguration configuration, bool persist, out string? error)
    {
        var previousConfiguration = _activationConfiguration;
        var settingsChanged = false;
        var desiredKeyboard = ActivationBindingInfo.Keyboard(configuration);
        var desiredMouse = ActivationBindingInfo.MouseButtons(configuration);
        var listenForClick = _livePreview is not null;
        GlobalHotkeyService? createdKeyboard = null;
        MousePushToTalkService? createdMouse = null;
        try
        {
            if (configuration.Binding == ActivationBinding.CustomKeyboard && desiredKeyboard is not { IsValid: true })
            {
                throw new InvalidDataException("Сначала задайте пользовательскую горячую клавишу.");
            }
            if (configuration.Binding == ActivationBinding.CustomMouse &&
                (!ActivationBindingInfo.AreMouseButtonsValid(desiredMouse) || desiredKeyboard is { IsValid: false }))
                throw new InvalidDataException("Выберите хотя бы одну кнопку мыши.");

            if (desiredKeyboard is not null && (_hotkey is null || _keyboardShortcut != desiredKeyboard))
            {
                var handle = new WindowInteropHelper(this).EnsureHandle();
                createdKeyboard = new GlobalHotkeyService(handle, desiredKeyboard.Value);
                createdKeyboard.Pressed += OnHotkeyPressed;
                createdKeyboard.Released += OnHotkeyReleased;
            }

            if ((listenForClick || desiredMouse != MouseActivationButtons.None) && (_mouseHotkey is null || _mouseButtons != desiredMouse))
            {
                createdMouse = new MousePushToTalkService(desiredMouse, allowClickOnly: listenForClick);
                createdMouse.Pressed += OnMouseHotkeyPressed;
                createdMouse.CanStartGameChat = CanStartGameChat;
                createdMouse.FieldClicked += OnFieldClicked;
                createdMouse.FieldDragged += OnFieldDragged;
                createdMouse.Released += OnMouseHotkeyReleased;
            }

            // Persist before swapping live hooks. If the atomic settings write fails,
            // the existing working binding remains untouched.
            if (persist)
            {
                _activationSettings.Save(configuration);
                settingsChanged = true;
            }

            var oldKeyboard = _hotkey;
            var oldMouse = _mouseHotkey;
            if (createdKeyboard is not null)
            {
                _hotkey = createdKeyboard;
                _keyboardShortcut = desiredKeyboard;
                createdKeyboard = null;
            }
            if (createdMouse is not null)
            {
                _mouseHotkey = createdMouse;
                _mouseButtons = desiredMouse;
                createdMouse = null;
            }

            if (desiredKeyboard is null && oldKeyboard is not null)
            {
                oldKeyboard.Pressed -= OnHotkeyPressed;
                oldKeyboard.Released -= OnHotkeyReleased;
                oldKeyboard.Dispose();
                _hotkey = null;
                _keyboardShortcut = null;
            }
            else if (desiredKeyboard is not null && oldKeyboard is not null && !ReferenceEquals(oldKeyboard, _hotkey))
            {
                oldKeyboard.Pressed -= OnHotkeyPressed;
                oldKeyboard.Released -= OnHotkeyReleased;
                oldKeyboard.Dispose();
            }
            if (!listenForClick && desiredMouse == MouseActivationButtons.None && oldMouse is not null)
            {
                oldMouse.Pressed -= OnMouseHotkeyPressed;
                oldMouse.Released -= OnMouseHotkeyReleased;
                oldMouse.Dispose();
                _mouseHotkey = null;
                _mouseButtons = MouseActivationButtons.None;
            }
            else if (oldMouse is not null && !ReferenceEquals(oldMouse, _mouseHotkey))
            {
                oldMouse.Pressed -= OnMouseHotkeyPressed;
                oldMouse.Released -= OnMouseHotkeyReleased;
                oldMouse.Dispose();
            }

            _pushToTalk.Reset();
            // Если мышь включена, её поток уже наблюдает за сменой активного окна.
            if (_mouseHotkey is null && _keyboardForeground is null && _cancelKey is not null)
            {
                _keyboardForeground = new ForegroundApplicationMonitor();
                _keyboardForeground.Start();
            }
            else if (_mouseHotkey is not null)
            {
                _keyboardForeground?.Dispose();
                _keyboardForeground = null;
            }
            _activationConfiguration = configuration;
            if (persist)
            {
                // Пользователь сам выбрал кнопку: прежнее предупреждение больше не нужно.
                ActivationFallbackNotice = null;
            }
            ActivationBindingChanged?.Invoke(this, EventArgs.Empty);
            AppLog.Write($"Activation binding changed: {ActivationBindingInfo.DisplayName(configuration)}");
            error = null;
            return true;
        }
        catch (Exception exception)
        {
            if (settingsChanged)
            {
                try
                {
                    _activationSettings.Save(previousConfiguration);
                }
                catch (Exception rollbackException)
                {
                    AppLog.Write("Activation settings rollback failed", rollbackException);
                }
            }
            if (createdKeyboard is not null)
            {
                createdKeyboard.Pressed -= OnHotkeyPressed;
                createdKeyboard.Released -= OnHotkeyReleased;
                createdKeyboard.Dispose();
            }
            if (createdMouse is not null)
            {
                createdMouse.Pressed -= OnMouseHotkeyPressed;
                createdMouse.Released -= OnMouseHotkeyReleased;
                createdMouse.Dispose();
            }
            error = exception.Message;
            AppLog.Write($"Activation binding rejected: {ActivationBindingInfo.DisplayName(configuration)}", exception);
            return false;
        }
    }

    private void OnHotkeyPressed(object? sender, PushToTalkEventArgs args)
    {
        if (_activationCaptureActive)
        {
            return;
        }
        BeginPushToTalk(PushToTalkSource.Keyboard, args.PressTimestamp, args.Target);
    }

    private async void OnHotkeyReleased(object? sender, PushToTalkEventArgs args)
    {
        if (_activationCaptureActive)
        {
            return;
        }
        await EndPushToTalkAsync(PushToTalkSource.Keyboard, args.ReleaseTimestamp);
    }

    private void OnMouseHotkeyPressed(object? sender, PushToTalkEventArgs args)
    {
        if (_activationCaptureActive)
        {
            return;
        }
        BeginPushToTalk(PushToTalkSource.Mouse, args.PressTimestamp, args.Target);
    }

    private async void OnMouseHotkeyReleased(object? sender, PushToTalkEventArgs args)
    {
        if (_activationCaptureActive)
        {
            return;
        }
        await EndPushToTalkAsync(PushToTalkSource.Mouse, args.ReleaseTimestamp);
    }

    private void BeginPushToTalk(PushToTalkSource source, long pressTimestamp, PressTarget? target)
    {
        if (target is { Process: > 0 } address && GameForegroundPolicy.Describe(address.Process).IsGame &&
            (!RememberClicks || !CanStartGameChat(address) || LatestClick()?.Usable != true)) return;
        // Нажатие во время распознавания прошлой фразы разрешено: у каждой записи свой TakeContext.
        if (_disposed || _isChangingCapture || _isCancellingCapture || CurrentAudioCaptureState.IsUserPaused)
        {
            LogPushToTalkDropped(source, "capture busy or paused");
            return;
        }
        if (!_pushToTalk.Press(source))
        {
            LogPushToTalkDropped(source, "coordinator rejected the press");
            return;
        }
        if (!CanStartRecording)
        {
            LogPushToTalkDropped(source, "cannot start recording");
            return;
        }

        var press = pressTimestamp != 0 ? pressTimestamp : Stopwatch.GetTimestamp();
        // Хвост прежней записи ещё пишется или её старт ждёт в очереди: обрезаем его по нажатию
        // сразу, минуя очередь, иначе начало новой фразы уйдёт в старую запись.
        if (_activeTakes.Any(take => !take.CaptureReleased.Task.IsCompleted))
        {
            try { _audioCapture.CapTail(press); }
            catch (Exception exception) { AppLog.Write("CapTail failed", exception); }
        }
        _ = StartRecordingAsync(press, target);
    }

    private long _lastPushDropLogTimestamp;

    /// <summary>Причина отброшенного нажатия: только флаги и числа, не чаще раза в секунду.</summary>
    private void LogPushToTalkDropped(PushToTalkSource source, string reason)
    {
        var now = Stopwatch.GetTimestamp();
        if (_lastPushDropLogTimestamp != 0 && PushToTalkTiming.ElapsedMs(_lastPushDropLogTimestamp, now) < 1000)
        {
            return;
        }

        _lastPushDropLogTimestamp = now;
        AppLog.Write($"push-to-talk press dropped ({source}): {reason}; disposed={_disposed}, " +
                     $"changing={_isChangingCapture}, cancelling={_isCancellingCapture}, " +
                     $"paused={CurrentAudioCaptureState.IsUserPaused}, " +
                     $"heldTakes={_activeTakes.Count(take => take.IsHeld)}, activeTakes={_activeTakes.Count}");
    }

    private void OnAudioCaptureStateChanged(object? sender, AudioCaptureStateChangedEventArgs change)
    {
        if (_disposed) return;
        _captureState = change.State;
        if (change.State.IsUserPaused) ForgetClickedField();
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(() => HandleAudioCaptureStateChanged(change));
            return;
        }
        HandleAudioCaptureStateChanged(change);
    }

    private void HandleAudioCaptureStateChanged(AudioCaptureStateChangedEventArgs change)
    {
        if (_disposed) return;
        // A newer worker snapshot must not be overwritten by an older queued notification.
        change = change with { State = CurrentAudioCaptureState };
        _pushToTalk.SetPaused(_isChangingCapture || change.State.IsUserPaused);
        if (change.ActiveTakeCancelled)
        {
            // Записи, у которых звук уже получен и распознаётся, не трогаем: у них нет живого захвата.
            foreach (var take in _activeTakes.Where(take => take.Phase is TakePhase.Starting or TakePhase.Recording).ToArray())
                CancelTake(take);
            _isRecording = false;
            ShowError("Запись отменена");
        }
        if (change.Kind == AudioCaptureChangeKind.DeviceUnavailable)
        {
            PersistAudioSettings();
        }
        AudioCaptureStateChanged?.Invoke(this, change);
        if ((change.Kind is AudioCaptureChangeKind.InventoryChanged or AudioCaptureChangeKind.DefaultDeviceChanged) &&
            _inventoryNotificationTask is not { IsCompleted: false })
            _inventoryNotificationTask = RefreshCaptureDevicesAndNotifyAsync(change);
    }

    private async Task RefreshCaptureDevicesAndNotifyAsync(AudioCaptureStateChangedEventArgs change)
    {
        try
        {
            await RefreshCaptureDevicesAsync();
            if (!_disposed) AudioCaptureStateChanged?.Invoke(this, change with { State = CurrentAudioCaptureState });
        }
        catch (Exception exception) { AppLog.Write("Microphone inventory refresh failed", exception); }
    }

    private void PersistAudioSettings()
    {
        var state = CurrentAudioCaptureState;
        _settingsService.Save(_settingsService.Load() with
        {
            CaptureDeviceId = state.SelectedDeviceId,
            IsCapturePaused = state.IsUserPaused
        });
    }

    private async Task EndPushToTalkAsync(PushToTalkSource source, long releaseTimestamp)
    {
        if (_pushToTalk.Release(source) && _isRecording)
        {
            await EndRecordingAsync(releaseTimestamp != 0 ? releaseTimestamp : Stopwatch.GetTimestamp());
        }
    }

    public void ShowReadyBriefly()
    {
        SetReadyState();
        ShowCapsule();
        ScheduleHide();
    }

    public void ShowListeningPreview()
    {
        PrepareListeningPreview();
        ShowCapsule();
    }

    internal void RenderOffscreenPreview(string outputPath)
    {
        PrepareListeningPreview();
        var surface = (FrameworkElement)Content;
        var size = new System.Windows.Size(Width, Height);
        surface.Measure(size);
        surface.Arrange(new Rect(size));
        RenderPreview(outputPath, surface);
    }

    private void PrepareListeningPreview()
    {
        _isRecording = true;
        SetListeningState();

        _recordingStartedUtc = DateTime.UtcNow;
        _audioLevelTarget = 0.72f;
        _timbreBassTarget = 0.55f;
        _timbreTrebleTarget = 0.45f;
        lock (_spectrumFrameGate) _spectrumFrame = new VoiceSpectrum(0.9f, 0.56f, 0.93f, 0.36f, 0.72f, 0.42f, 0.5f, 0.2f);
        for (var frame = 0; frame < 18; frame++)
        {
            AnimateWaveformFrame();
        }

        EnforceRecordingDurationLimit();
    }

    public void ShowStatePreview(string state)
    {
        switch (state.ToLowerInvariant())
        {
            case "ready":
                SetReadyState();
                ShowCapsule();
                break;
            case "listening":
                ShowListeningPreview();
                break;
            case "tail-full":
            case "tail-half":
                // Статичный кадр дуги хвоста: полная окружность и середина сжатия.
                ShowListeningPreview();
                _isFinishingTail = true;
                TailArc.StrokeDashOffset = state.EndsWith("half", StringComparison.OrdinalIgnoreCase) ? 30 : 0;
                TailArc.Visibility = Visibility.Visible;
                break;
            case "processing":
            case "recognizing":
                _isProcessing = true;
                SetProcessingState("Распознаю", null);
                break;
            case "success-unformatted":
                ShowSuccess("Вставлено без оформления");
                break;
            case "success":
                ShowSuccess();
                break;
            case "clipboard":
                ShowClipboardFallback();
                break;
            case "field-changed":
                ShowClipboardFallback(ManualPasteCause.FocusChanged);
                break;
            case "check-paste":
                ShowClipboardFallback(ManualPasteCause.CheckResult);
                break;
            case "wait-field":
                SetProcessingState("Жду возврата поля", null);
                break;
            case "error":
                ShowError("Не услышал");
                break;
            case "download":
                SetModelTransferState(new ModelTransferProgress(
                    "GigaAM v4 · ядро", 1, 5, ModelTransferStage.Downloading,
                    133_978_319, 318_995_997, 42, 14, 38_000_000, TimeSpan.FromSeconds(5)));
                break;
            default:
                ShowListeningPreview();
                break;
        }
    }

    public void RenderPreview(string outputPath) => RenderPreview(outputPath, this);

    private void RenderPreview(string outputPath, FrameworkElement surface)
    {
        // RenderTargetBitmap can sample separate animated WPF layers between
        // composition ticks. Freeze diagnostic previews on one coherent frame;
        // this path is used only by visual QA and never changes runtime motion.
        StopStateAnimations();
        ((Storyboard)Resources["EnterStoryboard"]).Stop(this);
        _exitStoryboard.Stop(this);
        _exitReducedStoryboard.Stop(this);
        ((Storyboard)Resources["EnterReducedStoryboard"]).Stop(this);
        CapsuleBody.BeginAnimation(FrameworkElement.WidthProperty, null);
        CapsuleBody.Width = _capsuleWidthTarget;
        CapsuleShell.Opacity = 1;
        ShellScale.ScaleX = 1;
        ShellScale.ScaleY = 1;
        ShellTranslate.X = 0;
        ShellTranslate.Y = 0;
        CenterContent.Opacity = 1;
        StateContentTranslate.X = 0;
        surface.UpdateLayout();
        var dpi = VisualTreeHelper.GetDpi(surface);
        var bitmap = new RenderTargetBitmap(
            (int)Math.Ceiling(surface.ActualWidth * dpi.DpiScaleX),
            (int)Math.Ceiling(surface.ActualHeight * dpi.DpiScaleY),
            dpi.PixelsPerInchX,
            dpi.PixelsPerInchY,
            PixelFormats.Pbgra32);
        bitmap.Render(surface);

        var directory = Path.GetDirectoryName(Path.GetFullPath(outputPath));
        if (directory is not null)
        {
            Directory.CreateDirectory(directory);
        }
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(outputPath);
        encoder.Save(stream);
    }

    public Action? RequestOpenSettings { get; set; }
    public Action? RequestOpenHistory { get; set; }
    public Action? RequestExit { get; set; }

    private void RootBorder_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (FindVisualParent<System.Windows.Controls.Button>(e.OriginalSource as DependencyObject) is not null)
        {
            return;
        }

        if (e.ClickCount >= 2)
        {
            e.Handled = true;
            RequestOpenSettings?.Invoke();
            return;
        }

        e.Handled = true;
        var handle = new WindowInteropHelper(this).Handle;
        _capsuleMonitor = 0;
        NativeMethods.BeginWindowDrag(handle);
        KeepCapsuleOnScreen();
        _manualAnchor = NativeMethods.ReadAnchor(handle);
        ApplyMotionFrameRate();
        _positionService.Save(Left, Top, Width, _manualAnchor);
        AppLog.Write($"Capsule moved: left={Left:0}, top={Top:0}");
    }

    private void CapsuleContextMenu_OnOpened(object sender, RoutedEventArgs e)
    {
        var settings = _settingsService.Load();
        MenuSpeechPunctuation.IsChecked = settings.FormatSpeechPunctuation;
        MenuUnloadIdle.IsChecked = settings.UnloadFormatterOnIdle;
        MenuUnloadIdle.Visibility = CanUnloadSpeechFormatter ? Visibility.Visible : Visibility.Collapsed;
        MenuUnloadIdle.IsEnabled = settings.FormatSpeechPunctuation;
        MenuUseDictionary.IsChecked = !settings.PreserveSpokenWords;
        MenuFormatWithQwen.Visibility = VoiceRuntimeProfile.IsPortable ? Visibility.Collapsed : Visibility.Visible;
        MenuFormatWithQwen.IsChecked = settings.FormatWithQwen && !settings.PreserveSpokenWords;
        MenuSoundFeedback.IsChecked = _sounds.Enabled;
    }

    private void MenuSettings_OnClick(object sender, RoutedEventArgs e) => RequestOpenSettings?.Invoke();

    private void MenuHistory_OnClick(object sender, RoutedEventArgs e) => RequestOpenHistory?.Invoke();

    private void MenuSpeechPunctuation_OnClick(object sender, RoutedEventArgs e)
    {
        var current = _settingsService.Load();
        _settingsService.Save(current with { FormatSpeechPunctuation = MenuSpeechPunctuation.IsChecked });
        ApplyDictationSettings();
    }

    private void MenuUnloadIdle_OnClick(object sender, RoutedEventArgs e)
    {
        var current = _settingsService.Load();
        _settingsService.Save(current with { UnloadFormatterOnIdle = MenuUnloadIdle.IsChecked });
        ApplyDictationSettings();
    }

    private void MenuUseDictionary_OnClick(object sender, RoutedEventArgs e)
    {
        var useDictionary = MenuUseDictionary.IsChecked;
        var current = _settingsService.Load();
        _settingsService.Save(current with
        {
            PreserveSpokenWords = !useDictionary,
            FormatWithQwen = useDictionary ? current.FormatWithQwen : false
        });
        ApplyDictationSettings();
    }

    private void MenuFormatWithQwen_OnClick(object sender, RoutedEventArgs e)
    {
        if (VoiceRuntimeProfile.IsPortable) return;
        var current = _settingsService.Load();
        _settingsService.Save(current with { FormatWithQwen = MenuFormatWithQwen.IsChecked,
            PreserveSpokenWords = !MenuFormatWithQwen.IsChecked });
        ApplyDictationSettings();
    }

    private void MenuSoundFeedback_OnClick(object sender, RoutedEventArgs e)
    {
        var current = _settingsService.Load();
        _settingsService.Save(current with { SoundFeedback = MenuSoundFeedback.IsChecked });
        ApplyDictationSettings();
    }

    private void MenuHide_OnClick(object sender, RoutedEventArgs e) => HideCapsuleAnimated();

    private void MenuExit_OnClick(object sender, RoutedEventArgs e) => RequestExit?.Invoke();

    private void ShowCapsule()
    {
        if (_forceHideAfterCancellation)
        {
            return;
        }

        var foregroundBefore = NativeMethods.GetForegroundWindow();
        KeepCapsuleOnScreen();
        var wasHiding = _hideRequested;
        _hideRequested = false;
        _forceHideAfterCancellation = false;
        var wasVisible = IsVisible;
        if (!wasVisible)
        {
            _exitStoryboard.Stop(this);
            _exitReducedStoryboard.Stop(this);
        }
        var handle = new WindowInteropHelper(this).Handle;
        if (!IsVisible)
        {
            // Stop() выше снял удержанные значения ухода, но базовые значения могли остаться любыми:
            // до первого кадра входа окно не должно успеть показаться в «полном» состоянии.
            PrepareShellForEnter();
            // Окно скрыто: ширина должна совпасть с целью до первого кадра, без остатков анимации.
            CapsuleBody.BeginAnimation(FrameworkElement.WidthProperty, null);
            CapsuleBody.Width = _capsuleWidthTarget;
            _capsuleWidthVersion++;
            Show();
            NativeMethods.ShowWithoutActivation(handle);

            // Re-apply position after Show(): a WM_DPICHANGED raised while the window becomes
            // visible on a differently scaled monitor overwrites the placement set above.
            KeepCapsuleOnScreen();
        }
        else if (wasHiding)
        {
            // Плавный разворот из прерванного ухода без резкого телепорта в Opacity=1.
            var currentOpacity = CapsuleShell.Opacity;
            var currentScale = ShellScale.ScaleX;
            var currentY = ShellTranslate.Y;
            _exitStoryboard.Stop(this);
            _exitReducedStoryboard.Stop(this);
            if (IsReducedMotion)
            {
                RestoreShellRest();
            }
            else
            {
                // Базовые значения сразу выставляем в покой, а локальные анимации — с FillBehavior.Stop,
                // чтобы после завершения они отпускали свойства и не перебивали PrepareShellForEnter/RenderPreview.
                CapsuleShell.Opacity = 1;
                ShellScale.ScaleX = ShellScale.ScaleY = 1;
                ShellTranslate.X = 0;
                ShellTranslate.Y = 0;
                var duration = Motion.Enter;
                var ease = Motion.EaseOut();
                var opacityAnim = new DoubleAnimation(currentOpacity, 1, duration) { EasingFunction = ease, FillBehavior = FillBehavior.Stop };
                var scaleAnim = new DoubleAnimation(currentScale, 1, duration) { EasingFunction = ease, FillBehavior = FillBehavior.Stop };
                var yAnim = new DoubleAnimation(currentY, 0, duration) { EasingFunction = ease, FillBehavior = FillBehavior.Stop };
                Timeline.SetDesiredFrameRate(opacityAnim, _motionFrameRate);
                Timeline.SetDesiredFrameRate(scaleAnim, _motionFrameRate);
                Timeline.SetDesiredFrameRate(yAnim, _motionFrameRate);
                CapsuleShell.BeginAnimation(OpacityProperty, opacityAnim, HandoffBehavior.SnapshotAndReplace);
                ShellScale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnim, HandoffBehavior.SnapshotAndReplace);
                ShellScale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnim, HandoffBehavior.SnapshotAndReplace);
                ShellTranslate.BeginAnimation(TranslateTransform.YProperty, yAnim, HandoffBehavior.SnapshotAndReplace);
            }
        }

        NativeMethods.ReassertTopmost(handle);
        if (!wasVisible)
        {
            ApplyMotionFrameRate();
            BeginFrameStats();
            if (IsReducedMotion)
            {
                // «Уменьшить движение»: только прозрачность, 80 мс.
                ShellScale.ScaleX = 1;
                ShellScale.ScaleY = 1;
                ShellTranslate.Y = 0;
                ((Storyboard)Resources["EnterReducedStoryboard"]).Begin(this, true);
            }
            else
            {
                ((Storyboard)Resources["EnterStoryboard"]).Begin(this, true);
            }
        }
        AppLog.Write($"Capsule shown: foregroundBefore=0x{foregroundBefore:X}, foregroundAfter=0x{NativeMethods.GetForegroundWindow():X}");
    }

    private void HideCapsuleAnimated(bool forceAfterCancellation = false)
    {
        if (!IsVisible || _hideRequested)
        {
            return;
        }

        _hideRequested = true;
        _forceHideAfterCancellation = forceAfterCancellation;
        StopWaveformAnimation();
        (IsReducedMotion ? _exitReducedStoryboard : _exitStoryboard).Begin(this, true);
    }

    private void OnExitStoryboardCompleted(object? sender, EventArgs args)
    {
        if (CapsuleHidePolicy.CanComplete(
                _hideRequested,
                _isRecording,
                _isProcessing,
                _forceHideAfterCancellation))
        {
            _hideRequested = false;
            _forceHideAfterCancellation = false;
            _displayingBackgroundModelProgress = false;
            EndFrameStats();
            Hide();
        }
    }

    private void InitializeCapsulePosition()
    {
        if (_positionInitialized)
        {
            return;
        }

        var saved = _positionService.Load();
        var manual = saved is not null;
        if (saved is null)
        {
            var workArea = SystemParameters.WorkArea;
            saved = new CapsulePosition(
                workArea.Left + ((workArea.Width - Width) / 2),
                workArea.Bottom - Height - 20,
                Width);
        }
        else
        {
            saved = CapsulePositionService.Recentre(saved, Width, LegacyWindowWidth);
        }

        var clamped = ClampToVirtualScreen(saved);
        Left = clamped.Left;
        Top = clamped.Top;
        _positionInitialized = true;
        if (manual)
            _manualAnchor = saved.Anchor is { X: >= 0 and <= 1, Y: >= 0 and <= 1 } anchor
                ? anchor : NativeMethods.ReadAnchor(new WindowInteropHelper(this).Handle);
    }

    private void KeepCapsuleOnScreen()
    {
        InitializeCapsulePosition();
        if (NativeMethods.TryClampToMonitorWorkArea(new WindowInteropHelper(this).Handle, _capsuleMonitor, _manualAnchor))
        {
            // SetWindowPos already moved the window; WPF picks Left/Top up from the position
            // change, so no second, competing assignment is needed here.
            return;
        }

        var clamped = ClampToVirtualScreen(new CapsulePosition(Left, Top));
        Left = clamped.Left;
        Top = clamped.Top;
    }

    private async Task FollowVerifiedFieldAsync(TakeContext take, Task<DictationField> check)
    {
        // Поле Chromium может лежать на другом экране, чем большая часть окна.
        // Не ждём UIA для первого кадра и не двигаем более новую или перетащенную капсулу.
        try
        {
            var field = await check;
            if (!OwnsCapsule(take) || !take.HasVerifiedOrigin || _capsuleMonitor == 0 ||
                take.ReleaseTimestamp != 0 || field.Monitor == 0 || field.Monitor == _capsuleMonitor ||
                take.RecordingFocus?.Changed == true || take.TargetWindow != NativeMethods.GetForegroundWindow()) return;
            _capsuleMonitor = field.Monitor;
            KeepCapsuleOnScreen();
            ApplyMotionFrameRate();
        }
        catch (OperationCanceledException) { }
        catch (Exception) { AppLog.Write("Capsule field location unavailable"); }
    }

    private CapsulePosition ClampToVirtualScreen(CapsulePosition position) => CapsulePositionService.Clamp(
        position,
        Width,
        Height,
        SystemParameters.VirtualScreenLeft,
        SystemParameters.VirtualScreenTop,
        SystemParameters.VirtualScreenWidth,
        SystemParameters.VirtualScreenHeight);

    internal bool ReloadDictionary(DictationSettingsService.DictionarySnapshot snapshot)
    {
        if (_disposed || !_currentTextSettings.ApplyDictionary) return false;
        if (_currentTextSettings.PreserveSpokenWords)
        {
            if (!_currentTextSettings.UsePersonalHints || !_currentTextSettings.ContextualTerms ||
                _transcription is not RussianSpeechQualityService { SupportsLivePreview: true } live) return false;
            live.ReplaceTinyVocabulary(snapshot.Bias);
            return true;
        }
        _postProcessor = new TranscriptPostProcessor(snapshot.Dictionary, _currentTextSettings.ToPostProcessingOptions())
        {
            Corrections = _postProcessor.Corrections
        };
        if (_transcription is RussianSpeechQualityService speech) speech.ReplaceTinyVocabulary(snapshot.Bias);
        return true;
    }

    /// <summary>
    /// Rebuilds the post-processing pipeline from disk. Called at start-up and whenever the user
    /// edits the dictionary, so a new term takes effect without restarting the application.
    /// </summary>
    public void ApplyDictationSettings()
    {
        var settings = _settingsService.Load();
        var translationChanged = settings.TranslateToEnglish != _currentTextSettings.TranslateToEnglish &&
            VoiceRuntimeProfile.ModelName == "TinyASR";
        if (translationChanged)
            _ = settings.TranslateToEnglish ? _offlineTranslation.WarmUpAsync(_lifetimeCancellation.Token)
                : _offlineTranslation.UnloadAsync();
        _currentTextSettings = settings;
        if (translationChanged) EnglishTranslationChanged?.Invoke(this, EventArgs.Empty);
        if (!RememberClicks || settings.IsCapturePaused)
            ForgetClickedField();
        ApplyLocalQwenPreference(settings);
        // Загружается при первом применении: в дословном режиме словарь не нужен вовсе.
        var settingsService = _settingsService;
        _postProcessor = new TranscriptPostProcessor(
            new Lazy<UserDictionary>(() => settingsService.LoadDictionary()),
            settings.ToPostProcessingOptions())
        {
            Corrections = settingsService.Corrections.Load() ?? PersonalCorrections.Empty
        };
        _saveRecentRecordings = settings.SaveRecentRecordings;
        _delivery.RestoreClipboard = settings.RestoreClipboard;
        _sounds.Enabled = settings.SoundFeedback;
        _sounds.Volume = settings.SoundVolume;
        _sounds.Invalidate();
        _themeService.Apply(settings.Theme);

        if (!settings.SaveRecentRecordings)
        {
            _recentRecordings.CancelPending();
        }

        if (_transcription is RussianSpeechQualityService russianQuality)
        {
            russianQuality.UseContextualTerms = settings.ContextualTerms;
            russianQuality.SetTinyVocabulary(settings);
            if (russianQuality.FormatSpeechPunctuation != settings.FormatSpeechPunctuation)
            {
                russianQuality.FormatSpeechPunctuation = settings.FormatSpeechPunctuation;
                BeginWarmUp(showProgress: false, announceModelDownloads: _announceModelDownloads);
            }
        }

        RefreshIdleMemoryTimer();
    }

    private void RefreshIdleMemoryTimer()
    {
        if (_disposed) return;
        _idleMemoryTimer.Stop();
        if (CanUnloadSpeechFormatter && _currentTextSettings.UnloadFormatterOnIdle &&
            !_isRecording && !_isProcessing && _activeTakes.Count == 0)
        {
            _idleMemoryTimer.Start();
        }
        ScheduleIdleWorkingSetCheck();
    }

    internal void ScheduleIdleWorkingSetCheck()
    {
        _idleWorkingSetTimer.Stop();
        if (CanCheckIdleWorkingSet)
            _idleWorkingSetTimer.Start();
    }

    private bool CanCheckIdleWorkingSet => !_disposed && !_isRecording && !_isProcessing && _activeTakes.Count == 0;

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        Dispatcher.BeginInvoke(() =>
        {
            if (_disposed || !_positionInitialized)
            {
                return;
            }
            // При смене частоты или DPI не заменяем монитор подтверждённого
            // виртуального поля монитором большей части окна браузера.
            if (_capsuleMonitor != 0 && !NativeMethods.HasWorkArea(_capsuleMonitor))
                _capsuleMonitor = NativeLiveEditTarget.MonitorForField(CurrentTargetWindow);
            KeepCapsuleOnScreen();
        });
    }

    /// <summary>
    /// PerMonitorV2 means the capsule really does change scale when it crosses monitors, so the
    /// supersampled chrome has to be re-rasterized and the placement re-checked.
    /// </summary>
    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        if (_disposed)
        {
            return;
        }

        AppLog.Write($"Capsule DPI changed: {oldDpi.DpiScaleX:0.##} -> {newDpi.DpiScaleX:0.##}");
        ApplyMotionFrameRate();
        InvalidateCapsuleChrome();

        // Deferred: Windows sends WM_DPICHANGED with a suggested rectangle and expects WPF to
        // apply it. Calling SetWindowPos from inside the same handler fights that placement and
        // can flip the window back and forth between two monitors.
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            if (!_disposed)
            {
                KeepCapsuleOnScreen();
            }
        });
    }

    /// <summary>
    /// Forces the supersampled chrome to re-rasterize. Only <see cref="RootBorder"/> needs it now:
    /// the shadow is a blurred effect rather than a stack of hairline borders, and the effect
    /// scales with the visual on its own.
    /// </summary>
    private void InvalidateCapsuleChrome() => RootBorder.InvalidateVisual();

    private void ScheduleHide(TimeSpan? delay = null)
    {
        _hideTimer.Stop();
        _hideTimer.Interval = delay ?? TimeSpan.FromSeconds(2.2);
        _hideTimer.Start();
    }

    private void StopStateAnimations()
    {
        ((Storyboard)Resources["SpinStoryboard"]).Stop(this);
        ((Storyboard)Resources["ProcessingStoryboard"]).Stop(this);
        ((Storyboard)Resources["SuccessStoryboard"]).Stop(this);
        ((Storyboard)Resources["ErrorStoryboard"]).Stop(this);
        ((Storyboard)Resources["DownloadStoryboard"]).Stop(this);
        ((Storyboard)Resources["StartRingStoryboard"]).Stop(this);
        ((Storyboard)Resources["TailArcStoryboard"]).Stop(this);
        StartRing.Opacity = 0;
        if (!_isFinishingTail) TailArc.Visibility = Visibility.Collapsed;
    }

    private void SetWaveform(double scaleY)
    {
        BuildWaveform();
        Waveform.SetUniformScale(scaleY);
    }

    private static T? FindVisualParent<T>(DependencyObject? source) where T : DependencyObject
    {
        while (source is not null)
        {
            if (source is T match)
            {
                return match;
            }
            source = VisualTreeHelper.GetParent(source);
        }
        return null;
    }

    /// <summary>
    /// Turns a capture failure into something the user can act on.
    /// </summary>
    /// <remarks>
    /// This existed but was never called: every failure showed "Нет микрофона", including a denied
    /// microphone permission and a denied write to %LOCALAPPDATA%. Somebody whose disk permissions
    /// are wrong was being told to check their microphone.
    /// </remarks>
    internal static string GetMicrophoneError(Exception exception)
    {
        if (exception is UnauthorizedAccessException)
        {
            return "Нет доступа к папке приложения";
        }

        if (exception is InvalidOperationException && exception.Message.Contains("уже запущена", StringComparison.Ordinal))
        {
            return "Запись уже идёт";
        }

        // «Не найден» и «занят/недоступен» — разные действия для пользователя.
        return MicrophoneFailure.Message(exception);
    }

    private static SolidColorBrush FrozenBrush(string color)
    {
        var brush = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(color));
        brush.Freeze();
        return brush;
    }

    private SolidColorBrush ThemeBrush(string key) => (SolidColorBrush)FindResource(key);

    private static void TryDelete(string? path)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Temporary audio is also cleared on the next startup.
        }
    }

    // IDisposable starts the same tracked shutdown. App awaits ShutdownAsync before exiting;
    // native driver joins and model disposal are never executed synchronously on the dispatcher.
    public void Dispose() => _ = ShutdownAsync();

    public Task ShutdownAsync()
    {
        Dispatcher.VerifyAccess();
        return _disposeTask ??= DisposeCoreAsync();
    }

    private async Task DisposeCoreAsync()
    {
        if (_disposed) return;
        _disposed = true;
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        if (_cancelKey is not null) _cancelKey.Cancelled -= OnCancelKeyPressed;
        _hideTimer.Stop();
        _idleMemoryTimer.Stop();
        _idleWorkingSetTimer.Stop();
        StopWaveformAnimation();
        StopLiveDictation();
        var liveShutdown = _livePreview?.DisposeAsync().AsTask();
        // Положение сохраняется при перетаскивании. Автоперенос не заменяет ручную позицию.
        var active = _activeTakes.ToArray();
        _fieldHighlight.Dispose();
        _unsent.Clear();
        foreach (var take in active) take.Cancel(preserve: true);
        _pushToTalk.Reset();
        _lifetimeCancellation.Cancel();
        foreach (var take in active)
            if (take.Inline is { } inline) await inline.FinishAsync();
        _hotkey?.Dispose();
        _mouseHotkey?.Dispose();
        _keyboardForeground?.Dispose();
        _modelManager.ProgressChanged -= OnModelProgressChanged;
        _audioCapture.LevelChanged -= OnAudioLevelChanged;
        _audioCapture.TimbreChanged -= OnAudioTimbreChanged;
        _audioCapture.StateChanged -= OnAudioCaptureStateChanged;
        _themeService.ThemeChanged -= OnCapsuleThemeChanged;
        try
        {
            await Task.WhenAll(PendingTakeTasks().Concat(new[] { _captureCancelTask, liveShutdown,
                _captureInitializationTask, _captureRefreshTask, _inventoryNotificationTask, _translationWarmupTask, _modelWarmupTask })
                .Where(task => task is not null).Cast<Task>());
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) { AppLog.Write("Pending operation ended during shutdown", exception); }
        foreach (var take in active) FinalizeTake(take);
        try { await _captureOperations.ShutdownAsync(); }
        finally
        {
            await Task.Run(() =>
            {
                DisposeOwned(_cancelKey); DisposeOwned(_sounds); DisposeOwned(_recentRecordings);
                DisposeOwned(_transcription);
                DisposeOwned(_translator);
#if !TINY_ASR
                DisposeOwned(_offlineTranslation);
#endif
                DisposeOwned(_textFormatter);
                DisposeOwned(_localQwen); DisposeOwned(_modelManager);
            });
            _lifetimeCancellation.Dispose();
        }
        _isRecording = false;
        _isProcessing = false;
    }

    private static void DisposeOwned(IDisposable? owned)
    {
        try { owned?.Dispose(); }
        catch (Exception exception) { AppLog.Write("Owned service disposal failed", exception); }
    }
}
