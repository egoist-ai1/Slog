using Egoist.Voice.Core;

namespace Egoist.Voice;

public partial class MainWindow
{
    internal event EventHandler? EnglishTranslationChanged;
    internal bool EnglishTranslationEnabled => _currentTextSettings.TranslateToEnglish;

    // Оба переключателя проверяют состояние ещё раз при нажатии. Пока меню
    // открыто, пользователь мог начать запись сочетанием клавиш.
    internal bool CanChangeEnglishTranslation => VoiceRuntimeProfile.ModelName == "TinyASR" &&
        !_disposed && !_isRecording && !_isProcessing && _activeTakes.Count == 0;

    internal bool TrySetEnglishTranslation(bool enabled)
    {
        if (!CanChangeEnglishTranslation || !_settingsService.TrySetEnglishTranslation(enabled)) return false;
        ApplyDictationSettings();
        return EnglishTranslationEnabled == enabled;
    }
}
