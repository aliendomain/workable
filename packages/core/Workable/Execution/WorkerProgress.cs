using System.Text.Json;

namespace Workable;

internal sealed class SuspensionSignal(WorkSuspension request, string? payload) : Exception
{
    public WorkSuspension Request => request;
    public string? Payload => payload;
}

internal sealed class WorkerProgress(WorkerRecord worker, CancellationToken execution) : IWorkCheckpoints
{
    private volatile bool closed;

    public WorkResolution? Resolution => worker.Recovery.Resolution;

    public void Close() => this.closed = true;

    public Task<T?> Load<T>(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        this.CheckAccess();
        return Task.FromResult(worker.Recovery.Checkpoint is { } json ? JsonSerializer.Deserialize<T>(json) : default);
    }

    public Task Save<T>(T value, CancellationToken cancellationToken) => this.Replace(Serialize(value), cancellationToken);

    public Task Clear(CancellationToken cancellationToken) => this.Replace(null, cancellationToken);

    public void Suspend(string details, object? checkpoint, bool approval, DateTimeOffset? expiresAt)
    {
        this.CheckAccess(checkpoint is not null);
        var policy = worker.Configuration.Lifecycle;
        var now = worker.DeadlineClock.GetUtcNow();
        if (!policy.Suspensions || string.IsNullOrWhiteSpace(details) || details.Length > 4096 || expiresAt <= now)
        {
            throw new InvalidOperationException("Enable suspensions and specify 1 to 4096 characters with a future expiry.");
        }

        if (approval && policy.ApprovalLifetime is { } limit && (expiresAt is null || expiresAt > now + limit))
        {
            expiresAt = now + limit;
        }

        throw new SuspensionSignal(new WorkSuspension(Guid.NewGuid(), details, approval, now, expiresAt),
            checkpoint is null ? null : Serialize(checkpoint));
    }

    private static string Serialize<T>(T value)
    {
        var json = JsonSerializer.Serialize(value);
        return json.Length <= 524288 ? json : throw new InvalidOperationException("Checkpoint exceeds 524288 characters.");
    }

    private async Task Replace(string? json, CancellationToken token)
    {
        await worker.LifecycleLock.WaitAsync(token);
        try
        {
            this.CheckAccess();
            var next = worker.Recovery with { Checkpoint = json, CheckpointAt = json is null ? null : DateTimeOffset.UtcNow };
            await worker.Commit(next, null, "checkpoint", token, execution);
        }
        finally
        {
            worker.LifecycleLock.Release();
        }
    }

    private void CheckAccess(bool needsCheckpoint = true)
    {
        execution.ThrowIfCancellationRequested();
        if (this.closed || worker.State != WorkerState.Running || needsCheckpoint && !worker.Configuration.Lifecycle.Checkpoints)
        {
            throw new InvalidOperationException("This execution cannot access worker progress.");
        }
    }
}
