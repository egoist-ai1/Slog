namespace Egoist.Voice.Services;

// Одна запись, один перевод в работе. Пока он идёт, сохраняем только
// последнюю гипотезу ASR. Отпускание сразу останавливает публикацию черновиков.
internal sealed class LiveTranslation : IDisposable
{
    private readonly object _gate = new();
    private readonly Func<string, string, CancellationToken, Task<VoiceTranslationOutcome>> _translate;
    private readonly string _language;
    private readonly CancellationToken _token;
    private CancellationTokenSource? _recording;
    private CancellationTokenSource? _drafts;
    private Task? _worker;
    private Task<VoiceTranslationOutcome>? _completion;
    private string? _latest;
    private volatile bool _newerLocalDraft;
    private string? _draft;
    private readonly OfflineTranslationDrafts? _local;

    internal LiveTranslation(OfflineTranslation client, CancellationToken token)
        : this(client.TranslateAsync, "English", token, local: true) { }

    internal LiveTranslation(TranslatorClient client, string language, CancellationToken token)
        : this(client.TranslateLiveAsync, language, token)
    {
    }

    internal LiveTranslation(Func<string, string, CancellationToken, Task<VoiceTranslationOutcome>> translate,
        string language, CancellationToken token, bool local = false)
    {
        _translate = translate;
        _language = language;
        _recording = CancellationTokenSource.CreateLinkedTokenSource(token);
        _token = _recording.Token;
        _drafts = CancellationTokenSource.CreateLinkedTokenSource(_token);
        if (local) _local = new(TranslateAsync, () => _newerLocalDraft);
    }

    internal string? Draft
    {
        get { lock (_gate) return _token.IsCancellationRequested ? null : _draft; }
    }

    internal void Post(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        lock (_gate)
        {
            if (_drafts is null || _token.IsCancellationRequested || _latest == text) return;
            _latest = text;
            if (_local is not null) _newerLocalDraft = true;
            var token = _drafts.Token;
            _worker ??= Task.Run(() => TranslateDraftsAsync(token));
        }
    }

    private async Task TranslateDraftsAsync(CancellationToken token)
    {
        while (true)
        {
            string text;
            lock (_gate)
            {
                if (_latest is null || token.IsCancellationRequested) return;
                text = _latest;
                _newerLocalDraft = false;
            }
            var result = _local is not null ? await _local.PreviewAsync(text, token).ConfigureAwait(false)
                : await TranslateAsync(text, token).ConfigureAwait(false);
            lock (_gate)
            {
                if (_drafts is null || token.IsCancellationRequested) return;
                // Даже когда фраза уже выросла, показываем её переведённое начало.
                // Иначе непрерывная речь оставит поле пустым до первой паузы.
                if (result.Succeeded) _draft = result.Text;
                // Пока заканчивалось окно, ASR мог вернуться к прежнему тексту.
                if (text != _latest || _newerLocalDraft) continue;
                _worker = null;
                return;
            }
        }
    }

    internal void StopDrafts()
    {
        lock (_gate)
        {
            _latest = _draft = null;
            if (_drafts is null) return;
            // Уже начатый локальный проход можно использовать для хвоста. Запрет
            // публикации срабатывает сразу, отмена всей записи прерывает и ONNX.
            _local?.StopDrafts();
            _ = CancelAsync(_drafts, _worker, cancel: _local is null);
            _drafts = null;
        }
    }

    internal Task<VoiceTranslationOutcome> FinishAsync(string final, string? shownDraft = null)
    {
        StopDrafts();
        lock (_gate)
        {
            var worker = _worker;
            return _completion ??= Task.Run(async () =>
            {
                // Локальный движок может ещё выходить из нативного вызова после отмены.
                if (worker is not null)
                    await worker.WaitAsync(_token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                if (_local is not null)
                    return await _local.FinishAsync(final, shownDraft, _token).ConfigureAwait(false);
                return await TranslateAsync(final, _token).ConfigureAwait(false);
            }, _token);
        }
    }

    private async Task<VoiceTranslationOutcome> TranslateAsync(string text, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(text))
            return VoiceTranslationOutcome.Error(TranslationFailureKind.Failed, "Не услышал");
        if (string.IsNullOrWhiteSpace(_language) || _language.Equals("Russian", StringComparison.OrdinalIgnoreCase))
            return VoiceTranslationOutcome.Error(TranslationFailureKind.UnsupportedLanguage, "Выберите язык перевода");
        try
        {
            var result = await _translate(text, _language, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (result.Failure != TranslationFailureKind.None)
                return VoiceTranslationOutcome.Error(result.Failure, result.UserMessage);
            if (result.Succeeded && !IsRussianEcho(text, result.Text!)) return result;
        }
        catch (Exception)
        {
            // Текст исключения движка может содержать слова диктовки.
            token.ThrowIfCancellationRequested();
        }
        return VoiceTranslationOutcome.Error(TranslationFailureKind.Failed, "Не удалось выполнить перевод");
    }

    private static bool IsRussianEcho(string original, string translated) =>
        original.Any(c => c is >= 'А' and <= 'я' or 'Ё' or 'ё') &&
        original.Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant)
            .SequenceEqual(translated.Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant));

    private static async Task CancelAsync(CancellationTokenSource source, Task? worker, bool cancel = true)
    {
        using (source)
        {
            if (cancel) await source.CancelAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (worker is not null) await worker.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    public void Dispose()
    {
        StopDrafts();
        lock (_gate)
        {
            if (_recording is null) return;
            _ = CancelAsync(_recording, _completion);
            _recording = null;
        }
    }
}
