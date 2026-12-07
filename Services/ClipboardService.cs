using System.Runtime.InteropServices;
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

    public async Task<ClipboardSnapshot> CopyAsync(
        string text,
        bool captureSnapshot,
        CancellationToken cancellationToken)
    {
        var sessionId = Guid.NewGuid().ToString("N");
        for (var attempt = 1; attempt <= Attempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var snapshot = await RunOnStaAsync(
                    () => WriteWithMarker(text, sessionId, captureSnapshot),
                    cancellationToken).ConfigureAwait(false);
                AppLog.Write($"Transcript copied to clipboard, characters={text.Length}");
                return snapshot;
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

        return ClipboardSnapshot.None;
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
                if (after != before) return false;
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

    private ClipboardSnapshot WriteWithMarker(string text, string sessionId, bool captureSnapshot)
    {
        DataObject? previous = null;
        if (captureSnapshot)
        {
            previous = TryConsumePreCapturedSnapshot(out var cached) ? cached : CaptureSnapshot();
        }
        else
        {
            ClearPreCapturedSnapshot();
        }

        WriteNativeClipboard(text, sessionId);
        return new ClipboardSnapshot(previous, sessionId, text);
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
    private static void WriteNativeClipboard(string text, string sessionId)
    {
        var textHandle = AllocateUnicodeClipboardData(text);
        var sessionHandle = AllocateUnicodeClipboardData(sessionId);
        var excludeMonitorHandle = AllocateDwordClipboardData(0);
        var excludeHistoryHandle = AllocateDwordClipboardData(0);
        var excludeCloudHandle = AllocateDwordClipboardData(0);

        try
        {
            if (!OpenClipboard(nint.Zero))
            {
                throw CreateClipboardException("OpenClipboard");
            }

            try
            {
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
        catch (Exception exception)
        {
            AppLog.Write("Could not snapshot the clipboard; restore will be skipped", exception);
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
        var current = Clipboard.GetDataObject();
        if (current is null)
        {
            return false;
        }

        if (!IsStillOurs(current, snapshot))
        {
            AppLog.Write("Clipboard changed during dictation; user content preserved");
            return false;
        }

        // The same OLE flush that broke transcript delivery also breaks restoration after it has
        // already made this process the owner. Keeping the materialized snapshot owned by this
        // long-running tray process preserves every captured format without the failing flush.
        Clipboard.SetDataObject(snapshot.Data!, copy: false);
        return true;
    }

    /// <summary>
    /// Two independent checks. The private session format is the precise one, but custom formats do
    /// not always survive the OLE flush on every Windows build; comparing the text we wrote is the
    /// fallback that always works. Either matching means the clipboard is still ours.
    /// </summary>
    private static bool IsStillOurs(IDataObject current, ClipboardSnapshot snapshot)
    {
        try
        {
            if (current.GetDataPresent(SessionFormat))
            {
                var raw = current.GetData(SessionFormat);
                if (TryDecodeSessionMarker(raw) == snapshot.SessionId)
                {
                    return true;
                }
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
    private static extern uint GetClipboardSequenceNumber();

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
