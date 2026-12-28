using System.IO;
using Egoist.Voice.Core;

namespace Egoist.Voice.Services;

/// <summary>Локальная модель русского перевода на английский для диктовки и команд.</summary>
internal sealed class OfflineTranslation : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _shutdown = new();
    private OfflineTranslationModel? _model;
    internal bool IsLoaded => Volatile.Read(ref _model) is not null;
    private int _disposed;

    internal async Task<VoiceTranslationOutcome> TranslateAsync(
        string text, string language, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        token.ThrowIfCancellationRequested();
        if (!string.Equals(language, "English", StringComparison.OrdinalIgnoreCase))
            return VoiceTranslationOutcome.Error(TranslationFailureKind.UnsupportedLanguage,
                "Живой перевод доступен только на английский");
        if (string.IsNullOrWhiteSpace(text))
            return VoiceTranslationOutcome.Error(TranslationFailureKind.Failed, "Нет текста для перевода");

        using var request = CancellationTokenSource.CreateLinkedTokenSource(token, _shutdown.Token);
        await _gate.WaitAsync(request.Token).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => Translate(text, request.Token), request.Token).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    internal async Task WarmUpAsync(CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token, _shutdown.Token);
        await _gate.WaitAsync(request.Token).ConfigureAwait(false);
        try
        {
            if (_model is null)
                await Task.Run(() =>
                {
                    LoadModel();
                    // Первый проход подготавливает обе ветки декодера и их буферы
                    // до начала диктовки. Пользовательский текст здесь не нужен.
                    _model!.Translate("Привет", request.Token);
                }, request.Token).ConfigureAwait(false);
            request.Token.ThrowIfCancellationRequested();
        }
        catch (Exception) when (!request.IsCancellationRequested)
        {
            // Уведомление об отсутствующей модели выдаст запрос перевода.
            // Нельзя срывать обычную диктовку ошибкой фонового прогрева.
        }
        finally
        {
            _gate.Release();
        }
    }

    internal async Task UnloadAsync()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_model is { } model)
            {
                _model = null;
                await Task.Run(model.Dispose).ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private void LoadModel() =>
        _model ??= new OfflineTranslationModel(
            Path.Combine(VoiceRuntimeProfile.ModelsRoot, "Translation", "opus-mt-ru-en"), _shutdown.Token);

    private VoiceTranslationOutcome Translate(string text, CancellationToken token)
    {
        try
        {
            // Замена черновика не должна начинать прогрев с нуля при каждом новом слове.
            LoadModel();
            token.ThrowIfCancellationRequested();
            var translated = _model!.Translate(text, token);
            token.ThrowIfCancellationRequested();
            return string.IsNullOrWhiteSpace(translated)
                ? VoiceTranslationOutcome.Error(TranslationFailureKind.Failed, "Не удалось перевести фразу")
                : VoiceTranslationOutcome.Success(translated);
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            token.ThrowIfCancellationRequested();
            throw;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException or DllNotFoundException)
        {
            return VoiceTranslationOutcome.Error(TranslationFailureKind.EngineMissing,
                "Не найден пакет живого перевода");
        }
        catch (Exception) when (_model is null)
        {
            return VoiceTranslationOutcome.Error(TranslationFailureKind.ModelInvalid,
                "Проверьте файлы пакета живого перевода");
        }
        catch (Exception)
        {
            return VoiceTranslationOutcome.Error(TranslationFailureKind.Failed, "Не удалось перевести фразу");
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        _shutdown.Cancel();
        _gate.Wait();
        try
        {
            _model?.Dispose();
            _model = null;
            _shutdown.Dispose();
        }
        finally
        {
            _gate.Release();
        }
    }
}
