using System.Windows;
using System.Windows.Threading;
using Egoist.Voice.Services;

namespace Egoist.Voice;

public partial class App
{
    // Diagnostic jobs own a single shutdown path. A failed write must never leave
    // a hidden WPF dispatcher (or a visible recording indicator) running.
    private async Task RenderDiagnosticAsync(string[] args, MainWindow window,
        DictationSettingsService settingsService, AppThemeService theme)
    {
        try
        {
            if (args[0].Equals("--render-settings-preview", StringComparison.OrdinalIgnoreCase))
            {
                await RenderSettingsAsync(args, window, settingsService, theme);
                return;
            }

            if (args[0].Equals("--render-state-preview", StringComparison.OrdinalIgnoreCase))
            {
                if (args.Length < 3) throw new ArgumentException("Missing preview destination.");
                if (args.Length >= 4)
                {
                    var palette = args[3].ToLowerInvariant() switch
                    {
                        "light" => EffectiveAppTheme.Light,
                        "contrast" => EffectiveAppTheme.HighContrast,
                        _ => EffectiveAppTheme.Dark
                    };
                    theme.ApplyDiagnostic(palette, reducedMotion: palette == EffectiveAppTheme.HighContrast);
                }
                window.Show();
                window.ShowStatePreview(args[1]);
                await Task.Delay(320);
                window.RenderPreview(args[2]);
                return;
            }

            if (args[0].Equals("--background-render-preview", StringComparison.OrdinalIgnoreCase))
            {
                window.RenderOffscreenPreview(args[1]);
                return;
            }

            window.Show();
            window.ShowListeningPreview();
            await System.Windows.Threading.Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            window.RenderPreview(args[1]);
        }
        catch (Exception error)
        {
            _diagnosticExitCode = 1;
            AppLog.Write($"Visual preview failed: {error.GetType().Name}");
        }
        finally
        {
            RequestShutdown();
        }
    }

    private static async Task RenderSettingsAsync(string[] args, MainWindow window,
        DictationSettingsService settingsService, AppThemeService theme)
    {
        var settingsWindow = new SettingsWindow(window, settingsService, quit: () => { })
        {
            DiagnosticPreview = true,
            ShowActivated = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -20000,
            Top = -20000
        };
        try
        {
            settingsWindow.Show();
            await System.Windows.Threading.Dispatcher.Yield(DispatcherPriority.ContextIdle);
            var renderMode = args.Length >= 3 ? args[2] : "default";
            bool Has(string option) => renderMode.Contains(option, StringComparison.OrdinalIgnoreCase);
            if (Has("light")) theme.ApplyDiagnostic(EffectiveAppTheme.Light, reducedMotion: false);
            else if (Has("contrast")) theme.ApplyDiagnostic(EffectiveAppTheme.HighContrast, reducedMotion: true);
            else if (Has("dark")) theme.ApplyDiagnostic(EffectiveAppTheme.Dark, reducedMotion: false);

            if (renderMode.StartsWith("text", StringComparison.OrdinalIgnoreCase))
            {
                settingsWindow.ShowTextPreview(Has("filled"));
                if (Has("result")) settingsWindow.ScrollTextResultForPreview();
            }
            else if (Has("appearance")) settingsWindow.ShowAppearanceAndActivate();
            else if (Has("feedback") || Has("audio")) settingsWindow.ShowFeedbackAndActivate();
            else if (Has("general"))
            {
                if (Has("problems")) settingsWindow.ShowReadinessProblemsPreview();
                else settingsWindow.ShowGeneralAndActivate();
            }
            else if (Has("models")) settingsWindow.ShowModelsAndActivate();
            else if (Has("recognition"))
            {
                if (Has("formatting-unavailable")) settingsWindow.ShowRecognitionFormattingUnavailablePreview();
                else if (Has("model-error")) settingsWindow.ShowRecognitionModelFailurePreview();
                else if (Has("engine-error")) settingsWindow.ShowTranslationEngineRepairPreview();
                else settingsWindow.ShowRecognitionAndActivate();
            }
            else if (renderMode.StartsWith("history", StringComparison.OrdinalIgnoreCase))
            {
                if (Has("filled")) settingsWindow.ShowFilledHistoryPreview();
                else settingsWindow.ShowHistoryAndActivate();
            }
            if (renderMode.EndsWith("min", StringComparison.OrdinalIgnoreCase))
            {
                settingsWindow.Width = settingsWindow.MinWidth;
                settingsWindow.Height = settingsWindow.MinHeight;
            }
            // Let selection bindings, layout and rendering finish before sampling.
            await System.Windows.Threading.Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var renderOpenDropdown = renderMode.StartsWith("open", StringComparison.OrdinalIgnoreCase);
            if (renderOpenDropdown)
            {
                settingsWindow.Left = 100;
                settingsWindow.Top = 100;
                settingsWindow.Topmost = true;
                settingsWindow.ShowAndActivate();
                settingsWindow.OpenMicrophoneDropdownForPreview();
                await Task.Delay(180);
                settingsWindow.RenderScreenPreview(args[1]);
                settingsWindow.Topmost = false;
            }
            else
            {
                settingsWindow.RenderPreview(args[1]);
            }
        }
        finally
        {
            settingsWindow.CloseForExit();
        }
    }
}
