using Egoist.Voice.Services;

namespace Egoist.Voice.Tests;

public sealed class GigaAmV4LifetimeTests
{
    [Fact]
    public async Task Disposing_during_model_resolution_stops_before_the_next_model()
    {
        using var models = new DelayedModelManager();
        using var engine = new GigaAmV4TranscriptionService(models);

        var warmup = engine.WarmUpAsync(null, CancellationToken.None);
        var queued = engine.WarmUpAsync(null, CancellationToken.None);
        engine.Dispose();
        models.FirstPath.SetResult("unused");

        await Assert.ThrowsAsync<ObjectDisposedException>(() => warmup);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => queued);
        Assert.Equal(1, models.Requests);
    }

    [Fact]
    public async Task Cancelled_waiter_does_not_interrupt_another_warmup()
    {
        using var models = new DelayedModelManager();
        using var engine = new GigaAmV4TranscriptionService(models);
        using var cancellation = new CancellationTokenSource();

        var warmup = engine.WarmUpAsync(null, CancellationToken.None);
        var queued = engine.WarmUpAsync(null, cancellation.Token);
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        Assert.False(warmup.IsCompleted);
        models.FirstPath.SetException(new FileNotFoundException());
        await Assert.ThrowsAsync<FileNotFoundException>(() => warmup);
        Assert.Equal(1, models.Requests);
    }

    private sealed class DelayedModelManager : IModelManager
    {
        public TaskCompletionSource<string> FirstPath { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Requests { get; private set; }
        public event EventHandler<ModelTransferProgress>? ProgressChanged { add { } remove { } }
        public IReadOnlyList<ModelDescriptor> RequiredModels => [];
        public bool AreAllModelsReady => false;
        public ModelTransferProgress? CurrentProgress => null;

        public Task<string> EnsureModelAsync(ModelDescriptor descriptor,
            IProgress<ModelTransferProgress>? progress, CancellationToken cancellationToken)
        {
            Requests++;
            return FirstPath.Task;
        }

        public Task DownloadRequiredModelsAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
