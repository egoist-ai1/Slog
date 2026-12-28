using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows.Controls;
using System.Windows.Threading;
using Egoist.Voice.Core;
using Egoist.Voice.Services;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        // Pump only the private TextBox dispatcher. Never create or activate a window.
        var dispatcher = Dispatcher.CurrentDispatcher;
        var exitCode = 1;
        dispatcher.InvokeAsync(async () =>
        {
            try { exitCode = await RunAsync(args); }
            catch (Exception error) { Console.Error.WriteLine(error.GetBaseException().GetType().Name); }
            finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Normal); }
        });
        Dispatcher.Run();
        return exitCode;
    }

    private static async Task<int> RunAsync(string[] args)
    {
        if (args.Length < 2 || !VoiceRuntimeProfile.IsPortable || VoiceRuntimeProfile.ModelName != "TinyASR" ||
            VoiceRuntimeProfile.DataRoot != Path.Combine(Environment.CurrentDirectory, "Data") ||
            !Path.IsPathFullyQualified(Environment.GetEnvironmentVariable("EGOIST_VOICE_MODELS_ROOT") ?? ""))
            return 2;
        using var privacy = AppLog.SuppressSensitiveData();
        using var models = new LocalModels();
        using var service = (RussianSpeechQualityService)VoiceRuntimeProfile.CreateTranscription(models);
        using var mt = Environment.GetEnvironmentVariable("SLOG_TEST_ENGLISH") == "1" ? new OfflineTranslation() : null;
        if (mt is not null) await mt.WarmUpAsync(default);
        var settings = DictationSettings.Default with { PreserveSpokenWords = true,
            UsePersonalHints = File.Exists(new DictationSettingsService().DictionaryPath) };
        service.SetTinyVocabulary(settings);
        var processor = new TranscriptPostProcessor(options: settings.ToPostProcessingOptions());
        await service.WarmUpAsync(null, default);
        if (!service.PrimaryAvailable || !service.FormattingAvailable) return 3;
        var version = FileVersionInfo.GetVersionInfo(typeof(VoiceRuntimeProfile).Assembly.Location);
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            version = new[] { version.FileMajorPart, version.FileMinorPart, version.FileBuildPart, version.FilePrivatePart }
        }));
        var passed = true;
        foreach (var number in args.Skip(1))
        {
            if (!int.TryParse(number, out var clip) || clip < 0) return 2;
            var samples = AudioSampleReader.ReadMono16Khz(Path.Combine(args[0], $"{clip}.wav"));
            if (samples.Length is 0 or > 60 * 16_000) return 2;
            passed &= await ReplayAsync(clip, samples, service, processor, mt);
        }
        return passed ? 0 : 4;
    }

    private static async Task<bool> ReplayAsync(int clip, float[] samples, RussianSpeechQualityService service,
        TranscriptPostProcessor processor, OfflineTranslation? mt)
    {
        using var process = Process.GetCurrentProcess();
        var cpuBefore = process.TotalProcessorTime;
        using var translation = mt is null ? null : new LiveTranslation(mt, default);
        var duration = TimeSpan.FromSeconds(samples.Length / 16_000d);
        var editor = new HiddenEditor();
        var inline = editor.Open(default);
        await using var preview = new LiveDictationPreview(service.OpenLiveSession, (press, offset) =>
        {
            // Only expose samples already played. Match ReadLiveSamples' 512 ms copy limit.
            var available = (int)(Stopwatch.GetElapsedTime(press).TotalSeconds * 16_000);
            var end = Math.Min(Math.Min(available, samples.Length), offset + 8192);
            return end > offset ? samples[offset..end] : null;
        });
        preview.Start(editor.Press, null, raw =>
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            var formatted = processor.ProcessBeforeCorrections(TinyVocabulary.Format(raw, true, true),
                EntityProfile.General, allowStructure: false);
            return translation is null ? processor.Corrections.Apply(formatted) : formatted;
        });
        string? first = null;
        try
        {
            while (editor.Elapsed < duration)
            {
                if (preview.Draft is not { } draft) throw new InvalidOperationException();
                if (translation is not null)
                {
                    translation.Post(draft);
                    draft = translation.Draft ?? string.Empty;
                }
                if (!string.IsNullOrWhiteSpace(draft))
                {
                    first ??= draft;
                    inline.Post(draft);
                }
                await Task.Delay(Math.Clamp((int)Math.Ceiling((duration - editor.Elapsed).TotalMilliseconds), 1, 32));
            }
            inline.StopDrafts();
            translation?.StopDrafts();
            using var tail = inline.HasEdited ? preview.Detach() : null;
            preview.Stop();
            var released = Stopwatch.GetTimestamp();
            var draftWords = editor.WordCounts.ToArray();
            var draftTimes = editor.WriteTimes.ToArray();
            var corrections = editor.Corrections;
            var visible = draftWords.Length == 0 ? "" : editor.Read()!.Value.Text[1..^1];
            var fast = tail is null ? null : await tail.CompleteAsync(samples, 16000, true, true, default);
            var result = fast ?? await ((ISampleTranscriptionService)service).TranscribeSamplesAsync(samples, 16_000, default);
            var final = processor.ProcessBeforeCorrections(result.Text,
                EntityProfilePolicy.Resolve(result.Text, null, false, false), allowStructure: false);
            if (translation is null) final = processor.Corrections.Apply(final);
            if (translation is not null)
            {
                var translated = await translation.FinishAsync(final, inline.VisibleText);
                if (!translated.Succeeded) throw new InvalidOperationException(translated.Failure.ToString());
                final = translated.Text!;
            }
            var field = new DictationField(FieldAccess.Writable, SingleLine: true);
            var prepared = field.PrepareText(final.Replace('\t', ' '));
            var before = editor.WordCounts.Count;
            var delivery = await inline.FinishAsync(final);
            var finishMs = (int)Stopwatch.GetElapsedTime(released).TotalMilliseconds;
            var cpuMs = (process.TotalProcessorTime - cpuBefore).TotalMilliseconds;
            process.Refresh();
            var expected = StreamingText.Complete(visible, prepared);
            var retained = editor.Read()!.Value.Text[1..^1].StartsWith(visible, StringComparison.Ordinal) &&
                (visible.Length == 0 || editor.Removed.Skip(draftWords.Length).Sum() == 0);
            var matched = delivery?.Status == DictationDeliveryStatus.Inserted &&
                editor.Matches(expected) && retained && !string.IsNullOrWhiteSpace(prepared);
            var finalWords = prepared.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
            // От отдельного слова нельзя требовать второе. Оно должно появиться
            // до отпускания, с теми же требованиями к доставке и отмене.
            var streamed = finalWords == 1 ? draftWords.Length > 0 && draftWords[0] == 1 :
                draftWords.Length >= 2 && draftWords.Max() > draftWords[0];
            var cancelled = first is not null && await VerifyCancellationAsync(first);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                clip, audioMs = (int)duration.TotalMilliseconds, retained, resumed = fast != null,
                exactModelText = editor.Matches(prepared),
                translated = mt is not null, cpuMs, workingSetMiB = process.WorkingSet64 / 1048576d,
                latinWrites = editor.LatinWrites, cyrillicWrites = editor.CyrillicWrites,
                releaseMs = (int)Stopwatch.GetElapsedTime(editor.Press, released).TotalMilliseconds,
                firstWriteMs = editor.FirstWriteMs, draftWrites = draftWords.Length, draftWords, draftTimes,
                corrections, finishMs, finalMatch = matched ? 1 : 0, cancelRestored = cancelled ? 1 : 0,
                delivery = delivery?.Status.ToString(), normalized = prepared != final, finalWords, streamed,
                finalChanges = editor.WordCounts.Count - before,
                finalLength = prepared.Length, fieldLength = editor.Read()?.Text.Length - 2,
                finalInserted = editor.Inserted.Skip(before).Sum(), finalRemoved = editor.Removed.Skip(before).Sum(),
                caret = editor.Read()?.Start - 1
            }));
            return (mt is null || editor.LatinWrites > 0) && streamed &&
                editor.FirstWriteMs < duration.TotalMilliseconds * .8 && matched && cancelled;
        }
        finally { await inline.FinishAsync(); }
    }

    private static async Task<bool> VerifyCancellationAsync(string draft)
    {
        using var cancel = new CancellationTokenSource();
        // Один пакет ASR может содержать несколько слов. Отменяем синхронно
        // на первой правке, пока исполнитель не перешёл ко второму слову.
        var editor = new HiddenEditor { AfterFirstWrite = cancel.Cancel };
        var inline = editor.Open(cancel.Token);
        inline.Post(draft);
        try { await editor.FirstWrite.Task.WaitAsync(TimeSpan.FromSeconds(2)); }
        finally { cancel.Cancel(); await inline.FinishAsync(); }
        return editor.WordCounts.Count == 1 && editor.Read() == HiddenEditor.Original;
    }
}

