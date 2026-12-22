using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Workable;

internal sealed class WorkflowRuntime
{
    private static readonly TimeSpan AutoResumeRetryInitialDelay = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan AutoResumeRetryMaximumDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ControlSessionTimeout = TimeSpan.FromSeconds(30);
    private readonly string? systemName;
    private readonly bool requiresAuthorization;
    private readonly WorkflowCatalog catalog;
    private readonly ConcurrentDictionary<string, string> definitionFingerprints = new();
    private readonly Func<string, RegisteredWork?> getRegisteredWork;
    private readonly Func<WorkRequestContext, CancellationToken, ValueTask<IWorkSystemSession>> createSession;
    private readonly Func<WorkerId, IWorkerHandle> createWorkerHandle;
    private readonly Func<WorkerId, CancellationToken, Task<WorkerSnapshot?>>? getAuthoritativeWorker;
    private readonly WorkflowPersistenceCoordinator persistence;
    private readonly WorkflowEventPublisher workflowEvents;
    private readonly WorkSystemAuthorizationConfiguration systemAuthorizationConfiguration;
    private readonly IWorkAuthorizationGroupResolver groupResolver;
    private readonly ILogger logger;
    private readonly WorkerOperations? delegatedWorkers;
    private readonly NonDurableWorkflowExecutor nonDurable;
    private readonly DurableWorkflowExecutor? durable;
    private readonly ConcurrentDictionary<WorkflowRunId, WorkflowRunState> runs = new();
    private readonly ConcurrentDictionary<WorkflowRunId, Task<WorkflowRunCompletion>> executions = new();
    private readonly ConcurrentDictionary<WorkflowRunId, WorkflowExecutionControl> controls = new();
    private readonly Lock actionGatesSync = new();
    private readonly Dictionary<WorkflowRunId, WorkflowActionGate> actionGates = [];
    private readonly ConcurrentDictionary<WorkflowRunId, byte> cancellationsInProgress = new();
    private readonly ConcurrentDictionary<WorkflowRunId, byte> recoveryPending = new();
    private readonly ConcurrentDictionary<WorkerId, Lazy<Task>> receiptPersistences = new();
    private readonly ConcurrentDictionary<WorkerId, byte> failedReceiptPersistences = new();
    private readonly ConcurrentDictionary<WorkerId, byte> pendingReceiptRegistrations = new();
    private readonly ConcurrentDictionary<WorkflowRunId, AutoResumeRetryState> autoResumeRetries = new();
    private readonly Lock lifecycleSync = new();
    private CancellationTokenSource executionLifetime = new();
    private long version;

    public WorkflowRuntime(
        string? systemName,
        bool requiresAuthorization,
        WorkflowCatalog catalog,
        Func<string, RegisteredWork?> getRegisteredWork,
        Func<WorkRequestContext, CancellationToken, ValueTask<IWorkSystemSession>> createSession,
        Func<WorkerId, IWorkerHandle> createWorkerHandle,
        Func<WorkerId, CancellationToken, Task<WorkerSnapshot?>>? getAuthoritativeWorker,
        WorkflowPersistenceCoordinator persistence,
        WorkSystemAuthorizationConfiguration systemAuthorizationConfiguration,
        IWorkAuthorizationGroupResolver groupResolver,
        WorkflowEventPublisher? workflowEvents = null,
        ILogger? logger = null,
        WorkQueueService? delegatedQueue = null,
        WorkerOperations? delegatedWorkers = null)
    {
        this.systemName = systemName;
        this.requiresAuthorization = requiresAuthorization;
        this.catalog = catalog;
        this.getRegisteredWork = getRegisteredWork;
        this.createSession = createSession;
        this.createWorkerHandle = createWorkerHandle;
        this.getAuthoritativeWorker = getAuthoritativeWorker;
        this.persistence = persistence;
        this.persistence.Conflict += this.OnPersistenceConflict;
        this.persistence.SiblingCommitted += (id, receipt) =>
        {
            if (this.runs.TryGetValue(id, out var run))
            {
                run.RecordChildReceipt(receipt);
            }
        };
        this.persistence.ReceiptsCommitted += record =>
        {
            if (this.runs.TryGetValue(record.RunId, out var run))
            {
                run.AcknowledgeReceipts(record.ReceiptLeases);
            }
        };
        this.workflowEvents = workflowEvents ?? new WorkflowEventPublisher(default, null, new WorkEventStream());
        this.systemAuthorizationConfiguration = systemAuthorizationConfiguration;
        this.groupResolver = groupResolver;
        this.logger = logger ?? NullLogger.Instance;
        this.delegatedWorkers = delegatedWorkers;
        this.nonDurable = new NonDurableWorkflowExecutor(
            createSession,
            createWorkerHandle,
            this.workflowEvents,
            getAuthoritativeWorker,
            delegatedQueue,
            delegatedWorkers,
            this.ReconcileRegisteredChild);
        if (!string.IsNullOrWhiteSpace(systemName))
        {
            this.durable = new DurableWorkflowExecutor(
                systemName,
                getRegisteredWork,
                createSession,
                createWorkerHandle,
                persistence,
                this.workflowEvents,
                getAuthoritativeWorker,
                logger,
                delegatedQueue,
                delegatedWorkers);
        }
    }

    public void StartExecutionLifetime()
    {
        lock (this.lifecycleSync)
        {
            if (!this.executionLifetime.IsCancellationRequested)
            {
                return;
            }

            this.executionLifetime.Dispose();
            this.executionLifetime = new CancellationTokenSource();
        }
    }

    public long Version => Interlocked.Read(ref this.version);

    public void CancelExecutionLifetime()
    {
        lock (this.lifecycleSync)
        {
            this.executionLifetime.Cancel();
        }
    }

    public async Task StopBackgroundTasks(CancellationToken cancellationToken)
    {
        var pending = this.autoResumeRetries.Values
            .Where(static retry => retry.Task.IsValueCreated)
            .Select(static retry => retry.Task.Value)
            .ToArray();
        if (pending.Length > 0)
        {
            await Task.WhenAll(pending).WaitAsync(cancellationToken);
        }
    }

    private void OnPersistenceConflict(WorkflowRunId id, WorkflowPersistenceConflictException conflict)
    {
        if (this.runs.TryRemove(id, out var run))
        {
            run.TryClaimCompletion();
            run.TrySetClaimedCompletionException(conflict);
            this.AdvanceVersion();
        }
    }

    public void ClearRuns()
    {
        List<WorkflowRunState> activeRuns;
        List<WorkflowExecutionControl> activeControls;
        lock (this.lifecycleSync)
        {
            activeRuns = [.. this.runs.Values];
            activeControls = [.. this.controls.Values];
            this.runs.Clear();
            this.persistence.ClearRuns();
            this.executions.Clear();
            this.controls.Clear();
            this.cancellationsInProgress.Clear();
            this.recoveryPending.Clear();
            this.receiptPersistences.Clear();
            this.failedReceiptPersistences.Clear();
            this.pendingReceiptRegistrations.Clear();
            this.autoResumeRetries.Clear();
        }

        foreach (var run in activeRuns)
        {
            run.TrySetCompletion(new WorkflowRunCompletion(WorkflowRunStatus.Canceled, null, []));
        }

        foreach (var control in activeControls)
        {
            control.Dispose();
        }
    }

    public async Task WaitForExecutions(CancellationToken cancellationToken)
    {
        Task<WorkflowRunCompletion>[] pending;
        lock (this.lifecycleSync)
        {
            pending = [.. this.executions.Values];
        }

        if (pending.Length == 0)
        {
            return;
        }

        await Task.WhenAll(pending).WaitAsync(cancellationToken);
    }

    public async Task RecoverDurableRuns(CancellationToken cancellationToken)
    {
        var recoveredRunIds = await this.LoadDurableRuns(cancellationToken);
        await this.ResumeRecoveredDurableRuns(recoveredRunIds, cancellationToken);
    }

    internal async Task<IReadOnlyList<WorkflowRunId>> LoadDurableRuns(CancellationToken cancellationToken)
    {
        if (!this.persistence.IsAvailable || this.durable is null)
        {
            return [];
        }

        var recoveredRunIds = new List<WorkflowRunId>();
        await foreach (var record in this.persistence.ListRuns(cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!this.catalog.TryGet(record.DefinitionName, out var workflow) ||
                !workflow.Definition.Coordination.IsDurable ||
                !string.Equals(record.WorkSystemName, this.systemName, StringComparison.Ordinal))
            {
                continue;
            }

            var currentFingerprint = this.Fingerprint(workflow);
            var matches = string.Equals(record.DefinitionFingerprint, currentFingerprint, StringComparison.Ordinal);
            if (!matches && !IsFinal(record.Status))
            {
                await this.FailRecoveredRunForDefinitionMismatch(record);
                continue;
            }

            // Historical results belong to their original graph, including its step names.
            var run = matches
                ? WorkflowRunState.Rehydrate(workflow, record, this.AdvanceVersion)
                : WorkflowRunState.FromPersistenceRecord(record, this.AdvanceVersion);
            if (!this.runs.TryAdd(run.Id, run))
            {
                continue;
            }

            this.persistence.RestoreRevision(record);
            this.recoveryPending[run.Id] = 0;
            recoveredRunIds.Add(run.Id);
            this.AdvanceVersion();
        }

        return recoveredRunIds;
    }

    internal async Task ResumeRecoveredDurableRuns(
        IReadOnlyList<WorkflowRunId> recoveredRunIds,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(recoveredRunIds);
        var recoveredBlockedRunIds = new List<WorkflowRunId>();
        foreach (var runId in recoveredRunIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!this.runs.TryGetValue(runId, out var run) ||
                !this.catalog.TryGet(run.DefinitionName, out var workflow))
            {
                this.recoveryPending.TryRemove(runId, out _);
                continue;
            }

            this.recoveryPending.TryRemove(runId, out _);
            if (IsFinal(run.GetStatus()))
            {
                await this.TryPurgeFinalRunIfChildrenGone(run, cancellationToken);
            }
            else if (ShouldCancelWorkflowForCanceledChild(run, workflow))
            {
                await this.ApplyCanceledChildWorkflowCancellation(run, workflow, cancellationToken);
            }
            else if (run.GetStatus() == WorkflowRunStatus.Running)
            {
                this.StartExecution(run, workflow);
            }
            else if (run.GetStatus() == WorkflowRunStatus.Blocked)
            {
                recoveredBlockedRunIds.Add(run.Id);
            }
        }

