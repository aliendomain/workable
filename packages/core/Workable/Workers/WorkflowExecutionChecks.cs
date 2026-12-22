namespace Workable;

// One group per claimed batch. Only invocations waiting at the same time share
// a read. A delayed start, restart or retry always joins a new observation.
internal sealed class WorkflowExecutionChecks(
    IWorkflowClaimStore store, string systemName, CancellationToken lifetime)
{
    private readonly Lock sync = new();
    private Batch? pending;

    private sealed class Batch
    {
        internal List<WorkflowChildClaim> Claims { get; } = [];
        internal Task<IReadOnlyDictionary<WorkerId, WorkflowClaimObservation>>? Observation { get; set; }
    }

    public async Task<WorkflowClaimObservation?> Read(WorkflowChildClaim claim, CancellationToken token)
    {
        Task<IReadOnlyDictionary<WorkerId, WorkflowClaimObservation>> read;
        lock (this.sync)
        {
            var batch = this.pending ??= new Batch();
            batch.Claims.Add(claim);
            read = batch.Observation ??= this.Flush(batch);
        }

        // Each caller can stop waiting independently. The shared read uses the
        // system lifetime and propagates provider failures to every waiter.
        var runs = await read.WaitAsync(token).ConfigureAwait(false);
        return runs.GetValueOrDefault(claim.Lease.WorkerId);
    }

    private async Task<IReadOnlyDictionary<WorkerId, WorkflowClaimObservation>> Flush(Batch batch)
    {
        await Task.Delay(1).ConfigureAwait(false);
        lock (this.sync)
        {
            this.pending = null;
        }

        return await store.ReadWorkflowClaims(systemName, batch.Claims, lifetime).ConfigureAwait(false);
    }
}
