using System.Diagnostics;
using System.Windows.Threading;
using Egoist.Voice.Core;
using Egoist.Voice.Services;

namespace Egoist.Voice;

public partial class MainWindow
{
    private sealed record RecoveryClick(ClickedField Field, long At, Task<ClickedField?> Probe);
    private RecoveryClick? _recoveryClick;
    private bool _recoveryRunning;
    private readonly UnsentDictation _unsent = new();
    internal bool CanCopyUnsent => _unsent.Available && !_recoveryRunning;
    internal bool CopyUnsent() => !_recoveryRunning && _unsent.Copy(System.Windows.Clipboard.SetText);

    private void ShowRecoveryHint(TakeContext take)
    {
        if (!OwnsCapsule(take)) return;
        SetProcessingState(_unsent.CanRestore(long.MaxValue) ?
            "Кликните в поле · 30 с" : "Фраза в меню Слога", null);
        ScheduleHide(TimeSpan.FromSeconds(4));
    }

    private async Task<bool> RememberUnsentAsync(TakeContext take, string text, bool manualOnly = false)
    {
        if (_disposed || !RememberClicks || !OwnsCapsule(take) || take.IsCancellationRequested ||
            take.PrivateOrigin || take.Inline?.SensitiveRejected == true ||
            take.InitialFieldCheck is { IsCompletedSuccessfully: true, Result.Access: FieldAccess.Sensitive } ||
            take.Clicked is { Field.Access: FieldAccess.Sensitive }) return false;
        var pending = take.Inline;
        if (pending is not null) await pending.PreserveAsync();
        if (!OwnsCapsule(take) || _disposed || take.IsCancellationRequested || pending?.SensitiveRejected == true)
            return false;

        take.Trail.Remember(take.Address, pending?.Mark);
        _unsent.Keep(text, take.RoutingCutoff, take.Trail);
        if (manualOnly || pending is { HasEdited: true } && (!pending.Worker.IsCompleted || take.Address is null))
            _unsent.StopAutomatic();
        return _unsent.Available;
    }

    // Единственное основание для повтора — новый физический клик. Даже если он
    // пришёл во время завершения ASR, используем его только при неудаче доставки.
    private async void TryRecoverClick()
    {
        if (_disposed || _recoveryRunning || _activeTakes.Count != 0 || !RememberClicks ||
            _recoveryClick is not { } click || !_unsent.CanRestore(click.At) ||
            !ReferenceEquals(_clickProbe, click.Probe)) return;
        var field = click.Field;
        _recoveryClick = null;
        if (!field.Usable || field.Field.DigitsOnly || field.Field.AccessibleEditor is not null ||
            field.Window != NativeMethods.GetForegroundWindow() ||
            field.Field.Focus != GetFocusedChildWindow(field.Window)) return;
        _recoveryRunning = true;
        try
        {
            var generation = _unsent.Generation;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCancellation.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            var token = timeout.Token;
            GameForegroundPolicy.GetWindowThreadProcessId(field.Window, out var process);
            using var watch = new FieldFocusWatch(process, field.Window, childProcess: field.Field.ProviderProcess,
                trackForeground: true);
            var version = watch.FocusVersion;
            bool Same() => !token.IsCancellationRequested && _unsent.Generation == generation &&
                ReferenceEquals(_clickProbe, click.Probe) && watch.Available && watch.FocusVersion == version &&
                field.Usable && field.Window == NativeMethods.GetForegroundWindow() &&
                field.Field.Focus == NativeLiveEditTarget.ActiveFocusForWindow(field.Window);
            if (!Same()) return;
            var inspect = _interactionHooks.InspectField ?? InspectFieldAsync;
            var confirmed = await RecheckFieldAsync(field.Field, inspect, field.Window, field.Field.Focus, token,
                FieldProbeStage.Confirmation);
            if (confirmed.Access != FieldAccess.Writable || !field.Field.IsSameField(confirmed) || !Same() ||
                !_unsent.CanRestore(click.At)) return;

            var delivery = await _unsent.DeliverAsync(field, click.At, Same, field.Open, token);
            if (delivery && !_disposed && _activeTakes.Count == 0)
            {
                AppLog.Write("Recovery delivery: Inserted");
                ShowSuccess();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception) { AppLog.Write("Recovery delivery: unavailable"); }
        finally
        {
            _recoveryRunning = false;
            if (_recoveryClick is not null) TryRecoverClick();
        }
    }
}

// Только последняя недоставленная фраза, без аудио и текста чужих полей.
// Таймер очищает память, монотонные часы дополнительно проверяются на каждом действии.
internal sealed class UnsentDictation
{
    internal const int AutoMs = 30_000, LifetimeMs = AutoMs + 180_000;
    private readonly DispatcherTimer _expiration = new() { Interval = TimeSpan.FromMilliseconds(LifetimeMs) };
    private readonly Func<long> _now;
    private string? _text;
    private long _started, _release;
    private int _generation;
    private bool _automatic, _sending;
    private DictationTrail _trail = new();
    internal UnsentDictation(Func<long>? now = null)
    {
        _now = now ?? (() => Environment.TickCount64);
        _expiration.Tick += (_, _) => Clear();
    }

    internal int Generation => Volatile.Read(ref _generation);
    internal bool Available => _text is not null && _now() - _started < LifetimeMs;
    internal bool CanRestore(long click) => _automatic && !_sending && Available && click > _release &&
        _now() - _started < AutoMs;

    internal void Keep(string text, long release = 0, DictationTrail? trail = null)
    {
        Clear();
        if (string.IsNullOrWhiteSpace(text)) return;
        _text = text;
        _started = _now();
        _release = release;
        _automatic = true;
        _trail = trail ?? new();
        _expiration.Start();
    }

    internal void StopAutomatic()
    {
        _automatic = false;
        Interlocked.Increment(ref _generation);
    }

    internal void Clear()
    {
        StopAutomatic();
        _expiration.Stop();
        _text = null;
        _trail = new();
    }

    internal bool Copy(Action<string> copy)
    {
        if (_sending || !Available || _text is not { } text) return false;
        try { copy(text); }
        catch (Exception) { return false; }
        if (ReferenceEquals(_text, text)) Clear();
        return true;
    }

    internal async Task<bool> DeliverAsync(ClickedField field, long click, Func<bool> valid,
        InlineDictation.OpenField open, CancellationToken token)
    {
        if (!CanRestore(click) || !valid() || field.Window == 0 || field.Field.DigitsOnly ||
            field.Field.Access != FieldAccess.Writable || _text is not { } text) return false;
        var generation = Generation;
        var trail = _trail;
        _sending = true;
        try
        {
            bool Current() => generation == Generation && !token.IsCancellationRequested &&
                _now() - _started < AutoMs && valid();
            var prepared = field.Field.NativeMultiline && field.Field.RuntimeId is not { Length: > 0 }
                ? field.Field.PrepareText(text)
                : (field.Field with { SingleLine = true, NativeMultiline = false }).PrepareText(text.Replace('\t', ' '));
            var mark = trail.Find(field);
            var inline = new InlineDictation(field.Window, field.Field, Current, default, token, field.WithMark(mark, open),
                requireDirect: true, mark: mark, recoveryText: prepared);
            var result = await inline.FinishAsync(text);
            if (!ReferenceEquals(trail, _trail)) return false;
            if (result?.Status == DictationDeliveryStatus.Inserted)
            {
                Clear();
                return true;
            }
            trail.Remember(field, inline.Mark);
            if (!inline.Worker.IsCompleted && inline.HasEdited) StopAutomatic();
            return false;
        }
        finally { _sending = false; }
    }
}
