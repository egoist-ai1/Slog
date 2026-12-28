using System.Windows;
using System.Windows.Controls;
using Egoist.Voice.Core;

namespace Egoist.Voice;

public partial class SettingsWindow
{
    private PersonalCorrections? _corrections;

    private void LoadCorrections()
    {
        _corrections = _settingsService.Corrections.Load();
        RememberCorrection.IsEnabled = _corrections != null;
        CorrectionList.ItemsSource = _corrections?.Entries
            .Select(pair => $"{pair.Spoken}  →  {pair.Written}").Prepend("Новое исправление").ToArray();
        CorrectionList.Visibility = _corrections?.Entries.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        CorrectionList.SelectedIndex = _corrections == null ? -1 : 0;
        CorrectionStatus.Text = _corrections == null
            ? "Не удалось прочитать исправления. Файл сохранён без изменений."
            : "Например, «слог диктовка» можно заменить на «Слог».";
    }

    private void CorrectionSelected(object sender, SelectionChangedEventArgs e)
    {
        if (CorrectionFrom == null || _corrections == null) return;
        var index = CorrectionList.SelectedIndex - 1;
        var editing = index >= 0 && index < _corrections.Entries.Count;
        CorrectionFrom.IsReadOnly = ForgetCorrection.IsEnabled = editing;
        CorrectionFrom.Text = editing ? _corrections.Entries[index].Spoken : "";
        CorrectionTo.Text = editing ? _corrections.Entries[index].Written : "";
        CorrectionStatus.Text = editing ? "Измените написание или удалите эту замену." : "";
    }

    private void RememberCorrection_Click(object sender, RoutedEventArgs e)
    {
        if (_corrections == null) return;
        var from = CorrectionFrom.Text.Trim();
        if (CorrectionList.SelectedIndex == 0 && _corrections.Entries.Any(pair =>
            string.Equals(pair.Spoken, from, StringComparison.OrdinalIgnoreCase)))
        {
            CorrectionStatus.Text = "Такая замена уже есть. Выберите её в списке для изменения.";
            return;
        }
        var next = _corrections.With(from, CorrectionTo.Text);
        if (next == null)
        {
            CorrectionStatus.Text = _corrections.Entries.Count >= PersonalCorrections.Limit && CorrectionList.SelectedIndex == 0
                ? "Сохранено 256 замен. Удалите ненужную замену перед добавлением новой."
                : "Нужны два разных варианта с буквами, до 80 знаков в каждом.";
            return;
        }
        SaveCorrections(next, "Готово. Замена действует со следующей диктовки.");
    }

    private void ForgetCorrection_Click(object sender, RoutedEventArgs e)
    {
        if (_corrections == null || CorrectionList.SelectedIndex <= 0) return;
        SaveCorrections(_corrections.Without(CorrectionFrom.Text), "Замена удалена.");
    }

    private void SaveCorrections(PersonalCorrections updated, string message)
    {
        if (_corrections == null || !_settingsService.Corrections.TrySave(_corrections, updated))
        {
            CorrectionStatus.Text = "Не удалось сохранить замену. Проверьте доступ к файлу и откройте настройки заново.";
            return;
        }
        _mainWindow.UseCorrections(updated);
        LoadCorrections();
        if (_corrections != null) CorrectionStatus.Text = message;
    }

    private void LearnSelection_Click(object sender, RoutedEventArgs e)
    {
        var selected = EditorTextBox.SelectedText.Trim();
        if (selected.Length is 0 or > PersonalCorrections.Width || selected.Any(char.IsControl))
        {
            TextWorkStatus.Text = "Выделите слово или фразу до 80 знаков в исходном тексте.";
            return;
        }
        SettingsTabs.SelectedItem = RecognitionTab;
        if (_corrections == null) LoadCorrections();
        if (_corrections == null) return;
        CorrectionList.SelectedIndex = 1 + _corrections.Entries.ToList().FindIndex(e =>
            string.Equals(e.Spoken, selected, StringComparison.OrdinalIgnoreCase));
        if (CorrectionList.SelectedIndex == 0)
        {
            CorrectionFrom.Text = selected;
            CorrectionTo.Clear();
        }
        Dispatcher.InvokeAsync(() =>
        {
            if (!_active || !RecognitionTab.IsSelected) return;
            CorrectionsCard.BringIntoView();
            CorrectionTo.Focus();
            CorrectionTo.SelectAll();
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }
}
