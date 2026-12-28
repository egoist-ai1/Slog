using System.IO;
using System.Runtime.InteropServices;

namespace Egoist.Voice.Services;

internal interface ITinyAsrSession : IDisposable
{
    string Push(float[] samples);
    string Finish();
}

internal sealed class TinyAsrNative : IDisposable
{
    private readonly Api _api;
    private readonly Handle _model;
    private bool _disposed;

    public TinyAsrNative(string modelPath, string vadPath, int threads)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(threads);
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("TinyASR requires x64.");

        var path = Path.Combine(AppContext.BaseDirectory, "tinyasr.dll");
        using var library = new Handle(NativeLibrary.Load(path, typeof(TinyAsrNative).Assembly,
            DllImportSearchPath.UseDllDirectoryForDependencies | DllImportSearchPath.System32), NativeLibrary.Free);
        _api = new Api(library);
        var model = _api.Load(Path.GetFullPath(modelPath), Path.GetFullPath(vadPath), 0, 0);
        _model = new Handle(model, _api.FreeModel, library);
        try { _api.SetThreads(_model, (uint)threads); }
        catch
        {
            _model.Dispose();
            throw;
        }
    }

    public string Transcribe(ReadOnlyMemory<float> pcm, string? context, int beam, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var file = Open(context, beam, streaming: false, lowCpu: false);
        if (pcm.IsEmpty) return string.Empty;
        var result = new TinyAsrEvents();
        // Короткая запись уже целиком в памяти. До FileFinish не ставим
        // границу посередине фразы при каждом входящем блоке.
        var completeTake = pcm.Length <= 20 * 16_000;
        while (!pcm.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            var count = Math.Min(pcm.Length, 16_000);
            _api.FilePush(file, in pcm.Span[0], (nuint)count);
            pcm = pcm[count..];
            if (!completeTake) Drain();
        }
        _api.FileFinish(file);
        Drain();
        return result.Text;

        void Drain()
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var piece = _api.FileNext(file);
                token.ThrowIfCancellationRequested();
                if (piece == 0) return;
                result.AppendPiece(ReadJson(piece));
            }
        }
    }

    public ITinyAsrSession OpenSession(string? context, int beam, bool lowCpu) =>
        new Session(_api, Open(context, beam, streaming: true, lowCpu));

    private Handle Open(string? context, int beam, bool streaming, bool lowCpu)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(beam);
        if (context?.Contains('\0') == true) throw new ArgumentException("Invalid TinyASR context.", nameof(context));
        Handle child;
        lock (_model)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var value = streaming
                ? _api.NewSession(_model, "ru", 0, (uint)beam, lowCpu ? 1 : 0, 0, 0)
                : _api.NewFile(_model, "ru", (uint)beam, 0, 0);
            child = new Handle(value, streaming ? _api.FreeSession : _api.FreeFile, _model);
        }
        try
        {
            // description имеет единичный вес. У title в ABI v10 он удвоен.
            if (!string.IsNullOrWhiteSpace(context))
                (streaming ? _api.SessionContext : _api.FileContext)(child, 0, context, 0, 1.0f);
            return child;
        }
        catch
        {
            child.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        lock (_model)
        {
            _disposed = true;
            _model.Dispose();
        }
    }

    private static string ReadJson(nint value) =>
        Marshal.PtrToStringUTF8(value) ?? throw new InvalidDataException("TinyASR returned no result.");

    private sealed class Session(Api api, Handle session) : ITinyAsrSession
    {
        private readonly TinyAsrEvents _events = new();
        private bool _finished;

        public string Push(float[] samples)
        {
            ArgumentNullException.ThrowIfNull(samples);
            // JSON принадлежит сессии и живёт только до следующего вызова.
            lock (session)
            {
                ObjectDisposedException.ThrowIf(session.IsClosed, this);
                if (_finished) throw new InvalidOperationException("TinyASR session already finished.");
                if (samples.Length > 0)
                    _events.Apply(ReadJson(api.SessionPush(session, in samples[0], (nuint)samples.Length)));
                return _events.Draft;
            }
        }

        public string Finish()
        {
            lock (session)
            {
                ObjectDisposedException.ThrowIf(session.IsClosed, this);
                if (_finished) return _events.Text;
                _finished = true;
                return _events.Apply(ReadJson(api.SessionFinish(session)), final: true);
            }
        }

        public void Dispose()
        {
            lock (session) session.Dispose();
        }
    }

    // Rust хранит ссылки на модель. До завершения последнего файла/сессии
    // должны оставаться живы и сама модель, и DLL с функциями освобождения.
    internal sealed class Handle : SafeHandle
    {
        private readonly Free _free;
        private readonly Handle? _parent;

        internal Handle(nint value, Free free, Handle? parent = null) : base(0, true)
        {
            if (value == 0) throw new InvalidOperationException("TinyASR initialization failed.");
            _free = free;
            var added = false;
            parent?.DangerousAddRef(ref added);
            if (added) _parent = parent;
            SetHandle(value);
        }

        public override bool IsInvalid => handle == 0;

        protected override bool ReleaseHandle()
        {
            try { _free(handle); }
            finally { _parent?.DangerousRelease(); }
            return true;
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void Free(nint handle);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate uint Version();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate nint LoadFile([MarshalAs(UnmanagedType.LPUTF8Str)] string modelPath,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string vadPath, nint error, nuint errorSize);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void Threads(Handle model, uint threads);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate nint CreateSession(Handle model, [MarshalAs(UnmanagedType.LPUTF8Str)] string language,
        nint clock, uint beam, int lowCpu, nint error, nuint errorSize);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate nint CreateFile(Handle model, [MarshalAs(UnmanagedType.LPUTF8Str)] string language,
        uint beam, nint error, nuint errorSize);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void Context(Handle target, nint title, [MarshalAs(UnmanagedType.LPUTF8Str)] string description,
        nint caption, float score);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate nint PushSession(Handle session, in float first, nuint count);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void PushFile(Handle file, in float first, nuint count);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate nint Result(Handle target);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void FinishFile(Handle file);

    private sealed class Api
    {
        public readonly LoadFile Load;
        public readonly Threads SetThreads;
        public readonly Free FreeModel, FreeFile, FreeSession;
        public readonly CreateFile NewFile;
        public readonly CreateSession NewSession;
        public readonly Context FileContext, SessionContext;
        public readonly PushFile FilePush;
        public readonly PushSession SessionPush;
        public readonly FinishFile FileFinish;
        public readonly Result FileNext, SessionFinish;

        public Api(Handle library)
        {
            T Bind<T>(string name) where T : Delegate =>
                Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(library.DangerousGetHandle(), name));

            if (Bind<Version>("tinyasr_version")() != 10)
                throw new NotSupportedException("Expected TinyASR ABI version 10.");
            Load = Bind<LoadFile>("tinyasr_load_file");
            SetThreads = Bind<Threads>("tinyasr_set_threads");
            FreeModel = Bind<Free>("tinyasr_free");
            NewFile = Bind<CreateFile>("tinyasr_file_new");
            FileContext = Bind<Context>("tinyasr_file_set_context");
            FilePush = Bind<PushFile>("tinyasr_file_push");
            FileNext = Bind<Result>("tinyasr_file_next");
            FileFinish = Bind<FinishFile>("tinyasr_file_finish");
            FreeFile = Bind<Free>("tinyasr_file_free");
            NewSession = Bind<CreateSession>("tinyasr_session_new");
            SessionContext = Bind<Context>("tinyasr_session_set_context");
            SessionPush = Bind<PushSession>("tinyasr_session_push");
            SessionFinish = Bind<Result>("tinyasr_session_finish");
            FreeSession = Bind<Free>("tinyasr_session_free");
        }
    }
}
