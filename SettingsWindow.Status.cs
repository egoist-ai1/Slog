using System.Windows;
using Egoist.Voice.Core;
using Egoist.Voice.Services;

namespace Egoist.Voice;

public partial class SettingsWindow
{
    // The timer polls engine state. An unchanged tick must neither rebuild rows
    // nor move focus. Live memory figures only belong to the Models page.
    private readonly record struct ControlState(
        AudioCaptureState Audio, ActivationConfiguration Activation, string? Fallback,
        bool Recording, bool Processing, bool CanStart, bool Pending, bool Autostart,
        bool Ready, bool Parked, bool FormattingUnavailable, ModelTransferProgress? Progress);

    private ControlState? _renderedState;

    private void UpdateControlCenterState()
    {
        if (ModelsTab.IsSelected) UpdateMemoryUsageText();
        var timing = _mainWindow.LastOperationSummary;
        if (LastTimingText.Text != timing) LastTimingText.Text = timing;
        if (GeneralLastDictationText.Text != timing) GeneralLastDictationText.Text = timing;
        if (AutoQwenCheck.IsEnabled && LocalQwenStatusText.Text != _mainWindow.LocalQwenStatus)
            LocalQwenStatusText.Text = _mainWindow.LocalQwenStatus;

        var current = new ControlState(
            _mainWindow.CurrentAudioCaptureState, _mainWindow.CurrentActivationConfiguration,
            _mainWindow.ActivationFallbackNotice, _mainWindow.IsRecording, _mainWindow.IsProcessing,
            _mainWindow.CanStartRecording, _mainWindow.IsCaptureOperationPending, AutostartCheck.IsChecked == true,
            _mainWindow.IsRecognitionReadyForDisplay, _mainWindow.IsFormattingParked,
            _mainWindow.IsSpeechFormattingUnavailable, _mainWindow.RecognitionModelProgress);
        if (_renderedState == current && StartStopButton.IsEnabled == (current.Recording || current.CanStart)
            && GeneralPauseButton.IsEnabled == !current.Pending && PauseButton.IsEnabled == !current.Pending)
            return;
        var state = current.Audio;
        string title;
        string detail;
        string? pillText = null;
        System.Windows.Media.Brush statusBrush;

        if (current.Recording)
        {
            title = "Идёт запись";
            detail = "Остановите запись, чтобы вставить текст.";
            statusBrush = NormalBrush;
        }
        else if (current.Processing)
        {
            title = "Распознаю речь";
            detail = "Можно свернуть окно.";
            statusBrush = NormalBrush;
        }
        else if (!state.IsAvailable)
        {
            title = "Микрофон недоступен";
            detail = "Откройте раздел «Аудио» и выберите доступное устройство.";
            statusBrush = LoudBrush;
        }
        else if (state.IsPaused)
        {
            title = "Микрофон на паузе";
            detail = "Возобновите работу, чтобы начать диктовку.";
            pillText = "Пауза";
            statusBrush = LoudBrush;
        }
        else if (current.Fallback is { } fallbackNotice)
        {
            title = "Работает запасная кнопка";
            detail = fallbackNotice;
            statusBrush = LoudBrush;
            pillText = "Запасная кнопка";
        }
        else if (!current.Ready)
        {
            title = "Модели распознавания не готовы";
            detail = "Подробности в разделе «Модели».";
            statusBrush = LoudBrush;
            pillText = "Нет моделей";
        }
        else
        {
            title = "Всё готово к диктовке";
            detail = $"Для запуска нажмите {_mainWindow.CurrentActivationDisplayName}.";
            statusBrush = SuccessBrush;
            pillText = "Готово к диктовке";
        }

        VoiceStateTitle.Text = title;
        VoiceStateDetail.Text = detail;
        VoiceStatusText.Text = pillText ?? title;
        VoiceStatusDot.Fill = statusBrush;

        var canStart = current.Recording || current.CanStart;
        StartStopButton.IsEnabled = canStart;
        StartStopButton.Content = _mainWindow.IsRecording ? "Остановить" : "Начать";
        StartStopButton.SetValue(
            System.Windows.Automation.AutomationProperties.NameProperty,
            _mainWindow.IsRecording ? "Остановить диктовку и распознать" : "Начать диктовку");

        GeneralPauseButton.Content = state.IsUserPaused ? "Возобновить" : "Приостановить";
        SetPauseAvailability(!current.Pending);
        GeneralPauseButton.SetValue(
            System.Windows.Automation.AutomationProperties.NameProperty,
            state.IsUserPaused ? "Возобновить микрофон" : "Приостановить микрофон");

        UpdateReadiness();

        if (!_recognitionModelPreviewActive)
        {
            UpdateRecognitionModelState(current.Ready, current.Progress);
        }
        _renderedState = current;
    }

