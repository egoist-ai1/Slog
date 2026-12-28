using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using Egoist.Voice.Core;
using Egoist.Voice.Services;

namespace Egoist.Voice;

public partial class MainWindow
{
    private DispatcherTimer? _liveTimer;
    private LiveDictationPreview? _livePreview;
    internal InlineDictation.OpenField? OpenInlineField { get; set; }
    private Task? _inlineWorker;
    private TakeContext? _liveTake;
    private TakeContext? _cancelAreaTake;
    private bool _liveStarted;
    private long _lastVerifiedDraft;
    private Task? _liveFieldCheck;
    private string _lastOfferedDraft = string.Empty;

    // У редактора свой такт. Скрытие, остановка волны и смена ширины
    // индикатора не должны прерывать диктовку. Текст не передаётся в XAML.
    private void BeginLiveDictation(TakeContext take)
    {
        _liveTake = take;
        if (_liveTimer is null)
        {
            _liveTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
                { Interval = TimeSpan.FromMilliseconds(32) };
            _liveTimer.Tick += (_, _) => RefreshLiveDictation();
        }
        _liveTimer.Start();
        RefreshLiveDictation();
    }

    private void RefreshLiveDictation()
    {
        if (_liveTake is not { } take || _livePreview is null) return;
        if (!take.IsHeld || take.IsCancellationRequested || _disposed || !OwnsCapsule(take))
        {
            StopLiveDictation();
            return;
        }
        if (take.PrivateOrigin || take.InitialFieldCheck is { IsCompletedSuccessfully: true, Result.Access: FieldAccess.Sensitive })
        {
            take.PrivateOrigin = true;
            take.Inline?.Reject(sensitive: true);
            StopLiveDictation();
            return;
        }
        // Продолжаем распознавание от начала фразы, даже когда редактор пока неизвестен.
        if (RememberClicks) StartStream();
        if (!take.Routing.IsCompleted ||
            take.RouteFailed || take.WaitingForClick || take.InitialFieldCheck is not { IsCompleted: true } check) return;
        var clicked = take.Clicked;
        if (clicked is not null && !clicked.Usable)
        {
            // UI Automation требует активного редактора. Не отправляем клавиши
            // в другое окно и возобновляем показ после подтверждения RuntimeId.
            take.Inline?.DiscardPendingDraft();
            _lastOfferedDraft = string.Empty;
            return;
        }
        if (clicked is null && (!check.IsCompletedSuccessfully || !CanPreview(take)))
        {
            if (RememberClicks && take.InputWatch?.FirstAction != FieldInputAction.Keyboard)
            {
                take.Inline?.DiscardPendingDraft();
                return;
            }
            take.Inline?.Reject();
            StopLiveDictation();
            return;
        }
        if (clicked is not null && take.Inline is { Worker.IsCompleted: true, NoSession: true,
                SafeToRetarget: true, HasEdited: false } && take.OpenRetries < 3 &&
            Stopwatch.GetElapsedTime(take.LastOpen).TotalMilliseconds >= 180 && take.CurrentClickVersion)
        {
            take.OpenRetries++;
            take.Inline = null;
        }
        var opened = clicked is null ? PrepareInlineDictation(take, check.Result) :
            take.Inline is null && _activeTakes.Count == 1 && StartClickedInput(take, clicked);
        StartStream();

        void StartStream()
        {
            if (_liveStarted) return;
            var settings = _currentTextSettings;
            var processor = _postProcessor;
            var translate = take.Translation is not null;
            string FormatDraft(string raw)
            {
                if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
                var text = TinyVocabulary.Format(raw, settings.FormatSpeechPunctuation, settings.ContextualTerms);
                if (!settings.PreserveSpokenWords) return text;
                var formatted = processor.ProcessBeforeCorrections(text, EntityProfile.General, allowStructure: false);
                return translate ? formatted : processor.Corrections.Apply(formatted);
            }
            _livePreview.Start(take.PressTimestamp, _modelWarmupTask, FormatDraft);
            _liveStarted = true;
        }
        if (_livePreview.Draft is not { } draft)
        {
            StopLiveDictation();
            return;
        }
        if (_liveFieldCheck is { IsCompleted: false }) return;
        if (take.Translation is { } translation)
        {
            translation.Post(draft);
            if (translation.Draft is not { Length: > 0 } translated) return;
            draft = translated;
        }
        // У виртуального поля признак пароля может измениться без смены HWND или фокуса.
        if (!opened && draft == _lastOfferedDraft && (draft.Length == 0 ||
            Stopwatch.GetElapsedTime(_lastVerifiedDraft).TotalMilliseconds < 350)) return;
        if (string.IsNullOrWhiteSpace(draft)) _lastOfferedDraft = string.Empty;
        else if (clicked?.Native is not null)
        {
            _lastVerifiedDraft = Stopwatch.GetTimestamp();
            take.Inline?.Post(draft);
            _lastOfferedDraft = draft;
        }
        else _liveFieldCheck = ConfirmLiveDraftAsync(take, clicked?.Field ?? check.Result, clicked);
    }

    private bool PrepareInlineDictation(TakeContext take, DictationField field)
    {
        // В режиме команд перевод может быть запрошен в самом конце фразы.
        // Нельзя показать её исходный текст в поле до разбора команды.
        // Пока предыдущая запись не доставлена, положение каретки ещё изменится.
        if (take.Inline is not null || OpenInlineField is not { } open ||
            !_currentTextSettings.InlineDictation || (!_currentTextSettings.PreserveSpokenWords && take.Translation is null) ||
            _activeTakes.Count != 1 || _inlineWorker is { IsCompleted: false } ||
            field.ProviderProcess == 0 || field.AccessibleEditor is not null || field.DigitsOnly ||
            take.RecordingFocus is not { Available: true } watch) return false;
        var version = watch.FocusVersion;
        bool SameField() => watch.Available && watch.FocusVersion == version &&
            take.HasVerifiedOrigin && take.OriginUninterrupted &&
            _interactionHooks.CaptureForegroundTarget() == take.TargetWindow &&
            GetFocusedChildWindow(take.TargetWindow) == field.Focus;
        take.Inline = new(take.TargetWindow, field, SameField, take.HeldModifiers, take.Token, open,
            released: () => take.RoutingCutoff != 0);
        TrackInlineCancellation(take);
        return true;
    }