        foreach (var runId in recoveredBlockedRunIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await this.TryAutoResumeBlockedRun(runId, cancellationToken);
        }
    }

    public Task<IWorkflowRunHandle> Start(
        string workflowName,
        WorkRequestContext requestContext,
        CancellationToken cancellationToken = default)
        => this.Start(
            workflowName,
            requestContext,
            input: null,
            cancellationToken);

    public Task<IWorkflowRunHandle> Start(
        string workflowName,
        WorkRequestContext requestContext,
        WorkInput? input,
        CancellationToken cancellationToken = default)
        => this.StartCore(workflowName, requestContext, input, cancellationToken);

    private async Task<IWorkflowRunHandle> StartCore(
        string workflowName,
        WorkRequestContext requestContext,
        WorkInput? input,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workflowName);
        ArgumentNullException.ThrowIfNull(requestContext);
        cancellationToken.ThrowIfCancellationRequested();

        if (!this.catalog.TryGet(workflowName, out var workflow))
        {
            return WorkflowRunHandle.Rejected(WorkflowStartOutcome.NotFound(workflowName));
        }

        var operationAuthorization = await this.ResolveOperationAuthorization(
            workflow,
            requestContext,
            action: null,
            targetId: null,
            input,
            cancellationToken);
        if (!operationAuthorization.IsAllowed)
        {
            return WorkflowRunHandle.Rejected(operationAuthorization.Decision.IsInvalid
                ? WorkflowStartOutcome.Invalid(operationAuthorization.Decision.Messages)
                : operationAuthorization.CanDiscover
                    ? WorkflowStartOutcome.Unauthorized(workflow.Definition.Name)
                    : WorkflowStartOutcome.NotFound(workflowName));
        }

        if (workflow.Definition.Coordination.IsDurable)
        {
            if (!this.persistence.IsAvailable)
            {
                return WorkflowRunHandle.Rejected(WorkflowStartOutcome.Invalid(
                    [WorkMessage.Error(
                        "workable.workflow.coordination.persistence_store_required",
                        $"Workflow '{workflow.Definition.Name}' is marked durable, but no work persistence store is registered.",
                        "workflow.coordination")]));
            }

            if (this.durable is null)
            {
                return WorkflowRunHandle.Rejected(WorkflowStartOutcome.Invalid(
                    [WorkMessage.Error(
                        "workable.workflow.coordination.named_system_required",
                        $"Workflow '{workflow.Definition.Name}' is marked durable, but durable workflows require a named Workable system.",
                        "workflow.coordination")]));
            }
        }

        var validationMessages = this.ValidateDispatchDurability(workflow);
        if (validationMessages.Count > 0)
        {
            return WorkflowRunHandle.Rejected(WorkflowStartOutcome.Invalid(validationMessages));
        }

        // Workable stores origin and actor durably, but not precomputed authorization snapshots.
        var run = WorkflowRunState.Create(workflow, requestContext.WithoutAuthorization(), input, this.AdvanceVersion);
        if (workflow.Definition.Coordination.IsDurable)
        {
            await this.persistence.UpsertRun(
                run.Id,
                () => this.CreatePersistenceRecord(run),
                cancellationToken);
        }

        this.runs[run.Id] = run;
        this.AdvanceVersion();
        this.workflowEvents.Started(run.ToSnapshot(), requestContext);
        this.StartExecution(run, workflow, initialAuthorization: operationAuthorization.Authorization);
        return WorkflowRunHandle.Accepted(WorkflowStartOutcome.Accepted(run.Id), run.WaitForCompletion());
    }

    public WorkflowRunSnapshot? Get(WorkflowRunId runId)
        => this.runs.TryGetValue(runId, out var run)
            ? run.ToSnapshot()
            : null;

    internal async ValueTask<WorkflowRunState?> GetVisibleState(
        WorkflowRunId runId,
        WorkRequestContext requestContext,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(requestContext);

        if (!this.runs.TryGetValue(runId, out var run))
        {
            return null;
        }

        if (!this.catalog.TryGet(run.DefinitionName, out var workflow) ||
            !await this.CanRead(workflow.Definition, requestContext, cancellationToken))
        {
            return null;
        }

        return run;
    }

    internal async ValueTask<WorkflowRunSnapshot?> GetVisible(
        WorkflowRunId runId,
        WorkRequestContext requestContext,
        CancellationToken cancellationToken = default)
    {
        return (await this.GetVisibleState(runId, requestContext, cancellationToken))?.ToSnapshot();
    }

    internal async ValueTask<IReadOnlyList<WorkflowRunState>> ListVisibleStates(
        WorkRequestContext requestContext,
        bool includeFinal = false,
        string? definitionName = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(requestContext);

        IReadOnlySet<string>? groups = null;
        WorkSystemAuthorizationEvaluator? systemAuthorization = null;
        if (this.requiresAuthorization)
        {
            groups = await this.groupResolver.GetGroups(requestContext, this.systemName, cancellationToken);
            systemAuthorization = new WorkSystemAuthorizationEvaluator(this.systemAuthorizationConfiguration, groups);
        }

        var canReadAllWork = !this.requiresAuthorization || systemAuthorization!.HasReadAllWorkAccess();
        var isKnownActor = requestContext.IsAuthenticated && requestContext.Actor.IsKnown;
        var readableDefinitionNames = this.catalog.Definitions
            .Where(workflow => canReadAllWork || workflow.Authorization.CanRead(groups!, isKnownActor))
            .Select(static workflow => workflow.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return [.. this.runs.Values
            .Where(run =>
                (includeFinal || !IsFinal(run.GetStatus())) &&
                (string.IsNullOrWhiteSpace(definitionName) || string.Equals(run.DefinitionName, definitionName, StringComparison.OrdinalIgnoreCase)) &&
                readableDefinitionNames.Contains(run.DefinitionName))
            .OrderByDescending(run => run.CreatedAt)];
    }

    internal async ValueTask<(IReadOnlyList<WorkflowRunState> Runs, int TotalCount)> ListVisibleStatesPage(
        WorkRequestContext requestContext,
        bool includeFinal,
        string? definitionName,
        int skip,
        int take,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(requestContext);
        ArgumentOutOfRangeException.ThrowIfNegative(skip);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(take);

        IReadOnlySet<string>? groups = null;
        WorkSystemAuthorizationEvaluator? systemAuthorization = null;
        if (this.requiresAuthorization)
        {
            groups = await this.groupResolver.GetGroups(requestContext, this.systemName, cancellationToken);
            systemAuthorization = new WorkSystemAuthorizationEvaluator(this.systemAuthorizationConfiguration, groups);
        }

        var canReadAllWork = !this.requiresAuthorization || systemAuthorization!.HasReadAllWorkAccess();
        var isKnownActor = requestContext.IsAuthenticated && requestContext.Actor.IsKnown;
        var readableDefinitionNames = this.catalog.Definitions
            .Where(workflow => canReadAllWork || workflow.Authorization.CanRead(groups!, isKnownActor))
            .Select(static workflow => workflow.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var retainedCount = checked(skip + take);
        var retained = new PriorityQueue<WorkflowRunState, DateTimeOffset>();
        var totalCount = 0;

        foreach (var run in this.runs.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if ((!includeFinal && IsFinal(run.GetStatus())) ||
                (!string.IsNullOrWhiteSpace(definitionName) &&
                    !string.Equals(run.DefinitionName, definitionName, StringComparison.OrdinalIgnoreCase)) ||
                !readableDefinitionNames.Contains(run.DefinitionName))
            {
                continue;
            }

            totalCount++;
            retained.Enqueue(run, run.CreatedAt);
            if (retained.Count > retainedCount)
            {
                retained.Dequeue();
            }
        }

        var page = retained.UnorderedItems
            .Select(static item => item.Element)
            .OrderByDescending(static run => run.CreatedAt)
            .Skip(skip)
            .Take(take)
            .ToArray();
        return (page, totalCount);
    }

    internal async ValueTask<IReadOnlyList<WorkflowRunSnapshot>> ListVisible(
        WorkRequestContext requestContext,
        bool includeFinal = false,
        string? definitionName = null,
        CancellationToken cancellationToken = default)
    {
        return [.. (await this.ListVisibleStates(requestContext, includeFinal, definitionName, cancellationToken))
            .Select(run => run.ToSnapshot())];
    }

    internal ValueTask<WorkflowAvailableActions> GetAvailableActions(
        WorkflowRunId runId,
        WorkRequestContext requestContext,
        CancellationToken cancellationToken = default)
        => this.GetAvailableActions(runId, (WorkflowRunStatus?)null, requestContext, cancellationToken);

    internal ValueTask<WorkflowAvailableActions> GetAvailableActions(
        WorkflowRunId runId,
        WorkflowRunStatus status,
        WorkRequestContext requestContext,
        CancellationToken cancellationToken = default)
        => this.GetAvailableActions(runId, (WorkflowRunStatus?)status, requestContext, cancellationToken);

    private async ValueTask<WorkflowAvailableActions> GetAvailableActions(
        WorkflowRunId runId,
        WorkflowRunStatus? status,
        WorkRequestContext requestContext,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(requestContext);
        cancellationToken.ThrowIfCancellationRequested();
        if (!this.runs.TryGetValue(runId, out var run))
        {
            return WorkflowAvailableActions.None;
        }

        var snapshot = run.ToSnapshot();
        var stateActions = WorkflowAvailableActions.For(status ?? snapshot.Status);
        if (stateActions == WorkflowAvailableActions.None ||
            !this.catalog.TryGet(snapshot.DefinitionName, out var workflow))
        {
            return WorkflowAvailableActions.None;
        }

        if (!this.requiresAuthorization)
        {
            return stateActions;
        }

        var groups = await this.groupResolver.GetGroups(requestContext, this.systemName, cancellationToken);
        var systemAuthorization = new WorkSystemAuthorizationEvaluator(this.systemAuthorizationConfiguration, groups);
        if (systemAuthorization.HasOperateAllWorkAccess())
        {
            return stateActions;
        }

        var isKnownAuthenticatedActor = requestContext.IsAuthenticated && requestContext.Actor.IsKnown;
        if (!workflow.Definition.Authorization.CanOperate(groups, isKnownAuthenticatedActor))
        {
            return WorkflowAvailableActions.None;
        }

        bool CanExecute(WorkflowAction action)
            => workflow.OperateAuthorization.EvaluateWorkerAction(
                groups,
                isKnownAuthenticatedActor,
                workflow.AuthorizationDefinition,
                runId.Value.ToString("D"),
                run.Input,
                ToOperateAction(action),
                requestContext).IsAllowed;

        return new WorkflowAvailableActions(
            Start: stateActions.Start && CanExecute(WorkflowAction.Start),
            Pause: stateActions.Pause && CanExecute(WorkflowAction.Pause),
            Cancel: stateActions.Cancel && CanExecute(WorkflowAction.Cancel));
    }

    public async Task<WorkflowActionOutcome> Execute(
        WorkflowRunId runId,
        WorkflowAction action,
        WorkRequestContext requestContext,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(requestContext);
        cancellationToken.ThrowIfCancellationRequested();
        if (action == WorkflowAction.Start &&
            this.runs.TryGetValue(runId, out var settlingRun) &&
            settlingRun.GetStatus() is WorkflowRunStatus.Paused or WorkflowRunStatus.Blocked &&
            this.executions.TryGetValue(runId, out var settlingExecution))
        {
            try
            {
                await settlingExecution.WaitAsync(cancellationToken);
            }
            catch (Exception exception) when (IsNonCriticalExecutionFailure(exception))
            {
                // The action is validated against the authoritative run state after settlement.
            }
        }

        var actionGate = this.ReferenceActionGate(runId);
        await actionGate.Sync.WaitAsync(cancellationToken);
        try
        {

        if (!this.runs.TryGetValue(runId, out var run))
        {
            return WorkflowActionOutcome.NotFound(action, runId);
        }

        var snapshot = run.ToSnapshot();
        if (!this.catalog.TryGet(snapshot.DefinitionName, out var workflow))
        {
            return this.requiresAuthorization
                ? WorkflowActionOutcome.NotFound(action, runId)
                : WorkflowActionOutcome.Invalid(
                    action,
                    runId,
                    snapshot,
                    [WorkMessage.Error(
                        "workable.workflow.definition.not_found",
                        $"Workflow definition '{snapshot.DefinitionName}' is no longer registered.",
                        "workflow.definition")]);
        }

        var operationAuthorization = await this.ResolveOperationAuthorization(
            workflow,
            requestContext,
            ToOperateAction(action),
            runId.Value.ToString("D"),
            run.Input,
            cancellationToken);
        if (!operationAuthorization.IsAllowed)
        {
            if (!operationAuthorization.CanDiscover)
            {
                return WorkflowActionOutcome.NotFound(action, runId);
            }

            return operationAuthorization.Decision.IsInvalid
                ? operationAuthorization.Filter(WorkflowActionOutcome.Invalid(
                    action,
                    runId,
                    snapshot,
                    operationAuthorization.Decision.Messages))
                : WorkflowActionOutcome.Unauthorized(action, runId);
        }

        if (IsFinal(snapshot.Status))
        {
            return operationAuthorization.Filter(WorkflowActionOutcome.Invalid(
                action,
                runId,
                snapshot,
                [WorkMessage.Error(
                    "workable.workflow.run.final",
                    $"Workflow run '{runId.Value:D}' is already final and cannot accept '{action}'.",
                    "workflow.run")]));
        }

        if (action == WorkflowAction.Start)
        {
            if (snapshot.Status is not (WorkflowRunStatus.Paused or WorkflowRunStatus.Blocked))
            {
                return operationAuthorization.Filter(WorkflowActionOutcome.Invalid(
                    action,
                    runId,
                    snapshot,
                    [WorkMessage.Error(
                        "workable.workflow.run.not_resumable",
                        $"Workflow run '{runId.Value:D}' cannot be started from status '{snapshot.Status}'.",
                        "workflow.run")]));
            }

            if (this.controls.ContainsKey(runId) || this.executions.ContainsKey(runId))
            {
                return operationAuthorization.Filter(WorkflowActionOutcome.Invalid(
                    action,
                    runId,
                    snapshot,
                    [WorkMessage.Error(
                        "workable.workflow.run.executing",
                        $"Workflow run '{runId.Value:D}' is already executing.",
                        "workflow.run")]));
            }

            var wasPaused = snapshot.Status == WorkflowRunStatus.Paused;
            if (workflow.Definition.Coordination.IsDurable)
            {
                await this.persistence.UpsertRunAndApply(
                    run.Id,
                    () => run.ToRunningPersistenceRecord(this.systemName),
                    run.MarkRunning,
                    CancellationToken.None);
            }
            else
            {
                run.MarkRunning();
            }
            var resumedSnapshot = run.ToSnapshot();
            this.StartExecution(run, workflow, wasPaused);
            this.workflowEvents.ActionAccepted(resumedSnapshot, action, requestContext);
            return operationAuthorization.Filter(WorkflowActionOutcome.Accepted(action, resumedSnapshot));
        }

        if (snapshot.Status is WorkflowRunStatus.Paused or WorkflowRunStatus.Blocked)
        {
            if (action != WorkflowAction.Cancel)
            {
                return operationAuthorization.Filter(WorkflowActionOutcome.Invalid(
                    action,
                    runId,
                    snapshot,
                    [WorkMessage.Error(
                        "workable.workflow.run.not_executing",
                        $"Workflow run '{runId.Value:D}' is not currently executing.",
                        "workflow.run")]));
            }

            this.cancellationsInProgress[runId] = 0;

            try
            {
                var cancelSession = await this.createSession(requestContext, cancellationToken);
                if (workflow.Definition.Coordination.IsDurable)
                {
                    // Fence a stale blocked/paused owner before it can withdraw a
                    // child's approval. The final parent write would be too late.
                    await this.persistence.UpsertRun(run.Id, () => this.CreatePersistenceRecord(run), cancellationToken);
                }

                var childCancellation = await WorkflowExecutionSupport.CancelOutstandingChildren(
                    run,
                    cancelSession,
                    this.getAuthoritativeWorker,
                    cancellationToken,
                    this.delegatedWorkers);
                if (!childCancellation.IsSuccessful)
                {
                    return operationAuthorization.Filter(
                        WorkflowActionOutcome.Invalid(action, runId, run.ToSnapshot(), childCancellation.Messages));
                }

                var canceled = run.CreateFinalCompletion(WorkflowRunStatus.Canceled);
                if (await this.TryPersistAndSetFinalCompletion(
                    run,
                    canceled,
                    workflow.Definition.Coordination.IsDurable))
                {
                    this.workflowEvents.ActionAccepted(canceled.Run ?? snapshot, action, requestContext);
                    this.workflowEvents.Completion(canceled);
                    await this.TryPurgeFinalRunIfChildrenGone(run, CancellationToken.None);
                }

                return operationAuthorization.Filter(WorkflowActionOutcome.Accepted(action, canceled.Run ?? snapshot));
            }
            finally
            {
                this.cancellationsInProgress.TryRemove(runId, out _);
            }
        }

        if (!this.controls.TryGetValue(runId, out var control))
        {
            return operationAuthorization.Filter(WorkflowActionOutcome.Invalid(
                action,
                runId,
                snapshot,
                [WorkMessage.Error(
                    "workable.workflow.run.not_executing",
                    $"Workflow run '{runId.Value:D}' is not currently executing.",
                    "workflow.run")]));
        }

        if (control.CancelRequested)
        {
            if (action == WorkflowAction.Cancel)
            {
                return operationAuthorization.Filter(WorkflowActionOutcome.Accepted(action, snapshot));
            }

            return operationAuthorization.Filter(WorkflowActionOutcome.Invalid(
                action,
                runId,
                snapshot,
                [WorkMessage.Error(
                    "workable.workflow.run.cancellation_pending",
                    $"Workflow run '{runId.Value:D}' already has an accepted cancellation and cannot be paused.",
                    "workflow.run")]));
        }

        if (control.PauseRequested)
        {
            if (action == WorkflowAction.Pause)
            {
                return operationAuthorization.Filter(WorkflowActionOutcome.Accepted(action, snapshot));
            }

            return operationAuthorization.Filter(WorkflowActionOutcome.Invalid(
                action,
                runId,
                snapshot,
                [WorkMessage.Error(
                    "workable.workflow.run.pause_pending",
                    $"Workflow run '{runId.Value:D}' already has an accepted pause and cannot be canceled until it settles.",
                    "workflow.run")]));
        }

        var outcomeSnapshot = run.ToSnapshot();
        var storedActionContext = requestContext.WithoutAuthorization();
        if (workflow.Definition.Coordination.IsDurable)
        {
            await this.persistence.UpsertRunAndApply(
                run.Id,
                () => run.ToPendingControlActionPersistenceRecord(this.systemName, action, storedActionContext),
                () =>
                {
                    if (!run.TryRecordAcceptedControlAction(action, storedActionContext, out outcomeSnapshot))
                    {
                        throw new InvalidOperationException(
                            $"Workflow run '{run.Id.Value:D}' became final while its '{action}' action gate was held.");
                    }

                    // Signal before releasing the run gate. Otherwise a queued
                    // dispatch can acquire it after acceptance with a live token.
                    ApplyControlRequest(control, action, storedActionContext);
                },
                CancellationToken.None);
        }
        else
        {
            ApplyControlRequest(control, action, storedActionContext);
        }

        this.workflowEvents.ActionAccepted(outcomeSnapshot, action, requestContext);
        return operationAuthorization.Filter(WorkflowActionOutcome.Accepted(action, outcomeSnapshot));
        }
        finally
        {
            actionGate.Sync.Release();
            this.ReleaseActionGate(runId, actionGate);
        }
    }

    private void StartExecution(
        WorkflowRunState run,
        RegisteredWorkflow workflow,
        bool wasPaused = false,
        WorkAuthorizationSnapshot? initialAuthorization = null)
    {
        if (this.executions.ContainsKey(run.Id))
        {
            throw new InvalidOperationException(
                $"Workflow run '{run.Id.Value:D}' is already executing.");
        }

        var control = new WorkflowExecutionControl(this.GetExecutionLifetimeToken());
        if (run.GetPendingControlAction() is { } pendingAction)
        {
            ApplyControlRequest(control, pendingAction, run.GetPendingControlRequestContext());
        }

        if (!this.controls.TryAdd(run.Id, control))
        {
            control.Dispose();
            throw new InvalidOperationException(
                $"Workflow run '{run.Id.Value:D}' is already executing.");
        }

        var executionCompletion = new TaskCompletionSource<WorkflowRunCompletion>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        if (!this.executions.TryAdd(run.Id, executionCompletion.Task))
        {
            this.controls.TryRemove(run.Id, out var removedControl);
            removedControl!.Dispose();
            throw new InvalidOperationException(
                $"Workflow run '{run.Id.Value:D}' is already executing.");
        }

        _ = Task.Run(
            () => this.RunRegisteredExecution(
                run,
                workflow,
                control,
                wasPaused,
                initialAuthorization,
                executionCompletion),
            CancellationToken.None);
    }

    private async Task RunRegisteredExecution(
        WorkflowRunState run,
        RegisteredWorkflow workflow,
        WorkflowExecutionControl control,
        bool wasPaused,
        WorkAuthorizationSnapshot? initialAuthorization,
        TaskCompletionSource<WorkflowRunCompletion> executionCompletion)
    {
        WorkflowRunCompletion? result = null;
        OperationCanceledException? cancellation = null;
        Exception? failure = null;
        try
        {
            result = await this.RunExecution(run, workflow, control, wasPaused, initialAuthorization);
        }
        catch (OperationCanceledException exception)
        {
            cancellation = exception;
        }
        catch (Exception exception) when (IsNonCriticalExecutionFailure(exception))
        {
            failure = exception;
        }
        catch (Exception exception) when (!IsNonCriticalExecutionFailure(exception))
        {
            executionCompletion.TrySetException(exception);
            throw;
        }
        finally
        {
            if (this.controls.TryRemove(run.Id, out var controlToDispose))
            {
                using var _ = controlToDispose;
            }

            this.executions.TryRemove(run.Id, out _);
        }

        if (result is not null)
        {
            executionCompletion.TrySetResult(result);
        }
        else if (cancellation is not null)
        {
            executionCompletion.TrySetCanceled(cancellation.CancellationToken);
        }
        else
        {
            executionCompletion.TrySetException(failure!);
        }

        if (run.GetStatus() == WorkflowRunStatus.Blocked)
        {
            await this.TryAutoResumeBlockedRunSafely(run.Id);
        }
    }

    private async Task FailRecoveredRunForDefinitionMismatch(WorkflowRunPersistenceRecord record)
    {
        var run = WorkflowRunState.FromPersistenceRecord(record, this.AdvanceVersion);
        var completion = run.CreateFinalCompletion(
            WorkflowRunStatus.Failed,
            [WorkMessage.Error(
                "workable.workflow.definition_mismatch",
                $"Workflow '{record.DefinitionName}' run '{record.RunId.Value:D}' could not be recovered because the persisted workflow definition fingerprint does not match the current registered workflow.",
                "workflow.definition")]);
        if (!this.runs.TryAdd(run.Id, run))
        {
            return;
        }

        this.persistence.RestoreRevision(record);
        this.AdvanceVersion();
        if (await this.TryPersistAndSetFinalCompletionWithActionGate(run, completion, shouldPersist: true))
        {
            this.workflowEvents.Completion(completion);
            await this.TryPurgeFinalRunIfChildrenGone(run, CancellationToken.None);
        }
    }

    private async Task<WorkflowRunCompletion> RunExecution(
        WorkflowRunState run,
        RegisteredWorkflow workflow,
        WorkflowExecutionControl control,
        bool wasPaused = false,
        WorkAuthorizationSnapshot? initialAuthorization = null)
    {
        try
        {
            var completion = await this.Execute(run, workflow, control, wasPaused, initialAuthorization);
            if (control.CancelRequested && !completion.IsFinal)
            {
                completion = new WorkflowRunCompletion(
                    WorkflowRunStatus.Canceled,
                    null,
                    completion.Messages,
                    CancelOutstandingChildren: true);
            }

            if (completion.Status == WorkflowRunStatus.Canceled &&
                (control.CancelRequested || completion.CancelOutstandingChildren))
            {
                var childCancellation = await WorkflowExecutionSupport.CancelOutstandingChildren(
                    run,
                    await this.CreateControlSession(
                        control.CancellationRequestContext ?? run.RequestContext),
                    this.getAuthoritativeWorker,
                    CancellationToken.None,
                    this.delegatedWorkers);
                if (!childCancellation.IsSuccessful)
                {
                    completion = run.Block(childCancellation.Messages);
                }
            }

            var actionGate = this.ReferenceActionGate(run.Id);
            await actionGate.Sync.WaitAsync(CancellationToken.None);
            try
            {
                if (!completion.IsFinal && run.GetStatus() != completion.Status)
                {
                    var current = run.ToSnapshot();
                    return new WorkflowRunCompletion(current.Status, current, current.Messages);
                }

                // A peer can observe the durable cancel and remove the child
                // before this host receives the acknowledgment. The join can
                // then report a missing child. Follow the accepted cancellation
                // path, including cancellation of any remaining siblings.
                if (control.CancelRequested && completion.Status == WorkflowRunStatus.Failed)
                {
                    control.Token.ThrowIfCancellationRequested();
                }

                // The last child can finish while an operator holds this gate
                // to persist control intent. A successful wait is still provisional.
                var pauseAtCompletion = completion.IsCompletedSuccessfully && control.PauseRequested;
                if (completion.Status == WorkflowRunStatus.Canceled ||
                    (completion.IsCompletedSuccessfully && control.CancelRequested))
                {
                    completion = run.CreateFinalCompletion(
                        WorkflowRunStatus.Canceled,
                        completion.Messages,
                        completion.CancelOutstandingChildren);
                }
                else if (pauseAtCompletion)
                {
                    completion = run.Pause();
                }

                var shouldPersistState = workflow.Definition.Coordination.IsDurable &&
                    (pauseAtCompletion || completion.Status == WorkflowRunStatus.Blocked || ShouldPersistFinalState(completion, control));
                var shouldPublishCompletion = !completion.IsFinal ||
                    await this.TryPersistAndSetFinalCompletion(
                        run,
                        completion,
                        shouldPersistState);

                if (completion.IsFinal && !shouldPublishCompletion)
                {
                    return await run.WaitForCompletion();
                }

                if (!completion.IsFinal && shouldPersistState)
                {
                    await this.persistence.UpsertRun(run.Id, () => this.CreatePersistenceRecord(run), CancellationToken.None);
                }

                if (shouldPublishCompletion)
                {
                    this.workflowEvents.Completion(completion);
                }

                if (completion.IsFinal && shouldPersistState && shouldPublishCompletion)
                {
                    await this.TryPurgeFinalRunIfChildrenGone(run, CancellationToken.None);
                }

                return completion;
            }
            finally
            {
                actionGate.Sync.Release();
                this.ReleaseActionGate(run.Id, actionGate);
            }
        }
        catch (OperationCanceledException) when (control.Token.IsCancellationRequested)
        {
            if (control.CancelRequested || !control.PauseRequested)
            {
                if (control.CancelRequested)
                {
                    var childCancellation = await WorkflowExecutionSupport.CancelOutstandingChildren(
                        run,
                        await this.CreateControlSession(
                            control.CancellationRequestContext ?? run.RequestContext),
                        this.getAuthoritativeWorker,
                        CancellationToken.None,
                        this.delegatedWorkers);
                    if (!childCancellation.IsSuccessful)
                    {
                        var blocked = run.Block(childCancellation.Messages);
                        if (workflow.Definition.Coordination.IsDurable)
                        {
                            await this.persistence.UpsertRun(run.Id, () => this.CreatePersistenceRecord(run), CancellationToken.None);
                        }

                        this.workflowEvents.Completion(blocked);
                        return blocked;
                    }
                }

                var completion = run.CreateFinalCompletion(WorkflowRunStatus.Canceled);
                var shouldPersistCompletion = workflow.Definition.Coordination.IsDurable &&
                    ShouldPersistFinalState(completion, control);
                var shouldPublishCompletion = await this.TryPersistAndSetFinalCompletionWithActionGate(
                    run,
                    completion,
                    shouldPersistCompletion);

                if (shouldPublishCompletion)
                {
                    this.workflowEvents.Completion(completion);
                    if (ShouldPersistFinalState(completion, control))
                    {
                        await this.TryPurgeFinalRunIfChildrenGone(run, CancellationToken.None);
                    }
                }

                return shouldPublishCompletion
                    ? completion
                    : await run.WaitForCompletion();
            }

            await WorkflowExecutionSupport.PauseOutstandingChildren(
                run,
                await this.CreateControlSession(run.RequestContext),
                this.getAuthoritativeWorker,
                CancellationToken.None,
                this.delegatedWorkers);
            var paused = run.Pause();
            if (workflow.Definition.Coordination.IsDurable)
            {
                await this.persistence.UpsertRun(run.Id, () => this.CreatePersistenceRecord(run), CancellationToken.None);
            }

            this.workflowEvents.Completion(paused);
            return paused;
        }
        catch (Exception) when (!run.IsCompletionFaulted)
        {
            var completion = run.CreateFinalCompletion(
                WorkflowRunStatus.Failed,
                [WorkMessage.Error(
                    "workable.workflow.execution_exception",
                    "Workflow execution failed with an unhandled exception.",
                    "workflow.execution")]);
            var shouldPublishCompletion = await this.TryPersistAndSetFinalCompletionWithActionGate(
                run,
                completion,
                workflow.Definition.Coordination.IsDurable);

            if (shouldPublishCompletion)
            {
                this.workflowEvents.Completion(completion);
                await this.TryPurgeFinalRunIfChildrenGone(run, CancellationToken.None);
            }
            return shouldPublishCompletion
                ? completion
                : await run.WaitForCompletion();
        }
    }

    internal async Task TryAutoResumeBlockedRunForCompletedWorker(
        WorkerId workerId,
        CancellationToken cancellationToken)
    {
        var worker = await this.GetCompletedWorkerSnapshot(workerId, cancellationToken);
        if (worker is null)
        {
            return;
        }

        if (!TryGetWorkflowProvenance(worker, out var provenance) ||
            !this.runs.TryGetValue(provenance.RunId, out var run) ||
            !string.Equals(provenance.DefinitionName, run.DefinitionName, StringComparison.OrdinalIgnoreCase) ||
            !run.StepContainsWorker(provenance.StepName, worker.Id))
        {
            return;
        }

        await this.TryAutoResumeBlockedRun(provenance.RunId, cancellationToken);
    }

    private Task<WorkflowRunCompletion> RunExecution(
        WorkflowRunState run,
        RegisteredWorkflow workflow,
        CancellationToken cancellationToken)
        => RunExecutionWithEphemeralControl(this, run, workflow, cancellationToken);

    static async Task<WorkflowRunCompletion> RunExecutionWithEphemeralControl(
        WorkflowRuntime runtime,
        WorkflowRunState run,
        RegisteredWorkflow workflow,
        CancellationToken cancellationToken)
    {
        using var control = new WorkflowExecutionControl(cancellationToken);
        return await runtime.RunExecution(run, workflow, control);
    }

    private Task<WorkflowRunCompletion> Execute(
        WorkflowRunState run,
        RegisteredWorkflow workflow,
        WorkflowExecutionControl control,
        bool wasPaused = false,
        WorkAuthorizationSnapshot? initialAuthorization = null)
        => workflow.Definition.Coordination.IsDurable
            ? this.durable!.Execute(
                run,
                workflow,
                wasPaused,
                () => control.PauseRequested,
                () => control.CancelRequested,
                control.Token,
                initialAuthorization)
            : this.nonDurable.Execute(
                run,
                workflow,
                wasPaused,
                () => control.PauseRequested,
                () => control.CancelRequested,
                control.Token,
                initialAuthorization);

    private WorkflowRunPersistenceRecord CreatePersistenceRecord(WorkflowRunState run)
        => run.ToPersistenceRecord(this.systemName);

    private async Task<bool> TryPersistAndSetFinalCompletion(
        WorkflowRunState run,
        WorkflowRunCompletion completion,
        bool shouldPersist)
    {
        if (!run.TryClaimCompletion())
        {
            return false;
        }

        try
        {
            if (shouldPersist)
            {
                await this.persistence.UpsertRunAndApply(
                    run.Id,
                    () => run.ToPersistenceRecord(this.systemName, completion),
                    () =>
                    {
                        var persistedCompletion = run.CommitFinalCompletion(completion);
                        run.TrySetClaimedCompletion(persistedCompletion);
                    },
                    CancellationToken.None);
                return true;
            }
        }
        catch (Exception exception)
        {
            run.TrySetClaimedCompletionException(exception);
            throw;
        }

        var committed = run.CommitFinalCompletion(completion, localOnly: true);
        run.TrySetClaimedCompletion(committed);
        return true;
    }

    private async Task<bool> TryPersistAndSetFinalCompletionWithActionGate(
        WorkflowRunState run,
        WorkflowRunCompletion completion,
        bool shouldPersist)
    {
        var actionGate = this.ReferenceActionGate(run.Id);
        await actionGate.Sync.WaitAsync(CancellationToken.None);
        try
        {
            return await this.TryPersistAndSetFinalCompletion(run, completion, shouldPersist);
        }
        finally
        {
            actionGate.Sync.Release();
            this.ReleaseActionGate(run.Id, actionGate);
        }
    }

    private async Task<AutoResumeAttemptResult> TryAutoResumeBlockedRun(
        WorkflowRunId runId,
        CancellationToken cancellationToken)
    {
        if (!this.runs.TryGetValue(runId, out var run))
        {
            return AutoResumeAttemptResult.NotEligible;
        }

        var snapshot = run.ToSnapshot();
        if (snapshot.Status != WorkflowRunStatus.Blocked ||
            !this.catalog.TryGet(snapshot.DefinitionName, out var workflow))
        {
            return AutoResumeAttemptResult.NotEligible;
        }

        if (this.controls.ContainsKey(runId) ||
            this.executions.ContainsKey(runId) ||
            this.cancellationsInProgress.ContainsKey(runId))
        {
            return AutoResumeAttemptResult.Deferred;
        }

        if (!await this.CanResume(run, snapshot, workflow, cancellationToken))
        {
            return AutoResumeAttemptResult.NotEligible;
        }

        var actionGate = this.ReferenceActionGate(runId);
        await actionGate.Sync.WaitAsync(CancellationToken.None);
        try
        {
            // Shutdown drains receipt writes. Leave a newly satisfied wait
            // for recovery instead of starting it on a canceled lifetime.
            if (this.GetExecutionLifetimeToken().IsCancellationRequested ||
                !this.runs.TryGetValue(runId, out var currentRun) ||
                !ReferenceEquals(run, currentRun) ||
                run.GetStatus() != WorkflowRunStatus.Blocked)
            {
                return AutoResumeAttemptResult.NotEligible;
            }

            if (this.controls.ContainsKey(runId) ||
                this.executions.ContainsKey(runId) ||
                this.cancellationsInProgress.ContainsKey(runId))
            {
                return AutoResumeAttemptResult.Deferred;
            }

            if (workflow.Definition.Coordination.IsDurable)
            {
                await this.persistence.UpsertRunAndApply(
                    run.Id,
                    () => run.ToRunningPersistenceRecord(this.systemName),
                    run.MarkRunning,
                    CancellationToken.None);
            }
            else
            {
                run.MarkRunning();
            }
            var resumedSnapshot = run.ToSnapshot();
            this.StartExecution(run, workflow, wasPaused: false);
            this.workflowEvents.ActionAccepted(resumedSnapshot, WorkflowAction.Start, run.RequestContext);
            return AutoResumeAttemptResult.Resumed;
        }
        finally
        {
            actionGate.Sync.Release();
            this.ReleaseActionGate(runId, actionGate);
        }
    }

    private async Task<bool> CanResume(
        WorkflowRunState run,
        WorkflowRunSnapshot snapshot,
        RegisteredWorkflow workflow,
        CancellationToken cancellationToken)
    {
        var branchWaits = WorkflowExecutionSupport.BranchWaits(snapshot, workflow).ToArray();
        if (branchWaits.Length == 0)
        {
            return await Satisfied(run.GetOutstandingWorkerIds());
        }

        foreach (var wait in branchWaits)
        {
            if (await Satisfied(wait))
            {
                return true;
            }
        }

        return false;

        async Task<bool> Satisfied(IReadOnlyList<WorkerId> ids)
        {
            foreach (var id in ids)
            {
                if (run.TryGetChildReceipt(id, out var receipt) &&
                    IsSatisfiedForAutoResume(run, workflow, id, receipt.CompletionStatus))
                {
                    continue;
                }

                var worker = await this.GetWorkerSnapshot(id, cancellationToken);
                if (worker is null || !IsSatisfiedForAutoResume(
                    run, workflow, id, WorkerStateMachine.CompletionStatusFor(worker.State)))
                {
                    return false;
                }
            }

            return ids.Count > 0;
        }
    }

    private CancellationToken GetExecutionLifetimeToken()
    {
        lock (this.lifecycleSync)
        {
            return this.executionLifetime.Token;
        }
    }

    private void AdvanceVersion()
        => Interlocked.Increment(ref this.version);

    private async Task ReconcileRegisteredChild(WorkerId workerId)
    {
        if (this.pendingReceiptRegistrations.ContainsKey(workerId) &&
            await this.GetWorkerSnapshot(workerId, CancellationToken.None) is { } worker)
        {
            await this.ObserveFinalWorkflowChild(worker, CancellationToken.None);
        }
    }

    private static string? DispatchedWorkName(IEnumerable<WorkflowStepDefinition> steps, string name)
        => steps.FirstOrDefault(s => s.Name == name) switch
        {
            DispatchWorkflowStepDefinition step => step.WorkDefinition.Name,
            DispatchEachWorkflowStepDefinition step => step.WorkDefinition.Name,
            _ => null,
        };

    internal WorkflowReceiptPlan PrepareWorkflowReceipt(WorkerRecord worker, IWorkflowChildCompletionTransaction completion,
        CancellationToken cancellationToken)
    {
        var child = worker.WorkflowProvenance!;
        if (!this.catalog.TryGet(child.DefinitionName, out var workflow) ||
            !workflow.Definition.Coordination.IsDurable || !HasExactWorkflowRunIdentifier(worker.ToSnapshot(), child.RunId))
        {
            throw new WorkflowPersistenceConflictException(child.RunId);
        }

        var steps = WorkflowExecutionSupport.FlattenSteps(workflow.Steps);
        if (DispatchedWorkName(steps, child.StepName) != worker.Work.Definition.Name)
        {
            throw new WorkflowPersistenceConflictException(child.RunId);
        }

        if (!this.persistence.SupportsTransactionalReceipts)
        {
            throw new NotSupportedException("CompleteDurably for a workflow child requires ITransactionalWorkflowReceiptStore.");
        }

        var result = completion.Result ?? WorkExecutionResult.Success();
        if (result.HasErrors)
        {
            throw new InvalidOperationException("A failed result cannot complete a durable workflow child.");
        }

        foreach (var consumer in steps.OfType<DispatchEachWorkflowStepDefinition>()
            .Where(s => s.SourceStep.StepName == child.StepName))
        {
            WorkflowExecutionSupport.ValidateTransactionalOutput(consumer, result.Output);
        }

        var transaction = completion.WorkflowTransaction ??
            throw new InvalidOperationException("The workflow transaction is required for durable child completion.");
        var receipt = new WorkflowChildReceipt(worker.Id, child.StepName, worker.Work.Definition.Name,
            WorkerState.Completed, DateTimeOffset.UtcNow, result.Messages, result.Output);
        var fingerprint = this.Fingerprint(workflow);
        var persistence = this.persistence;
        return new WorkflowReceiptPlan(
            () => persistence.StageChildReceipt(child, fingerprint, receipt, transaction, cancellationToken),
            () => persistence.ReadCommittedChild(child, fingerprint, receipt));
    }

    internal async Task ObserveFinalWorkflowChild(
        WorkerSnapshot worker,
        CancellationToken cancellationToken,
        WorkQueueDurabilityLease? lease = null,
        bool stagedReceipt = false)
    {
        ArgumentNullException.ThrowIfNull(worker);

        var completionStatus = WorkerStateMachine.CompletionStatusFor(worker.State);
        if (completionStatus == WorkCompletionStatus.Invalid)
        {
            return;
        }

        if (!TryGetWorkflowProvenance(worker, out var provenance))
        {
            return;
        }

        this.catalog.TryGet(provenance.DefinitionName, out var workflow);
        var receipt = new WorkflowChildReceipt(
            worker.Id, provenance.StepName, worker.DefinitionName, worker.State,
            worker.StateChangedAt, worker.Messages, worker.Output);
        this.runs.TryGetValue(provenance.RunId, out var run);
        if (stagedReceipt && worker.State == WorkerState.Completed)
        {
            if (run is not null && run.StepContainsWorker(provenance.StepName, worker.Id))
            {
                await this.persistence.ObserveCommittedChild(run.Id, worker.Id);
                if (this.runs.ContainsKey(run.Id) && !this.recoveryPending.ContainsKey(run.Id))
                {
                    this.workflowEvents.StepUpdated(run.ToSnapshot(), provenance.StepName);
                    await this.TryAutoResumeBlockedRunSafely(run.Id);
                }
            }
            return;
        }

        if (lease is not null && workflow?.Definition.Coordination.IsDurable == true &&
            (run is null || !run.StepContainsWorker(provenance.StepName, worker.Id)))
        {
            if (!HasExactWorkflowRunIdentifier(worker, provenance.RunId))
                throw new WorkQueueDurabilityLeaseLostException(lease);

            await this.PublishRemoteChild(provenance, this.Fingerprint(workflow), receipt, lease);
            return;
        }

        if (run is null || !string.Equals(provenance.DefinitionName, run.DefinitionName, StringComparison.OrdinalIgnoreCase) ||
            !run.TryGetStepWorkerIds(provenance.StepName, out _))
        {
            return;
        }

        if (!run.StepContainsWorker(provenance.StepName, worker.Id))
        {
            if (!HasExactWorkflowRunIdentifier(worker, provenance.RunId))
            {
                return;
            }

            // Non-durable children begin execution as soon as queue acceptance completes. A fast child can
            // therefore finish just before the executor records its worker id against the workflow step.
            // Registration checks this flag. Recheck membership in case registration
            // finished between the first membership check and publication of the flag.
            this.pendingReceiptRegistrations[worker.Id] = 0;
            if (!run.StepContainsWorker(provenance.StepName, worker.Id))
            {
                return;
            }
        }

        this.pendingReceiptRegistrations.TryRemove(worker.Id, out _);
        await this.PersistWorkflowChildReceiptCoalesced(run, provenance.StepName, receipt, workflow, lease);

        if (this.recoveryPending.ContainsKey(run.Id) || !this.runs.ContainsKey(run.Id))
        {
            return;
        }

        if (worker.State == WorkerState.Canceled &&
            workflow is not null &&
            WorkflowExecutionSupport.ResolveCanceledChildBehavior(run, workflow, worker.Id) ==
                WorkflowCanceledChildBehavior.CancelWorkflow)
        {
            await this.ApplyCanceledChildWorkflowCancellation(run, workflow, cancellationToken);
        }

        await this.TryAutoResumeBlockedRunSafely(run.Id);
    }

    private async Task PublishRemoteChild(WorkflowProvenance child, string fingerprint,
        WorkflowChildReceipt receipt, WorkQueueDurabilityLease lease)
    {
        // The peer may have no local run or retention callback for this child.
        // Keep the original result and lease, releasing the parent gate between
        // attempts. Each attempt reads back before writing, including after a lost ack.
        var lifetime = this.GetExecutionLifetimeToken();
        var delay = AutoResumeRetryInitialDelay;
        while (true)
        {
            try
            {
                await this.persistence.PublishClaimedChild(child, fingerprint, receipt, lease);
                return;
            }
            catch (WorkflowPersistenceConflictException)
            {
                // SQL reports a replaced lease as a revision conflict. Readback
                // has already failed to confirm the result or a newer revision.
                throw new WorkQueueDurabilityLeaseLostException(lease);
            }
            catch (Exception error) when (error is TimeoutException or WorkPersistenceStoreUnavailableException)
            {
                this.logger.LogWarning(error,
                    "Retrying workflow receipt for remote child {WorkerId} in run {WorkflowRunId}.",
                    receipt.WorkerId.Value, child.RunId.Value);
                await Task.Delay(delay, lifetime);
                delay = NextAutoResumeRetryDelay(delay);
            }
        }
    }

    private async Task TryAutoResumeBlockedRunSafely(WorkflowRunId runId)
    {
        try
        {
            if (await this.TryAutoResumeBlockedRun(runId, CancellationToken.None) ==
                AutoResumeAttemptResult.Deferred)
            {
                this.ScheduleAutoResumeRetry(runId);
            }
        }
        catch (Exception exception) when (IsNonCriticalExecutionFailure(exception))
        {
            this.LogAutoResumeFailure(runId, exception);
            this.ScheduleAutoResumeRetry(runId);
        }
    }

    private void ScheduleAutoResumeRetry(WorkflowRunId runId)
    {
        while (true)
        {
            if (this.autoResumeRetries.TryGetValue(runId, out var existing))
            {
                existing.RequestRetry();
                // Recheck ownership after publishing the request so a retiring retry either
                // consumes it or this caller installs a successor after removal.
                if (this.autoResumeRetries.TryGetValue(runId, out var current) &&
                    ReferenceEquals(existing, current))
                {
                    _ = existing.Task.Value;
                    return;
                }

                continue;
            }

            var created = new AutoResumeRetryState(
                state => this.RetryAutoResumeBlockedRun(runId, state));
            created.RequestRetry();
            if (this.autoResumeRetries.TryAdd(runId, created))
            {
                _ = created.Task.Value;
                return;
            }
        }
    }

    private async Task RetryAutoResumeBlockedRun(
        WorkflowRunId runId,
        AutoResumeRetryState retryState)
    {
        var delay = AutoResumeRetryInitialDelay;
        var cancellationToken = this.GetExecutionLifetimeToken();
        try
        {
            retryState.ConsumeRetryRequest();
            while (this.runs.TryGetValue(runId, out var run) &&
                run.GetStatus() == WorkflowRunStatus.Blocked)
            {
                retryState.ConsumeRetryRequest();
                try
                {
                    await Task.Delay(delay, cancellationToken);
                    var result = await this.TryAutoResumeBlockedRun(runId, cancellationToken);
                    if (result != AutoResumeAttemptResult.Deferred)
                    {
                        return;
                    }

                    delay = NextAutoResumeRetryDelay(delay);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception exception) when (IsNonCriticalExecutionFailure(exception))
                {
                    this.LogAutoResumeFailure(runId, exception);
                    delay = NextAutoResumeRetryDelay(delay);
                }
            }
        }
        finally
        {
            // Remove this exact owner before consuming the handoff. A racing scheduler will
            // then either leave a request on this state or install the successor itself.
            this.autoResumeRetries.TryRemove(
                new KeyValuePair<WorkflowRunId, AutoResumeRetryState>(runId, retryState));
            if (retryState.ConsumeRetryRequest())
            {
                this.ScheduleAutoResumeRetry(runId);
            }
        }
    }

    private void LogAutoResumeFailure(WorkflowRunId runId, Exception exception)
        => this.logger.LogWarning(
            exception,
            "Workflow auto-resume processing failed for run {WorkflowRunId} in work system {WorkSystem}; retrying while the run remains blocked.",
            runId.Value,
            this.systemName ?? "default");

    private static TimeSpan NextAutoResumeRetryDelay(TimeSpan delay)
        => TimeSpan.FromMilliseconds(Math.Min(
            delay.TotalMilliseconds * 2,
            AutoResumeRetryMaximumDelay.TotalMilliseconds));

    private async Task PersistWorkflowChildReceiptCoalesced(
        WorkflowRunState run,
        string stepName,
        WorkflowChildReceipt receipt,
        RegisteredWorkflow? workflow,
        WorkQueueDurabilityLease? lease)
    {
        while (true)
        {
            var receiptPersistence = this.receiptPersistences.GetOrAdd(
                receipt.WorkerId,
                _ => new Lazy<Task>(
                    () => this.PersistWorkflowChildReceipt(run, stepName, receipt, workflow, lease),
                    LazyThreadSafetyMode.ExecutionAndPublication));
            try
            {
                await receiptPersistence.Value;
            }
            finally
            {
                if (this.receiptPersistences.TryGetValue(receipt.WorkerId, out var current) &&
                    ReferenceEquals(current, receiptPersistence))
                {
                    this.receiptPersistences.TryRemove(receipt.WorkerId, out _);
                }
            }

            if (run.TryGetChildReceipt(receipt.WorkerId, out var persistedReceipt) &&
                (persistedReceipt == receipt || persistedReceipt.CompletedAt >= receipt.CompletedAt))
            {
                return;
            }
        }
    }

    private async Task PersistWorkflowChildReceipt(
        WorkflowRunState run,
        string stepName,
        WorkflowChildReceipt receipt,
        RegisteredWorkflow? workflow,
        WorkQueueDurabilityLease? lease)
    {
        var isRetry = this.failedReceiptPersistences.ContainsKey(receipt.WorkerId);
        var changed = run.RecordChildReceipt(receipt, lease);
        try
        {
            if (workflow?.Definition.Coordination.IsDurable == true)
            {
                await this.persistence.UpsertRunCoalesced(
                    run.Id,
                    () => this.CreatePersistenceRecord(run),
                    CancellationToken.None);
            }

            this.failedReceiptPersistences.TryRemove(receipt.WorkerId, out _);
        }
        catch
        {
            this.failedReceiptPersistences[receipt.WorkerId] = 0;
            throw;
        }

        if ((changed || isRetry) && this.runs.ContainsKey(run.Id))
        {
            this.workflowEvents.StepUpdated(run.ToSnapshot(), stepName);
        }
    }

    private async Task ApplyCanceledChildWorkflowCancellation(
        WorkflowRunState run,
        RegisteredWorkflow workflow,
        CancellationToken cancellationToken)
    {
        if (run.GetStatus() == WorkflowRunStatus.Running &&
            this.controls.TryGetValue(run.Id, out var control))
        {
            control.RequestCancel();
        }

        if (this.cancellationsInProgress.ContainsKey(run.Id))
        {
            return;
        }

        var actionGate = this.ReferenceActionGate(run.Id);
        await actionGate.Sync.WaitAsync(CancellationToken.None);
        try
        {
            var status = run.GetStatus();
            if (status is not (WorkflowRunStatus.Running or WorkflowRunStatus.Blocked or WorkflowRunStatus.Paused) ||
                !this.cancellationsInProgress.TryAdd(run.Id, 0))
            {
                return;
            }

            try
            {
                var childCancellation = await WorkflowExecutionSupport.CancelOutstandingChildren(
                    run,
                    await this.createSession(run.RequestContext, cancellationToken),
                    this.getAuthoritativeWorker,
                    CancellationToken.None,
                    this.delegatedWorkers);
                if (!childCancellation.IsSuccessful)
                {
                    var blocked = run.Block(childCancellation.Messages);
                    if (workflow.Definition.Coordination.IsDurable)
                    {
                        await this.persistence.UpsertRun(run.Id, () => this.CreatePersistenceRecord(run), CancellationToken.None);
                    }

                    this.workflowEvents.Completion(blocked);
                    return;
                }

                var canceled = run.CreateFinalCompletion(WorkflowRunStatus.Canceled);
                if (await this.TryPersistAndSetFinalCompletion(
                    run,
                    canceled,
                    workflow.Definition.Coordination.IsDurable))
                {
                    this.workflowEvents.Completion(canceled);
                    await this.TryPurgeFinalRunIfChildrenGone(run, CancellationToken.None);
                }
            }
            finally
            {
                this.cancellationsInProgress.TryRemove(run.Id, out _);
            }
        }
        finally
        {
            actionGate.Sync.Release();
            this.ReleaseActionGate(run.Id, actionGate);
        }
    }

    private static bool ShouldCancelWorkflowForCanceledChild(
        WorkflowRunState run,
        RegisteredWorkflow workflow)
        => run.GetChildReceipts().Any(receipt =>
            receipt.CompletionStatus == WorkCompletionStatus.Canceled &&
            WorkflowExecutionSupport.ResolveCanceledChildBehavior(run, workflow, receipt.WorkerId) ==
                WorkflowCanceledChildBehavior.CancelWorkflow);

    private string Fingerprint(RegisteredWorkflow workflow)
        => this.definitionFingerprints.GetOrAdd(workflow.Definition.Name,
            static (_, registration) => WorkflowDefinitionFingerprint.Create(registration), workflow);

    internal async ValueTask<WorkflowClaimStatus> InspectChildClaim(
        WorkflowProvenance child, WorkerId id, string workName, bool firstClaim, CancellationToken token,
        WorkflowRunPersistenceRecord? observed = null)
    {
        if (!this.catalog.TryGet(child.DefinitionName, out var workflow) || !workflow.Definition.Coordination.IsDurable)
            return WorkflowClaimStatus.Incompatible;

        // A peer may have dispatched a different graph or failed our local run
        // for a definition mismatch since startup, even on a child's first lease.
        var fingerprint = this.Fingerprint(workflow);
        if (this.runs.TryGetValue(child.RunId, out var local))
        {
            if (local.DefinitionName != child.DefinitionName || local.DefinitionFingerprint != fingerprint)
                return WorkflowClaimStatus.Incompatible;
            if (this.HasSuccessfulReceipt(child, id, workName)) return WorkflowClaimStatus.AlreadyCompleted;
        }

        var saved = observed ?? await this.persistence.ReadRun(child.RunId, token);
        if (saved is null || saved.RunId != child.RunId || saved.WorkSystemName != this.systemName ||
            saved.DefinitionName != child.DefinitionName || saved.DefinitionFingerprint != fingerprint ||
            !WorkflowPersistenceCoordinator.IsDispatched(saved, child.StepName, id) ||
            saved.Status == WorkflowRunStatus.Failed && saved.Messages.Any(m => m.Code == "workable.workflow.definition_mismatch"))
            return WorkflowClaimStatus.Incompatible;

        if (!firstClaim && saved.ChildReceipts.Any(r => r.WorkerId == id && r.StepName == child.StepName &&
            r.DefinitionName == workName && r.State == WorkerState.Completed))
            return WorkflowClaimStatus.AlreadyCompleted;

        if (saved.Status == WorkflowRunStatus.Canceled)
        {
            // Withdrawal may have committed before the former owner could delete
            // its queue row. A receipt for a different dispatch is never authority.
            return saved.RunRevision.HasValue && !saved.ChildReceipts.Any(r => r.WorkerId == id &&
                (r.State != WorkerState.Canceled || r.StepName != child.StepName || r.DefinitionName != workName)) &&
                DispatchedWorkName(WorkflowExecutionSupport.FlattenSteps(workflow.Steps), child.StepName) == workName
                ? WorkflowClaimStatus.ParentCanceled : WorkflowClaimStatus.Incompatible;
        }
        return saved.PendingControlAction == nameof(WorkflowAction.Cancel)
            ? WorkflowClaimStatus.Incompatible : WorkflowClaimStatus.Compatible;
    }

    internal bool HasSuccessfulReceipt(WorkflowProvenance provenance, WorkerId workerId, string workName)
        => this.runs.TryGetValue(provenance.RunId, out var run) &&
            run.DefinitionName == provenance.DefinitionName &&
            run.TryGetChildReceipt(workerId, out var receipt) &&
            receipt.StepName == provenance.StepName &&
            receipt.DefinitionName == workName &&
            receipt.State == WorkerState.Completed &&
            !this.failedReceiptPersistences.ContainsKey(workerId) &&
            !this.receiptPersistences.ContainsKey(workerId);

    internal bool ShouldKeepWorkflowChildWorker(WorkerSnapshot worker)
    {
        ArgumentNullException.ThrowIfNull(worker);

        if (!TryGetWorkflowProvenance(worker, out var provenance) ||
            !this.runs.TryGetValue(provenance.RunId, out var run) ||
            !string.Equals(provenance.DefinitionName, run.DefinitionName, StringComparison.OrdinalIgnoreCase) ||
            !run.TryGetStepWorkerIds(provenance.StepName, out _))
        {
            return false;
        }

        if (this.pendingReceiptRegistrations.ContainsKey(worker.Id))
        {
            return !IsFinal(run.GetStatus());
        }

        if (!run.StepContainsWorker(provenance.StepName, worker.Id))
        {
            return false;
        }

        if (this.failedReceiptPersistences.ContainsKey(worker.Id) ||
            this.receiptPersistences.ContainsKey(worker.Id))
        {
            return true;
        }

        var status = run.GetStatus();
        if (IsFinal(status))
        {
            return false;
        }

        return !run.TryGetChildReceipt(worker.Id, out var receipt) ||
            receipt.CompletionStatus != WorkCompletionStatus.Completed;
    }

    internal bool ShouldRetryWorkflowChildFinalization(WorkerSnapshot worker)
    {
        ArgumentNullException.ThrowIfNull(worker);

        return (this.pendingReceiptRegistrations.ContainsKey(worker.Id) ||
                this.failedReceiptPersistences.ContainsKey(worker.Id)) &&
            TryGetWorkflowProvenance(worker, out var provenance) &&
            this.runs.TryGetValue(provenance.RunId, out var run) &&
            string.Equals(provenance.DefinitionName, run.DefinitionName, StringComparison.OrdinalIgnoreCase) &&
            run.StepContainsWorker(provenance.StepName, worker.Id);
    }

    internal async Task ObservePurgedWorkflowChild(
        WorkerSnapshot worker,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(worker);
        this.pendingReceiptRegistrations.TryRemove(worker.Id, out _);

        if (!TryGetWorkflowProvenance(worker, out var provenance) ||
            !this.runs.TryGetValue(provenance.RunId, out var run) ||
            !string.Equals(provenance.DefinitionName, run.DefinitionName, StringComparison.OrdinalIgnoreCase) ||
            !run.StepContainsWorker(provenance.StepName, worker.Id) ||
            !IsFinal(run.GetStatus()))
        {
            return;
        }

        await this.TryPurgeFinalRunIfChildrenGone(run, cancellationToken, worker.Id);
    }

    private async Task<WorkerSnapshot?> GetCompletedWorkerSnapshot(
        WorkerId workerId,
        CancellationToken cancellationToken)
    {
        var worker = await this.GetWorkerSnapshot(workerId, cancellationToken);
        return worker?.State == WorkerState.Completed
            ? worker
            : null;
    }

    private async Task<WorkerSnapshot?> GetWorkerSnapshot(
        WorkerId workerId,
        CancellationToken cancellationToken)
    {
        var worker = this.getAuthoritativeWorker is not null
            ? await this.getAuthoritativeWorker(workerId, cancellationToken)
            : await (await this.createSession(
                WorkRequestContext.Create(WorkInvocationChannel.InProcess),
                cancellationToken)).Query.Worker(workerId, cancellationToken);
        return worker;
    }

    private static bool IsSatisfiedForAutoResume(
        WorkflowRunState run,
        RegisteredWorkflow workflow,
        WorkerId workerId,
        WorkCompletionStatus completionStatus)
        => completionStatus == WorkCompletionStatus.Completed ||
            (completionStatus == WorkCompletionStatus.Canceled &&
                WorkflowExecutionSupport.ResolveCanceledChildBehavior(run, workflow, workerId) ==
                    WorkflowCanceledChildBehavior.Continue);

    private static bool IsFinal(WorkflowRunStatus status)
        => status is WorkflowRunStatus.Completed or WorkflowRunStatus.Failed or WorkflowRunStatus.Canceled;

    private static bool IsNonCriticalExecutionFailure(Exception exception)
        => exception is not (
            OutOfMemoryException or
            StackOverflowException or
            AccessViolationException or
            AppDomainUnloadedException or
            BadImageFormatException or
            CannotUnloadAppDomainException or
            ThreadAbortException or
            InvalidProgramException);

    private async Task TryPurgeFinalRunIfChildrenGone(
        WorkflowRunState run,
        CancellationToken cancellationToken,
        WorkerId? justPurgedWorkerId = null)
    {
        if (!IsFinal(run.GetStatus()))
        {
            return;
        }

        var workerIds = run.GetAllWorkerIds();
        IWorkSystemSession? session = null;
        if (this.getAuthoritativeWorker is null)
        {
            try
            {
                session = await this.createSession(
                    WorkRequestContext.Create(WorkInvocationChannel.InProcess),
                    cancellationToken);
            }
            catch (NotSupportedException)
            {
                return;
            }
        }

        var durableWorkerIds = new List<WorkerId>(workerIds.Count);
        foreach (var workerId in workerIds)
        {
            var snapshot = this.getAuthoritativeWorker is not null
                ? await this.getAuthoritativeWorker(workerId, cancellationToken)
                : await session!.Query.Worker(workerId, cancellationToken);
            if (snapshot is not null)
            {
                return;
            }

            if (justPurgedWorkerId != workerId)
            {
                durableWorkerIds.Add(workerId);
            }
        }

        if (durableWorkerIds.Count > 0 &&
            (await this.persistence.DurableWorkersExist(durableWorkerIds, cancellationToken)).Count > 0)
        {
            return;
        }

        if (this.runs.TryRemove(run.Id, out _))
        {
            this.AdvanceVersion();
        }
        if (this.catalog.TryGet(run.DefinitionName, out var workflow) &&
            workflow.Definition.Coordination.IsDurable)
        {
            await this.persistence.DeleteRun(run.Id, cancellationToken);
        }
    }

    private static bool ShouldPersistFinalState(
        WorkflowRunCompletion completion,
        WorkflowExecutionControl control)
        => completion.Status switch
        {
            WorkflowRunStatus.Canceled => control.CancelRequested || completion.CancelOutstandingChildren,
            WorkflowRunStatus.Completed => true,
            WorkflowRunStatus.Failed => true,
            _ => false,
        };

    private static bool TryGetWorkflowProvenance(
        WorkerSnapshot worker,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out WorkflowProvenance? provenance)
    {
        provenance = worker.WorkflowProvenance;
        if (provenance is null ||
            string.IsNullOrWhiteSpace(provenance.DefinitionName) ||
            string.IsNullOrWhiteSpace(provenance.StepName))
        {
            provenance = null;
            return false;
        }

        return true;
    }

    private static bool HasExactWorkflowRunIdentifier(WorkerSnapshot worker, WorkflowRunId runId)
    {
        var runIdentifiers = worker.Identifiers
            .Where(static identifier => WorkflowProvenanceRules.IsRunIdentifier(identifier.Type))
            .ToArray();
        return runIdentifiers.Length == 1 &&
            string.Equals(runIdentifiers[0].Value, runId.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    private async ValueTask<WorkflowOperationAuthorization> ResolveOperationAuthorization(
        RegisteredWorkflow workflow,
        WorkRequestContext requestContext,
        WorkOperateAction? action,
        string? targetId,
        WorkInput? input,
        CancellationToken cancellationToken)
    {
        if (!this.requiresAuthorization)
        {
            return new(
                CanDiscover: true,
                CanRead: true,
                WorkOperateAuthorizationDecision.Allow(),
                Authorization: null);
        }

        var groups = await this.groupResolver.GetGroups(requestContext, this.systemName, cancellationToken);
        var systemAuthorization = new WorkSystemAuthorizationEvaluator(this.systemAuthorizationConfiguration, groups);
        var isKnownAuthenticatedActor = requestContext.IsAuthenticated && requestContext.Actor.IsKnown;
        var canOperateAll = systemAuthorization.HasOperateAllWorkAccess();
        var canDiscover = systemAuthorization.HasReadAllWorkAccess() ||
            canOperateAll ||
            workflow.Definition.Authorization.CanDiscover(groups, isKnownAuthenticatedActor);
        var canRead = systemAuthorization.HasReadAllWorkAccess() ||
            workflow.Definition.Authorization.CanRead(groups, isKnownAuthenticatedActor);
        var decision = canOperateAll
            ? WorkOperateAuthorizationDecision.Allow()
            : !workflow.Definition.Authorization.CanOperate(groups, isKnownAuthenticatedActor)
                ? WorkOperateAuthorizationDecision.Deny()
                : action is null
                    ? workflow.OperateAuthorization.EvaluateQueue(
                        groups,
                        isKnownAuthenticatedActor,
                        workflow.AuthorizationDefinition,
                        input,
                        options: null,
                        requestContext)
                    : workflow.OperateAuthorization.EvaluateWorkerAction(
                        groups,
                        isKnownAuthenticatedActor,
                        workflow.AuthorizationDefinition,
                        targetId ?? throw new InvalidOperationException("Workflow actions require a run id."),
                        input,
                        action.Value,
                        requestContext);
        var authorization = requestContext.Authorization is { Scope: { } scope } snapshot &&
            snapshot.Actor == requestContext.Actor &&
            scope.IsForSystem(this.systemName)
            ? snapshot
            : WorkAuthorizationSnapshot.CreateForSystem(
                this.systemName,
                requestContext.Actor,
                groups,
                readableDefinitionIds: null,
                isAuthenticated: requestContext.IsAuthenticated);
        return new(canDiscover, canRead, decision, authorization);
    }

    private static WorkOperateAction ToOperateAction(WorkflowAction action)
        => action switch
        {
            WorkflowAction.Start => WorkOperateAction.Start,
            WorkflowAction.Pause => WorkOperateAction.Pause,
            WorkflowAction.Cancel => WorkOperateAction.Cancel,
            _ => throw new InvalidOperationException($"Unsupported workflow action '{action}'."),
        };

    private async ValueTask<IWorkSystemSession> CreateControlSession(WorkRequestContext requestContext)
    {
        using var timeout = new CancellationTokenSource(ControlSessionTimeout);
        return await this.createSession(requestContext, timeout.Token).AsTask().WaitAsync(timeout.Token);
    }

    private async ValueTask<bool> CanRead(
        WorkflowDefinition definition,
        WorkRequestContext requestContext,
        CancellationToken cancellationToken)
    {
        if (!this.requiresAuthorization)
        {
            return true;
        }

        var groups = await this.groupResolver.GetGroups(requestContext, this.systemName, cancellationToken);
        var systemAuthorization = new WorkSystemAuthorizationEvaluator(this.systemAuthorizationConfiguration, groups);
        return systemAuthorization.HasReadAllWorkAccess() ||
            definition.Authorization.CanRead(groups, requestContext.IsAuthenticated && requestContext.Actor.IsKnown);
    }

    private WorkflowActionGate ReferenceActionGate(WorkflowRunId runId)
    {
        lock (this.actionGatesSync)
        {
            if (!this.actionGates.TryGetValue(runId, out var gate))
            {
                gate = new WorkflowActionGate();
                this.actionGates[runId] = gate;
            }

            gate.References++;
            return gate;
        }
    }

    private void ReleaseActionGate(WorkflowRunId runId, WorkflowActionGate gate)
    {
        lock (this.actionGatesSync)
        {
            gate.References--;
            if (gate.References == 0)
            {
                this.actionGates.Remove(runId);
            }
        }
    }

    private IReadOnlyList<WorkMessage> ValidateDispatchDurability(RegisteredWorkflow workflow)
    {
        var isDurable = workflow.Definition.Coordination.IsDurable;
        if (isDurable && this.persistence.SupportsTransactionalReceipts) return [];

        var messages = new List<WorkMessage>();
        foreach (var step in WorkflowExecutionSupport.FlattenSteps(workflow.Steps))
        {
            var work = step switch
            {
                DispatchWorkflowStepDefinition dispatch => dispatch.WorkDefinition,
                DispatchEachWorkflowStepDefinition each => each.WorkDefinition,
                _ => null,
            };
            if (work is null || this.getRegisteredWork(work.Name) is not { } registered) continue;

            var coordination = registered.DefaultRuntimePlan.Configuration.Coordination;
            if (isDurable && coordination.Durability.CompleteDurably)
            {
                return [WorkMessage.Error("workable.workflow.transactional_receipts_required",
                    $"Step '{step.Name}' uses CompleteDurably and requires ITransactionalWorkflowReceiptStore.",
                    "workflow.coordination")];
            }
            if (!isDurable && coordination.IsDurabilityEnabled)
            {
                messages.Add(WorkMessage.Error(
                    "workable.workflow.child_durability_requires_durable_workflow",
                    $"Workflow '{workflow.Definition.Name}' cannot dispatch durably queued work '{work.Name}' from step '{step.Name}' unless the workflow itself is durable.",
                    "workflow.coordination"));
            }
        }

        return messages;
    }

    private readonly record struct WorkflowOperationAuthorization(
        bool CanDiscover,
        bool CanRead,
        WorkOperateAuthorizationDecision Decision,
        WorkAuthorizationSnapshot? Authorization)
    {
        public bool IsAllowed => this.Decision.IsAllowed;

        public WorkflowActionOutcome Filter(WorkflowActionOutcome outcome)
            => this.CanRead || outcome.Run is null
                ? outcome
                : outcome with { Run = null };
    }

    private sealed class WorkflowExecutionControl : IDisposable
    {
        private readonly CancellationTokenSource cancellation;
        private int pauseRequested;
        private int cancelRequested;
        private WorkRequestContext? cancellationRequestContext;

        public WorkflowExecutionControl(CancellationToken lifetimeToken)
        {
            this.cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
        }

        public CancellationToken Token => this.cancellation.Token;

        public bool PauseRequested => Volatile.Read(ref this.pauseRequested) == 1;

        public bool CancelRequested => Volatile.Read(ref this.cancelRequested) == 1;

        public WorkRequestContext? CancellationRequestContext => Volatile.Read(ref this.cancellationRequestContext);

        public void RequestPause()
        {
            Interlocked.Exchange(ref this.pauseRequested, 1);
            this.cancellation.Cancel();
        }

        public void RequestCancel()
            => this.RequestCancelCore(requestContext: null);

        public void RequestCancelWithContext(WorkRequestContext requestContext)
        {
            ArgumentNullException.ThrowIfNull(requestContext);
            this.RequestCancelCore(requestContext);
        }

        private void RequestCancelCore(WorkRequestContext? requestContext)
        {
            if (requestContext is not null)
            {
                Volatile.Write(ref this.cancellationRequestContext, requestContext.WithoutAuthorization());
            }

            Interlocked.Exchange(ref this.cancelRequested, 1);
            this.cancellation.Cancel();
        }

        public void Dispose()
        {
            this.cancellation.Dispose();
        }
    }

    private enum AutoResumeAttemptResult
    {
        NotEligible,
        Deferred,
        Resumed,
    }

    private sealed class AutoResumeRetryState
    {
        private int retryRequested;

        public AutoResumeRetryState(Func<AutoResumeRetryState, Task> createTask)
        {
            this.Task = new Lazy<Task>(
                () => createTask(this),
                LazyThreadSafetyMode.ExecutionAndPublication);
        }

        public Lazy<Task> Task { get; }

        public void RequestRetry()
            => Interlocked.Exchange(ref this.retryRequested, 1);

        public bool ConsumeRetryRequest()
            => Interlocked.Exchange(ref this.retryRequested, 0) == 1;
    }

    private sealed class WorkflowActionGate
    {
        public SemaphoreSlim Sync { get; } = new(1, 1);

        public int References { get; set; }
    }

    private static void ApplyControlRequest(
        WorkflowExecutionControl control,
        WorkflowAction action,
        WorkRequestContext? requestContext)
    {
        if (action == WorkflowAction.Cancel)
        {
            if (requestContext is null)
            {
                control.RequestCancel();
            }
            else
            {
                control.RequestCancelWithContext(requestContext);
            }

            return;
        }

        control.RequestPause();
    }
}
