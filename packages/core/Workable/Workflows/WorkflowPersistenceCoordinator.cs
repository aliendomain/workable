using System.Collections.Concurrent;

namespace Workable;

internal sealed class WorkflowPersistenceCoordinator(
    IWorkPersistenceStore? store,
    string? workSystemName)
{
    private readonly IWorkPersistenceStore? store = store;
    private readonly string? workSystemName = workSystemName;
    private readonly Lock runGatesSync = new();
    private readonly Dictionary<WorkflowRunId, RunGate> runGates = [];
    private readonly Dictionary<WorkflowRunId, PendingObservation> pendingObservations = [];
    private readonly ConcurrentDictionary<WorkflowRunId, CoalescedUpsertState> coalescedUpserts = new();

    // Remember the graph this owner actually committed. A newer revision alone
    // cannot distinguish new receipts from a competing dispatch or control action.
    // A null entry fences retired writers without keeping the graph or its payloads alive.
    // Absence, by contrast, authorizes a new run at revision zero.
    private readonly ConcurrentDictionary<WorkflowRunId, WorkflowRunPersistenceRecord?> checkpoints = new();

    private WorkflowRunPersistenceRecord? Checkpoint(WorkflowRunId id)
        => this.checkpoints.TryGetValue(id, out var saved)
            ? saved ?? throw new WorkflowPersistenceConflictException(id)
            : null;

    private long Revision(WorkflowRunId id) => this.Checkpoint(id)?.RunRevision ?? 0;

    public event Action<WorkflowRunId, WorkflowPersistenceConflictException>? Conflict;

    public event Action<WorkflowRunPersistenceRecord>? ReceiptsCommitted;

    public event Action<WorkflowRunId, WorkflowChildReceipt>? SiblingCommitted;

    public void RestoreRevision(WorkflowRunPersistenceRecord record)
        => this.checkpoints[record.RunId] = record;

    public void ClearRuns()
    {
        this.checkpoints.Clear();
        this.coalescedUpserts.Clear();
    }

    public bool IsAvailable => this.store is not null;

    public bool SupportsTransactionalReceipts => this.store is ITransactionalWorkflowReceiptStore;

    public Task Initialize(
        IReadOnlyList<WorkflowDefinition> definitions,
        CancellationToken cancellationToken)
    {
        if (definitions.Count == 0 || string.IsNullOrWhiteSpace(this.workSystemName))
        {
            return Task.CompletedTask;
        }

        var durableDefinitions = definitions
            .Where(definition => definition.Coordination.IsDurable)
            .ToArray();
        if (durableDefinitions.Length == 0)
        {
            return Task.CompletedTask;
        }

        if (this.store is null)
        {
            return Task.CompletedTask;
        }

        return this.store.InitializeWorkflows(
            new WorkflowPersistenceInitializationContext(
                this.workSystemName,
                durableDefinitions),
            cancellationToken);
    }

    public IAsyncEnumerable<WorkflowRunPersistenceRecord> ListRuns(CancellationToken cancellationToken)
        => this.store is not null && !string.IsNullOrWhiteSpace(this.workSystemName)
            ? this.store.ListWorkflowRuns(
                new WorkflowPersistenceReadRequest(this.workSystemName),
                cancellationToken)
            : Empty();

    public Task UpsertRun(WorkflowRunPersistenceRecord run, CancellationToken cancellationToken)
        => this.RunExclusive(
            run.RunId,
            () => this.Write(run, null, cancellationToken),
            cancellationToken);

    public Task UpsertRun(
        WorkflowRunId runId,
        Func<WorkflowRunPersistenceRecord> createRun,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(createRun);
        return this.RunExclusive(
            runId,
            () => this.store is null
                ? Task.CompletedTask
                : this.Write(createRun(), null, cancellationToken),
            cancellationToken);
    }

    public Task UpsertRunAndApply(
        WorkflowRunId runId,
        Func<WorkflowRunPersistenceRecord> createRun,
        Action applyPersistedState,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(createRun);
        ArgumentNullException.ThrowIfNull(applyPersistedState);
        return this.RunExclusive(
            runId,
            async () =>
            {
                if (this.store is not null)
                {
                    await this.Write(createRun(), null, cancellationToken);
                }

                applyPersistedState();
            },
            cancellationToken);
    }

    public Task UpsertRunCoalesced(
        WorkflowRunId runId,
        Func<WorkflowRunPersistenceRecord> createRun,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(createRun);
        if (this.store is null)
        {
            return Task.CompletedTask;
        }

        var state = this.coalescedUpserts.GetOrAdd(
            runId,
            _ => new CoalescedUpsertState(this, runId));
        return state.Enqueue(createRun, cancellationToken);
    }

    public Task UpsertRun(
        WorkflowRunPersistenceRecord run,
        IWorkflowPersistenceTransaction? transaction,
        CancellationToken cancellationToken)
        => this.UpsertRunCore(run, transaction, cancellationToken);

    public Task UpsertRun(
        WorkflowRunId runId,
        Func<WorkflowRunPersistenceRecord> createRun,
        IWorkflowPersistenceTransaction? transaction,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(createRun);
        return transaction is null
            ? this.UpsertRun(runId, createRun, cancellationToken)
            : this.Write(createRun(), transaction, cancellationToken);
    }

    public async Task DeleteRun(WorkflowRunId runId, CancellationToken cancellationToken)
    {
        this.coalescedUpserts.TryGetValue(runId, out var coalescedUpsert);
        if (coalescedUpsert is not null)
        {
            await coalescedUpsert.StopAndDrain();
        }

        await this.RunExclusive(
            runId,
            () => this.store?.DeleteWorkflowRun(this.DeleteRequest(runId), cancellationToken)
                ?? Task.CompletedTask,
            cancellationToken);
        this.checkpoints.TryRemove(runId, out _);
        if (coalescedUpsert is not null)
        {
            this.coalescedUpserts.TryRemove(
                new KeyValuePair<WorkflowRunId, CoalescedUpsertState>(runId, coalescedUpsert));
        }
    }

    public Task DeleteRun(
        WorkflowRunId runId,
        IWorkflowPersistenceTransaction? transaction,
        CancellationToken cancellationToken)
        => this.DeleteRunCore(runId, transaction, cancellationToken);

    public Task<bool> DurableWorkerExists(WorkerId workerId, CancellationToken cancellationToken)
        => this.store?.DurableWorkerExists(workerId, cancellationToken)
        ?? Task.FromResult(false);

    public Task<IReadOnlySet<WorkerId>> DurableWorkersExist(
        IReadOnlyCollection<WorkerId> workerIds,
        CancellationToken cancellationToken)
        => this.store is null
            ? Task.FromResult<IReadOnlySet<WorkerId>>(new HashSet<WorkerId>())
            : this.store.DurableWorkersExist(workerIds, cancellationToken);

    public Task ExecuteTransaction(
        WorkflowRunId runId,
        Func<IWorkflowPersistenceTransaction?, WorkerOptions, CancellationToken, Task> action,
        CancellationToken cancellationToken)
        => this.store is null
            ? this.ExecuteInTransaction(action, cancellationToken)
            : this.RunExclusive(
                runId,
                async () =>
                {
                    var prior = this.Checkpoint(runId);
                    try
                    {
                        await this.ExecuteInTransaction(action, cancellationToken);
                    }
                    catch
                    {
                        // Transactional writes are provisional until Commit succeeds.
                        if (prior is null)
                        {
                            this.checkpoints.TryRemove(runId, out _);
                        }
                        else
                        {
                            this.checkpoints[runId] = prior;
                        }
                        throw;
                    }
                },
                cancellationToken);

    private async Task RunExclusive(
        WorkflowRunId runId,
        Func<Task> action,
        CancellationToken cancellationToken)
    {
        RunGate gate;
        lock (this.runGatesSync)
        {
            if (!this.runGates.TryGetValue(runId, out gate!))
            {
                gate = new RunGate();
                this.runGates[runId] = gate;
            }

            gate.References++;
        }

        try
        {
            await gate.Sync.WaitAsync(cancellationToken);
            try
            {
                await action();
            }
            catch (WorkflowPersistenceConflictException conflict)
            {
                this.RetireRun(runId, conflict);
                throw;
            }
            finally
            {
                gate.Sync.Release();
            }
        }
        finally
        {
            lock (this.runGatesSync)
            {
                gate.References--;
                if (gate.References == 0)
                {
                    this.runGates.Remove(runId);
                }
            }
        }
    }

    private void RetireRun(WorkflowRunId id, WorkflowPersistenceConflictException conflict)
    {
        this.checkpoints[id] = null;
        this.coalescedUpserts.TryRemove(id, out _);
        this.Conflict?.Invoke(id, conflict);
    }

    private sealed class RunGate
    {
        public SemaphoreSlim Sync { get; } = new(1, 1);

        public int References { get; set; }
    }

    private sealed class CoalescedUpsertState(
        WorkflowPersistenceCoordinator owner,
        WorkflowRunId runId)
    {
        private static readonly TimeSpan CoalescingInterval = TimeSpan.FromMilliseconds(5);
        private readonly Lock sync = new();
        private readonly List<TaskCompletionSource> waiters = [];
        private readonly TaskCompletionSource drained =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Func<WorkflowRunPersistenceRecord>? createRun;
        private bool isRunning;
        private bool isStopped;

        public Task Enqueue(
            Func<WorkflowRunPersistenceRecord> createRun,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (this.sync)
            {
                if (this.isStopped)
                {
                    return Task.CompletedTask;
                }

                this.createRun = createRun;
                this.waiters.Add(waiter);
                if (!this.isRunning)
                {
                    this.isRunning = true;
                    _ = this.Run();
                }
            }

            return waiter.Task.WaitAsync(cancellationToken);
        }

        public Task StopAndDrain()
        {
            lock (this.sync)
            {
                this.isStopped = true;
                if (!this.isRunning)
                {
                    this.drained.TrySetResult();
                }

                return this.drained.Task;
            }
        }

        private async Task Run()
        {
            while (true)
            {
                await Task.Delay(CoalescingInterval);

                Func<WorkflowRunPersistenceRecord> createRun;
                TaskCompletionSource[] waiters;
                lock (this.sync)
                {
                    createRun = this.createRun!;
                    waiters = [.. this.waiters];
                    this.waiters.Clear();
                }

                try
                {
                    await owner.RunExclusive(
                        runId,
                        () => owner.WriteReceiptCheckpoint(createRun()),
                        CancellationToken.None);
                    foreach (var waiter in waiters)
                    {
                        waiter.TrySetResult();
                    }
                }
                catch (Exception exception) when (IsNonCriticalPersistenceFailure(exception))
                {
                    SetWaiterException(waiters, exception);
                }
                catch (Exception exception)
                    when (!IsNonCriticalPersistenceFailure(exception))
                {
                    SetWaiterException(waiters, exception);

                    TaskCompletionSource[] pendingWaiters;
                    lock (this.sync)
                    {
                        pendingWaiters = [.. this.waiters];
                        this.waiters.Clear();
                        this.isRunning = false;
                        if (this.isStopped)
                        {
                            this.drained.TrySetException(exception);
                        }
                    }

                    SetWaiterException(pendingWaiters, exception);
                    throw;
                }

                lock (this.sync)
                {
                    if (this.waiters.Count == 0)
                    {
                        this.isRunning = false;
                        if (this.isStopped)
                        {
                            this.drained.TrySetResult();
                        }

                        return;
                    }
                }
            }
        }

        private static void SetWaiterException(
            IEnumerable<TaskCompletionSource> waiters,
            Exception exception)
        {
            foreach (var waiter in waiters)
            {
                waiter.TrySetException(exception);
            }
        }
    }

    private static bool IsNonCriticalPersistenceFailure(Exception exception)
        => exception is not (
            OutOfMemoryException or
            StackOverflowException or
            AccessViolationException or
            AppDomainUnloadedException or
            BadImageFormatException or
            CannotUnloadAppDomainException or
            ThreadAbortException or
            InvalidProgramException);

    private async Task UpsertRunCore(
        WorkflowRunPersistenceRecord run,
        IWorkflowPersistenceTransaction? transaction,
        CancellationToken cancellationToken)
    {
        if (transaction is null)
        {
            await this.UpsertRun(run, cancellationToken);
            return;
        }

        await this.Write(run, transaction, cancellationToken);
    }

    // A receipt writer can contribute to a newer graph without taking it over.
    private async Task WriteReceiptCheckpoint(WorkflowRunPersistenceRecord local)
    {
        var candidate = local;
        var expected = this.Revision(local.RunId);
        while (true)
        {
            try
            {
                await this.Write(candidate, null, CancellationToken.None, expected);
                break;
            }
            catch (Exception error) when (local.ReceiptLeases.Count > 0 &&
                error is WorkflowPersistenceConflictException or TimeoutException or WorkPersistenceStoreUnavailableException)
            {
                var saved = await this.ReadRun(local.RunId, CancellationToken.None);
                if (saved?.RunRevision is not long revision || revision <= expected ||
                    saved.DefinitionName != local.DefinitionName || saved.DefinitionFingerprint != local.DefinitionFingerprint ||
                    saved.CreatedAt != local.CreatedAt)
                {
                    throw;
                }

                var missing = MissingReceipts(candidate, saved);
                if (missing is null)
                {
                    throw;
                }

                if (!SameCheckpoint(local, saved))
                {
                    if (missing.Count != 0)
                    {
                        // A different branch resumed while these children were
                        // executing. Publish only their results, never our graph.
                        if (local.Status != WorkflowRunStatus.Blocked || local.PendingControlAction is not null ||
                            saved.Status != WorkflowRunStatus.Running ||
                            !await this.PublishRemoteReceipts(saved, missing, local.ReceiptLeases))
                        {
                            throw;
                        }
                    }

                    // The peer owns the newer graph.
                    // Allow owned queue cleanup without granting the stale host
                    // the revision of a graph it has never executed.
                    this.ReceiptsCommitted?.Invoke(local);
                    this.RetireRun(local.RunId, new WorkflowPersistenceConflictException(local.RunId));
                    return;
                }

                if (missing.Count == 0)
                {
                    // SQL committed the exact results but its acknowledgment was lost.
                    this.RestoreRevision(saved);
                    this.ReceiptsCommitted?.Invoke(local);
                    candidate = saved;
                    break;
                }

                // Each retry must incorporate at least one new sibling. Keep the
                // original leases so SQL can still reject a replaced executor.
                if (saved.ChildReceipts.Count + missing.Count <= candidate.ChildReceipts.Count)
                {
                    throw;
                }

                expected = revision;
                candidate = saved with
                {
                    ChildReceipts = [.. saved.ChildReceipts, .. missing],
                    ReceiptLeases = local.ReceiptLeases,
                };
            }
        }

        if (!ReferenceEquals(candidate, local))
        {
            var known = local.ChildReceipts.Select(r => r.WorkerId).ToHashSet();
            foreach (var receipt in candidate.ChildReceipts.Where(r => !known.Contains(r.WorkerId)))
            {
                this.SiblingCommitted?.Invoke(local.RunId, receipt);
            }
        }
    }

    // The business transaction has already fenced and removed the leased queue row.
    // Never advance this host's checkpoint until the executor has committed.
    internal async Task StageChildReceipt(WorkflowProvenance child, string fingerprint, WorkflowChildReceipt receipt,
        IWorkflowPersistenceTransaction transaction, CancellationToken cancellationToken)
    {
        var saved = await this.ReadRun(child.RunId, cancellationToken, transaction);
        if (saved?.RunRevision is null || saved.DefinitionName != child.DefinitionName ||
            saved.DefinitionFingerprint != fingerprint || !IsDispatched(saved, receipt) ||
            saved.ChildReceipts.Any(r => r.WorkerId == receipt.WorkerId))
        {
            throw new WorkflowPersistenceConflictException(child.RunId);
        }

        if (saved.Status is not (WorkflowRunStatus.Running or WorkflowRunStatus.Paused or WorkflowRunStatus.Blocked) ||
            saved.PendingControlAction == nameof(WorkflowAction.Cancel))
        {
            // Keep the conflict visible to the transaction owner. A running
            // parent's committed Cancel is authoritative even before the host
            // receives its acknowledgment and writes the final parent state.
            throw new WorkflowPersistenceConflictException(child.RunId)
            {
                CanceledChild = saved.Status is WorkflowRunStatus.Canceled or WorkflowRunStatus.Running
                    ? receipt.WorkerId : null,
            };
        }

        if (this.store is IWorkflowReceiptAppender appender)
        {
            await appender.AppendReceipt(saved, receipt, transaction, cancellationToken);
            return;
        }

        await ((ITransactionalWorkflowReceiptStore)this.store!).StageWorkflowChildReceipt(saved with
        {
            ChildReceipts = [.. saved.ChildReceipts, receipt],
        }, transaction, cancellationToken);
    }

    // Resolve the executor's outcome on a fresh connection, after its transaction
    // scope has ended. Never use the caller's canceled token for this decision.
    internal async Task<WorkExecutionResult?> ReadCommittedChild(WorkflowProvenance child, string fingerprint,
        WorkflowChildReceipt staged)
    {
        var saved = await this.ReadRun(child.RunId, CancellationToken.None);
        if (saved?.RunRevision is null || saved.DefinitionName != child.DefinitionName ||
            saved.DefinitionFingerprint != fingerprint || !IsDispatched(saved, staged))
        {
            throw new WorkflowPersistenceConflictException(child.RunId);
        }

        var committed = saved.ChildReceipts.SingleOrDefault(r => r.WorkerId == staged.WorkerId);
        if (committed is null) return null;
        if (committed.State != WorkerState.Completed || committed.StepName != staged.StepName ||
            committed.DefinitionName != staged.DefinitionName || committed.CompletedAt != staged.CompletedAt ||
            committed.Output != staged.Output)
        {
            throw new WorkflowPersistenceConflictException(child.RunId);
        }

        return new WorkExecutionResult(committed.Output, committed.Messages);
    }

    internal Task ObserveCommittedChild(WorkflowRunId id, WorkerId workerId)
    {
        PendingObservation pending;
        lock (this.runGatesSync)
        {
            if (!this.pendingObservations.TryGetValue(id, out pending!))
            {
                pending = new PendingObservation(new Lazy<Task>(() => this.ObserveCommittedChildren(id)));
                this.pendingObservations.Add(id, pending);
            }

            pending.Workers.Add(workerId);
        }

        return pending.Observation.Value;
    }

    private sealed class PendingObservation(Lazy<Task> observation)
    {
        internal Lazy<Task> Observation { get; } = observation;
        internal List<WorkerId> Workers { get; } = [];
    }

    // Only siblings already waiting for the same parent gate can share this read.
    // A later commit must observe a fresh graph, even while this read is in flight.
    private Task ObserveCommittedChildren(WorkflowRunId id)
        => this.RunExclusive(id, async () =>
        {
            PendingObservation pending;
            lock (this.runGatesSync)
            {
                this.pendingObservations.Remove(id, out pending!);
            }

            var saved = await this.ReadRun(id, CancellationToken.None);
            var prior = this.Checkpoint(id);
            if (prior is null || saved?.RunRevision is not long revision || revision < prior.RunRevision ||
                saved.CreatedAt != prior.CreatedAt || saved.DefinitionName != prior.DefinitionName ||
                saved.DefinitionFingerprint != prior.DefinitionFingerprint ||
                !SameCheckpoint(prior, saved, allowJoinProgress: false) ||
                MissingReceipts(prior, saved) is not { Count: 0 } ||
                !pending.Workers.All(workerId => saved.ChildReceipts.Any(r =>
                    r.WorkerId == workerId && r.State == WorkerState.Completed && IsDispatched(saved, r))))
            {
                this.RetireRun(id, new WorkflowPersistenceConflictException(id));
                return;
            }

            this.RestoreRevision(saved);
            var known = prior.ChildReceipts.Select(r => r.WorkerId).ToHashSet();
            foreach (var receipt in saved.ChildReceipts.Where(r => !known.Contains(r.WorkerId)))
            {
                this.SiblingCommitted?.Invoke(id, receipt);
            }
        }, CancellationToken.None);

    internal static bool IsDispatched(WorkflowRunPersistenceRecord saved, WorkflowChildReceipt receipt)
        => IsDispatched(saved, receipt.StepName, receipt.WorkerId);

    internal static bool IsDispatched(WorkflowRunPersistenceRecord saved, string stepName, WorkerId id)
        => saved.Steps.Any(s => s.Name == stepName &&
            s.Kind is WorkflowStepKind.DispatchWork or WorkflowStepKind.DispatchEach &&
            s.Status == WorkflowStepRunStatus.Completed && s.WorkerIds.Contains(id));

    // Remote siblings on this host share the same revision. Serialize the read
    // and publication per parent, keeping the lease and revision checks for peers.
    public Task PublishClaimedChild(WorkflowProvenance child, string fingerprint, WorkflowChildReceipt receipt,
        WorkQueueDurabilityLease lease)
        => this.RunExclusive(child.RunId, async () =>
        {
            var saved = await this.ReadRun(child.RunId, CancellationToken.None);
            if (saved is null || saved.DefinitionName != child.DefinitionName ||
                saved.DefinitionFingerprint != fingerprint || !IsDispatched(saved, receipt))
                throw new WorkQueueDurabilityLeaseLostException(lease);

            // Cancellation can settle unfinished work without a successful result.
            // A pending pause, however, must preserve the result for resume.
            if (receipt.State == WorkerState.Canceled && saved.RunRevision.HasValue &&
                (saved.Status == WorkflowRunStatus.Canceled || saved.PendingControlAction == nameof(WorkflowAction.Cancel)))
                return;

            if (!await this.PublishRemoteReceipts(saved, [receipt], [lease]))
                throw new WorkQueueDurabilityLeaseLostException(lease);
        }, CancellationToken.None);

    // A host may have claimed children dispatched after it started. Its
    // lease authorizes those results only, not advancement of the parent.
    public async Task<bool> PublishRemoteReceipts(
        WorkflowRunPersistenceRecord saved,
        IReadOnlyList<WorkflowChildReceipt> receipts,
        IReadOnlyList<WorkQueueDurabilityLease> leases)
    {
        while (saved.RunRevision is long revision)
        {
            if (!receipts.All(r => leases.Any(l => l.WorkerId == r.WorkerId) &&
                IsDispatched(saved, r)))
            {
                return false;
            }

            var missing = MissingReceipts(saved with { ChildReceipts = receipts, ReceiptLeases = leases }, saved);
            if (missing is null) return false;
            if (missing.Count == 0) return true;
            if (saved.Status is not (WorkflowRunStatus.Running or WorkflowRunStatus.Blocked or WorkflowRunStatus.Paused) ||
                saved.PendingControlAction is not (null or nameof(WorkflowAction.Pause))) return false;

            try
            {
                await this.store!.UpsertWorkflowRun(saved with
                {
                    ChildReceipts = [.. saved.ChildReceipts, .. missing],
                    ReceiptLeases = leases,
                }, CancellationToken.None);
                return true;
            }
            catch (Exception error) when (error is WorkflowPersistenceConflictException or
                TimeoutException or WorkPersistenceStoreUnavailableException)
            {
                var current = await this.ReadRun(saved.RunId, CancellationToken.None);
                if (current?.RunRevision is not long next || next <= revision ||
                    current.CreatedAt != saved.CreatedAt || current.DefinitionName != saved.DefinitionName ||
                    current.DefinitionFingerprint != saved.DefinitionFingerprint)
                {
                    throw;
                }
                saved = current;
            }
        }

        return false;
    }

    public async Task<WorkflowRunPersistenceRecord?> ReadRun(WorkflowRunId id, CancellationToken cancellationToken,
        IWorkflowPersistenceTransaction? transaction = null)
    {
        if (this.store is null || string.IsNullOrWhiteSpace(this.workSystemName))
        {
            return null;
        }

        var request = new WorkflowPersistenceReadRequest(this.workSystemName) { RunId = id, Transaction = transaction };
        await foreach (var saved in this.store.ListWorkflowRuns(request, cancellationToken))
        {
            // Providers predating the optional filter may return the entire scope.
            if (saved.RunId == id && saved.WorkSystemName == this.workSystemName)
            {
                return saved;
            }
        }

        return null;
    }

    private static bool SameCheckpoint(WorkflowRunPersistenceRecord local, WorkflowRunPersistenceRecord saved,
        bool allowJoinProgress = true)
        => local.Status is WorkflowRunStatus.Blocked or WorkflowRunStatus.Running or WorkflowRunStatus.Paused &&
            saved.Status == local.Status &&
            saved.PendingControlAction == local.PendingControlAction &&
            (local.PendingControlAction is null ||
                local.PendingControlAction == nameof(WorkflowAction.Pause) &&
                saved.PendingControlRequestContext == local.PendingControlRequestContext) &&
            saved.StartedAt == local.StartedAt &&
            saved.Steps.Count == local.Steps.Count && local.Steps.Zip(saved.Steps).All(pair =>
                pair.First.Name == pair.Second.Name && pair.First.Kind == pair.Second.Kind &&
                pair.First.Status == pair.Second.Status &&
                (allowJoinProgress ? SameWorkers(pair.First, pair.Second, saved) :
                    pair.First.StartedAt == pair.Second.StartedAt && pair.First.CompletedAt == pair.Second.CompletedAt &&
                    pair.First.WorkerIds.SequenceEqual(pair.Second.WorkerIds)));

    private static bool SameWorkers(WorkflowStepPersistenceRecord local, WorkflowStepPersistenceRecord current,
        WorkflowRunPersistenceRecord saved)
    {
        if (local.WorkerIds.SequenceEqual(current.WorkerIds))
        {
            return true;
        }

        // A running join periodically removes successful siblings. Dispatch
        // identities must still match exactly, including their output order.
        if (local.Kind != WorkflowStepKind.Join || local.Status != WorkflowStepRunStatus.Running)
        {
            return false;
        }

        var completed = saved.ChildReceipts.Where(r => r.State == WorkerState.Completed)
            .Select(r => r.WorkerId).ToHashSet();
        return local.WorkerIds.Where(id => !completed.Contains(id))
            .SequenceEqual(current.WorkerIds.Where(id => !completed.Contains(id)));
    }

    private static List<WorkflowChildReceipt>? MissingReceipts(
        WorkflowRunPersistenceRecord candidate, WorkflowRunPersistenceRecord saved)
    {
        var committed = saved.ChildReceipts.ToDictionary(r => r.WorkerId);
        var leased = candidate.ReceiptLeases.Select(l => l.WorkerId).ToHashSet();
        var missing = new List<WorkflowChildReceipt>();
        foreach (var receipt in candidate.ChildReceipts)
        {
            if (committed.TryGetValue(receipt.WorkerId, out var existing))
            {
                if (receipt.StepName != existing.StepName || receipt.DefinitionName != existing.DefinitionName ||
                    receipt.CompletedAt != existing.CompletedAt || receipt.State != existing.State || receipt.Output != existing.Output)
                {
                    return null;
                }
            }
            else if (leased.Contains(receipt.WorkerId))
            {
                missing.Add(receipt);
            }
            else
            {
                return null;
            }
        }

        return missing;
    }

    private async Task Write(
        WorkflowRunPersistenceRecord run,
        IWorkflowPersistenceTransaction? transaction,
        CancellationToken cancellationToken,
        long? expectedRevision = null)
    {
        if (this.store is null)
        {
            return;
        }

        var prior = this.Checkpoint(run.RunId);
        var expected = expectedRevision ?? prior?.RunRevision ?? 0;
        var original = run;
        while (true)
        {
            run = run with { RunRevision = expected };
            try
            {
                if (transaction is null)
                {
                    await this.store.UpsertWorkflowRun(run, cancellationToken);
                }
                else
                {
                    await this.store.UpsertWorkflowRun(run, transaction, cancellationToken);
                }
                break;
            }
            catch (WorkflowPersistenceConflictException) when (expectedRevision is null &&
                (prior?.Status == WorkflowRunStatus.Running &&
                    (run.Status is WorkflowRunStatus.Running or WorkflowRunStatus.Blocked or WorkflowRunStatus.Completed ||
                     run.Status == WorkflowRunStatus.Paused && prior.PendingControlAction == nameof(WorkflowAction.Pause)) ||
                 prior?.Status == WorkflowRunStatus.Blocked && run.Status == WorkflowRunStatus.Blocked ||
                 prior?.Status == WorkflowRunStatus.Paused &&
                    run.Status is WorkflowRunStatus.Running or WorkflowRunStatus.Paused or WorkflowRunStatus.Canceled))
            {
                // A peer can publish a result while a dispatch or control write waits.
                // Retry only the snapshot when the previous graph and control state
                // are unchanged. Never repeat an enqueue or an action side effect.
                var current = await this.ReadRun(run.RunId, cancellationToken, transaction);
                if (current?.RunRevision is not long revision || revision <= expected ||
                    current.CreatedAt != prior.CreatedAt || current.DefinitionFingerprint != prior.DefinitionFingerprint ||
                    current.DefinitionName != prior.DefinitionName || !SameCheckpoint(prior, current, allowJoinProgress: false) ||
                    MissingReceipts(prior, current) is not { Count: 0 } ||
                    current.ChildReceipts.Count <= prior.ChildReceipts.Count)
                {
                    throw;
                }

                var known = run.ChildReceipts.Select(r => r.WorkerId).ToHashSet();
                var additions = current.ChildReceipts.Where(r => !known.Contains(r.WorkerId)).ToArray();
                if (additions.Length != current.ChildReceipts.Count - prior.ChildReceipts.Count ||
                    additions.Any(r => !IsDispatched(current, r)))
                {
                    throw;
                }

                run = run with { ChildReceipts = [.. run.ChildReceipts, .. additions] };
                prior = current;
                expected = revision;
            }
        }

        this.checkpoints[run.RunId] = run with { RunRevision = expected + 1, ReceiptLeases = [] };
        foreach (var receipt in run.ChildReceipts.Skip(original.ChildReceipts.Count))
        {
            this.SiblingCommitted?.Invoke(run.RunId, receipt);
        }
        if (transaction is null && run.ReceiptLeases.Count > 0)
        {
            this.ReceiptsCommitted?.Invoke(run);
        }
    }

    private async Task DeleteRunCore(
        WorkflowRunId runId,
        IWorkflowPersistenceTransaction? transaction,
        CancellationToken cancellationToken)
    {
        if (transaction is null)
        {
            await this.DeleteRun(runId, cancellationToken);
            return;
        }

        await this.store!.DeleteWorkflowRun(this.DeleteRequest(runId), transaction, cancellationToken);
        this.checkpoints.TryRemove(runId, out _);
    }

    private WorkflowPersistenceDeleteRequest DeleteRequest(WorkflowRunId runId)
        => new(runId) { RunRevision = this.Revision(runId) };

    private async Task ExecuteInTransaction(
        Func<IWorkflowPersistenceTransaction?, WorkerOptions, CancellationToken, Task> action,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(action);

        if (this.store is null || string.IsNullOrWhiteSpace(this.workSystemName))
        {
            await action(null, WorkerOptions.Default, cancellationToken);
            return;
        }

        await using var transaction = await this.store.BeginWorkflowTransaction(
            new WorkflowPersistenceTransactionRequest(this.workSystemName),
            cancellationToken);
        await action(
            transaction,
            WorkerOptions.Default with
            {
                QueueDurabilityTransaction = transaction,
            },
            cancellationToken);
        await transaction.Commit(cancellationToken);
    }

    private static async IAsyncEnumerable<WorkflowRunPersistenceRecord> Empty()
    {
        await Task.CompletedTask;
        yield break;
    }
}
