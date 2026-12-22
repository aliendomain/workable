namespace Workable;

// One group per claimed batch. Only invocations waiting at the same time share
// a read. A delayed start, restart or retry always joins a new observation.
internal sealed class WorkflowExecutionChecks(
    IWorkflowClaimStore store, string systemName, CancellationToken lifetime)
{
    private readonly Lock sync = new();
    private List<Pending>? pending;

    public Task<WorkflowClaimObservation?> Read(WorkflowChildClaim claim, CancellationToken token)
    {
        var item = new Pending(claim);
        lock (this.sync)
        {
            if (this.pending is null)
            {
                this.pending = [item];
                _ = this.Flush();
            }
            else this.pending.Add(item);
        }
        return item.Completion.Task.WaitAsync(token);
    }

    private async Task Flush()
    {
        await Task.Delay(1).ConfigureAwait(false);
        List<Pending> group;
        lock (this.sync)
        {
            group = this.pending!;
            this.pending = null;
        }

        try
        {
            var runs = await store.ReadWorkflowClaims(systemName, group.Select(p => p.Claim).ToArray(), lifetime);
            foreach (var item in group)
                item.Completion.TrySetResult(runs.GetValueOrDefault(item.Claim.Lease.WorkerId));
        }
        catch (Exception error)
        {
            foreach (var item in group) item.Completion.TrySetException(error);
        }
    }

    private sealed record Pending(WorkflowChildClaim Claim)
    {
        public TaskCompletionSource<WorkflowClaimObservation?> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
