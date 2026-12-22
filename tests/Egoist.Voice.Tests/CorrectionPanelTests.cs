using System.Windows;
using System.Windows.Controls;
using Egoist.Voice.Core;
using Egoist.Voice.Services;

namespace Egoist.Voice.Tests;

[Collection("Actual capture window")]
public sealed class CorrectionPanelTests(CaptureWindowDispatcher dispatcher)
{
    [Fact]
    public Task Explicit_replacements_can_be_added_edited_and_removed_in_settings() => dispatcher.RunAsync(async () =>
    {
        await using var fixture = new WindowFixture();
        await fixture.ReadyAsync();
        var panel = new SettingsWindow(fixture.Window, fixture.Settings)
        {
            ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -20000, Top = -20000, Width = 860, Height = 680, DiagnosticPreview = true
        };
        try
        {
            panel.Show();
            panel.SettingsTabs.SelectedItem = panel.RecognitionTab;
            panel.UpdateLayout();
            panel.CorrectionsCard.BringIntoView();
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            Assert.True(panel.CorrectionFrom.ActualWidth > 90);
            Assert.True(panel.CorrectionTo.ActualWidth > 90);
            Assert.True(panel.ContextualTermsCheck.IsChecked);
            Assert.True(panel.StructureCheck.IsChecked);
            panel.SpeechPunctuationCheck.IsChecked = false;
            Assert.False(panel.StructureCheck.IsEnabled);
            Assert.False(fixture.Settings.Load().ToPostProcessingOptions().StructureDictation);
            panel.SpeechPunctuationCheck.IsChecked = true;
            panel.CorrectionFrom.Text = "феникс";
            panel.CorrectionTo.Text = "Phoenix";
            panel.RememberCorrection.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal("Phoenix", fixture.Settings.Corrections.Load()!.Apply("феникс"));
            Assert.Equal(2, panel.CorrectionList.Items.Count);
            panel.CorrectionList.SelectedIndex = 1;
            Assert.True(panel.CorrectionFrom.IsReadOnly);
            Assert.Equal("Phoenix", panel.CorrectionTo.Text);
            panel.CorrectionTo.Text = "Phoenix Studio";
            panel.RememberCorrection.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal("Phoenix Studio", fixture.Settings.Corrections.Load()!.Apply("Феникс"));
            panel.CorrectionList.SelectedIndex = 1;
            panel.ForgetCorrection.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Empty(fixture.Settings.Corrections.Load()!.Entries);
            Assert.False(panel.ForgetCorrection.IsEnabled);
            Assert.False(panel.CorrectionFrom.IsReadOnly);
            Assert.Equal(Visibility.Collapsed, panel.CorrectionList.Visibility);
        }
        finally { panel.CloseForExit(); }
    });
}