// No HWND, clipboard, UI Automation or keyboard input. All edits run on the control's own dispatcher.
internal sealed class HiddenEditor : ILiveEditTarget
{
    internal static readonly LiveEditState Original = new("[...]", 1, 4);
    private readonly TextBox _box = new() { Text = Original.Text, Focusable = false };
    internal long Press { get; private set; }
    internal TimeSpan Elapsed => Stopwatch.GetElapsedTime(Press);
    internal TaskCompletionSource FirstWrite { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Action? AfterFirstWrite { get; init; }
    internal long FirstWriteMs { get; private set; } = -1;
    internal List<int> WordCounts { get; } = [];
    internal List<int> Inserted { get; } = [];
    internal List<int> Removed { get; } = [];
    internal List<long> WriteTimes { get; } = [];
    internal int Corrections { get; private set; }
    internal int LatinWrites { get; private set; }
    internal int CyrillicWrites { get; private set; }

    internal InlineDictation Open(CancellationToken token)
    {
        _box.Select(Original.Start, Original.End - Original.Start);
        if (Read() != Original) throw new InvalidOperationException();
        Press = Stopwatch.GetTimestamp();
        return new(0, new(FieldAccess.Writable, SingleLine: true), () => true, default, token,
            (_, _, _, _, _) => new(new LiveEditSession(this, Original), false));
    }

    public LiveEditState? Read() => _box.Dispatcher.Invoke(() =>
        new LiveEditState(_box.Text, _box.SelectionStart, _box.SelectionStart + _box.SelectionLength));

    internal bool Matches(string text) => Read() == new LiveEditState($"[{text}]", text.Length + 1, text.Length + 1);

    public bool Replace(LiveEditState expected, int start, int end, string text, CancellationToken token,
        Func<bool> tryBeginWrite, bool restoring = false) => _box.Dispatcher.Invoke(() =>
    {
        if (Read() != expected || token.IsCancellationRequested || !tryBeginWrite()) return false;
        _box.Select(start, end - start);
        _box.SelectedText = text;
        _box.Select(start + text.Length, 0);
        if (!restoring)
        {
            WriteTimes.Add((long)Elapsed.TotalMilliseconds);
            Inserted.Add(text.Length);
            Removed.Add(end - start);
            if (_box.Text.Any(char.IsAsciiLetter)) LatinWrites++;
            if (_box.Text.Any(c => c is >= '\u0400' and <= '\u04ff')) CyrillicWrites++;
            if (WordCounts.Count == 0) FirstWriteMs = WriteTimes[0];
            else if (end > start) Corrections++;
            WordCounts.Add(_box.Text[1..^1].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length);
            if (FirstWrite.TrySetResult()) AfterFirstWrite?.Invoke();
        }
        return true;
    });

    public bool Select(LiveEditState expected, int start, int end, CancellationToken token) => _box.Dispatcher.Invoke(() =>
    {
        if (Read() != expected || token.IsCancellationRequested) return false;
        _box.Select(start, end - start);
        return true;
    });
}

// The published TinyAsrEngine checks both model digests again before loading them.
internal sealed class LocalModels : IModelManager
{
    public event EventHandler<ModelTransferProgress>? ProgressChanged { add { } remove { } }
    public IReadOnlyList<ModelDescriptor> RequiredModels { get; } = VoiceRuntimeProfile.Models;
    public bool AreAllModelsReady => true;
    public ModelTransferProgress? CurrentProgress => null;
    public Task DownloadRequiredModelsAsync(CancellationToken token) => throw new NotSupportedException();
    public void Dispose() { }
    public Task<string> EnsureModelAsync(ModelDescriptor model, IProgress<ModelTransferProgress>? progress,
        CancellationToken token) => RequiredModels.Contains(model)
        ? Task.FromResult(ModelManager.GetModelPath(VoiceRuntimeProfile.ModelsRoot, model))
        : throw new InvalidDataException();
}
