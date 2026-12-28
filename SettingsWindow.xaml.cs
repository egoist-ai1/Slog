using System.IO;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Egoist.Voice.Controls;
using Egoist.Voice.Core;
using Egoist.Voice.Services;

namespace Egoist.Voice;

public partial class SettingsWindow : Window
{
    private System.Windows.Media.Brush MutedBrush => (System.Windows.Media.Brush)FindResource("AppTextMutedBrush");
    private System.Windows.Media.Brush NormalBrush => (System.Windows.Media.Brush)FindResource("AppAccentBrush");
    private System.Windows.Media.Brush LoudBrush => (System.Windows.Media.Brush)FindResource("AppWarningBrush");
    private System.Windows.Media.Brush SuccessBrush => (System.Windows.Media.Brush)FindResource("AppSuccessBrush");
    private System.Windows.Media.Brush PrimaryBrush => (System.Windows.Media.Brush)FindResource("AppTextPrimaryBrush");
    private readonly MainWindow _mainWindow;
    private readonly DictationSettingsService _settingsService;
    private readonly RecentRecordingHistoryService _recentRecordings;
    private readonly Action? _quit;
    private readonly DispatcherTimer _levelTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(50) };
    private readonly DispatcherTimer _stateTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _volumeSaveTimer = new() { Interval = TimeSpan.FromMilliseconds(180) };
    private bool _loading;
    private bool _allowClose;
    private bool _closed;
    private bool _active;
    private bool _loadedForShow;
    private bool _selectingMicrophone;
    private (AudioLevelBand Band, bool Paused)? _renderedLevel;
    private Task? _microphoneRefreshTask;
    private bool _recognitionModelPreviewActive;
    public bool DiagnosticPreview { get; set; }

    public SettingsWindow(MainWindow mainWindow, DictationSettingsService settingsService, Action? quit = null)
    {
        InitializeComponent();
        var workArea = SystemParameters.WorkArea;
        MinWidth = Math.Min(MinWidth, workArea.Width);
        MinHeight = Math.Min(MinHeight, workArea.Height);
        Width = Math.Min(Width, workArea.Width);
        Height = Math.Min(Height, workArea.Height);
        ApplyLayout(Width, Height);
        _mainWindow = mainWindow;
        _settingsService = settingsService;
        _recentRecordings = mainWindow.RecentRecordings;
        _quit = quit;
        AddHandler(System.Windows.Controls.Primitives.ToggleButton.CheckedEvent, new RoutedEventHandler(Switch_OnChanged));
        AddHandler(System.Windows.Controls.Primitives.ToggleButton.UncheckedEvent, new RoutedEventHandler(Switch_OnChanged));
        ThemeCombo.ItemsSource = ThemeChoices;
        ActivationCombo.ItemsSource = ActivationChoices;
        ActivationCombo.DisplayMemberPath = nameof(ActivationChoice.Label);
        ExitButton.Visibility = quit is null ? Visibility.Collapsed : Visibility.Visible;
        MicrophoneCombo.DisplayMemberPath = nameof(MicrophoneChoice.Label);
        _levelTimer.Tick += (_, _) => UpdateLevelMeter();
        _stateTimer.Tick += (_, _) => UpdateControlCenterState();
        _volumeSaveTimer.Tick += (_, _) =>
        {
            _volumeSaveTimer.Stop();
            SaveGeneralSettings();
        };
        // При первом показе приходят и IsVisibleChanged(true), и Loaded (первым идёт IsVisibleChanged,
        // когда IsLoaded ещё false). Загрузка выполняется ровно один раз за показ.
        Loaded += (_, _) => UpdateWindowActivity();
        Unloaded += (_, _) => DeactivateSettings();
        IsVisibleChanged += (_, _) =>
        {
            UpdateWindowActivity();
            if (!IsVisible)
            {
                _loadedForShow = false;
                FlushPendingVolumeSettings();
                _textOperation?.Cancel();
                _recentRecordings.StopPlayback();
                _mainWindow.ScheduleIdleWorkingSetCheck();
            }
        };
        StateChanged += (_, _) =>
        {
            UpdateWindowActivity();
            if (WindowState == WindowState.Minimized)
            {
                _mainWindow.ScheduleIdleWorkingSetCheck();
            }
        };
        Closing += (_, args) =>
        {
            FlushPendingVolumeSettings();
            if (!_allowClose)
            {
                args.Cancel = true;
                Hide();
            }
        };
        Closed += (_, _) =>
        {
            _closed = true;
            DeactivateSettings();
            _textOperation?.Cancel();
            _volumeSaveTimer.Stop();
        };
    }

    private void RootGrid_OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        // Контент растягивается адаптивно в 1:1 ClearType без масштабирования Viewbox;
        // значок кнопки разворачивания синхронизируется с WindowState.
        if (MaximizeButton is not null)
        {
            MaximizeButton.Content = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
            MaximizeButton.ToolTip = WindowState == WindowState.Maximized ? "Восстановить" : "Развернуть";
        }
    }

    public void ShowAndActivate() => ShowPageAndActivate(SettingsTabs.SelectedItem);

    private void ShowPageAndActivate(object? page)
    {
        var refresh = _active && ReferenceEquals(SettingsTabs.SelectedItem, page);
        SettingsTabs.SelectedItem = page;
        if (!IsVisible)
        {
            Show();
        }
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }
        if (!DiagnosticPreview)
        {
            Activate();
            Focus();
        }
        if (refresh) RefreshActivePage();
    }

    public void ShowHistoryAndActivate() => ShowPageAndActivate(HistoryTab);
    public void ShowAppearanceAndActivate() => ShowPageAndActivate(AppearanceTab);
    public void ShowFeedbackAndActivate() => ShowPageAndActivate(AudioTab);
    public void ShowGeneralAndActivate() => ShowPageAndActivate(GeneralTab);

    // Static render fixture: все четыре проблемные строки «Готовности» сразу; реальные настройки не меняются.
    public void ShowReadinessProblemsPreview()
    {
        ShowGeneralAndActivate();
        _readinessPreviewActive = true;
        var rows = new List<ReadinessRow>
        {
            new("mic", "Микрофон", "Устройство недоступно. Выберите другое в разделе «Аудио».", true, false, "Выбрать"),
            new("models", "Распознавание", "GigaAM v4 · ядро · не удалось скачать", true, false, "Подробнее"),
            new("key", "Кнопка запуска", "Mouse 5 · запасная. Кнопка занята другой программой.", true, false, "Изменить"),
            new("autostart", "Автозапуск", "Выключен: после перезагрузки Слог не запустится сам", false, true, "Включить")
        };
        _readinessRows = rows;
        ReadinessItems.ItemsSource = rows;
    }

    private bool _readinessPreviewActive;

    public void ShowRecognitionAndActivate() => ShowPageAndActivate(RecognitionTab);

    public void ShowTranslationEngineRepairPreview()
    {
        ShowRecognitionAndActivate();
        UpdateTranslationEngineState(new TranslationEngineHealth(
            TranslationEngineHealthState.RepairRequired,
            "Нужно восстановить движок",
            "Runtime-пакет повреждён или неполон. Переустановите Слог и повторите проверку.",
            CanRetry: true));
    }

    public void ShowRecognitionModelFailurePreview()
    {
        ShowModelsAndActivate();
        _recognitionModelPreviewActive = true;
        UpdateRecognitionModelState(
            allModelsReady: false,
            new ModelTransferProgress(
                "GigaAM v4 · ядро",
                1,
                5,
                ModelTransferStage.Failed,
                0,
                318_995_997,
                0,
                0));
    }

    // Static render fixture only; never changes the real engine or saved settings.
    public void ShowRecognitionFormattingUnavailablePreview()
    {
        ShowModelsAndActivate();
        _recognitionModelPreviewActive = true;
        UpdateRecognitionModelState(allModelsReady: true, progress: null);
        RecognitionModelStatusText.Text = "Речь готова · оформление недоступно";
    }
    public void ShowFilledHistoryPreview()
    {
        ShowHistoryAndActivate();
        var now = DateTime.Now;
        HistoryItemsControl.ItemsSource = new[]
        {
            new HistoryItemPresentation("preview-1", $"Сегодня, {now:HH:mm}", "0:08 · Распознано", "Остановить", "Остановить воспроизведение записи", false),
            new HistoryItemPresentation("preview-2", $"Сегодня, {now.AddMinutes(-4):HH:mm}", "0:15 · Распознано", "Слушать", "Воспроизвести запись", false),
            new HistoryItemPresentation("preview-3", "Вчера, 22:41", "0:04 · Обработка не завершена", "Слушать", "Воспроизвести запись", true)
        };
        HistoryEmptyState.Visibility = Visibility.Collapsed;
        HistoryItemsControl.Visibility = Visibility.Visible;
        ClearHistoryButton.IsEnabled = true;
        HistorySummaryText.Text = "3 из 3 · 0:27 аудио";
        HistoryStateMessage.Visibility = Visibility.Collapsed;
    }

    public void CloseForExit()
    {
        _allowClose = true;
        Close();
    }

    public void RenderPreview(string outputPath)
    {
        UpdateLayout();
        var dpi = VisualTreeHelper.GetDpi(this);
        var bitmap = new RenderTargetBitmap(
            (int)Math.Ceiling(ActualWidth * dpi.DpiScaleX),
            (int)Math.Ceiling(ActualHeight * dpi.DpiScaleY),
            dpi.PixelsPerInchX,
            dpi.PixelsPerInchY,
            PixelFormats.Pbgra32);
        bitmap.Render(this);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(outputPath);
        encoder.Save(stream);
        if (DiagnosticPreview && SettingsTabs.SelectedItem is TabItem { Content: FrameworkElement page })
        {
            var viewport = page.TransformToAncestor(this).TransformBounds(new Rect(page.RenderSize));
            var controls = new List<object>();
            var overflow = new List<string>();
            void Inspect(DependencyObject node)
            {
                if (node is FrameworkElement element && element.IsVisible && !string.IsNullOrEmpty(element.Name) &&
                    (element is System.Windows.Controls.Button or System.Windows.Controls.CheckBox or System.Windows.Controls.ComboBox or System.Windows.Controls.TextBox or TextBlock))
                {
                    var bounds = element.TransformToAncestor(this).TransformBounds(new Rect(element.RenderSize));
                    var fits = bounds.Top >= viewport.Top - 2 && bounds.Bottom <= viewport.Bottom + 2 &&
                        bounds.Left >= viewport.Left - 2 && bounds.Right <= viewport.Right + 2;
                    controls.Add(new { element.Name, fits, bounds.X, bounds.Y, bounds.Width, bounds.Height });
                    if (!fits) overflow.Add(element.Name);
                }
                for (var index = 0; index < VisualTreeHelper.GetChildrenCount(node); index++) Inspect(VisualTreeHelper.GetChild(node, index));
            }
            Inspect(page);
            File.WriteAllText(Path.ChangeExtension(outputPath, ".layout.json"), System.Text.Json.JsonSerializer.Serialize(
                new
                {
                    fits = overflow.Count == 0, page = ((TabItem)SettingsTabs.SelectedItem).Name, width = ActualWidth, height = ActualHeight,
                    contentWidth = SettingsContent.ActualWidth, tabsWidth = SettingsTabs.ActualWidth, pageWidth = page.ActualWidth,
                    overflow, controls
                },
                new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        }
    }

    public void OpenMicrophoneDropdownForPreview() => MicrophoneCombo.IsDropDownOpen = true;

    public void RenderScreenPreview(string outputPath)
    {
        UpdateLayout();
        var dpi = VisualTreeHelper.GetDpi(this);
        var topLeft = PointToScreen(new System.Windows.Point(0, 0));
        var width = Math.Max(1, (int)Math.Ceiling(ActualWidth * dpi.DpiScaleX));
        var height = Math.Max(1, (int)Math.Ceiling(ActualHeight * dpi.DpiScaleY));
        using var bitmap = new System.Drawing.Bitmap(
            width,
            height,
            System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var graphics = System.Drawing.Graphics.FromImage(bitmap))
        {
            graphics.CopyFromScreen(
                (int)Math.Round(topLeft.X),
                (int)Math.Round(topLeft.Y),
                0,
                0,
                new System.Drawing.Size(width, height),
                System.Drawing.CopyPixelOperation.SourceCopy);
        }
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);
        bitmap.Save(outputPath, System.Drawing.Imaging.ImageFormat.Png);
    }

    private void LoadGeneralSettings()
    {
        _loading = true;
        try
        {
            var settings = _settingsService.Load();
            LoadTextSettings(settings);
            SpeechPunctuationCheck.IsChecked = settings.FormatSpeechPunctuation;
            ContextualTermsCheck.IsChecked = settings.ContextualTerms;
            TinyInputOptions.Visibility = VoiceRuntimeProfile.ModelName == "TinyASR" ? Visibility.Visible : Visibility.Collapsed;
            if (TinyInputOptions.Visibility == Visibility.Visible) CommandModeHint.Visibility = Visibility.Collapsed;
            InlineDictationCheck.IsChecked = settings.InlineDictation;
            TranslateEnglishCheck.IsChecked = settings.TranslateToEnglish;
            RememberFieldCheck.IsChecked = settings.RememberClickedField;
            InlineDictationCheck.IsEnabled = settings.PreserveSpokenWords || settings.TranslateToEnglish;
            RememberFieldCheck.IsEnabled = settings.InlineDictation && InlineDictationCheck.IsEnabled;
            PersonalHintsCheck.IsChecked = settings.UsePersonalHints;
            PersonalHintsCheck.IsEnabled = settings.PreserveSpokenWords && settings.ApplyDictionary && settings.ContextualTerms;
            StructureCheck.IsChecked = settings.StructureDictation;
            StructureCheck.IsEnabled = settings.FormatSpeechPunctuation;
            UnloadIdleFormatterCheck.IsChecked = settings.UnloadFormatterOnIdle;
            var legacyFormattingControls = _mainWindow.CanUnloadSpeechFormatter
                ? Visibility.Visible : Visibility.Collapsed;
            UnloadIdleFormatterCheck.Visibility = UnloadIdleFormatterHint.Visibility = legacyFormattingControls;
            NumbersCheck.Visibility = NumbersHint.Visibility = legacyFormattingControls;
            UnloadIdleFormatterCheck.IsEnabled = settings.FormatSpeechPunctuation;
            NumbersCheck.IsEnabled = VoiceCommandsCheck.IsEnabled =
                !settings.PreserveSpokenWords;
            NumbersCheck.IsChecked = settings.ApplyNumberNormalization;
            VoiceCommandsCheck.IsChecked = settings.ApplyVoiceCommands;
            if (VoiceRuntimeProfile.ManagesWindowsStartup)
                AutostartCheck.IsChecked = AutostartService.IsEnabled();
            else
                AutostartCheck.Visibility = Visibility.Collapsed;
            RestoreClipboardCheck.IsChecked = settings.RestoreClipboard;
            SoundCheck.IsChecked = settings.SoundFeedback;
            SoundVolumeSlider.Value = settings.SoundVolume;
            SoundVolumeLabel.Text = FormatVolume(settings.SoundVolume);
            NotificationsCheck.IsChecked = settings.DesktopNotifications;
            ThemeCombo.SelectedItem = ThemeChoices.First(choice => choice.Theme == settings.Theme);
            HistorySaveCheck.IsChecked = settings.SaveRecentRecordings;
        }
        finally
        {
            _loading = false;
        }
    }

    private void RequestMicrophoneInventoryRefresh()
    {
        if (!_active || !AudioTab.IsSelected || _microphoneRefreshTask is { IsCompleted: false }) return;
        _microphoneRefreshTask = RefreshMicrophoneInventoryAsync();
    }

    private async Task RefreshMicrophoneInventoryAsync()
    {
        try
        {
            await _mainWindow.RefreshCaptureDevicesAsync();
            if (!_active || !AudioTab.IsSelected) return;
            RefreshMicrophones();
            UpdateControlCenterState();
        }
        catch (Exception exception)
        {
            if (_active) AppLog.Write("Settings microphone inventory refresh failed", exception);
        }
    }

    private void RefreshMicrophones()
    {
        var previousLoading = _loading;
        _loading = true;
        try
        {
            var state = _mainWindow.CurrentAudioCaptureState;
            var devices = _mainWindow.CaptureDevices;
            var defaultDevice = devices.FirstOrDefault(device => device.IsDefault);
            var choices = new List<MicrophoneChoice>
            {
                new(null, defaultDevice is null
                    ? "Системный микрофон · недоступен"
                    : $"Системный · {defaultDevice.Name}")
            };
            choices.AddRange(devices.Select(device => new MicrophoneChoice(
                device.Id,
                device.IsDefault ? $"{device.Name} · по умолчанию" : device.Name)));
            if (state.SelectedDeviceId is not null
                && choices.All(choice => !string.Equals(choice.Id, state.SelectedDeviceId, StringComparison.Ordinal)))
            {
                choices.Add(new MicrophoneChoice(state.SelectedDeviceId, "Выбранный микрофон · недоступен"));
            }

            if (MicrophoneCombo.ItemsSource is not List<MicrophoneChoice> existing || !existing.SequenceEqual(choices))
                MicrophoneCombo.ItemsSource = choices;
            else
                choices = existing;
            var selected = choices.First(choice => string.Equals(
                choice.Id,
                state.SelectedDeviceId,
                StringComparison.Ordinal));
            if (!_selectingMicrophone && !ReferenceEquals(MicrophoneCombo.SelectedItem, selected))
                MicrophoneCombo.SelectedItem = selected;
            MicrophoneCombo.IsEnabled = !_selectingMicrophone &&
                (state.IsAvailable || state.SelectedDeviceId is not null || MicrophoneCombo.Items.Count > 1);
        }
        catch (Exception exception)
        {
            MicrophoneStatus.Text = "Не удалось получить список микрофонов.";
            MicrophoneStatus.Foreground = LoudBrush;
            AppLog.Write("Settings microphone refresh failed", exception);
        }
        finally
        {
            _loading = previousLoading;
        }
    }

    private async void MicrophoneCombo_OnSelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_loading || _selectingMicrophone || MicrophoneCombo.SelectedItem is not MicrophoneChoice choice)
        {
            return;
        }
        string? error = null;
        try
        {
            _selectingMicrophone = true;
            MicrophoneCombo.IsEnabled = false;
            await _mainWindow.SelectMicrophoneAsync(choice.Id);
        }
        catch (Exception exception)
        {
            error = exception.Message;
        }
        finally
        {
            _selectingMicrophone = false;
            if (_active && AudioTab.IsSelected)
            {
                RefreshMicrophones();
                UpdateControlCenterState();
                if (error is not null) ShowAudioError(error);
            }
        }
    }

    private async void PauseButton_OnClick(object sender, RoutedEventArgs e)
    {
        try
        {
            SetPauseAvailability(false);
            var state = _mainWindow.CurrentAudioCaptureState;
            await _mainWindow.SetMicrophonePausedAsync(!state.IsUserPaused);
        }
        catch (Exception exception)
        {
            if (_active && AudioTab.IsSelected) ShowAudioError(exception.Message);
        }
        finally
        {
            if (_active) UpdateControlCenterState();
        }
    }

    private async void StartStopButton_OnClick(object sender, RoutedEventArgs e)
    {
        try
        {
            _renderedState = null;
            StartStopButton.IsEnabled = false;
            await _mainWindow.ToggleRecordingAsync();
        }
        catch (Exception exception)
        {
            VoiceStateTitle.Text = "Не удалось изменить состояние диктовки";
            VoiceStateDetail.Text = exception.Message;
            VoiceStatusDot.Fill = LoudBrush;
            AppLog.Write("Control center start/stop failed", exception);
        }
        finally
        {
            if (_active) UpdateControlCenterState();
        }
    }

    private void ActivationCombo_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || ActivationCombo.SelectedItem is not ActivationChoice choice)
        {
            return;
        }

        if (choice.Binding == ActivationBinding.CustomMouse)
        {
            MouseButtonsPanel.Visibility = Visibility.Visible;
            ActivationStatus.Text = "Отметьте кнопки и примените выбор.";
            ActivationStatus.Foreground = MutedBrush;
            return;
        }

        if (_mainWindow.TrySetActivationBinding(choice.Binding, out var error))
        {
            RefreshActivationState();
            return;
        }

        ActivationEditor.Visibility = Visibility.Visible;
        ActivationStatus.Text = error ?? "Не удалось сменить кнопку запуска.";
        ActivationStatus.Foreground = LoudBrush;
        RefreshActivationState();
    }

    private void CustomShortcutButton_OnClick(object sender, RoutedEventArgs e)
    {
        _mainWindow.SetActivationCaptureActive(true);
        CustomShortcutDialog dialog;
        bool accepted;
        try
        {
            dialog = new CustomShortcutDialog(_mainWindow.CurrentCustomShortcut) { Owner = this };
            accepted = dialog.ShowDialog() == true;
        }
        finally
        {
            _mainWindow.SetActivationCaptureActive(false);
        }

        if (!accepted)
        {
            return;
        }

        if (_mainWindow.TrySetCustomShortcut(dialog.SelectedShortcut, out var error))
        {
            RefreshActivationState();
            return;
        }

        ActivationEditor.Visibility = Visibility.Visible;
        ActivationStatus.Text = error ?? "Не удалось назначить сочетание.";
        ActivationStatus.Foreground = LoudBrush;
    }

    private void ApplyMouseButtons_OnClick(object sender, RoutedEventArgs e)
    {
        var buttons = MouseActivationButtons.None;
        if (MouseMiddleCheck.IsChecked == true) buttons |= MouseActivationButtons.Middle;
        if (Mouse4Check.IsChecked == true) buttons |= MouseActivationButtons.Mouse4;
        if (Mouse5Check.IsChecked == true) buttons |= MouseActivationButtons.Mouse5;
        if (_mainWindow.TrySetMouseButtons(buttons, KeepKeyboardCheck.IsChecked == true, out var error))
        {
            RefreshActivationState();
            return;
        }
        ActivationStatus.Text = error ?? "Не удалось назначить кнопки мыши.";
        ActivationStatus.Foreground = LoudBrush;
    }

    private async void ReloadDictionary_OnClick(object sender, RoutedEventArgs e)
    {
        var button = (System.Windows.Controls.Button)sender;
        button.IsEnabled = false;
        try
        {
            var snapshot = await Task.Run(_settingsService.ReadDictionarySnapshot);
            if (!IsLoaded) return;
            if (snapshot is null)
            {
                CorrectionStatus.Text = "Проверьте файл dictionary.json. Прежние правила сохранены.";
                return;
            }
            CorrectionStatus.Text = _mainWindow.ReloadDictionary(snapshot)
                ? "Словарь обновлён. Новые правила применятся со следующей фразы."
                : "Для правил из файла выберите режим «Словарь и голосовые команды».";
        }
        finally { button.IsEnabled = true; }
    }

    private void OpenDictionaryButton_OnClick(object sender, RoutedEventArgs e)
    {
        try
        {
            _settingsService.EnsureDictionaryTemplate();
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = _settingsService.DictionaryPath,
                UseShellExecute = true
            });
        }
        catch (Exception exception)
        {
            VoiceStateTitle.Text = "Не удалось открыть словарь";
            VoiceStateDetail.Text = "Проверьте доступ к локальной папке настроек.";
            AppLog.Write("Could not open the user dictionary from settings", exception);
        }
    }

    private void ExitButton_OnClick(object sender, RoutedEventArgs e)
    {
        Hide();
        _quit?.Invoke();
    }

    private async void TranslationEngineRefreshButton_OnClick(object sender, RoutedEventArgs e)
    {
        TranslationEngineRefreshButton.IsEnabled = false;
        try
        {
            UpdateTranslationEngineState(TranslationEngineHealth.Initial);
            var health = await _mainWindow.RefreshTranslationEngineAsync();
            UpdateTranslationEngineState(health);
        }
        catch (OperationCanceledException)
        {
            // Application shutdown owns the cancellation.
        }
        finally
        {
            TranslationEngineRefreshButton.IsEnabled = true;
        }
    }

    private void ShowModelDownloadsButton_OnClick(object sender, RoutedEventArgs e) =>
        _mainWindow.ShowModelDownloadStatus();

    private void RetryModelDownloadsButton_OnClick(object sender, RoutedEventArgs e)
    {
        _mainWindow.RetryModelDownloads();
        UpdateControlCenterState();
    }

    private void GeneralSetting_OnChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        if (sender != TranslateEnglishCheck)
        {
            SaveGeneralSettings();
            return;
        }
        _mainWindow.TrySetEnglishTranslation(TranslateEnglishCheck.IsChecked == true);
        RefreshEnglishTranslation();
    }

    internal void RefreshEnglishTranslation()
    {
        var loading = _loading;
        _loading = true;
        try
        {
            TranslateEnglishCheck.IsChecked = _mainWindow.EnglishTranslationEnabled;
            TranslateEnglishCheck.IsEnabled = _mainWindow.CanChangeEnglishTranslation;
            InlineDictationCheck.IsEnabled = FormattingModeCombo.SelectedIndex == 0 || _mainWindow.EnglishTranslationEnabled;
            RememberFieldCheck.IsEnabled = InlineDictationCheck.IsEnabled && InlineDictationCheck.IsChecked == true;
        }
        finally { _loading = loading; }
    }

    private void Autostart_OnChanged(object sender, RoutedEventArgs e)
    {
        if (_loading || !VoiceRuntimeProfile.ManagesWindowsStartup) return;
        var wanted = AutostartCheck.IsChecked == true;
        var executable = Environment.ProcessPath;
        if (string.IsNullOrEmpty(executable) || !AutostartService.SetEnabled(wanted, executable))
        {
            // Registry refused the change: show the real state instead of a switch that lies.
            _loading = true;
            try { AutostartCheck.IsChecked = AutostartService.IsEnabled(); }
            finally { _loading = false; }
            UpdateControlCenterState();
            return;
        }

        // Remember the explicit choice so startup restores the entry only while the user wants it.
        _settingsService.Save(_settingsService.Load() with { Autostart = wanted });
        UpdateControlCenterState();
    }

    private void SoundVolumeSlider_OnValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading)
        {
            return;
        }
        _volumeSaveTimer.Stop();
        _volumeSaveTimer.Start();
        SoundVolumeLabel.Text = FormatVolume(e.NewValue);
    }

    private void SaveGeneralSettings()
    {
        if (_loading)
        {
            return;
        }
        var punctuationEnabled = SpeechPunctuationCheck.IsChecked == true;
        StructureCheck.IsEnabled = punctuationEnabled;
        UnloadIdleFormatterCheck.IsEnabled = punctuationEnabled;
        var current = _settingsService.Load();
        PersonalHintsCheck.IsEnabled = current.PreserveSpokenWords && current.ApplyDictionary && ContextualTermsCheck.IsChecked == true;
        InlineDictationCheck.IsEnabled = current.PreserveSpokenWords || TranslateEnglishCheck.IsChecked == true;
        RememberFieldCheck.IsEnabled = InlineDictationCheck.IsEnabled && InlineDictationCheck.IsChecked == true;
        _settingsService.Save(current with
        {
            FormatSpeechPunctuation = punctuationEnabled,
            InlineDictation = InlineDictationCheck.IsChecked == true,
            RememberClickedField = RememberFieldCheck.IsChecked == true,
            UsePersonalHints = PersonalHintsCheck.IsChecked == true,
            ContextualTerms = ContextualTermsCheck.IsChecked == true,
            StructureDictation = StructureCheck.IsChecked == true,
            UnloadFormatterOnIdle = UnloadIdleFormatterCheck.IsChecked == true,
            ApplyNumberNormalization = NumbersCheck.IsChecked == true,
            ApplyVoiceCommands = VoiceCommandsCheck.IsChecked == true,
            RestoreClipboard = RestoreClipboardCheck.IsChecked == true,
            SoundFeedback = SoundCheck.IsChecked == true,
            SoundVolume = Math.Clamp(SoundVolumeSlider.Value, 0, 1),
            DesktopNotifications = NotificationsCheck.IsChecked == true
        });
        _mainWindow.ApplyDictationSettings();
    }

    private void ThemeCombo_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || ThemeCombo.SelectedItem is not ThemeChoice choice)
        {
            return;
        }

        var current = _settingsService.Load();
        _settingsService.Save(current with { Theme = choice.Theme });
        _mainWindow.ApplyDictationSettings();
        UpdateAppearanceStatus();
    }

    private void SoundPreviewButton_OnClick(object sender, RoutedEventArgs e)
    {
        SaveGeneralSettings();
        _mainWindow.PreviewFeedbackSound();
    }

    private void UpdateActivityTimers()
    {
        var audioMonitorActive = _active && AudioTab.IsSelected && _mainWindow.CurrentAudioCaptureState.IsMonitoring;
        if (audioMonitorActive == _levelTimer.IsEnabled) return;
        _mainWindow.SetAudioLevelMonitoringActive(audioMonitorActive);
        if (audioMonitorActive) _levelTimer.Start();
        else _levelTimer.Stop();
    }

    private void FlushPendingVolumeSettings()
    {
        if (!_volumeSaveTimer.IsEnabled) return;
        _volumeSaveTimer.Stop();
        SaveGeneralSettings();
    }

    private void UpdateWindowActivity()
    {
        if (_closed || !IsLoaded || !IsVisible || WindowState == WindowState.Minimized)
        {
            DeactivateSettings();
            return;
        }
        if (_active) return;
        if (!_loadedForShow)
        {
            _corrections = null;
            LoadGeneralSettings();
            _loadedForShow = true;
        }
        ActivateSettings();
    }

    private void ActivateSettings()
    {
        if (_active || _closed) return;
        _active = true;
        _mainWindow.AudioCaptureStateChanged += OnAudioCaptureStateChanged;
        _mainWindow.ThemeChanged += OnThemeChanged;
        _mainWindow.ActivationBindingChanged += OnActivationBindingChanged;
        _mainWindow.TranslationEngineHealthChanged += OnTranslationEngineHealthChanged;
        _recentRecordings.Changed += OnRecentRecordingsChanged;
        _recentRecordings.PlaybackChanged += OnRecentRecordingPlaybackChanged;
        try
        {
            RefreshActivePage();
            if (_active) _stateTimer.Start();
        }
        catch
        {
            DeactivateSettings();
            throw;
        }
    }

    private void DeactivateSettings()
    {
        if (!_active) return;
        _active = false;
        StopSettingsMotion();
        _stateTimer.Stop();
        UpdateActivityTimers();
        _mainWindow.AudioCaptureStateChanged -= OnAudioCaptureStateChanged;
        _mainWindow.ThemeChanged -= OnThemeChanged;
        _mainWindow.ActivationBindingChanged -= OnActivationBindingChanged;
        _mainWindow.TranslationEngineHealthChanged -= OnTranslationEngineHealthChanged;
        _recentRecordings.Changed -= OnRecentRecordingsChanged;
        _recentRecordings.PlaybackChanged -= OnRecentRecordingPlaybackChanged;
    }

    private void RefreshActivePage()
    {
        _renderedState = null;
        UpdateActivityTimers();
        if (GeneralTab.IsSelected) RefreshActivationState();
        else if (AudioTab.IsSelected)
        {
            _renderedLevel = null;
            RefreshMicrophones();
            RequestMicrophoneInventoryRefresh();
        }
        else if (RecognitionTab.IsSelected)
        {
            if (_corrections == null) LoadCorrections();
            UpdateTranslationEngineState(_mainWindow.CurrentTranslationEngineHealth);
        }
        else if (HistoryTab.IsSelected) RefreshHistory();
        else if (AppearanceTab.IsSelected) UpdateAppearanceStatus();
        UpdateControlCenterState();
    }

    private void SettingsTabs_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_active || !ReferenceEquals(e.Source, SettingsTabs)) return;
        RefreshActivePage();
        if (e.RemovedItems.Count > 0)
            AnimatePage(SettingsTabs.Items.IndexOf(e.RemovedItems[0]));
    }

    private void UpdateAppearanceStatus()
    {
        ThemeStatus.Text = _mainWindow.EffectiveTheme switch
        {
            EffectiveAppTheme.Light => "Светлая тема",
            EffectiveAppTheme.HighContrast => "Высокая контрастность Windows",
            _ => "Тёмная тема"
        };
        MotionStatus.Text = _mainWindow.ReducedMotion
            ? "Анимации ограничены в Windows."
            : "Анимации разрешены в Windows.";
    }

    private static string FormatVolume(double volume) => $"{Math.Round(Math.Clamp(volume, 0, 1) * 100):0}%";

    private async void HistorySave_OnChanged(object sender, RoutedEventArgs e)
    {
        if (_loading)
        {
            return;
        }

        var enabled = HistorySaveCheck.IsChecked == true;
        if (!enabled)
        {
            var answer = System.Windows.MessageBox.Show(
                this,
                "Отключить сохранение новых записей. Удалить и три уже сохранённые записи?",
                "Локальная история",
                MessageBoxButton.YesNoCancel,
                MessageBoxImage.Question,
                MessageBoxResult.No);
            if (answer == MessageBoxResult.Cancel)
            {
                _loading = true;
                HistorySaveCheck.IsChecked = true;
                _loading = false;
                return;
            }

            SaveHistorySetting(false);
            _recentRecordings.StopPlayback();
            _recentRecordings.CancelPending();
            if (answer == MessageBoxResult.Yes)
            {
                await _recentRecordings.ClearAsync();
            }
        }
        else
        {
            SaveHistorySetting(true);
        }

        RefreshHistory();
    }

    private void SaveHistorySetting(bool enabled)
    {
        var current = _settingsService.Load();
        _settingsService.Save(current with { SaveRecentRecordings = enabled });
        _mainWindow.ApplyDictationSettings();
    }

    private async void HistoryPlayButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: string id })
        {
            return;
        }

        await _recentRecordings.PlayAsync(id);
        RefreshHistory();
    }

    private async void HistoryDeleteButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: string id })
        {
            return;
        }

        await _recentRecordings.DeleteAsync(id);
        RefreshHistory();
    }

    private async void ClearHistoryButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (_recentRecordings.GetItems().Count == 0)
        {
            return;
        }

        var answer = System.Windows.MessageBox.Show(
            this,
            "Удалить все локальные записи без возможности восстановления?",
            "Очистить историю",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        await _recentRecordings.ClearAsync();
        RefreshHistory();
    }

    private void OnRecentRecordingsChanged(object? sender, EventArgs e) => RefreshHistory();

    private void OnRecentRecordingPlaybackChanged(
        object? sender,
        RecentRecordingPlaybackChangedEventArgs e) => RefreshHistory();

    private void RefreshHistory()
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(RefreshHistory);
            return;
        }

        // History may change repeatedly during dictation. Read the latest snapshot
        // on entry instead of rebuilding controls while the editor is hidden.
        if (!_active || !HistoryTab.IsSelected) return;
        var items = _recentRecordings.GetItems();
        var playing = _recentRecordings.PlayingRecordingId;
        var rows = items.Select(item => HistoryItemPresentation.From(item, playing)).ToArray();
        if (HistoryItemsControl.ItemsSource is not HistoryItemPresentation[] existing || !existing.SequenceEqual(rows))
            HistoryItemsControl.ItemsSource = rows;
        HistoryEmptyState.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        HistoryItemsControl.Visibility = items.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        ClearHistoryButton.IsEnabled = items.Count > 0;
        var seconds = Math.Max(0, (int)Math.Round(items.Sum(item => item.Duration.TotalSeconds)));
        HistorySummaryText.Text = $"{items.Count} из {RecentRecordingHistoryService.Capacity} · {seconds / 60}:{seconds % 60:00} аудио";
        var message = _recentRecordings.StateMessage;
        HistoryStateMessage.Text = message ?? string.Empty;
        HistoryStateMessage.Visibility = string.IsNullOrWhiteSpace(message)
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void OnAudioCaptureStateChanged(object? sender, AudioCaptureStateChangedEventArgs change)
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(() => OnAudioCaptureStateChanged(sender, change));
            return;
        }
        if (!_active) return;
        if (AudioTab.IsSelected) RefreshMicrophones();
        UpdateControlCenterState();
    }

    private void OnActivationBindingChanged(object? sender, EventArgs e)
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(() => OnActivationBindingChanged(sender, e));
            return;
        }
        if (!_active) return;
        if (GeneralTab.IsSelected) RefreshActivationState();
        UpdateControlCenterState();
    }

    private void OnTranslationEngineHealthChanged(object? sender, TranslationEngineHealthChangedEventArgs e)
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(() => OnTranslationEngineHealthChanged(sender, e));
            return;
        }
        if (_active && RecognitionTab.IsSelected)
            UpdateTranslationEngineState(_mainWindow.CurrentTranslationEngineHealth);
    }

    private void OnThemeChanged(object? sender, AppThemeChangedEventArgs change)
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(() => OnThemeChanged(sender, change));
            return;
        }
        if (!_active) return;
        if (change.ReducedMotion) StopSettingsMotion();
        _renderedState = null;
        _renderedLevel = null;
        if (AppearanceTab.IsSelected) UpdateAppearanceStatus();
        else if (GeneralTab.IsSelected) RefreshActivationState();
        else if (RecognitionTab.IsSelected)
            UpdateTranslationEngineState(_mainWindow.CurrentTranslationEngineHealth);
        UpdateControlCenterState();
    }

    private void RefreshActivationState()
    {
        var previousLoading = _loading;
        _loading = true;
        try
        {
            ActivationCombo.SelectedItem = ActivationChoices.First(choice =>
                choice.Binding == _mainWindow.CurrentActivationBinding);
            var mouse = _mainWindow.CurrentMouseButtons;
            MouseMiddleCheck.IsChecked = (mouse & MouseActivationButtons.Middle) != 0;
            Mouse4Check.IsChecked = (mouse & MouseActivationButtons.Mouse4) != 0;
            Mouse5Check.IsChecked = (mouse & MouseActivationButtons.Mouse5) != 0;
            KeepKeyboardCheck.IsChecked = _mainWindow.HasKeyboardActivation;
            MouseButtonsPanel.Visibility = _mainWindow.CurrentActivationBinding == ActivationBinding.CustomMouse
                ? Visibility.Visible : Visibility.Collapsed;
            if (_mainWindow.ActivationFallbackNotice is { } fallbackNotice)
            {
                ActivationStatus.Text = $"Сейчас: {_mainWindow.CurrentActivationDisplayName}. {fallbackNotice}";
                ActivationStatus.Foreground = LoudBrush;
            }
            else
            {
                ActivationStatus.Text = $"Сейчас: {_mainWindow.CurrentActivationDisplayName}";
                ActivationStatus.Foreground = MutedBrush;
            }
        }
        finally
        {
            _loading = previousLoading;
        }
    }

    private void ReadinessAction_OnClick(object sender, RoutedEventArgs e)
    {
        switch ((sender as FrameworkElement)?.Tag as string)
        {
            case "mic":
                SettingsTabs.SelectedItem = AudioTab;
                break;
            case "models":
                SettingsTabs.SelectedItem = ModelsTab;
                break;
            case "key":
                if (ActivationEditor.Visibility == Visibility.Visible)
                {
                    ActivationEditor.Visibility = Visibility.Collapsed;
                }
                else
                {
                    ActivationEditor.Visibility = Visibility.Visible;
                    ActivationCombo.Focus();
                }
                break;
            case "autostart" when VoiceRuntimeProfile.ManagesWindowsStartup:
                AutostartCheck.IsChecked = true;
                break;
        }
    }

    private void AllRecordingsButton_OnClick(object sender, RoutedEventArgs e) =>
        SettingsTabs.SelectedItem = HistoryTab;

    private async void OptimizeMemoryButton_OnClick(object sender, RoutedEventArgs e)
    {
        OptimizeMemoryButton.IsEnabled = false;
        try
        {
            await _mainWindow.OptimizeMemoryAsync();
            UpdateControlCenterState();
        }
        finally
        {
            OptimizeMemoryButton.IsEnabled = true;
        }
    }

    private void UpdateTranslationEngineState(TranslationEngineHealth health)
    {
        TranslationEngineStateText.Text = health.Title;
        TranslationEngineDetailText.Text = health.Detail;
        TranslationEngineStateText.Foreground = health.State switch
        {
            TranslationEngineHealthState.Ready => SuccessBrush,
            TranslationEngineHealthState.Checking => PrimaryBrush,
            _ => LoudBrush
        };
        TranslationEngineRefreshButton.Content = health.State == TranslationEngineHealthState.Checking
            ? "Проверяю…"
            : "Проверить снова";
        TranslationEngineRefreshButton.IsEnabled = health.State != TranslationEngineHealthState.Checking;
    }

    private void SetPauseAvailability(bool enabled)
    {
        if (PauseButton.IsEnabled != enabled) PauseButton.IsEnabled = enabled;
        if (GeneralPauseButton.IsEnabled != enabled) GeneralPauseButton.IsEnabled = enabled;
    }

    private void UpdateAudioState(AudioCaptureState state)
    {
        PauseButton.Content = state.IsUserPaused ? "Возобновить" : "Приостановить";
        PauseButton.SetValue(System.Windows.Automation.AutomationProperties.NameProperty,
            state.IsUserPaused ? "Возобновить микрофон" : "Приостановить микрофон");
        UpdateActivityTimers();
        if (!state.IsAvailable)
        {
            MicrophoneStatus.Text = state.IsTransientlyUnavailable
                ? "Устройство недоступно · ожидаю восстановления"
                : "Устройство недоступно · запись приостановлена";
            MicrophoneStatus.Foreground = LoudBrush;
        }
        else if (state.IsPaused)
        {
            MicrophoneStatus.Text = "Устройство подключено · на паузе";
            MicrophoneStatus.Foreground = MutedBrush;
        }
        else
        {
            MicrophoneStatus.Text = $"{state.DeviceName} · готов";
            MicrophoneStatus.Foreground = MutedBrush;
        }
    }

    /// <summary>Плавное экспоненциальное сглаживание без создания DoubleAnimation 20 раз/сек.</summary>
    internal static double NextMeterValue(double current, double target, bool monitoring, bool animate)
    {
        // При паузе таймер остановлен, следующего кадра сглаживания не будет.
        if (!monitoring) return 0;
        if (!animate) return target;
        var factor = target > current ? 0.65 : 0.32;
        var next = current + (target - current) * factor;
        return Math.Abs(next - target) < 0.25 ? target : next;
    }

    private void UpdateLevelMeter()
    {
        var state = _mainWindow.CurrentAudioCaptureState;
        var level = state.IsMonitoring ? Math.Clamp(_mainWindow.CurrentAudioLevel, 0, 1) : 0;
        LevelMeter.Value = NextMeterValue(LevelMeter.Value, level * 100, state.IsMonitoring,
            IsVisible && !_mainWindow.ReducedMotion);
        var band = AudioLevelBandPolicy.Classify((float)level);
        if (_renderedLevel == (band, state.IsPaused)) return;
        _renderedLevel = (band, state.IsPaused);
        switch (band)
        {
            case AudioLevelBand.Quiet:
                LevelLabel.Text = state.IsPaused ? "Микрофон на паузе" : "Тихо · подвиньтесь ближе";
                LevelLabel.Foreground = MutedBrush;
                LevelMeter.Foreground = NormalBrush;
                break;
            case AudioLevelBand.Normal:
                LevelLabel.Text = "Хороший уровень";
                LevelLabel.Foreground = MutedBrush;
                LevelMeter.Foreground = NormalBrush;
                break;
            case AudioLevelBand.TooLoud:
                LevelLabel.Text = "Громко · отодвиньте микрофон";
                LevelLabel.Foreground = LoudBrush;
                LevelMeter.Foreground = LoudBrush;
                break;
        }
    }

    private void ShowAudioError(string message)
    {
        MicrophoneStatus.Text = string.IsNullOrWhiteSpace(message)
            ? "Не удалось изменить настройки микрофона."
            : message;
        MicrophoneStatus.Foreground = LoudBrush;
    }

    private void Window_OnKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (_textOperation is not null)
            {
                _textOperation.Cancel();
                e.Handled = true;
                return;
            }
            Hide();
            e.Handled = true;
        }
        else if (SettingsTabs.SelectedItem == TextTab && Keyboard.Modifiers == ModifierKeys.Control)
        {
            if (e.Key == Key.O) { OpenAudio_OnClick(sender, e); e.Handled = true; }
            else if (e.Key == Key.Enter) { _ = EditTextAsync(false); e.Handled = true; }
        }
    }

    private void TitleBar_OnMouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            ToggleMaximize();
            return;
        }
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void MinimizeButton_OnClick(object sender, RoutedEventArgs e) =>
        WindowState = WindowState.Minimized;

    private void MaximizeButton_OnClick(object sender, RoutedEventArgs e) =>
        ToggleMaximize();

    private void ToggleMaximize()
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        MaximizeButton.Content = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
        MaximizeButton.ToolTip = WindowState == WindowState.Maximized ? "Восстановить" : "Развернуть";
    }

    private void CloseButton_OnClick(object sender, RoutedEventArgs e) => Hide();

    private sealed record MicrophoneChoice(string? Id, string Label);

    private sealed record ThemeChoice(AppTheme Theme, string Label);

    private sealed record ActivationChoice(ActivationBinding Binding, string Label);

    private static readonly IReadOnlyList<ThemeChoice> ThemeChoices =
    [
        new(AppTheme.System, "Системная"),
        new(AppTheme.Light, "Светлая"),
        new(AppTheme.Dark, "Тёмная")
    ];

    private static readonly IReadOnlyList<ActivationChoice> ActivationChoices =
    [
        new(ActivationBinding.Mouse5AndKeyboard, "Mouse 5 + Ctrl + Alt + Space"),
        new(ActivationBinding.Mouse5, "Mouse 5"),
        new(ActivationBinding.Mouse4, "Mouse 4"),
        new(ActivationBinding.Keyboard, "Ctrl + Alt + Space"),
        new(ActivationBinding.CustomKeyboard, "Своя клавиша"),
        new(ActivationBinding.CustomMouse, "Кнопки мыши…")
    ];

    private sealed record HistoryItemPresentation(
        string Id,
        string TimeLabel,
        string DetailLabel,
        string PlayLabel,
        string PlayAutomationName,
        bool Unfinished)
    {
        internal static HistoryItemPresentation From(RecentRecording item, string? playingId)
        {
            var local = item.CreatedUtc.ToLocalTime();
            var today = DateTime.Today;
            var time = local.Date == today
                ? $"Сегодня, {local:HH:mm}"
                : local.Date == today.AddDays(-1)
                    ? $"Вчера, {local:HH:mm}"
                    : local.ToString("d MMM, HH:mm", CultureInfo.GetCultureInfo("ru-RU"));
            var totalSeconds = Math.Max(1, (int)Math.Round(item.Duration.TotalSeconds));
            var duration = $"{totalSeconds / 60}:{totalSeconds % 60:00}";
            var status = item.Status == RecentRecordingStatus.Recognized
                ? "Распознано"
                : "Обработка не завершена";
            var isPlaying = string.Equals(item.Id, playingId, StringComparison.Ordinal);
            return new HistoryItemPresentation(
                item.Id,
                time,
                $"{duration} · {status}",
                isPlaying ? "Остановить" : "Слушать",
                isPlaying ? "Остановить воспроизведение записи" : "Воспроизвести запись",
                item.Status != RecentRecordingStatus.Recognized);
        }
    }
}

internal enum AudioLevelBand
{
    Quiet,
    Normal,
    TooLoud
}

internal static class AudioLevelBandPolicy
{
    internal static AudioLevelBand Classify(float normalizedLevel) => normalizedLevel switch
    {
        < 0.18f => AudioLevelBand.Quiet,
        > 0.88f => AudioLevelBand.TooLoud,
        _ => AudioLevelBand.Normal
    };
}