    private void TrackInlineCancellation(TakeContext take)
    {
        _cancelKey?.BeginInline(take.InputWatch);
        _inlineWorker = take.Inline!.Worker;
        if (_cancelAreaTake is { } previous) StopTrackingCancelArea(previous);
        _cancelAreaTake = take;
        CloseButton.LayoutUpdated += UpdateCancelArea;
        UpdateCancelArea(null, EventArgs.Empty);
    }

    // После отпускания кнопки волна останавливается, но капсула ещё меняет ширину.
    // Крестик должен разрешать откат и во время финального прохода.
    private void UpdateCancelArea(object? sender, EventArgs args)
    {
        if (_cancelAreaTake is not { InputWatch: { } watch } take) return;
        if (!OwnsCapsule(take) || !CloseButton.IsVisible ||
            PresentationSource.FromVisual(CloseButton) is not System.Windows.Interop.HwndSource { IsDisposed: false } source)
        {
            watch.TrackCancelArea(0, 0, 0, 0, 0);
            return;
        }
        var start = CloseButton.PointToScreen(new System.Windows.Point(0, 0));
        var end = CloseButton.PointToScreen(new System.Windows.Point(CloseButton.ActualWidth, CloseButton.ActualHeight));
        watch.TrackCancelArea(source.Handle, (int)start.X, (int)start.Y, (int)end.X, (int)end.Y);
    }

    private void StopTrackingCancelArea(TakeContext take)
    {
        if (!ReferenceEquals(_cancelAreaTake, take)) return;
        CloseButton.LayoutUpdated -= UpdateCancelArea;
        take.InputWatch?.TrackCancelArea(0, 0, 0, 0, 0);
        _cancelAreaTake = null;
    }

    private bool CanPreview(TakeContext take) =>
        _isRecording && take.IsHeld && !take.IsCancellationRequested && OwnsCapsule(take) &&
        take.HasVerifiedOrigin &&
        take.OriginUninterrupted && take.RecordingFocus is { Available: true } &&
        take.InitialFieldCheck!.Result is { Access: FieldAccess.Writable } field &&
        (field.Focus != 0 || field.RuntimeId is { Length: > 0 }) &&
        take.TargetWindow != 0 && _interactionHooks.CaptureForegroundTarget() == take.TargetWindow &&
        GetFocusedChildWindow(take.TargetWindow) == field.Focus &&
        !NativeLiveEditTarget.IsPasswordField(take.TargetWindow);

    private async Task ConfirmLiveDraftAsync(TakeContext take, DictationField field, ClickedField? pin)
    {
        var actionVersion = take.InputWatch?.ActionVersion;
        // В WPF и браузерах один HWND может содержать несколько редакторов.
        // Не занимаем последний слот основной проверки поля вставки.
        DictationField current;
        try
        {
            current = await RecheckFieldAsync(field, _interactionHooks.InspectField ?? InspectFieldAsync,
                pin?.Window ?? take.TargetWindow, field.Focus, take.Token, FieldProbeStage.Return);
        }
        catch (Exception) { current = default; }
        if (current.Access == FieldAccess.Sensitive)
        {
            take.PrivateOrigin = true;
            // Признак пароля может измениться без смены RuntimeId. Не возобновляем
            // эту запись, даже если следующее чтение снова вернёт обычный Edit.
            take.RouteFailed = true;
            take.Inline?.Reject(sensitive: true);
            AppLog.Write("Field route refused: reason=sensitive");
            if (ReferenceEquals(take, _liveTake)) StopLiveDictation();
            return;
        }
        if (!ReferenceEquals(take, _liveTake) || !ReferenceEquals(pin, take.Clicked) || !take.Routing.IsCompleted) return;
        if (pin is not null && (!pin.Usable || !field.IsSameField(current) ||
                !take.CanContinueClick || take.InputWatch?.ActionVersion != actionVersion) ||
            current.Access == FieldAccess.Unknown && CanPreview(take))
        {
            // Занятый слот или тайм-аут UIA не доказывают смену поля.
            // Следующий такт повторит проверку перед публикацией новых слов.
            take.Inline?.DiscardPendingDraft();
            _lastOfferedDraft = string.Empty;
            return;
        }
        if (current.Access != FieldAccess.Writable || !field.IsSameField(current) || (pin is null && !CanPreview(take)))
        {
            take.Inline?.Reject(current.Access == FieldAccess.Sensitive);
            StopLiveDictation();
            return;
        }
        if ((take.Translation is { } translator ? translator.Draft : _livePreview?.Draft) is not { } draft)
        {
            StopLiveDictation();
            return;
        }
        _lastVerifiedDraft = Stopwatch.GetTimestamp();
        take.Inline?.Post(draft);
        _lastOfferedDraft = draft;
    }

    private void StopLiveDictation()
    {
        if (_liveTake is null) return;
        _liveTake.Inline?.StopDrafts();
        _liveTake.Translation?.StopDrafts();
        _liveTake = null;
        _liveTimer?.Stop();
        _liveStarted = false;
        _lastVerifiedDraft = 0;
        _liveFieldCheck = null;
        _livePreview?.Stop();
        _lastOfferedDraft = string.Empty;
    }
}
