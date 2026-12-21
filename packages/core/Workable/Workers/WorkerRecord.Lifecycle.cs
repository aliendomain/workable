using System.Text.Json;

namespace Workable;

internal sealed partial class WorkerRecord
{
    private IWorkLifecycleStore? lifecycleStore;
    private WorkQueueDurabilityLease? lifecycleLease;
    private WorkRecovery recovery = new();
    private CancellationToken systemLifetime;
    private static readonly System.Diagnostics.Metrics.Meter LifecycleMeter = new("Workable.Workers");
    private static readonly System.Diagnostics.Metrics.Counter<long> Changes = LifecycleMeter.CreateCounter<long>("workable.worker.lifecycle.changes");

    internal SemaphoreSlim LifecycleLock { get; } = new(1, 1);
    internal bool HasLifecycle => this.lifecycleStore is not null;
    private TaskCompletionSource? deadlineChanged;

    internal Task WatchDeadline(WorkRecovery expected)
    {
        lock (this.sync)
        {
            if (this.Recovery != expected)
            {
                return Task.CompletedTask;
            }

            this.deadlineChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return this.deadlineChanged.Task;
        }
    }

    internal bool HasRecoveredDelay { get; private set; }
    internal WorkRecovery Recovery => Volatile.Read(ref this.recovery);

    internal async Task Recover(IWorkLifecycleStore? store, WorkQueueDurabilityLease lease, CancellationToken token,
        WorkRecovery? claimed = null, CancellationToken systemLifetime = default)
    {
        var policy = this.Configuration.Lifecycle;
        if (store is null)
        {
            if (policy.IsEnabled)
            {
                throw new InvalidOperationException("This worker requires lifecycle persistence.");
            }

            return;
        }

        this.systemLifetime = systemLifetime;
        this.lifecycleStore = store;
        this.lifecycleLease = lease;
        var saved = claimed ?? await store.Load(lease, token);
        if (saved is { Generation: 0 })
        {
            saved = null;
        }

        if (policy != this.Work.Definition.Configuration.Lifecycle || saved is not null && saved.Version != policy.Version)
        {
            throw new InvalidOperationException("The stored worker lifecycle policy does not match the registered definition.");
        }

        this.recovery = saved ?? new WorkRecovery(Version: policy.Version);
        if (saved is null && policy.RequireApproval)
        {
            var request = new WorkSuspension(Guid.NewGuid(), this.RequestContext.Description ?? this.Work.Definition.Name,
                true, this.CreatedAt, this.CreatedAt + policy.ApprovalLifetime);
            await this.Commit(this.recovery with { State = WorkerState.Suspended, Suspension = request }, null, "requested", token, token);
        }

        // A replacement owner has no executor to unwind. Finish the previous owner's pause.
        if (saved?.State == WorkerState.Pausing)
        {
            await this.Commit(saved with { State = WorkerState.Paused }, null, "paused", token, token);
        }

        var current = this.recovery;
        if (current.Configuration is { } changes && !this.Reconfigure(changes, this.Revision).IsAccepted)
        {
            throw new InvalidOperationException("The saved worker settings are incompatible with the registered definition.");
        }

        // A live wait may have saved the disabled configuration just before shutdown.
        if (current.State == WorkerState.Waiting && current.Configuration?.Recurrence is { IsEnabled: false })
        {
            await this.Commit(current with { State = WorkerState.Completed, DueAt = null, Sequence = current.Sequence + 1 },
                null, "completed", token, token);
            current = this.Recovery;
        }

        this.Revision = current.Revision;
        this.StateSequence = current.Sequence;
        this.iterationSequence = current.Iteration;
        if (current.State is WorkerState.Paused or WorkerState.Suspended or WorkerState.Waiting or WorkerState.Retrying or WorkerState.Canceled or WorkerState.Completed)
        {
            this.State = current.State.Value;
            this.HasRecoveredDelay = this.State is WorkerState.Waiting or WorkerState.Retrying;
            if (this.HasRecoveredDelay || this.State == WorkerState.Completed)
            {
                this.lastIterationSequence = current.Iteration;
            }

            this.nextRunAt = current.DueAt;
            this.retryAttempt = current.Retry == 0 ? null : current.Retry;
        }
    }

    internal async Task FinishPause()
    {
        await this.LifecycleLock.WaitAsync(CancellationToken.None);
        try
        {
            // A later start or cancellation can already have superseded this pause.
            if (this.State == WorkerState.Paused && this.Recovery.State == WorkerState.Pausing)
            {
                await this.Commit(this.Recovery with { State = WorkerState.Paused, Sequence = this.StateSequence },
                    null, "paused", CancellationToken.None, this.systemLifetime);
            }
        }
        finally
        {
            this.LifecycleLock.Release();
        }
    }

