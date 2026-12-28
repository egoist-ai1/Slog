using System.Buffers;
using System.IO;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Egoist.Voice.Services;

/// <summary>
/// A continuously warm shared-mode WASAPI capture. Only a bounded pre-roll lives while idle;
/// accepted dictation is downmixed/resampled once into memory as it arrives.
/// </summary>
public sealed class AudioCaptureService : IAudioCaptureService
{
    internal const int OutputSampleRate = 16_000;
    internal const int ConversionBlockSamples = 16_384;
    internal const int CaptureBufferMilliseconds = 20;
    // Кольцо тёплого захвата с отметками времени: начало записи берётся не «сейчас», а с момента
    // нажатия минус PreRollDuration. 2 с для 48 кГц stereo float — около 750 KiB, звук лежит
    // только в памяти и не живёт при паузе.
    internal static readonly TimeSpan RingDuration = TimeSpan.FromSeconds(2);
    // Русские слова начинаются с шипящих и взрывных, которые тихие и лежат раньше нажатия
    // (реакция на кнопку + задержка хоткея), поэтому 500 мс вместо прежних 320.
    internal static readonly TimeSpan PreRollDuration = TimeSpan.FromMilliseconds(500);
    // Адаптивный хвост после отпускания: минимум от момента отпускания, дальше пишем, пока не
    // накопится ReleaseTailSilence тишины, но не дольше ReleaseTailMaximum.
    internal static readonly TimeSpan ReleaseTailMinimum = TimeSpan.FromMilliseconds(250);
    internal static readonly TimeSpan ReleaseTailSilence = TimeSpan.FromMilliseconds(200);
    internal static readonly TimeSpan ReleaseTailMaximum = TimeSpan.FromMilliseconds(900);
    // Порог тишины: и общий RMS, и энергия верхних частот (затухающее «с/ш/щ») не выше
    // оценки шума на это число дБ.
    internal static readonly double SilenceMarginDb = 5;
    // Запас реального времени сверх ReleaseTailMaximum, если устройство перестало отдавать буферы.
    internal static readonly TimeSpan ReleaseTailStallGrace = TimeSpan.FromMilliseconds(300);

    private readonly object _sync = new();
    // Never held while joining a capture thread. Audio callbacks acquire only _sync.
    private readonly object _lifecycleSync = new();
    private readonly Func<string?, AudioCaptureEndpoint> _captureFactory;
    private readonly Func<long> _clock;
    private readonly HashSet<Task> _pendingDisposals = [];
    // Reused per thread; nested synchronous observers may enter another service callback.
    [ThreadStatic] private static List<AudioCaptureService>? _callbackOwners;
    private long _lifecycleGeneration;
    private long _sessionGeneration;
    private long _sessionPressTimestamp;
    private bool _catalogDisposalStarted;
    private readonly VoiceSpectrumAnalyzer _spectrum = new();
    private readonly bool _persistCompletedTake;
    private readonly IMicrophoneDeviceCatalog _deviceCatalog;
    private readonly bool _ownsDeviceCatalog;
    private IWaveIn? _capture;
    private IDisposable? _captureDevice;
    private WaveFormat? _captureFormat;
    private CaptureSessionBuffer? _buffer;
    private string? _selectedDeviceId;
    private string? _activeDeviceId;
    private bool _paused;
    private bool _resumeWhenAvailable;
    private string? _lastRecoveryDeviceId;
    private bool _stopRequested;
    private bool _disposed;
    private Exception? _monitoringFailure;
    private float _smoothedLevel;
    private float _smoothedBass;
    private float _smoothedMid;
    private float _smoothedTreble;
    private long _feedbackSuppressedUntilTimestamp;
    // Оценка шума (дБ): падает мгновенно, растёт только вне записи, чтобы речь не поднимала порог.
    private double? _noiseFloorDb;
    private double? _trebleFloorDb;
    private int _idleMeasureCounter;
    private bool _lastIdleSilent;
    private volatile bool _emitIdleLevels = true;
    private TaskCompletionSource? _tailWait;
    private TaskCompletionSource? _settledWait;
    private long _settledRelease;
    private bool _guardLateOnset;

    /// <summary>
    /// В простое (вне записи) можно отключить 50 Гц рассылку LevelChanged/TimbreChanged и проредить
    /// измерять шум на каждом пятнадцатом пакете, сохраняя полный pre-roll в кольце.
    /// </summary>
    internal bool EmitIdleLevels
    {
        get => _emitIdleLevels;
        set => _emitIdleLevels = value;
    }
    private long _tailRelease;
    // За задержанный старт может прийти несколько нажатий. Каждое ограничивает
    // только свою предыдущую запись. Доступ под _sync.
    private readonly SortedList<long, double?> _pendingTailCaps = [];
    private double? _sessionStartFloor;
    // Буфер прежнего эндпоинта, сохранённый при перезапуске на то же устройство.
    private CaptureSessionBuffer? _retainedBuffer;
    private string? _retainedDeviceId;
    private WaveFormat? _retainedFormat;

    public event EventHandler<float>? LevelChanged;
    public event EventHandler<VoiceTimbreLevel>? TimbreChanged;
    public event EventHandler<float[]>? SamplesAvailable;
    public event EventHandler<AudioCaptureStateChangedEventArgs>? StateChanged;

    public AudioCaptureService(
        bool persistCompletedTake = false,
        string? captureDeviceId = null,
        bool startPaused = false)
        : this(
            new MicrophoneDeviceCatalog(),
            ownsDeviceCatalog: true,
            persistCompletedTake,
            captureDeviceId,
            startPaused)
    {
    }

    internal AudioCaptureService(
        IMicrophoneDeviceCatalog deviceCatalog,
        bool ownsDeviceCatalog,
        bool persistCompletedTake,
        string? captureDeviceId,
        bool startPaused,
        Func<string?, AudioCaptureEndpoint>? captureFactory = null,
        Func<long>? timestampProvider = null)
    {
        _captureFactory = captureFactory ?? OpenWasapiCapture;
        _clock = timestampProvider ?? System.Diagnostics.Stopwatch.GetTimestamp;
        _deviceCatalog = deviceCatalog;
        _ownsDeviceCatalog = ownsDeviceCatalog;
        _persistCompletedTake = persistCompletedTake;
        _selectedDeviceId = MicrophoneSelectionPolicy.NormalizeDeviceId(captureDeviceId);
        _paused = startPaused;
        _deviceCatalog.DevicesChanged += OnDevicesChanged;
        if (_paused)
        {
            return;
        }

        PendingDisposal? failedStart = null;
        try
        {
            lock (_lifecycleSync)
            {
                StartMonitoringLocked(out failedStart);
            }
        }
        catch (Exception exception)
        {
            // App start remains recoverable when the default endpoint is temporarily unavailable.
            // Start() retries and turns the same concrete failure into the capsule state.
            lock (_sync)
            {
                _monitoringFailure = exception;
                _resumeWhenAvailable = true;
            }
            AppLog.Write("WASAPI warm capture unavailable; will retry on trigger", exception);
        }
        finally
        {
            RunDisposal(failedStart);
        }
    }