    private string RecognitionStatusLine(RecognitionModelPresentation presentation, bool allModelsReady)
    {
        var text = presentation.StatusText;
        if (VoiceRuntimeProfile.IsPortable && allModelsReady)
            text = "GigaAM v4 · русский и английский · готово без сети";
        if (allModelsReady && _mainWindow.IsFormattingParked)
            text = "Речь в памяти · пунктуация выгружена до следующей диктовки";
        if (VoiceRuntimeProfile.IsPortable && _mainWindow.IsSpeechFormattingUnavailable)
            text = "Речь готова · оформление недоступно";
        return text;
    }

    // Четыре проверки на «Главной»: то, что мешает диктовке, видно сразу и с действием.
    private void UpdateReadiness()
    {
        if (_readinessPreviewActive) return;
        var capture = _mainWindow.CurrentAudioCaptureState;
        var rows = new List<ReadinessRow>(4);

        if (!capture.IsAvailable)
            rows.Add(new("mic", "Микрофон", "Устройство недоступно. Выберите другое в разделе «Аудио».", true, false, "Выбрать"));
        else if (capture.IsPaused)
            rows.Add(new("mic", "Микрофон", $"{capture.DeviceName} · приостановлен", true, false,
                "Настроить"));
        else
            rows.Add(new("mic", "Микрофон", capture.DeviceName, false, false, null));

        var modelsReady = _mainWindow.IsRecognitionReadyForDisplay;
        var presentation = ModelProgressFormatter.ControlCenter(modelsReady, _mainWindow.RecognitionModelProgress);
        var formattingDown = _mainWindow.IsSpeechFormattingUnavailable;
        var modelsProblem = !modelsReady || presentation.IsFailure || formattingDown;
        rows.Add(new("models", "Распознавание", RecognitionStatusLine(presentation, modelsReady), modelsProblem, false,
            modelsProblem ? "Подробнее" : null));

        var keyName = _mainWindow.CurrentActivationDisplayName;
        rows.Add(_mainWindow.ActivationFallbackNotice is { } notice
            ? new ReadinessRow("key", "Кнопка запуска", $"{keyName} · запасная. {notice}", true, false, "Изменить")
            : new ReadinessRow("key", "Кнопка запуска", keyName, false, false, "Изменить"));

        rows.Add(AutostartCheck.IsChecked == true
            ? new ReadinessRow("autostart", "Автозапуск", "Вместе с Windows", false, false, null)
            : new ReadinessRow("autostart", "Автозапуск", "Выключен", false, true, "Включить"));

        // Строки пересоздаются только при изменении, чтобы не сбрасывать фокус на кнопке.
        if (_readinessRows is not null && _readinessRows.SequenceEqual(rows)) return;
        _readinessRows = rows;
        ReadinessItems.ItemsSource = rows;
    }

    private List<ReadinessRow>? _readinessRows;

    private void UpdateRecognitionModelState(
        bool allModelsReady,
        ModelTransferProgress? progress)
    {
        var presentation = ModelProgressFormatter.ControlCenter(allModelsReady, progress);
        RecognitionModelStatusText.Text = RecognitionStatusLine(presentation, allModelsReady);
        RecognitionModelStatusText.Foreground = presentation.IsFailure ? LoudBrush : MutedBrush;
        ShowModelDownloadsButton.Visibility = presentation.ShowProgress
            ? Visibility.Visible
            : Visibility.Collapsed;
        RetryModelDownloadsButton.Visibility = presentation.CanRetry
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private readonly record struct MemoryState(long MiB, bool Loaded, bool CanUnload, bool Formatting, bool Parked);
    private MemoryState? _renderedMemory;

    private void UpdateMemoryUsageText()
    {
        var snapshot = new MemoryState(
            (Environment.WorkingSet + 524288) / 1048576,
            _mainWindow.IsPrimaryEngineLoaded, _mainWindow.CanUnloadSpeechFormatter,
            _mainWindow.IsFormattingEngineLoaded, _mainWindow.IsFormattingParked);
        if (_renderedMemory == snapshot) return;
        _renderedMemory = snapshot;
        MemoryUsageText.Text = $"{snapshot.MiB} МиБ";
        if (ModelSizeText.Text.Length == 0) ModelSizeText.Text = $"{VoiceRuntimeProfile.Models.Sum(model => model.SizeBytes) / 1048576d:0.0} МиБ";

        var primaryState = snapshot.Loaded ? "в памяти" : "выгружена";
        if (!snapshot.CanUnload)
        {
            EngineMemoryText.Text = $"Модель {primaryState}";
            return;
        }
        var formatterState = snapshot.Formatting
            ? "в памяти"
            : snapshot.Parked
                ? "выгружена на простое"
                : "не загружена";
        EngineMemoryText.Text = $"Речь {primaryState} · пунктуация {formatterState}";
    }

    private sealed record ReadinessRow(
        string Id,
        string Title,
        string Detail,
        bool IsProblem,
        bool IsNeutral,
        string? ActionText)
    {
        public Visibility ActionVisibility => ActionText is null ? Visibility.Collapsed : Visibility.Visible;
        public Visibility OkVisibility => ActionText is null && !IsProblem ? Visibility.Visible : Visibility.Collapsed;
        public string ActionAutomationName => $"{ActionText}: {Title}";
    }
}
