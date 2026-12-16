using System.Runtime.InteropServices;
using Com = System.Runtime.InteropServices.ComTypes;
using System.ComponentModel;
using System.Windows.Threading;
using Application = System.Windows.Application;
using Clipboard = System.Windows.Clipboard;
using DataObject = System.Windows.DataObject;
using IDataObject = System.Windows.IDataObject;

namespace Egoist.Voice.Services;

/// <summary>
/// A snapshot of the clipboard taken before a dictation overwrites it, plus the marker that proves
/// the clipboard still holds our text at restore time.
/// </summary>
public sealed record ClipboardSnapshot(IDataObject? Data, string SessionId, string OwnText)
{
    public static ClipboardSnapshot None { get; } = new(null, string.Empty, string.Empty);
    internal uint Sequence { get; init; }
    internal bool IsCurrent => Sequence == 0 || Sequence == ClipboardService.GetClipboardSequenceNumber();
}

public sealed class ClipboardService : IRestorableClipboardService
{
    /// <summary>
    /// A private clipboard format carrying a per-dictation id. Restoring blindly is how other
    /// products lose whatever the user copied during the second the transcript was being pasted;
    /// this marker makes "is it still ours?" answerable instead of assumed.
    /// </summary>
    internal const string SessionFormat = "EgoistVoice.DictationSession";
    // Стандартные форматы Windows 10/11: диктовка Слога не попадает в Win+V и облачный буфер.
    private const string ExcludeMonitorFormat = "ExcludeClipboardContentFromMonitorProcessing";
    private const string CanIncludeInHistoryFormat = "CanIncludeInClipboardHistory";
    private const string CanUploadToCloudFormat = "CanUploadToCloudClipboard";

    private const int Attempts = 6;
    private const int RestoreAttempts = 4;
    private const uint CfUnicodeText = 13;
    private const uint GmemMoveable = 0x0002;
    private const uint GmemZeroInit = 0x0040;

    private readonly object _preCaptureGate = new();
    private uint _preCapturedSequence;
    private DataObject? _preCapturedData;
    private bool _hasPreCapture;

    public async Task CopyAsync(string text, CancellationToken cancellationToken) =>
        await CopyAsync(text, captureSnapshot: false, cancellationToken).ConfigureAwait(false);

    public Task<ClipboardSnapshot> CopyAsync(
        string text,
        bool captureSnapshot,
        CancellationToken cancellationToken) =>
        WithRetriesAsync(() => CopyOnceAsync(() => Task.FromResult<string?>(text), captureSnapshot,
            cancellationToken), cancellationToken);

