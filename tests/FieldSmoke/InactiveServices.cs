using Egoist.Voice.Services;

// No audio endpoint or model is opened. A call into those paths fails the run.
internal sealed class InactiveServices : IAudioCaptureService, ITranscriptionService, IModelManager
{
    public event EventHandler<float>? LevelChanged { add { } remove { } }
    public event EventHandler<VoiceTimbreLevel>? TimbreChanged { add { } remove { } }
    public event EventHandler<AudioCaptureStateChangedEventArgs>? StateChanged { add { } remove { } }
    public event EventHandler<float[]>? SamplesAvailable { add { } remove { } }
    public event EventHandler<ModelTransferProgress>? ProgressChanged { add { } remove { } }
    public AudioCaptureState GetState() => new(null, "Synthetic", true, false, false);
    public IReadOnlyList<MicrophoneDeviceInfo> GetCaptureDevices() => [];
    public IReadOnlyList<ModelDescriptor> RequiredModels => [];
    public bool AreAllModelsReady => false;
    public ModelTransferProgress? CurrentProgress => null;
    public void Dispose() { }
    public void PauseMonitoring() { }
    public void SuppressFeedbackAudio(TimeSpan duration) { }
    public void SelectCaptureDevice(string? id) => throw new NotSupportedException();
    public void ResumeMonitoring() => throw new NotSupportedException();
    public void Start() => throw new NotSupportedException();
    public Task<AudioCaptureResult> StopAsync(CancellationToken token) => throw new NotSupportedException();
    public Task<string?> CancelAsync() => Task.FromResult<string?>(null);
    public Task WarmUpAsync(IProgress<ModelProgress>? progress, CancellationToken token) => throw new NotSupportedException();
    public Task<TranscriptionResult> TranscribeAsync(string path, IProgress<ModelProgress>? progress, CancellationToken token) => throw new NotSupportedException();
    public Task<string> EnsureModelAsync(ModelDescriptor model, IProgress<ModelTransferProgress>? progress, CancellationToken token) => throw new NotSupportedException();
    public Task DownloadRequiredModelsAsync(CancellationToken token) => throw new NotSupportedException();
}
