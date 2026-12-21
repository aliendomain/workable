namespace Workable;

/// <summary>Coalesces notifications for the single durable queue reader.</summary>
internal sealed class DurableReaderSignal
{
    private const int MaximumTrackedWorkers = 1024;
    private readonly Lock sync = new();
    private readonly SemaphoreSlim wake = new(0, 1);
    private readonly HashSet<WorkerId> workers = [];
    private bool needsProbe;
    private long count;

    public long Count => Volatile.Read(ref this.count);

    public void Notify(WorkerId? workerId)
    {
        lock (this.sync)
        {
            if (this.needsProbe)
            {
                return;
            }

            if (this.workers.Count == 0)
            {
                Interlocked.Increment(ref this.count);
                this.wake.Release();
            }

            // An explicit notification or overflow cannot be attributed to this batch.
            if (workerId is { } id && this.workers.Count < MaximumTrackedWorkers)
            {
                this.workers.Add(id);
            }
            else
            {
                this.needsProbe = true;
            }
        }
    }

    public Task<bool> WaitAsync(TimeSpan timeout, CancellationToken cancellationToken)
        => this.wake.WaitAsync(timeout, cancellationToken);

    public void BeginClaim()
    {
        lock (this.sync)
        {
            // A drain may already be running without an intervening wait.
            this.wake.Wait(0);
            this.needsProbe = false;
            this.workers.Clear();
        }
    }

    public void Acknowledge(IReadOnlyList<WorkQueueDurabilityEntry> accepted)
    {
        lock (this.sync)
        {
            if (this.needsProbe || this.workers.Count == 0)
            {
                return;
            }

            // Only suppress a racing wake if every notified ID was actually accepted.
            foreach (var entry in accepted)
            {
                this.workers.Remove(entry.Lease.WorkerId);
            }

            if (this.workers.Count == 0)
            {
                this.wake.Wait(0);
            }
        }
    }
}