    internal static async Task<T> WithRetriesAsync<T>(Func<Task<T>> write,
        CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return await write().ConfigureAwait(false);
            }
            catch (Exception exception) when (IsTransientClipboardFailure(exception, cancellationToken))
            {
                if (attempt == Attempts)
                {
                    throw new InvalidOperationException("Буфер обмена занят другим приложением.", exception);
                }
                await Task.Delay(35 * attempt, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Puts back what was on the clipboard before the dictation — unless the user copied something
    /// of their own in the meantime, in which case the right move is to do nothing.
    /// </summary>
    public async Task<bool> TryRestoreAsync(ClipboardSnapshot snapshot, CancellationToken cancellationToken)
    {
        if (snapshot.Data is null || snapshot.SessionId.Length == 0)
        {
            return false;
        }

        for (var attempt = 1; attempt <= RestoreAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return await RunOnStaAsync(() => Restore(snapshot), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (IsTransientClipboardFailure(exception, cancellationToken) && attempt < RestoreAttempts)
            {
                await Task.Delay(25 * attempt, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                AppLog.Write("Clipboard restore failed; leaving the transcript in place", exception);
                return false;
            }
        }
        return false;
    }

    public async Task<bool> IsSnapshotStillActiveAsync(ClipboardSnapshot snapshot, CancellationToken cancellationToken)
    {
        if (snapshot.Data is null || snapshot.SessionId.Length == 0)
        {
            return false;
        }

        try
        {
            return await RunOnStaAsync(() =>
            {
                var current = Clipboard.GetDataObject();
                return current is not null && IsStillOurs(current, snapshot);
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    public async Task PreCaptureSnapshotAsync(CancellationToken cancellationToken)
    {
        try
        {
            var seq = GetClipboardSequenceNumber();
            if (seq == 0) return;
            lock (_preCaptureGate)
            {
                if (_hasPreCapture && _preCapturedSequence == seq) return;
            }

            await RunOnStaAsync(() =>
            {
                var before = GetClipboardSequenceNumber();
                if (before == 0) return false;
                var current = Clipboard.GetDataObject();
                // Если в буфере лежит наша же прошлая диктовка — не кэшируем её как пользовательский буфер.
                if (current is not null && current.GetDataPresent(SessionFormat))
                    return false;
                var data = CaptureSnapshot(current);
                var after = GetClipboardSequenceNumber();
                if (after != before || data is null) return false;
                lock (_preCaptureGate)
                {
                    _preCapturedSequence = before;
                    _preCapturedData = data;
                    _hasPreCapture = true;
                }
                return true;
            }, cancellationToken, DispatcherPriority.Background, forceAsync: true).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Спекулятивный снимок — чистое ускорение; при любой ошибке CopyAsync снимет буфер штатно.
        }
    }

    public Task<ClipboardSnapshot> CopyOnceAsync(Func<Task<string?>> prepare, bool captureSnapshot,
        CancellationToken cancellationToken) => CopyCoreAsync(prepare, captureSnapshot, null, cancellationToken);

    public Task<ClipboardSnapshot> CopyReplacingAsync(Func<Task<string?>> prepare, ClipboardSnapshot previous,
        CancellationToken cancellationToken) => CopyCoreAsync(prepare, true, previous, cancellationToken);

    internal async Task<ClipboardSnapshot> CopyCoreAsync(Func<Task<string?>> prepare, bool captureSnapshot,
        ClipboardSnapshot? preceding, CancellationToken cancellationToken, Func<bool>? canPublish = null)
    {
        IDataObject? previous = null;
        var sequence = GetClipboardSequenceNumber();
        string? expectedMarker = null;
        if (preceding is { Sequence: > 0, Data: not null } && preceding.Sequence == sequence)
        {
            // Номер привязан к этой попытке. Под OpenClipboard сверим также метку.
            previous = preceding.Data;
            expectedMarker = preceding.SessionId;
            ClearPreCapturedSnapshot();
        }
        else if (captureSnapshot)
        {
            previous = TryConsumePreCapturedSnapshot(out var cached) ? cached :
                await RunOnStaAsync(() => CaptureSnapshot(), cancellationToken).ConfigureAwait(false);
            if (previous is null)
                throw new InvalidOperationException("Не удалось сохранить исходное содержимое буфера.");
        }
        else
        {
            ClearPreCapturedSnapshot();
        }

        // OLE может ждать владельца буфера. Проверяем поле после ожидания, в том числе при повторе.
        var text = await prepare().ConfigureAwait(false);
        if (text is null) return ClipboardSnapshot.None;
        cancellationToken.ThrowIfCancellationRequested();
        var sessionId = Guid.NewGuid().ToString("N");
        using var owner = new ClipboardOwner();
        var written = WriteNativeClipboard(owner.Handle, text, sessionId, sequence, expectedMarker, canPublish)
            ?? throw new InvalidOperationException("Содержимое буфера обмена изменилось.");
        // При CloseClipboard Windows может добавить производные текстовые форматы.
        // Принимаем новый номер только вместе с собственной меткой под блокировкой.
        if (written != GetClipboardSequenceNumber() && OpenClipboard(owner.Handle))
        {
            try
            {
                if (HasSessionMarker(sessionId)) written = GetClipboardSequenceNumber();
            }
            finally { CloseClipboard(); }
        }
        AppLog.Write($"Transcript copied to clipboard, characters={text.Length}");
        return new ClipboardSnapshot(previous, sessionId, text) { Sequence = written };
    }

    // Только под OpenClipboard. Чужая запись с совпадающим текстом не считается нашей.
    private static bool HasSessionMarker(string sessionId)
    {
        var format = RegisterClipboardFormat(SessionFormat);
        var handle = format == 0 ? 0 : GetClipboardData(format);
        if (handle == 0 || GlobalSize(handle) < (nuint)((sessionId.Length + 1) * sizeof(char))) return false;
        var view = GlobalLock(handle);
        if (view == 0) return false;
        try
        {
            return Marshal.ReadInt16(view, sessionId.Length * sizeof(char)) == 0 &&
                Marshal.PtrToStringUni(view, sessionId.Length) == sessionId;
        }
        finally { GlobalUnlock(handle); }
    }

    public Task<bool> TryReplaceAsync(ClipboardSnapshot snapshot, string text, CancellationToken cancellationToken) =>
        TryReplaceCheckedAsync(snapshot, text, cancellationToken, null);

    internal Task<bool> TryReplaceCheckedAsync(ClipboardSnapshot snapshot, string text,
        CancellationToken cancellationToken, Func<bool>? canPublish)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (snapshot.SessionId.Length == 0 || snapshot.Sequence == 0) return Task.FromResult(false);
        using var owner = new ClipboardOwner();
        return Task.FromResult(WriteNativeClipboard(owner.Handle, text, snapshot.SessionId, snapshot.Sequence,
            snapshot.SessionId, canPublish).HasValue);
    }

    private bool TryConsumePreCapturedSnapshot(out DataObject? data)
    {
        var currentSequence = GetClipboardSequenceNumber();
        lock (_preCaptureGate)
        {
            var hit = _hasPreCapture && currentSequence != 0 && currentSequence == _preCapturedSequence;
            data = hit ? _preCapturedData : null;
            _preCapturedData = null;
            _hasPreCapture = false;
            return hit;
        }
    }

    public void ClearPreCapturedSnapshot()
    {
        lock (_preCaptureGate)
        {
            _preCapturedData = null;
            _hasPreCapture = false;
        }
    }

    /// <summary>
    /// Writes the transcript through the Win32 clipboard API instead of WPF/OLE.
    /// </summary>
    /// <remarks>
    /// <c>Clipboard.SetDataObject(..., copy: true)</c> first transfers OLE ownership and then
    /// flushes delayed-rendered data. On affected Windows sessions the ownership transfer succeeds
    /// but the flush repeatedly fails with CLIPBRD_E_CANT_OPEN, leaving Egoist Voice itself as the
    /// clipboard owner and dropping every dictation. A Win32-owned global-memory block is already
    /// durable after <see cref="SetClipboardData"/>, so it has no second flush phase to deadlock.
    /// </remarks>
    private static uint? WriteNativeClipboard(nint owner, string text, string sessionId, uint sequence,
        string? expectedMarker, Func<bool>? canPublish = null)
    {
        var textHandle = AllocateUnicodeClipboardData(text);
        var sessionHandle = AllocateUnicodeClipboardData(sessionId);
        var excludeMonitorHandle = AllocateDwordClipboardData(0);
        var excludeHistoryHandle = AllocateDwordClipboardData(0);
        var excludeCloudHandle = AllocateDwordClipboardData(0);

        try
        {
            if (!OpenClipboard(owner))
            {
                throw CreateClipboardException("OpenClipboard");
            }

            try
            {
                if (sequence != GetClipboardSequenceNumber() || (expectedMarker is not null && !HasSessionMarker(expectedMarker)))
                    return null;
                // До EmptyClipboard ещё можно отказаться без потери исходных форматов.
                // Проверка здесь синхронная, без UIA, OLE и ожидания диспетчера.
                if (canPublish?.Invoke() == false) return null;
                if (!EmptyClipboard())
                {
                    throw CreateClipboardException("EmptyClipboard");
                }

                if (SetClipboardData(CfUnicodeText, textHandle) == nint.Zero)
                {
                    throw CreateClipboardException("SetClipboardData(CF_UNICODETEXT)");
                }
                textHandle = nint.Zero; // Ownership transferred to Windows.

                var sessionFormat = RegisterClipboardFormat(SessionFormat);
                if (sessionFormat != 0 && SetClipboardData(sessionFormat, sessionHandle) != nint.Zero)
                {
                    sessionHandle = nint.Zero; // Marker is advisory; text comparison is the fallback.
                }

                TrySetAdvisoryFormat(ExcludeMonitorFormat, ref excludeMonitorHandle);
                TrySetAdvisoryFormat(CanIncludeInHistoryFormat, ref excludeHistoryHandle);
                TrySetAdvisoryFormat(CanUploadToCloudFormat, ref excludeCloudHandle);
                // Считываем номер до CloseClipboard, пока чужой процесс не может подменить текст.
                return GetClipboardSequenceNumber();
            }
            finally
            {
                CloseClipboard();
            }
        }
        finally
        {
            FreeIfAllocated(textHandle);
            FreeIfAllocated(sessionHandle);
            FreeIfAllocated(excludeMonitorHandle);
            FreeIfAllocated(excludeHistoryHandle);
            FreeIfAllocated(excludeCloudHandle);
        }
    }

    private static void TrySetAdvisoryFormat(string formatName, ref nint handle)
    {
        if (handle == nint.Zero) return;
        var format = RegisterClipboardFormat(formatName);
        if (format != 0 && SetClipboardData(format, handle) != nint.Zero)
        {
            handle = nint.Zero;
        }
    }

    private static void FreeIfAllocated(nint handle)
    {
        if (handle != nint.Zero) GlobalFree(handle);
    }

    private static nint AllocateDwordClipboardData(uint value)
    {
        var handle = GlobalAlloc(GmemMoveable | GmemZeroInit, sizeof(uint));
        if (handle == nint.Zero) return nint.Zero;
        var pointer = GlobalLock(handle);
        if (pointer == nint.Zero)
        {
            GlobalFree(handle);
            return nint.Zero;
        }
        try
        {
            Marshal.WriteInt32(pointer, unchecked((int)value));
        }
        finally
        {
            GlobalUnlock(handle);
        }
        return handle;
    }

    private static nint AllocateUnicodeClipboardData(string value)
    {
        var bytes = checked((value.Length + 1) * sizeof(char));
        var handle = GlobalAlloc(GmemMoveable | GmemZeroInit, (nuint)bytes);
        if (handle == nint.Zero)
        {
            throw new OutOfMemoryException("GlobalAlloc failed while preparing clipboard data.");
        }

        var pointer = GlobalLock(handle);
        if (pointer == nint.Zero)
        {
            var exception = new Win32Exception(Marshal.GetLastWin32Error(), "GlobalLock failed while preparing clipboard data.");
            GlobalFree(handle);
            throw exception;
        }

        try
        {
            Marshal.Copy(value.ToCharArray(), 0, pointer, value.Length);
        }
        finally
        {
            GlobalUnlock(handle);
        }

        return handle;
    }

    private static ExternalException CreateClipboardException(string operation)
    {
        var error = Marshal.GetLastWin32Error();
        return new ExternalException($"{operation} failed: {new Win32Exception(error).Message}", error);
    }

    /// <summary>
    /// Copies the clipboard's contents into an object we own.
    /// </summary>
    /// <remarks>
    /// <see cref="Clipboard.GetDataObject"/> hands back a wrapper around a COM object owned by
    /// whichever application put it there. The moment we take ownership of the clipboard, many
    /// applications release theirs — so a stored wrapper would render nothing on restore, which is
    /// worse than not restoring at all, because by then the original is gone. Materializing the
    /// known formats up front is the only version of this feature that actually works.
    /// </remarks>
    private static DataObject? CaptureSnapshot(IDataObject? existing = null)
    {
        try
        {
            // Пустое состояние тоже нужно вернуть после вставки. Неподдерживаемые
            // форматы и отказ OLE нельзя принимать за пустой буфер.
            if (CountClipboardFormats() == 0)
            {
                if (Marshal.GetLastWin32Error() != 0) throw CreateClipboardException("CountClipboardFormats");
                return new DataObject();
            }
            var current = existing ?? Clipboard.GetDataObject();
            if (current is null)
            {
                return null;
            }

            var snapshot = new DataObject();
            var copied = 0;
            foreach (var format in PreservedFormats)
            {
                if (!current.GetDataPresent(format))
                {
                    continue;
                }

                var value = current.GetData(format);
                if (value is not null)
                {
                    snapshot.SetData(format, value);
                    copied++;
                }
            }

            return copied > 0 ? snapshot : null;
        }
        catch (ExternalException)
        {
            // Занятый буфер обрабатывается общей политикой повторов.
            throw;
        }
        catch (Exception exception)
        {
            AppLog.Write("Could not snapshot the clipboard; write skipped", exception);
            return null;
        }
    }

    /// <summary>
    /// The formats worth carrying across a dictation. An open-ended sweep of
    /// <c>GetFormats()</c> would pull in application-private COM formats that cannot be
    /// materialized and would fail on restore.
    /// </summary>
    private static readonly string[] PreservedFormats =
    [
        System.Windows.DataFormats.UnicodeText,
        System.Windows.DataFormats.Text,
        System.Windows.DataFormats.Html,
        System.Windows.DataFormats.Rtf,
        System.Windows.DataFormats.FileDrop,
        System.Windows.DataFormats.Bitmap
    ];

    private static bool Restore(ClipboardSnapshot snapshot)
    {
        if (snapshot.Sequence == 0 || !snapshot.IsCurrent || snapshot.Data is not Com.IDataObject data)
            return false;
        // Материализуем сохранённые форматы до захвата. Внутри OpenClipboard нельзя
        // обращаться к OLE: это может потребовать повторного открытия буфера.
        var media = new Com.STGMEDIUM[PreservedFormats.Length];
        var formats = new uint[media.Length];
        var count = 0;
        try
        {
            foreach (var name in PreservedFormats)
            {
                if (!snapshot.Data.GetDataPresent(name, autoConvert: false)) continue;
                if (name == System.Windows.DataFormats.Text && formats[0] == CfUnicodeText) continue;
                var id = System.Windows.DataFormats.GetDataFormat(name).Id;
                var format = new Com.FORMATETC
                {
                    cfFormat = unchecked((short)id), dwAspect = Com.DVASPECT.DVASPECT_CONTENT, lindex = -1,
                    tymed = name == System.Windows.DataFormats.Bitmap ? Com.TYMED.TYMED_GDI : Com.TYMED.TYMED_HGLOBAL
                };
                data.GetData(ref format, out media[count]);
                formats[count++] = (uint)id;
                ref var item = ref media[count - 1];
                if (item.unionmember == 0 || item.tymed != format.tymed || item.pUnkForRelease is not null)
                    return false;
            }

            using var owner = new ClipboardOwner();
            if (!OpenClipboard(owner.Handle)) throw CreateClipboardException("OpenClipboard");
            try
            {
                // Номер, метку и замену проверяем за один захват, в том числе для пустого отката.
                if (!snapshot.IsCurrent || !HasSessionMarker(snapshot.SessionId)) return false;
                if (!EmptyClipboard()) throw CreateClipboardException("EmptyClipboard");
                var complete = true;
                for (var i = 0; i < count; i++)
                {
                    if (SetClipboardData(formats[i], media[i].unionmember) == 0) complete = false;
                    else media[i] = default; // Владение успешно передано Windows.
                }
                return complete;
            }
            finally { CloseClipboard(); }
        }
        finally
        {
            for (var i = 0; i < count; i++)
                if (media[i].unionmember != 0) ReleaseStgMedium(ref media[i]);
        }
    }

    [DllImport("ole32.dll")]
    private static extern void ReleaseStgMedium(ref Com.STGMEDIUM medium);

    /// <summary>
    /// Two independent checks. The private session format is the precise one, but custom formats do
    /// not always survive the OLE flush on every Windows build; comparing the text we wrote is the
    /// fallback if the marker is unavailable. A newer sequence or a different marker takes priority.
    /// </summary>
    private static bool IsStillOurs(IDataObject current, ClipboardSnapshot snapshot)
    {
        if (!snapshot.IsCurrent) return false;
        try
        {
            if (current.GetDataPresent(SessionFormat))
            {
                var raw = current.GetData(SessionFormat);
                if (TryDecodeSessionMarker(raw) is { } marker) return marker == snapshot.SessionId;
            }
        }
        catch (Exception exception)
        {
            AppLog.Write("Session marker unreadable; falling back to text comparison", exception);
        }

        return current.GetDataPresent(System.Windows.DataFormats.UnicodeText) &&
            current.GetData(System.Windows.DataFormats.UnicodeText) as string == snapshot.OwnText;
    }

    internal static string? TryDecodeSessionMarker(object? raw)
    {
        if (raw is string text) return text.TrimEnd('\0');
        if (raw is System.IO.MemoryStream stream)
        {
            var bytes = stream.ToArray();
            if (bytes.Length < 2) return null;
            return System.Text.Encoding.Unicode.GetString(bytes).TrimEnd('\0');
        }
        return null;
    }

    /// <summary>
    /// OLE clipboard access requires an STA thread. Until now that held only by accident, because
    /// every continuation happened to return to the WPF dispatcher; once the ASR pipeline stopped
    /// capturing the UI context, the requirement had to become explicit.
    /// </summary>
    private static Task<T> RunOnStaAsync<T>(
        Func<T> action,
        CancellationToken cancellationToken,
        DispatcherPriority priority = DispatcherPriority.Send,
        bool forceAsync = false)
    {
        if (!forceAsync && Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            return Task.FromResult(action());
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
        {
            return dispatcher.InvokeAsync(action, priority, cancellationToken).Task;
        }

        return RunOnDedicatedStaThreadAsync(action);
    }

    /// <summary>Fallback for headless callers and for shutdown, when no dispatcher is available.</summary>
    private static Task<T> RunOnDedicatedStaThreadAsync<T>(Func<T> action)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                completion.SetResult(action());
            }
            catch (Exception exception)
            {
                completion.SetException(exception);
            }
        })
        {
            IsBackground = true,
            Name = "EgoistVoice.Clipboard"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    /// <remarks>
    /// A dispatcher shutdown aborts the queued operation and surfaces as a cancellation that has
    /// nothing to do with the caller's token. Treating it as transient keeps it from being read
    /// upstream as "the user cancelled", which would drop the transcript without a word — but only
    /// while the caller's own token is still alive, so real cancellation still propagates.
    /// </remarks>
    private static bool IsTransientClipboardFailure(Exception exception, CancellationToken cancellationToken) =>
        exception switch
        {
            OperationCanceledException => !cancellationToken.IsCancellationRequested,
            ExternalException or ThreadStateException => true,
            _ => false
        };

    [DllImport("user32.dll")]
    internal static extern uint GetClipboardSequenceNumber();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int CountClipboardFormats();

    // У каждой короткой операции свой HWND_MESSAGE. При совпадающем HWND (включая NULL)
    // Windows может разрешить повторный захват уже открытого буфера. В простое окон нет.
    private sealed class ClipboardOwner : IDisposable
    {
        public nint Handle { get; } = CreateWindowEx(0, "STATIC", "", 0, 0, 0, 0, 0, -3, 0, 0, 0);

        public ClipboardOwner()
        {
            if (Handle == 0) throw CreateClipboardException("CreateWindowEx");
        }

        public void Dispose() => DestroyWindow(Handle);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowEx(uint extendedStyle, string className, string name, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(nint window);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenClipboard(nint newOwner);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetClipboardData(uint format, nint memoryHandle);

    [DllImport("user32.dll")]
    private static extern nint GetClipboardData(uint format);

    [DllImport("kernel32.dll")]
    private static extern nuint GlobalSize(nint memoryHandle);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint RegisterClipboardFormat(string format);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GlobalAlloc(uint flags, nuint bytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GlobalLock(nint memoryHandle);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(nint memoryHandle);

    [DllImport("kernel32.dll")]
    private static extern nint GlobalFree(nint memoryHandle);
}
