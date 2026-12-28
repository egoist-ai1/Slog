using Egoist.Voice.Services;

// Каждый разрешённый тестом блок открывает одну новую гипотезу.
// Настоящие микрофон, аудиофайлы, веса и сетевые сервисы не нужны.
internal sealed class Speech : IAudioCaptureService, IModelManager, ITranscriptionService, ISampleTranscriptionService
{
    internal static readonly string[] Drafts = ["Привет", "Привет мир", "Привет, мир", "Привет, мир сегодня", "Привет, мир снова"];
    internal const string Final = "Привет, мир снова!";
    internal volatile int Available;
    internal int Finals;

    internal LiveDictationPreview Preview() => new(() => new Session(),
        (_, offset) => offset < Available ? [offset] : null);

    private sealed class Session : ITinyAsrSession
    {
        public string Push(float[] samples) => Drafts[(int)samples[0]];
        public string Finish() => throw new NotSupportedException();
        public void Dispose() { }
    }

    public event EventHandler<float>? LevelChanged { add { } remove { } }
    public event EventHandler<VoiceTimbreLevel>? TimbreChanged { add { } remove { } }
    public event EventHandler<AudioCaptureStateChangedEventArgs>? StateChanged { add { } remove { } }
    public event EventHandler<float[]>? SamplesAvailable { add { } remove { } }
    public event EventHandler<ModelTransferProgress>? ProgressChanged { add { } remove { } }
    public AudioCaptureState GetState() => new(null, "Synthetic", false, true, true);
    public IReadOnlyList<MicrophoneDeviceInfo> GetCaptureDevices() => [];
    public IReadOnlyList<ModelDescriptor> RequiredModels => [];
    public bool AreAllModelsReady => true;
    public ModelTransferProgress? CurrentProgress => null;
    public void Dispose() { }
    public void PauseMonitoring() { }
    public void SuppressFeedbackAudio(TimeSpan duration) { }
    public void SelectCaptureDevice(string? id) => throw new NotSupportedException();
    public void ResumeMonitoring() => throw new NotSupportedException();
    public void Start() { }
    public Task<AudioCaptureResult> StopAsync(CancellationToken token) =>
        Task.FromResult(new AudioCaptureResult(null, new float[16000], 16000, true,
            TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), -12));
    public Task<string?> CancelAsync() => Task.FromResult<string?>(null);
    public Task WarmUpAsync(IProgress<ModelProgress>? progress, CancellationToken token) => throw new NotSupportedException();
    public Task<TranscriptionResult> TranscribeAsync(string path, IProgress<ModelProgress>? progress, CancellationToken token) => throw new NotSupportedException();
    public Task<TranscriptionResult> TranscribeSamplesAsync(float[] samples, int sampleRate, CancellationToken token)
    {
        Interlocked.Increment(ref Finals);
        return Task.FromResult(new TranscriptionResult(Final, TimeSpan.Zero));
    }
    public Task<string> EnsureModelAsync(ModelDescriptor model, IProgress<ModelTransferProgress>? progress, CancellationToken token) => throw new NotSupportedException();
    public Task DownloadRequiredModelsAsync(CancellationToken token) => throw new NotSupportedException();
}