    internal Task SaveConfiguration(bool stopRecurrence)
    {
        var config = this.Configuration;
        var settings = new WorkerReconfiguration(this.Options.ProfilingEnabled, config.Start, config.Coordination,
            config.Recurrence, config.TransientRetry, config.FailedWorker, config.Logging, config.Retention)
        {
            ProfilingCaptureMode = this.Options.ProfilingCaptureMode,
        };
        return this.Commit(this.Recovery with
        {
            Configuration = settings, Revision = this.Revision,
            Sequence = stopRecurrence ? this.StateSequence + 1 : this.StateSequence,
            State = stopRecurrence ? WorkerState.Completed : this.Recovery.State,
            DueAt = stopRecurrence ? null : this.Recovery.DueAt,
        }, null, "reconfigured", CancellationToken.None, this.systemLifetime);
    }

    internal Task<bool> ReserveExecution(CancellationToken token)
        => this.Configuration.Coordination.IsConcurrencyEnabled
            ? this.lifecycleStore!.TryReserveExecution(this.lifecycleLease!, token)
            : Task.FromResult(true);

    internal bool OwnsLifecycleLease(WorkQueueDurabilityLeaseLostException error)
        => this.lifecycleLease is { } lease && error.Leases.Any(l => l.WorkerId == this.Id && l.LeaseId == lease.LeaseId);

    internal async Task Commit(WorkRecovery next, WorkApprovalRecord? audit, string operation, CancellationToken token,
        CancellationToken? retryUntil = null)
    {
        next = next with { Generation = checked(this.Recovery.Generation + 1), WriteId = Guid.NewGuid() };
        await this.SaveTransition(next, audit, token, retryUntil);
        Volatile.Write(ref this.recovery, next);
        Changes.Add(1, new KeyValuePair<string, object?>("operation", operation));
    }

    // The lifecycle lock protects the entire transition, including its already projected audit record.
    private async Task SaveTransition(WorkRecovery next, WorkApprovalRecord? audit,
        CancellationToken token, CancellationToken? retryUntil)
    {
        var store = this.lifecycleStore!;
        var lease = this.lifecycleLease!;
        var lifetime = retryUntil ?? this.systemLifetime;
        var delayMs = 100;
        while (true)
        {
            try
            {
                await store.Save(lease, next, audit, token);
                return;
            }
            catch (Exception error) when (CanReconcile(error))
            {
                // A timeout can occur on either side of COMMIT. Retry reads until the result is known.
                WorkRecovery? saved;
                while (true)
                {
                    Changes.Add(1, new KeyValuePair<string, object?>("operation", "retrying_save"));
                    await Task.Delay(delayMs, lifetime);
                    delayMs = Math.Min(delayMs * 2, 5000);
                    try
                    {
                        saved = await store.Load(lease, lifetime);
                        break;
                    }
                    catch (Exception readError) when (CanReconcile(readError))
                    {
                        lifetime.ThrowIfCancellationRequested();
                    }
                }

                if (saved?.Generation == next.Generation && saved.WriteId == next.WriteId)
                {
                    return;
                }

                if ((saved?.Generation ?? 0) != next.Generation - 1)
                {
                    throw new WorkQueueDurabilityLeaseLostException(lease);
                }

                // A caller must resubmit an uncommitted review for fresh identity, revision and deadline checks.
                if (!retryUntil.HasValue)
                {
                    throw;
                }

                lifetime.ThrowIfCancellationRequested();
                token.ThrowIfCancellationRequested();
                if (!token.CanBeCanceled)
                {
                    token = lifetime;
                }
            }
        }

        static bool CanReconcile(Exception exception)
            => exception is not WorkQueueDurabilityLeaseLostException && WorkerLifecycleExceptions.IsNonCritical(exception);
    }

    internal async Task PersistProgress(WorkerState state, int retry, int failures, CancellationToken token, DateTimeOffset? due = null)
    {
        if (!this.HasLifecycle)
        {
            return;
        }

        await this.LifecycleLock.WaitAsync(token);
        try
        {
            WorkRecovery next;
            lock (this.sync)
            {
                if (this.State != WorkerState.Running)
                {
                    return;
                }

                next = this.Recovery with
                {
                    Revision = this.Revision, Sequence = this.StateSequence, State = state,
                    Retry = retry, Failures = failures, Iteration = this.iterationSequence, DueAt = due,
                };
            }

            // Once a boundary starts committing, finish it even if shutdown cancels the attempt.
            await this.Commit(next, null, state.ToString(), CancellationToken.None, token);
        }
        finally
        {
            this.LifecycleLock.Release();
        }
    }