    public AudioCaptureState GetState()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return GetStateLocked(GetDevicesSafe());
        }
    }

    public IReadOnlyList<MicrophoneDeviceInfo> GetCaptureDevices()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return GetDevicesSafe();
        }
    }

    public void SelectCaptureDevice(string? deviceId)
    {
        var normalized = MicrophoneSelectionPolicy.NormalizeDeviceId(deviceId);
        PendingDisposal? retired;
        bool cancelled;
        long generation;
        lock (_lifecycleSync)
        {
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                var devices = GetDevicesSafe();
                if (!MicrophoneSelectionPolicy.IsAvailable(normalized, devices))
                    throw new MicrophoneUnavailableException(normalized is null
                        ? "Системный микрофон сейчас недоступен."
                        : "Выбранный микрофон сейчас недоступен.");
                var expected = ResolveActiveDeviceId(normalized, devices);
                if (string.Equals(_selectedDeviceId, normalized, StringComparison.Ordinal)
                    && (_paused && !_resumeWhenAvailable || _capture is not null
                        && string.Equals(_activeDeviceId, expected, StringComparison.Ordinal))) return;
                cancelled = _buffer?.IsSessionActive == true;
                DiscardSessionLocked();
                retired = DetachCaptureLocked(retainPreRoll: true);
                _selectedDeviceId = normalized;
                if (_resumeWhenAvailable) _paused = false;
                _resumeWhenAvailable = false;
                _lastRecoveryDeviceId = null;
                _monitoringFailure = null;
                generation = ++_lifecycleGeneration;
            }
        }
        RunDisposal(retired);
        StartMonitoringIfCurrent(generation);
        AudioCaptureStateChangedEventArgs? change;
        lock (_sync)
            change = _disposed || generation != _lifecycleGeneration ? null
                : new(GetStateLocked(GetDevicesSafe()), AudioCaptureChangeKind.DeviceChanged, cancelled);
        RaiseStateChanged(change, generation);
    }

    public void PauseMonitoring()
    {
        long generation;
        PendingDisposal? retired;
        AudioCaptureStateChangedEventArgs? change;
        lock (_lifecycleSync)
        {
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_paused && !_resumeWhenAvailable) return;
                _resumeWhenAvailable = false;
                _lastRecoveryDeviceId = null;
                var cancelled = _buffer?.IsSessionActive == true;
                _paused = true;
                generation = ++_lifecycleGeneration;
                _monitoringFailure = null;
                DiscardSessionLocked(clearPreRoll: true);
                retired = DetachCaptureLocked();
                change = new(GetStateLocked(GetDevicesSafe()), AudioCaptureChangeKind.Paused, cancelled);
            }
        }
        RunDisposal(retired);
        RaiseStateChanged(change, generation);
    }

    public void ResumeMonitoring()
    {
        long generation = 0;
        PendingDisposal? failedStart = null;
        AudioCaptureStateChangedEventArgs? change = null;
        try
        {
            lock (_lifecycleSync)
            {
                lock (_sync)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    if (!_paused && _capture is not null) return;
                    var devices = GetDevicesSafe();
                    if (!MicrophoneSelectionPolicy.IsAvailable(_selectedDeviceId, devices))
                        throw new MicrophoneUnavailableException(_selectedDeviceId is null
                            ? "Системный микрофон сейчас недоступен."
                            : "Выбранный микрофон сейчас недоступен.");
                    _paused = false;
                    _resumeWhenAvailable = false;
                    _lastRecoveryDeviceId = null;
                    _monitoringFailure = null;
                    generation = ++_lifecycleGeneration;
                }
                try
                {
                    StartMonitoringLocked(out failedStart);
                }
                catch (Exception exception)
                {
                    lock (_sync)
                    {
                        _paused = true;
                        _resumeWhenAvailable = true;
                        _monitoringFailure = exception;
                    }
                    throw;
                }
                lock (_sync)
                    if (!_disposed) change = new(GetStateLocked(GetDevicesSafe()),
                        AudioCaptureChangeKind.Resumed, ActiveTakeCancelled: false);
            }
        }
        finally
        {
            RunDisposal(failedStart);
        }
        RaiseStateChanged(change, generation);
    }

    public void Start() => StartCore(null);

    /// <summary>
    /// Запись начинается с <paramref name="pressTimestamp"/> (Stopwatch.GetTimestamp момента нажатия)
    /// минус PreRollDuration, но не раньше конца предыдущей записи.
    /// </summary>
    public void Start(long pressTimestamp) => StartCore(pressTimestamp);

    // Читает фоновый потребитель. Колбэк WASAPI не знает о предпросмотре,
    // а SamplesAvailable по-прежнему публикует только законченную запись.
    internal float[]? ReadLiveSamples(long pressTimestamp, int offset)
    {
        lock (_sync)
            return _disposed || _stopRequested || _sessionPressTimestamp != pressTimestamp
                ? null : _buffer?.ReadLiveSamples(offset);
    }

    internal float[]? ReadLiveWindow(long pressTimestamp, ref long previousOffset, out long windowStart)
    {
        WaveFormat format;
        byte[] raw;
        int length;
        windowStart = 0;
        lock (_sync)
        {
            if (_disposed || _stopRequested || _sessionPressTimestamp != pressTimestamp ||
                _captureFormat is not { } currentFormat || _buffer is not { } buffer ||
                buffer.RentLiveWindow(ref previousOffset, out length, out windowStart) is not { } rented)
                return null;
            format = currentFormat;
            raw = rented;
        }
        try
        {
            return ConvertToMono16Khz(raw.AsMemory(0, length), format);
        }
        finally
        {
            Array.Clear(raw, 0, length);
            ArrayPool<byte>.Shared.Return(raw);
        }
    }

    /// <summary>
    /// Нажатие следующей записи во время хвоста предыдущей: хвост обрезается по моменту нажатия.
    /// Вызывается сразу, минуя очередь операций, потому что очередь ждёт конца самого хвоста.
    /// </summary>
    public void CapTail(long pressTimestamp)
    {
        lock (_sync)
        {
            if (_disposed) return;
            _pendingTailCaps.TryAdd(pressTimestamp, _noiseFloorDb);
            _buffer?.CapTail(pressTimestamp);
            CheckTailLocked();
        }
    }

    private void StartCore(long? pressTimestamp)
    {
        var press = pressTimestamp ?? _clock();
        PendingDisposal? retired = null;
        PendingDisposal? failedStart = null;
        AudioCaptureStateChangedEventArgs? change = null;
        MicrophoneUnavailableException? unavailable = null;
        AudioCaptureChangeKind? successfulChange = null;
        long generation = 0;
        try
        {
            lock (_lifecycleSync)
            {
                // Перечисление COM-устройств может задержаться. В это время callback
                // продолжает писать pre-roll в кольцо под своим замком.
                var devices = GetDevicesSafe();
                lock (_sync)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    if (_buffer?.IsSessionActive == true)
                        throw new InvalidOperationException("Запись уже запущена.");
                    if (_paused && !_resumeWhenAvailable)
                        throw new InvalidOperationException("Запись приостановлена.");
                    // Windows notifications can be delayed/coalesced. Resolve the default anew
                    // before every take; a warm endpoint is not proof that it is still selected.
                    if (!MicrophoneSelectionPolicy.IsAvailable(_selectedDeviceId, devices))
                    {
                        unavailable = new MicrophoneUnavailableException(_selectedDeviceId is null
                            ? "Системный микрофон сейчас недоступен." : "Выбранный микрофон сейчас недоступен.");
                        _paused = true;
                        _resumeWhenAvailable = true;
                        _lastRecoveryDeviceId = null;
                        _monitoringFailure = unavailable;
                        DiscardSessionLocked(clearPreRoll: true);
                        retired = DetachCaptureLocked();
                        generation = ++_lifecycleGeneration;
                        change = new(GetStateLocked(devices), AudioCaptureChangeKind.DeviceUnavailable, false);
                    }
                    else
                    {
                        var expected = ResolveActiveDeviceId(_selectedDeviceId, devices);
                        if (_resumeWhenAvailable) successfulChange = AudioCaptureChangeKind.Resumed;
                        else if (_capture is not null && !string.Equals(expected, _activeDeviceId, StringComparison.Ordinal))
                            successfulChange = AudioCaptureChangeKind.DefaultDeviceChanged;
                        if (_paused || _capture is not null
                            && !string.Equals(expected, _activeDeviceId, StringComparison.Ordinal))
                        {
                            DiscardSessionLocked();
                            retired = DetachCaptureLocked(retainPreRoll: !_paused);
                            ++_lifecycleGeneration;
                        }
                        _paused = false;
                        _monitoringFailure = null;
                        generation = _lifecycleGeneration;
                    }
                }
            }
            RunDisposal(retired);
            retired = null;
            if (unavailable is not null) throw unavailable;
            lock (_lifecycleSync)
            {
                lock (_sync)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    if (_paused || generation != _lifecycleGeneration)
                        throw new OperationCanceledException("Состояние микрофона изменилось во время запуска.");
                    if (_buffer?.IsSessionActive == true)
                        throw new InvalidOperationException("Запись уже запущена.");
                }
                try { StartMonitoringLocked(out failedStart); }
                catch (Exception exception)
                {
                    lock (_sync)
                    {
                        if (!_disposed && generation == _lifecycleGeneration)
                        {
                            _paused = true;
                            _resumeWhenAvailable = true;
                            _monitoringFailure = exception;
                            change = new(GetStateLocked(GetDevicesSafe()), AudioCaptureChangeKind.DeviceUnavailable, false);
                        }
                    }
                    throw;
                }
                lock (_sync)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    if (_paused || generation != _lifecycleGeneration || _monitoringFailure is not null)
                        throw new InvalidOperationException("Микрофон недоступен.", _monitoringFailure);
                    var format = _captureFormat ?? throw new InvalidOperationException("Формат микрофона не определён.");
                    _spectrum.Reset();
                    _sessionStartFloor = _pendingTailCaps.TryGetValue(press, out var atPress) ? atPress : _noiseFloorDb;
                    while (_pendingTailCaps.Count != 0 && _pendingTailCaps.Keys[0] <= press)
                        _pendingTailCaps.RemoveAt(0);
                    (_buffer ?? throw new InvalidOperationException("Буфер микрофона не создан."))
                        .Begin(Math.Max(format.AverageBytesPerSecond * 2, 4096), press, PreRollDuration,
                            _pendingTailCaps.Count == 0 ? null : _pendingTailCaps.Keys[0]);
                    ++_sessionGeneration;
                    _sessionPressTimestamp = press;
                    _stopRequested = false;
                    _smoothedLevel = 0;
                    if (successfulChange is { } kind)
                        change = new(GetStateLocked(GetDevicesSafe()), kind, false);
                }
            }
        }
        finally
        {
            RunDisposal(retired);
            RunDisposal(failedStart);
            RaiseStateChanged(change, generation);
        }
    }

    /// <summary>
    /// Заменяет нулями содержимое буферов, пришедших до конца акустического хвоста сигнала.
    /// Длина и отметки времени сохраняются, поэтому хронология кольца не рвётся, а звук сигнала
    /// не попадает в принятое окно ASR. Захват остаётся активным: задержки UI и хоткея нет.
    /// </summary>
    public void SuppressFeedbackAudio(TimeSpan duration)
    {
        lock (_sync)
        {
            if (_disposed || duration <= TimeSpan.Zero)
            {
                return;
            }

            // Сигнал старта играется, только когда пользователь ждёт и молчит («Подключаю»), поэтому
            // подавляем всё окно CaptureExclusionWindow; потолок защищает лишь от ошибочно длинного окна.
            var effectiveMs = Math.Min(duration.TotalMilliseconds, 1000d);
            var now = _clock();
            var deadline = now + (long)Math.Ceiling(
                effectiveMs / 1000d * System.Diagnostics.Stopwatch.Frequency);
            _feedbackSuppressedUntilTimestamp = Math.Max(_feedbackSuppressedUntilTimestamp, deadline);
            _smoothedLevel = 0;
        }
    }

    public Task<AudioCaptureResult> StopAsync(CancellationToken cancellationToken) =>
        StopCoreAsync(null, cancellationToken);

    /// <summary>
    /// Хвост отсчитывается от <paramref name="releaseTimestamp"/> (Stopwatch.GetTimestamp момента
    /// отпускания), а не от момента вызова.
    /// </summary>
    public Task<AudioCaptureResult> StopAsync(long releaseTimestamp, CancellationToken cancellationToken) =>
        StopCoreAsync(releaseTimestamp, cancellationToken);

    // Ровно одно уведомление на запись. Не опрашиваем микрофон таймером.
    // В колбэке только проверяем готовность, копируем и декодируем вне него.
    internal async Task<bool> WaitForSettledSpeechAsync(long release, Task stopping, CancellationToken token,
        bool guardLateOnset = false)
    {
        TaskCompletionSource ready;
        lock (_sync)
        {
            if (stopping.IsCompleted || _settledWait is not null || _buffer?.IsSessionActive != true ||
                _stopRequested && release != _tailRelease) return false;
            _settledRelease = release;
            _guardLateOnset = guardLateOnset;
            ready = _settledWait = new(TaskCreationOptions.RunContinuationsAsynchronously);
            CheckSettledLocked();
        }
        try
        {
            return await Task.WhenAny(stopping, ready.Task).WaitAsync(token).ConfigureAwait(false) == ready.Task;
        }
        finally
        {
            lock (_sync)
                if (ReferenceEquals(_settledWait, ready)) _settledWait = null;
        }
    }

    private void CheckSettledLocked()
    {
        if (_settledWait is not { Task.IsCompleted: false } ready || !_stopRequested ||
            _settledRelease != _tailRelease || _tailWait is not { Task.IsCompleted: false }) return;
        var elapsed = (_clock() - _tailRelease) / (double)System.Diagnostics.Stopwatch.Frequency;
        if (elapsed is >= 0.180 and <= 0.820 && _buffer?.CanPrepareTail(_tailRelease, _guardLateOnset) == true)
            ready.TrySetResult();
    }

    internal float[]? TryCopySettledSpeech(long releaseTimestamp, bool guardLateOnset = false)
    {
        lock (_sync)
            return _stopRequested && _tailRelease == releaseTimestamp && _tailWait is { Task.IsCompleted: false }
                ? _buffer?.TryCopySettledSpeech(releaseTimestamp, guardLateOnset) : null;
    }

    private async Task<AudioCaptureResult> StopCoreAsync(long? releaseTimestamp, CancellationToken cancellationToken)
    {
        long generation;
        TaskCompletionSource tailWait;
        TimeSpan fallback;
        lock (_sync)
        {
            if (_buffer?.IsSessionActive != true)
            {
                throw new InvalidOperationException("Запись не запущена.");
            }
            if (_stopRequested)
            {
                throw new InvalidOperationException("Остановка записи уже выполняется.");
            }
            _stopRequested = true;
            generation = _sessionGeneration;
            _tailRelease = releaseTimestamp ?? _clock();
            tailWait = _tailWait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            // Данные после отпускания могли прийти ещё до вызова: проверяем сразу.
            CheckTailLocked();
            var elapsed = TimeSpan.FromSeconds(Math.Max(0, _clock() - _tailRelease)
                / (double)System.Diagnostics.Stopwatch.Frequency);
            fallback = (ReleaseTailMaximum > elapsed ? ReleaseTailMaximum - elapsed : TimeSpan.Zero)
                + ReleaseTailStallGrace;
        }

        try
        {
            // Сохраняем окончание слова/согласный: ждём минимум хвоста и тишину (см. CheckTailLocked).
            // WASAPI остаётся тёплым, поэтому следующее нажатие не переоткрывает устройство.
            try { await tailWait.Task.WaitAsync(fallback, cancellationToken).ConfigureAwait(false); }
            catch (TimeoutException) { /* устройство замолчало: берём то, что есть */ }

            CapturedPcm completed;
            WaveFormat format;
            double? nearbyFloor;
            long? nextPress;
            CaptureSessionBuffer source;
            lock (_sync)
            {
                if (generation != _sessionGeneration || _buffer?.IsSessionActive != true)
                    throw new OperationCanceledException("Запись была отменена или заменена.", cancellationToken);
                if (_monitoringFailure is not null)
                {
                    throw new InvalidOperationException("Микрофон отключился во время записи.", _monitoringFailure);
                }
                format = _captureFormat ?? throw new InvalidOperationException("Формат микрофона потерян.");
                source = _buffer;
                nextPress = source.TailCap;
                nearbyFloor = nextPress.HasValue ? _sessionStartFloor : null;
                completed = _buffer.Complete();
                _stopRequested = false;
                _tailWait = null;
            }

            var preRollBytes = completed.PreRollBytes;
            var samples = await ConvertCompletedTakeAsync(completed, format, cancellationToken).ConfigureAwait(false);

            var preRollSamples = (int)Math.Min(
                samples.Length,
                Math.Round(preRollBytes / (double)Math.Max(1, format.AverageBytesPerSecond) * OutputSampleRate));
            var activity = Analyze(samples, preRollSamples, nearbyFloor);
            // При задержанном старте уровень на втором нажатии уже включает
            // первую фразу. Уточняем фон только для её непосредственного соседа.
            // Цифровой ноль не меняет долговременную калибровку микрофона.
            if (nextPress is { } next && activity.HasSpeech &&
                AudioSignalAnalyzer.EstimateNoiseFloorDb(samples, preRollSamples, OutputSampleRate) is { } before)
            {
                lock (_sync)
                {
                    if (ReferenceEquals(source, _buffer) && _pendingTailCaps.TryGetValue(next, out var measured))
                        _pendingTailCaps[next] = Math.Min(measured ?? double.MaxValue, Math.Max(-64, before));
                }
            }
            var path = _persistCompletedTake
                ? await PersistTakeAsync(samples, cancellationToken).ConfigureAwait(false)
                : null;

            var handler = SamplesAvailable;
            if (handler is not null && samples.Length > 0)
            {
                try
                {
                    handler(this, samples);
                }
                catch (Exception exception)
                {
                    AppLog.Write("Sample subscriber threw after capture", exception);
                }
            }

            return new AudioCaptureResult(
                path,
                samples,
                OutputSampleRate,
                activity.HasSpeech,
                activity.Duration,
                activity.DetectedSpeech,
                activity.PeakDecibels,
                DescribeRejection(activity.Rejection));
        }
        catch
        {
            lock (_sync)
            {
                if (generation == _sessionGeneration) DiscardSessionLocked();
            }
            throw;
        }
    }

    public Task<string?> CancelAsync()
    {
        lock (_sync)
        {
            DiscardSessionLocked();
        }
        return Task.FromResult<string?>(null);
    }

    // The lifecycle lock serializes open/start; cleanup is always returned to the caller.
    // A partially started endpoint may already have a callback waiting for lifecycle state.
    private void StartMonitoringLocked(out PendingDisposal? failedStart)
    {
        failedStart = null;
        AudioCaptureEndpoint? endpoint = null;
        bool published = false;
        string? selected;
        long generation;
        lock (_sync)
        {
            if (_capture is not null) return;
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_paused) throw new InvalidOperationException("Запись приостановлена.");
            selected = _selectedDeviceId;
            generation = _lifecycleGeneration;
        }
        try
        {
            endpoint = _captureFactory(selected);
            var capture = endpoint.Capture;
            var format = capture.WaveFormat.AsStandardWaveFormat();
            var preRollBytes = AlignToBlock(
                (int)Math.Ceiling(format.AverageBytesPerSecond * RingDuration.TotalSeconds), format.BlockAlign);
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_paused || generation != _lifecycleGeneration)
                    throw new OperationCanceledException("Состояние микрофона изменилось во время запуска.");
                _captureFormat = format;
                _buffer = TakeRetainedBuffer(endpoint.DeviceId, format)
                    ?? new CaptureSessionBuffer(preRollBytes, format.BlockAlign, format);
                // From here on, even a partially installed subscription must be detached
                // together with the ring and device by the failed-start cleanup path.
                _capture = capture;
                _captureDevice = endpoint.Device;
                _activeDeviceId = endpoint.DeviceId;
                _monitoringFailure = null;
                published = true;
                capture.DataAvailable += OnDataAvailable;
                capture.RecordingStopped += OnRecordingStopped;
            }
            capture.StartRecording();
            lock (_sync)
            {
                if (!ReferenceEquals(capture, _capture))
                    throw new InvalidOperationException("Микрофон остановился во время запуска.", _monitoringFailure);
                _resumeWhenAvailable = false;
                _lastRecoveryDeviceId = null;
            }
            AppLog.Write($"WASAPI microphone warm: rate={format.SampleRate}, bits={format.BitsPerSample}, channels={format.Channels}");
        }
        catch
        {
            lock (_sync)
            {
                if (endpoint is not null && ReferenceEquals(endpoint.Capture, _capture))
                {
                    _lastRecoveryDeviceId = endpoint.DeviceId;
                    failedStart = DetachCaptureLocked();
                }
                else if (endpoint is not null && !published)
                    failedStart = RegisterDisposalLocked(() => DisposeEndpoint(endpoint));
            }
            throw;
        }
    }

    private void StartMonitoringIfCurrent(long generation)
    {
        PendingDisposal? failedStart = null;
        try
        {
            lock (_lifecycleSync)
            {
                lock (_sync)
                    if (_disposed || _paused || generation != _lifecycleGeneration) return;
                StartMonitoringLocked(out failedStart);
            }
        }
        finally
        {
            RunDisposal(failedStart);
        }
    }

    private AudioCaptureEndpoint OpenWasapiCapture(string? selectedDeviceId)
    {
        var device = _deviceCatalog.OpenCaptureDevice(selectedDeviceId);
        try
        {
            // Событийная синхронизация и короткий буфер: по умолчанию NAudio опрашивает раз в
            // 100 мс, из-за чего после отпускания в запись попадало лишь ~250-300 мс хвоста.
            var capture = CreateCaptureWithFallback((eventSync, milliseconds) => eventSync
                ? new WasapiCapture(device, true, milliseconds) { ShareMode = AudioClientShareMode.Shared }
                : new WasapiCapture(device) { ShareMode = AudioClientShareMode.Shared });
            return new(capture, device, device.ID);
        }
        catch
        {
            device.Dispose(); // No capture thread exists until StartRecording.
            throw;
        }
    }

    /// <summary>
    /// Сначала событийная синхронизация с коротким буфером; если драйвер её не принял — один
    /// повтор в обычном режиме (опрос, стандартный буфер). Факт пишется в лог без данных.
    /// </summary>
    internal static IWaveIn CreateCaptureWithFallback(Func<bool, int, IWaveIn> create)
    {
        try { return create(true, CaptureBufferMilliseconds); }
        catch (Exception exception)
        {
            AppLog.Write("WASAPI: событийный режим недоступен, повтор в обычном (" + exception.GetType().Name + ")");
            return create(false, 0);
        }
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs args)
    {
        var owners = _callbackOwners ??= [];
        owners.Add(this);
        try { ProcessDataAvailable(sender, args); }
        finally { owners.RemoveAt(owners.Count - 1); }
    }

    private void ProcessDataAvailable(object? sender, WaveInEventArgs args)
    {
        WaveFormat? format;
        bool measureSpectrum;
        bool emitIdle;
        long timestamp;
        lock (_sync)
        {
            // Unsubscribing cannot retract a callback that was already queued by the old WASAPI
            // endpoint. Identity is checked under the same lock as switch/clear so old samples
            // can neither enter the replacement buffer nor be measured with its format.
            if (!IsCurrentCaptureCallback(sender, _capture, _disposed, args.BytesRecorded))
            {
                return;
            }
            timestamp = _clock();
            if (timestamp < _feedbackSuppressedUntilTimestamp)
            {
                // Буфер не выбрасываем: кладём нули той же длины с той же отметкой времени.
                AppendSilenceLocked(args.BytesRecorded, timestamp);
                return;
            }
            format = _captureFormat;
            measureSpectrum = _buffer?.IsSessionActive == true;
            emitIdle = _emitIdleLevels;
            // В простое четырнадцать из пятнадцати пакетов нужны только для кольца. Остаёмся под
            // той же блокировкой, чтобы начало записи не вклинилось между проверкой и Append.
            if (!measureSpectrum && !emitIdle && _idleMeasureCounter++ % 15 != 0)
            {
                _buffer?.Append(args.Buffer.AsSpan(0, args.BytesRecorded), timestamp, _lastIdleSilent);
                return;
            }
        }

        var measureTimbre = measureSpectrum || (emitIdle && TimbreChanged is not null);
        double rms = 0, peak = 0, rawBass = 0, rawMid = 0, rawTreble = 0;
        var measured = format is not null && PcmLevelMeter.TryMeasureTimbre(
            args.Buffer, args.BytesRecorded, format,
            out rms, out peak, out rawBass, out rawMid, out rawTreble, measureBands: measureTimbre);
        lock (_sync)
        {
            if (!IsCurrentCaptureCallback(sender, _capture, _disposed, args.BytesRecorded))
            {
                return;
            }
            bool silent;
            var clearSpeech = false;
            if (measured)
            {
                silent = ClassifyChunkLocked(rms, rawTreble, sparseIdle: !measureSpectrum && !emitIdle,
                    out clearSpeech);
                _lastIdleSilent = silent;
            }
            else
            {
                silent = !measureSpectrum && _lastIdleSilent;
            }
            _buffer?.Append(args.Buffer.AsSpan(0, args.BytesRecorded), timestamp, silent, clearSpeech,
                quietRms: measureSpectrum && measured && silent ? rms : -1);
            CheckTailLocked();
        }
        if (!measured || (!measureSpectrum && !emitIdle))
        {
            return;
        }

        var rmsLevel = DbToLevel(rms, -62, -14);
        var spectrum = measureSpectrum && format is not null
            ? _spectrum.Measure(args.Buffer, args.BytesRecorded, format) : default;
        var peakLevel = DbToLevel(peak, -56, -7);
        var level = (float)Math.Clamp((rmsLevel * 0.76) + (peakLevel * 0.24), 0, 1);

        float smoothedLevel;
        float smoothedBass;
        float smoothedMid;
        float smoothedTreble;
        lock (_sync)
        {
            // The endpoint may have changed while level calculation ran outside the lock.
            if (!IsCurrentCaptureCallback(sender, _capture, _disposed, args.BytesRecorded))
            {
                return;
            }
            var smoothing = level > _smoothedLevel ? 0.62f : 0.20f;
            _smoothedLevel += (level - _smoothedLevel) * smoothing;
            if (measureTimbre)
            {
                var bassLevel = (float)Math.Clamp(DbToLevel(rawBass, -60, -16), 0, 1);
                var midLevel = (float)Math.Clamp(DbToLevel(rawMid, -62, -18), 0, 1);
                var trebleLevel = (float)Math.Clamp(DbToLevel(rawTreble, -58, -12), 0, 1);
                _smoothedBass += (bassLevel - _smoothedBass) * smoothing;
                _smoothedMid += (midLevel - _smoothedMid) * smoothing;
                _smoothedTreble += (trebleLevel - _smoothedTreble) * (level > _smoothedLevel ? 0.75f : 0.25f);
            }

            smoothedLevel = _smoothedLevel;
            smoothedBass = _smoothedBass;
            smoothedMid = _smoothedMid;
            smoothedTreble = _smoothedTreble;
        }
        try
        {
            LevelChanged?.Invoke(this, smoothedLevel);
            if (measureTimbre)
            {
                TimbreChanged?.Invoke(this, new VoiceTimbreLevel(smoothedLevel, smoothedBass, smoothedMid, smoothedTreble)
                    { Spectrum = spectrum });
            }
        }
        catch (Exception exception)
        {
            // A UI observer must never terminate the WASAPI callback thread.
            AppLog.Write("Microphone level subscriber threw", exception);
        }
    }

    // Нули вместо звука: нейтральны для PCM-16/24/32 и float; метка «тишина» для адаптивного хвоста.
    private void AppendSilenceLocked(int bytesRecorded, long timestamp)
    {
        if (_buffer is null) return;
        var zeros = ArrayPool<byte>.Shared.Rent(bytesRecorded);
        try
        {
            Array.Clear(zeros, 0, bytesRecorded);
            _buffer.Append(zeros.AsSpan(0, bytesRecorded), timestamp, silent: true);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(zeros);
        }
        _smoothedLevel = 0;
        CheckTailLocked();
    }

    // Тишина = и RMS, и верхние частоты (шипящие затухают последними) не выше шума + SilenceMarginDb.
    private bool ClassifyChunkLocked(double rms, double treble, bool sparseIdle, out bool clearSpeech)
    {
        clearSpeech = false;
        var sessionActive = _buffer?.IsSessionActive == true;
        var rmsDb = Math.Max(20 * Math.Log10(Math.Max(rms, 0.000001)), MinFloorDb);
        // Цифровой ноль (часто приходит сразу после открытия устройства) — не оценка шума:
        // иначе пол упал бы до −90 дБ, и любой реальный шум вечно считался бы речью.
        if (rmsDb <= DigitalSilenceDb) return true;
        var trebleDb = Math.Max(20 * Math.Log10(Math.Max(treble, 0.000001)), MinFloorDb);
        _noiseFloorDb = TrackFloor(_noiseFloorDb, rmsDb, sessionActive, sparseIdle);
        _trebleFloorDb = TrackFloor(_trebleFloorDb, trebleDb, sessionActive, sparseIdle);
        var silent = IsSilent(rmsDb, _noiseFloorDb!.Value, trebleDb, _trebleFloorDb!.Value);
        // Для сокращения паузы требуем отчётливый сигнал. Тихая речь и шипящие
        // по-прежнему считаются звуком по обычным порогам.
        clearSpeech = sessionActive && !silent && rmsDb >= -50 && rmsDb >= _noiseFloorDb.Value + 12;
        return silent;
    }

    internal const double MinFloorDb = -90;
    internal const double DigitalSilenceDb = -89;

    internal static double TrackFloor(double? floor, double levelDb, bool sessionActive, bool sparseIdle = false)
    {
        if (floor is not { } current) return levelDb;
        if (levelDb < current) return levelDb;
        // При постоянном шуме сохраняем скорость адаптации трёх шагов по 100 мс.
        var alpha = sparseIdle ? 1 - 0.98 * 0.98 * 0.98 : 0.02;
        return sessionActive ? current : current + ((levelDb - current) * alpha);
    }

    internal static bool IsSilent(double rmsDb, double rmsFloorDb, double trebleDb, double trebleFloorDb) =>
        rmsDb < rmsFloorDb + SilenceMarginDb && trebleDb < trebleFloorDb + SilenceMarginDb;

    // Завершает ожидание хвоста: прошёл минимум от отпускания и накоплена тишина, либо достигнут максимум.
    private void CheckTailLocked()
    {
        if (_tailWait is { Task.IsCompleted: false } wait && _buffer is { IsSessionActive: true } buffer
            && buffer.TrySealTail(_tailRelease))
        {
            wait.TrySetResult();
        }
        else if (_settledWait is not null) CheckSettledLocked();
    }

    private CaptureSessionBuffer? TakeRetainedBuffer(string deviceId, WaveFormat format)
    {
        var buffer = _retainedBuffer;
        var reuse = buffer is not null && string.Equals(_retainedDeviceId, deviceId, StringComparison.Ordinal)
            && _retainedFormat is { } previous && previous.Encoding == format.Encoding
            && previous.SampleRate == format.SampleRate && previous.Channels == format.Channels
            && previous.BitsPerSample == format.BitsPerSample;
        _retainedBuffer = null;
        _retainedDeviceId = null;
        _retainedFormat = null;
        if (reuse) return buffer;
        buffer?.Clear();
        return null;
    }

    internal static bool IsCurrentCaptureCallback(
        object? sender,
        object? currentCapture,
        bool disposed,
        int bytesRecorded) =>
        !disposed
        && bytesRecorded > 0
        && currentCapture is not null
        && ReferenceEquals(sender, currentCapture);

    private void OnRecordingStopped(object? sender, StoppedEventArgs args)
    {
        var owners = _callbackOwners ??= [];
        owners.Add(this);
        try { ProcessRecordingStopped(sender, args); }
        finally { owners.RemoveAt(owners.Count - 1); }
    }

    private void ProcessRecordingStopped(object? sender, StoppedEventArgs args)
    {
        long generation;
        PendingDisposal? retired;
        AudioCaptureStateChangedEventArgs? change;
        lock (_sync)
        {
            if (_disposed || !ReferenceEquals(sender, _capture)) return;
            var cancelled = _buffer?.IsSessionActive == true;
            _monitoringFailure = args.Exception ?? new InvalidOperationException("WASAPI capture stopped unexpectedly.");
            _resumeWhenAvailable = !_paused || _resumeWhenAvailable;
            _paused = true;
            generation = ++_lifecycleGeneration;
            DiscardSessionLocked(clearPreRoll: true);
            retired = DetachCaptureLocked();
            change = new(GetStateLocked(GetDevicesSafe()), AudioCaptureChangeKind.DeviceUnavailable,
                cancelled, "Микрофон отключён. Выберите доступное устройство и возобновите запись.");
        }
        // Offload Join from both this callback and any synchronous subscriber re-entering Dispose.
        RunDisposal(retired);
        RaiseStateChanged(change, generation);
    }

    private void OnDevicesChanged(object? sender, EventArgs args)
    {
        PendingDisposal? retired = null;
        AudioCaptureStateChangedEventArgs? change;
        long generation;
        bool restart = false;
        lock (_lifecycleSync)
        {
            lock (_sync)
            {
                if (_disposed) return;
                var devices = GetDevicesSafe();
                var available = MicrophoneSelectionPolicy.IsAvailable(_selectedDeviceId, devices);
                var expected = ResolveActiveDeviceId(_selectedDeviceId, devices);
                var cancelled = _buffer?.IsSessionActive == true;
                if (!available)
                {
                    _resumeWhenAvailable = !_paused || _resumeWhenAvailable;
                    _paused = true;
                    _lastRecoveryDeviceId = null;
                    _monitoringFailure = new MicrophoneUnavailableException(_selectedDeviceId is null
                        ? "Системный микрофон сейчас недоступен." : "Выбранный микрофон сейчас недоступен.");
                    DiscardSessionLocked(clearPreRoll: true);
                    retired = DetachCaptureLocked();
                    ++_lifecycleGeneration;
                    change = new(GetStateLocked(devices), AudioCaptureChangeKind.DeviceUnavailable, cancelled,
                        "Микрофон отключён. Подключите устройство или выберите другое.");
                }
                else if ((_resumeWhenAvailable
                    && !string.Equals(expected, _lastRecoveryDeviceId, StringComparison.Ordinal))
                    || (!_paused && _capture is not null && _selectedDeviceId is null
                    && !string.Equals(expected, _activeDeviceId, StringComparison.Ordinal)))
                {
                    var recovering = _resumeWhenAvailable;
                    _paused = false;
                    _monitoringFailure = null;
                    _lastRecoveryDeviceId = expected;
                    DiscardSessionLocked();
                    retired = DetachCaptureLocked(retainPreRoll: true);
                    ++_lifecycleGeneration;
                    restart = true;
                    change = new(GetStateLocked(devices), recovering ? AudioCaptureChangeKind.Resumed
                        : AudioCaptureChangeKind.DefaultDeviceChanged, cancelled);
                }
                else
                {
                    if (!_resumeWhenAvailable && _paused && _monitoringFailure is MicrophoneUnavailableException)
                        _monitoringFailure = null;
                    change = new(GetStateLocked(devices), AudioCaptureChangeKind.InventoryChanged, false);
                }
                generation = _lifecycleGeneration;
            }
        }
        RunDisposal(retired);
        if (restart)
        {
            try
            {
                StartMonitoringIfCurrent(generation);
                lock (_sync)
                    change = _disposed || generation != _lifecycleGeneration ? null
                        : change! with { State = GetStateLocked(GetDevicesSafe()) };
            }
            catch (Exception exception)
            {
                lock (_sync)
                {
                    if (_disposed || generation != _lifecycleGeneration) return;
                    _paused = true;
                    _resumeWhenAvailable = true;
                    _monitoringFailure = exception;
                    change = new(GetStateLocked(GetDevicesSafe()), AudioCaptureChangeKind.DeviceUnavailable,
                        change?.ActiveTakeCancelled ?? false,
                        "Не удалось открыть микрофон. Повторите запись или выберите другое устройство.");
                }
            }
        }
        RaiseStateChanged(change, generation);
    }

    private IReadOnlyList<MicrophoneDeviceInfo> GetDevicesSafe()
    {
        try
        {
            return _deviceCatalog.GetActiveDevices();
        }
        catch (Exception exception) when (exception is COMException or MicrophoneUnavailableException)
        {
            AppLog.Write("Could not enumerate capture endpoints", exception);
            return [];
        }
    }

    private AudioCaptureState GetStateLocked(IReadOnlyList<MicrophoneDeviceInfo> devices)
    {
        var available = MicrophoneSelectionPolicy.IsAvailable(_selectedDeviceId, devices);
        return new AudioCaptureState(
            _selectedDeviceId,
            MicrophoneSelectionPolicy.DisplayName(_selectedDeviceId, devices),
            _paused,
            _capture is not null && !_paused,
            available,
            !available || _monitoringFailure is not null ? "device-unavailable" : null)
            { IsTransientlyUnavailable = _resumeWhenAvailable };
    }

    private static string? ResolveActiveDeviceId(
        string? selectedDeviceId,
        IReadOnlyList<MicrophoneDeviceInfo> devices) =>
        selectedDeviceId ?? devices.FirstOrDefault(device => device.IsDefault)?.Id;

    private void RaiseStateChanged(AudioCaptureStateChangedEventArgs? change, long generation)
    {
        lock (_sync)
            if (_disposed || change is null || generation != _lifecycleGeneration) return;
        try
        {
            StateChanged?.Invoke(this, change);
        }
        catch (Exception exception)
        {
            AppLog.Write("Microphone state subscriber threw", exception);
        }
    }

    /// <summary>
    /// Uses the exact production speech gate for an already captured benchmark WAV. Exposed only
    /// inside the assembly so the offline harness can attribute a lost take without changing the
    /// interactive path or persisting another copy of the audio.
    /// </summary>
    internal static SpeechActivitySnapshot Analyze(float[] samples, int preRollSamples, double? nearbyFloor = null)
    {
        var detector = new SpeechActivityDetector();
        var noiseFloor = AudioSignalAnalyzer.EstimateNoiseFloorDb(samples, preRollSamples, OutputSampleRate);
        // Pre-roll can contain the very first word we intentionally preserved. Use the quieter
        // boundary as background evidence so that word cannot raise its own acceptance threshold.
        // This only calibrates session acceptance; every original sample still reaches ASR.
        var tailSamples = Math.Min(samples.Length, (int)(ReleaseTailMinimum.TotalSeconds * OutputSampleRate));
        var tailFloor = AudioSignalAnalyzer.EstimateNoiseFloorDb(samples.AsSpan(samples.Length - tailSamples), OutputSampleRate);
        if (tailFloor is { } tail && (noiseFloor is null || tail < noiseFloor.Value))
        {
            noiseFloor = tail;
        }
        // Между двумя быстрыми нажатиями у короткой фразы может не быть
        // ни одного кадра фона. Используем замер с того же микрофона до неё.
        if (preRollSamples < OutputSampleRate / 25 && nearbyFloor is { } nearby &&
            (noiseFloor is null || nearby < noiseFloor.Value)) noiseFloor = nearby;
        detector.Reset(noiseFloor);
        const int frameSamples = OutputSampleRate / 50; // 20 ms
        for (var offset = 0; offset < samples.Length; offset += frameSamples)
        {
            var count = Math.Min(frameSamples, samples.Length - offset);
            double sum = 0;
            double peak = 0;
            for (var index = 0; index < count; index++)
            {
                var sample = samples[offset + index];
                sum += sample * sample;
                peak = Math.Max(peak, Math.Abs(sample));
            }
            detector.Process(Math.Sqrt(sum / Math.Max(1, count)), peak, count * 1000d / OutputSampleRate);
        }
        return detector.Snapshot();
    }

    internal static async Task<float[]> ConvertCompletedTakeAsync(
        CapturedPcm completed, WaveFormat format, CancellationToken cancellationToken)
    {
        using (completed)
        {
            // Штатная очередь захвата уже вызвала Stop из пула. Не ставим
            // готовый PCM в ту же очередь повторно. Вызовы с UI остаются асинхронными.
            if (Thread.CurrentThread.IsThreadPoolThread && SynchronizationContext.Current is null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return completed.Convert(format);
            }
            // Ownership covers cancellation before Task.Run starts as well as conversion failure.
            return await Task.Run(
                () => completed.Convert(format), cancellationToken).ConfigureAwait(false);
        }
    }

    internal static float[] ConvertToMono16Khz(ReadOnlyMemory<byte> raw, WaveFormat format)
    {
        if (raw.Length == 0)
        {
            return [];
        }

        var readableFormat = format.AsStandardWaveFormat();
        // Live windows contain complete device frames. Reuse the capture decoder and its
        // pooled mono blocks instead of allocating a second waveform before returning it.
        if (format.BlockAlign > 0 && raw.Length % format.BlockAlign == 0 && readableFormat.Channels is 1 or 2 &&
            (readableFormat.Encoding == WaveFormatEncoding.IeeeFloat && readableFormat.BitsPerSample == 32 ||
             readableFormat.Encoding == WaveFormatEncoding.Pcm && readableFormat.BitsPerSample == 16))
        {
            using var converter = new StreamingCaptureConverter(readableFormat);
            converter.Append(raw.Span);
            return converter.Complete();
        }

        if (!MemoryMarshal.TryGetArray(raw, out var segment))
        {
            segment = new ArraySegment<byte>(raw.ToArray());
        }
        using var memory = new MemoryStream(segment.Array!, segment.Offset, segment.Count, writable: false);
        using var source = new RawSourceWaveStream(memory, readableFormat);
        ISampleProvider provider = source.ToSampleProvider();
        if (provider.WaveFormat.Channels > 1)
        {
            provider = new DownmixToMonoSampleProvider(provider);
        }
        if (provider.WaveFormat.SampleRate != OutputSampleRate)
        {
            provider = new WdlResamplingSampleProvider(provider, OutputSampleRate);
        }

        var expected = Math.Max(1024, (int)Math.Ceiling(
            raw.Length / (double)Math.Max(1, format.AverageBytesPerSecond) * OutputSampleRate) + 512);
        var output = new ArrayBufferWriter<float>(expected);
        var buffer = ArrayPool<float>.Shared.Rent(ConversionBlockSamples);
        try
        {
            int read;
            while ((read = provider.Read(buffer, 0, ConversionBlockSamples)) > 0)
            {
                buffer.AsSpan(0, read).CopyTo(output.GetSpan(read));
                output.Advance(read);
            }
            return output.WrittenSpan.ToArray();
        }
        finally
        {
            ArrayPool<float>.Shared.Return(buffer, clearArray: true);
        }
    }

    private static async Task<string> PersistTakeAsync(float[] samples, CancellationToken cancellationToken)
    {
        var directory = Path.Combine(
            Egoist.Voice.Core.VoiceRuntimeProfile.DataRoot, "Temp");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"voice-{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid():N}.wav");
        await Task.Run(() => WriteTake(path, samples, cancellationToken), cancellationToken).ConfigureAwait(false);
        return path;
    }

    internal static void WriteTake(string path, float[] samples, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Own the path only after CreateNew succeeds. A failed or cancelled write must
        // never leave a partial recording behind or erase an existing take.
        var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (stream)
                WriteWave(stream, samples, cancellationToken);
        }
        catch
        {
            try { File.Delete(path); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                AppLog.Write($"Could not remove incomplete recording ({error.GetType().Name}).");
            }
            throw;
        }
    }

    internal static void WriteWave(Stream stream, ReadOnlySpan<float> samples, CancellationToken cancellationToken)
    {
        using var writer = new WaveFileWriter(stream, new WaveFormat(OutputSampleRate, 16, 1));
        var buffer = ArrayPool<byte>.Shared.Rent(8192);
        try
        {
            while (!samples.IsEmpty)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var count = Math.Min(buffer.Length / sizeof(short), samples.Length);
                var pcm = MemoryMarshal.Cast<byte, short>(buffer.AsSpan(0, count * sizeof(short)));
                for (var index = 0; index < count; index++)
                    pcm[index] = (short)Math.Round(Math.Clamp(samples[index], -1, 1) * short.MaxValue);
                writer.Write(buffer, 0, count * sizeof(short));
                samples = samples[count..];
            }
            cancellationToken.ThrowIfCancellationRequested();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    internal static string? DescribeRejection(SpeechRejection rejection) => rejection switch
    {
        SpeechRejection.MicrophoneSilent => "Микрофон молчит",
        SpeechRejection.TooQuiet => "Слишком тихо",
        SpeechRejection.TooShort => "Слишком коротко",
        SpeechRejection.NoAudio => "Нет звука",
        _ => null
    };

    internal static float DbToLevel(double amplitude, double floorDb, double ceilingDb)
    {
        var decibels = 20 * Math.Log10(Math.Max(amplitude, 0.000001));
        return (float)Math.Clamp((decibels - floorDb) / (ceilingDb - floorDb), 0, 1);
    }

    private static int AlignToBlock(int bytes, int blockAlign) =>
        Math.Max(blockAlign, bytes - (bytes % Math.Max(1, blockAlign)));

    private void DiscardSessionLocked(bool clearPreRoll = false)
    {
        ++_sessionGeneration;
        _buffer?.CancelSession();
        _spectrum.Reset();
        if (clearPreRoll)
        {
            _buffer?.Clear();
            // A concurrent restart may already have detached the ring and be waiting
            // for native disposal. A pause must also revoke that pending handoff.
            ClearRetainedBufferLocked();
        }
        _stopRequested = false;
        // StopAsync проснётся и увидит смену поколения.
        _tailWait?.TrySetResult();
        _tailWait = null;
    }

    private sealed record PendingDisposal(Action Dispose, TaskCompletionSource Completion);

    private PendingDisposal RegisterDisposalLocked(Action dispose)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingDisposals.Add(completion.Task);
        return new(dispose, completion);
    }

    private void ClearRetainedBufferLocked()
    {
        _retainedBuffer?.Clear();
        _retainedBuffer = null;
        _retainedFormat = null;
        _retainedDeviceId = null;
    }

    private PendingDisposal? DetachCaptureLocked(bool retainPreRoll = false)
    {
        if (_capture is null) return null;
        var endpoint = new AudioCaptureEndpoint(_capture, _captureDevice, _activeDeviceId ?? string.Empty);
        var oldFormat = _captureFormat;
        // Reserve completion while ownership is still protected: a concurrent ordinary Dispose
        // must see even retirement that has not yet been scheduled by the source callback.
        var retired = RegisterDisposalLocked(() => DisposeEndpoint(endpoint));
        _capture.DataAvailable -= OnDataAvailable;
        _capture.RecordingStopped -= OnRecordingStopped;
        _capture = null;
        _captureDevice = null;
        _activeDeviceId = null;
        _captureFormat = null;
        ++_sessionGeneration;
        // Перезапуск на то же устройство не должен терять кольцо: оно переиспользуется, если
        // идентификатор и формат совпадут (иначе TakeRetainedBuffer очистит его).
        ClearRetainedBufferLocked();
        if (retainPreRoll && _buffer is not null)
        {
            _retainedBuffer = _buffer;
            _retainedDeviceId = endpoint.DeviceId;
            _retainedFormat = oldFormat;
        }
        else
        {
            _buffer?.Clear();
        }
        _buffer = null;
        _noiseFloorDb = null;
        _sessionStartFloor = null;
        for (var i = 0; i < _pendingTailCaps.Count; i++) _pendingTailCaps.SetValueAtIndex(i, null);
        _trebleFloorDb = null;
        _idleMeasureCounter = 0;
        _lastIdleSilent = false;
        return retired;
    }

    private static void DisposeEndpoint(AudioCaptureEndpoint endpoint)
    {
        try
        {
            try { endpoint.Capture.StopRecording(); }
            catch (Exception exception) { AppLog.Write("Could not stop retired capture", exception); }
            endpoint.Capture.Dispose();
        }
        finally
        {
            endpoint.Device?.Dispose();
        }
    }

    private void RunDisposal(PendingDisposal? pending)
    {
        if (pending is null) return;
        // ThreadStatic does not flow into the worker (unlike AsyncLocal). One work item is
        // created per detached owned resource, never per audio buffer or level notification.
        if (_callbackOwners?.Contains(this) == true)
            _ = Task.Run(() => CompleteDisposal(pending));
        else
            CompleteDisposal(pending);
    }

    private void CompleteDisposal(PendingDisposal pending)
    {
        try { pending.Dispose(); }
        catch (Exception exception) { AppLog.Write("Retired capture cleanup failed", exception); }
        finally
        {
            pending.Completion.TrySetResult();
            lock (_sync) _pendingDisposals.Remove(pending.Completion.Task);
        }
    }

    public void Dispose()
    {
        PendingDisposal? retired = null;
        PendingDisposal? catalog = null;
        lock (_lifecycleSync)
        {
            lock (_sync)
            {
                if (!_disposed)
                {
                    _disposed = true;
                    ++_lifecycleGeneration;
                    _deviceCatalog.DevicesChanged -= OnDevicesChanged;
                    DiscardSessionLocked(clearPreRoll: true);
                    retired = DetachCaptureLocked();
                    _pendingTailCaps.Clear();
                }
                if (_ownsDeviceCatalog && !_catalogDisposalStarted)
                {
                    _catalogDisposalStarted = true;
                    catalog = RegisterDisposalLocked(_deviceCatalog.Dispose);
                }
            }
        }
        RunDisposal(retired);
        RunDisposal(catalog);
        // A synchronous observer is still on the capture thread. Waiting here would indirectly
        // self-join through the cleanup worker. A later ordinary Dispose may drain, even if the
        // logical disposed flag has already been set by that observer.
        if (_callbackOwners?.Contains(this) == true) return;
        Task[] pending;
        lock (_sync) pending = _pendingDisposals.ToArray();
        Task.WhenAll(pending).GetAwaiter().GetResult();
    }


}

// Internal factory seam: production owns a shared WasapiCapture and its MMDevice;
// tests supply a controllable IWaveIn without opening a microphone.
internal sealed record AudioCaptureEndpoint(IWaveIn Capture, IDisposable? Device, string DeviceId);