    internal async Task Suspend(WorkSuspension request, string? payload, CancellationToken token)
    {
        await this.LifecycleLock.WaitAsync(token);
        try
        {
            token.ThrowIfCancellationRequested();
            if (this.State != WorkerState.Running)
            {
                throw new OperationCanceledException(token);
            }

            var next = this.Recovery with
            {
                Revision = this.Revision + 1, Sequence = this.StateSequence + 1,
                State = WorkerState.Suspended, Suspension = request, Resolution = null,
                Checkpoint = payload ?? this.Recovery.Checkpoint,
                CheckpointAt = payload is null ? this.Recovery.CheckpointAt : DateTimeOffset.UtcNow,
                Iteration = this.iterationSequence, Retry = 0, DueAt = null,
            };
            await this.Commit(next, null, "suspended", token, token);
            // Completion publishes the suspended state together with the finished iteration.
        }
        finally
        {
            this.LifecycleLock.Release();
        }
    }

    internal async Task<WorkActionOutcome> Decide(WorkerActionRequest request, long revision, WorkRequestContext actor,
        WorkApprovalHistoryOptions history, CancellationToken token, bool expire = false)
    {
        var action = request.Action;
        var pending = this.Recovery.Suspension;
        var policy = this.Configuration.Lifecycle;
        var now = DateTimeOffset.UtcNow;
        if (this.CheckRevision(action, revision) is { } conflict)
        {
            return conflict;
        }

        var cancel = action == WorkAction.Cancel;
        if (this.State != WorkerState.Suspended || pending is null ||
            !cancel && (pending.IsApproval != (action is WorkAction.Approve or WorkAction.Reject) ||
            string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Length > 4096 || pending.ExpiresAt <= now))
        {
            return WorkActionOutcome.Invalid(action, this.ToSnapshot(),
                [WorkMessage.Error("workable.suspension.invalid", "Expected a matching, unexpired request and a response of 1 to 4096 characters.")]);
        }

        if (!cancel && (!actor.IsAuthenticated || string.IsNullOrWhiteSpace(actor.Actor.Id) ||
            pending.IsApproval && !policy.AllowSelfApproval &&
            (string.IsNullOrWhiteSpace(this.RequestContext.Actor.Id) ||
            string.Equals(actor.Actor.Id, this.RequestContext.Actor.Id, StringComparison.OrdinalIgnoreCase))))
        {
            return WorkActionOutcome.Unauthorized(action, this.Id);
        }

        var resume = action is WorkAction.Approve or WorkAction.Resolve;
        var state = resume ? WorkerState.Queued : WorkerState.Canceled;
        var next = this.Recovery with
        {
            Revision = revision + 1, Sequence = this.StateSequence + 1, Suspension = null, State = state,
            Resolution = resume ? new WorkResolution(pending.Id, request.Reason!, actor.Actor, now) : null,
        };
        var decision = expire ? "Expired" : cancel ? "Withdrawn" : action.ToString();
        var audit = pending.IsApproval
            ? this.CreateApprovalRecord(history, pending, decision, actor.Actor, request.Reason, now)
            : null;
        await this.Commit(next, audit, decision, token, expire ? token : null);
        lock (this.sync)
        {
            this.ApplyAcceptedTransitionLocked(WorkerStateTransition.Accepted(action, WorkerState.Suspended, state));
            if (resume)
            {
                this.completion = CreateCompletionSource();
                this.started = CreateSnapshotSource();
            }

            return WorkActionOutcome.Accepted(action, this.ToSnapshotLocked());
        }
    }

    private WorkApprovalRecord CreateApprovalRecord(WorkApprovalHistoryOptions history, WorkSuspension pending,
        string decision, WorkActor reviewer, string? reason, DateTimeOffset now)
    {
        var requester = this.RequestContext.Actor;
        WorkApprovalDetails? payload = new(this.SubjectId, this.RequestContext.Description, pending.Details,
            reason, JsonSerializer.Serialize(this.Input));
        var failed = false;
        if (history.Project is { } project)
        {
            // Preserve trusted IDs, but omit mutable display names and email addresses from projected records.
            requester = new WorkActor(requester.Id);
            reviewer = new WorkActor(reviewer.Id);
            try
            {
                payload = project(payload);
            }
            catch (Exception error) when (WorkerLifecycleExceptions.IsNonCritical(error))
            {
                // Exceptions can contain private data. Preserve the decision without the payload or error text.
                payload = null;
                failed = true;
            }
        }

        return new WorkApprovalRecord(this.Id, this.Work.Definition.Name, payload?.Subject, requester,
            payload?.Justification, this.Configuration.Lifecycle, pending with { Details = payload?.Details ?? "[omitted]" },
            decision, reviewer, payload?.Reason, now, payload?.InputJson)
        {
            RetainUntil = now + history.Retention.Duration,
            ProjectionFailed = failed,
        };
    }
}
