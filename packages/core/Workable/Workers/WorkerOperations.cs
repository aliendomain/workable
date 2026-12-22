using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Workable;
internal sealed class WorkerOperations :
    IWorkerOperations,
    IAuthoritativeWorkerBulkCandidateSource,
    IDisposable
{
    private readonly WorkSystemCatalog catalog;
    private readonly Func<WorkSystemState> getSystemState;
    private readonly WorkerEventPublisher workerEvents;
    private readonly WorkerIterationTransitionCoordinator iterationTransitions;
    private readonly ConfiguredWorkerExecutionStrategy executionStrategy;
    private readonly WorkerExecutionCompletionRecorder completionRecorder;
    private readonly ConcurrentDictionary<WorkerId, WorkerRecord> workers = [];
    private readonly WorkerIndex index = new();
    private readonly WorkerPersistenceCoordinator persistence;
    private readonly WorkIterationStatusStream iterationStatusStream;
    private readonly ConcurrentDictionary<WorkerIterationReference, WorkCompletionStatus> iterationStatuses = [];
    private readonly ConcurrentDictionary<WorkerId, byte> finalizationInProgress = [];
    private int workflowFinalizations;
    private TaskCompletionSource? workflowFinalizationsDrained;
    private readonly InMemoryWorkMetricsSink metrics;
    private readonly IWorkSystemReadModelStore readModel;
    private readonly Lock lifecycleSync = new();
    private readonly List<CancellationTokenSource> retiredSystemExecutionLifetimes = [];
    private readonly WorkerDispatcher dispatcher;
    private readonly WorkConcurrencyCoordinator concurrency;
    private readonly FailedWorkerAutoCancelScheduler failedWorkerAutoCancel;
    private readonly WorkerRetentionScheduler retention;
    private Func<WorkerSnapshot, CancellationToken, WorkQueueDurabilityLease?, bool, Task>? workflowChildFinalizationObserver;
    private Func<WorkerSnapshot, bool>? workflowChildFinalizationRetryGuard;
    private Func<WorkerSnapshot, bool>? workflowChildRetentionGuard;
    private Func<WorkerSnapshot, CancellationToken, Task>? workflowChildPurgedObserver;
    private readonly TimeSpan shutdownGracePeriod;
    private readonly WorkSystemCapacityConfiguration capacity;
    private readonly WorkSystemQueueDiagnosticsTracker queueDiagnostics;
    private readonly WorkProfileCaptureRuleStore profileCaptureRules;
    private readonly ILogger logger;
    private readonly bool persistenceStoreAvailable;
    private readonly IWorkLifecycleStore? lifecycle;
    private readonly WorkApprovalHistoryOptions approvalHistory;
    private readonly string? logicalName;
    private readonly WorkExecutionDiagnosticsCoordinator? executionDiagnostics;
    private CancellationTokenSource systemExecutionLifetime = new();
    private Task workflowCancellationTask = Task.CompletedTask;
    private volatile bool acceptingWork;
    private long workerCount;
    private long finalWorkerCount;
    private readonly ConcurrentDictionary<WorkerId, byte> finalCapacityWorkers = [];

    internal WorkerOperations(
        WorkSystemCatalog catalog,
        Func<WorkSystemState> getSystemState,
        WorkSystemId workSystemId,
        string? workSystemName,
        IServiceProvider rootServices,
        WorkEventStream events,
        WorkIterationStatusStream iterationStatusStream,
        IWorkSystemReadModelStore readModel,
        IReadOnlyList<WorkExceptionClassifier> systemExceptionClassifiers,
        IReadOnlyList<WorkExceptionClassifier> globalExceptionClassifiers,
        TimeSpan shutdownGracePeriod,
        WorkSystemRetentionConfiguration retentionConfiguration,
        WorkSystemCapacityConfiguration capacity,
        WorkSystemProfilingConfiguration profilingConfiguration,
        WorkProfileCaptureRuleStore profileCaptureRules,
        InMemoryWorkMetricsSink metrics,
        WorkSystemQueueDiagnosticsTracker queueDiagnostics,
        WorkSystemIdempotencyDiagnosticsTracker idempotencyDiagnostics,
        IWorkPersistenceStore? persistenceStore,
        WorkExecutionDiagnosticsCoordinator? executionDiagnostics,
        Func<WorkerRecord, IChildWorkQueueService>? childQueueFactory = null)
    {
        this.catalog = catalog;
        this.getSystemState = getSystemState;
        this.iterationStatusStream = iterationStatusStream;
        this.shutdownGracePeriod = shutdownGracePeriod;
        this.capacity = capacity;
        this.profileCaptureRules = profileCaptureRules;
        this.metrics = metrics;
        this.queueDiagnostics = queueDiagnostics;
        this.persistenceStoreAvailable = persistenceStore is not null;
        this.lifecycle = persistenceStore as IWorkLifecycleStore;
        this.logicalName = workSystemName;
        this.executionDiagnostics = executionDiagnostics;
        this.readModel = readModel;
        this.concurrency = new WorkConcurrencyCoordinator();
        var persistenceLogger = rootServices.GetService<ILoggerFactory>()?.CreateLogger("Workable.Persistence");
        var durabilityOptions = rootServices.GetService<WorkQueueDurabilityRuntimeOptions>() ??
            WorkQueueDurabilityRuntimeOptions.Default;
        this.approvalHistory = durabilityOptions.ApprovalHistory;
        ArgumentNullException.ThrowIfNull(this.approvalHistory.Retention);
        this.persistence = new WorkerPersistenceCoordinator(
            catalog,
            this.workers,
            this.index,
            this.concurrency,
            workSystemId,
            workSystemName,
            persistenceStore,
            idempotencyDiagnostics,
            this.IsAcceptingWork,
            this.GetSystemExecutionLifetimeToken,
            this.AcceptWorkerIntoMemory,
            this.GetTrackedWorker,
            this.OnPersistedWorkerMaterialized,
            this.InterruptWorker,
            this.ForgetWorkerAfterLeaseLoss,
            persistenceLogger,
            durabilityOptions);
        this.workerEvents = new WorkerEventPublisher(workSystemId, workSystemName, events, this.SynchronizeWorkerIfTracked, readModel);
        this.logger = rootServices.GetService<ILoggerFactory>()?.CreateLogger("Workable.WorkerExecution")
            ?? NullLogger.Instance;
        var invoker = new WorkerExecutionInvoker(
            workSystemId,
            workSystemName,
            rootServices,
            this.persistence,
            this.workerEvents,
            this.AddIdentifier,
            new WorkInitializationExecutor(rootServices),
            iterationStatuses: iterationStatusStream,
            profilingConfiguration: profilingConfiguration,
            executionDiagnostics: executionDiagnostics,
            childQueueFactory: childQueueFactory);
        var exceptionHandler = new WorkerExecutionExceptionHandler(
            new WorkExceptionClassifierChain(systemExceptionClassifiers, globalExceptionClassifiers, this.logger),
            this.logger);
        var attemptRunner = new WorkerExecutionAttemptRunner(invoker, exceptionHandler);
        this.completionRecorder = new WorkerExecutionCompletionRecorder(this.workerEvents);
        this.iterationTransitions = new WorkerIterationTransitionCoordinator(this.workerEvents);
        var runOnce = new RunOnceWorkerExecutionStrategy(
            attemptRunner,
            this.completionRecorder);
        var transientRetry = new TransientRetryWorkerExecutionStrategy(
            attemptRunner,
            this.completionRecorder,
            this.workerEvents,
            this.iterationTransitions);
        var recurring = new RecurringWorkerExecutionStrategy(
            attemptRunner,
            this.completionRecorder,
            this.workerEvents,
            this.iterationTransitions);
        this.executionStrategy = new ConfiguredWorkerExecutionStrategy(runOnce, transientRetry, recurring);
        this.dispatcher = new WorkerDispatcher(this.DispatchQueuedWorker);
        var failedWorkerLogger = rootServices.GetService<ILoggerFactory>()?.CreateLogger("Workable.FailedWorkerHandling");
        this.failedWorkerAutoCancel = new FailedWorkerAutoCancelScheduler(this.AutoCancelFailedWorkers, failedWorkerLogger);
        this.retention = new WorkerRetentionScheduler(this.index, retentionConfiguration, this.PurgeFinalWorkersForRetention);
    }

    internal WorkSystemRetentionDiagnostics RetentionDiagnostics => this.retention.Diagnostics;

    internal WorkSystemConcurrencyDiagnostics ConcurrencyDiagnostics => this.concurrency.Diagnostics;

    internal WorkSystemDurabilityDiagnostics DurabilityDiagnostics => this.persistence.DurabilityDiagnostics;

    internal WorkSystemIdempotencyDiagnostics IdempotencyDiagnostics => this.persistence.IdempotencyDiagnostics;

    internal void SetCompletionObserver(Action<WorkerRecord, WorkCompletionStatus>? observer)
        => this.workerEvents.CompletionObserved = observer;

    internal void SetWorkflowReceiptWriter(PrepareWorkflowReceipt prepare)
        => this.persistence.PrepareReceipt = prepare;

    internal void SetWorkflowClaimInspector(InspectWorkflowClaim inspect)
        => this.persistence.InspectClaim = inspect;

    internal void SetWorkflowChildFinalizationObserver(Func<WorkerSnapshot, CancellationToken, WorkQueueDurabilityLease?, bool, Task>? observer)
        => this.workflowChildFinalizationObserver = observer;

    internal void SetWorkflowChildFinalizationRetryGuard(Func<WorkerSnapshot, bool>? guard)
        => this.workflowChildFinalizationRetryGuard = guard;

    internal void SetWorkflowChildRetentionGuard(Func<WorkerSnapshot, bool>? guard)
        => this.workflowChildRetentionGuard = guard;

    internal void SetWorkflowChildPurgedObserver(Func<WorkerSnapshot, CancellationToken, Task>? observer)
        => this.workflowChildPurgedObserver = observer;

    internal async Task<IWorkerHandle> CreateWorker(
        RegisteredWork registeredWork,
        WorkInput? input,
        WorkerOptions? options,
        WorkRequestContext requestContext,
        CancellationToken cancellationToken,
        WorkflowProvenance? workflowProvenance = null)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!this.TryAcceptWork(out var rejection))
        {
            return this.RejectQueue(rejection);
        }

        var storedRequestContext = requestContext.WithoutAuthorization();

        var workerId = WorkerId.New();
        using var fullCaptureRule = this.profileCaptureRules.TryAcquire(
            registeredWork.Definition.Name,
            storedRequestContext);
        var effectiveOptions = fullCaptureRule is null
            ? options
            : ForceFullProfileCapture(options);
        var runtimePlan = effectiveOptions is null
            ? registeredWork.DefaultRuntimePlan
            : RegisteredWorkRuntimePlan.Create(registeredWork.Definition, effectiveOptions);
        var runtimeValidation = this.ValidateRuntimePlan(runtimePlan, input);
        if (runtimeValidation is not null)
        {
            return this.RejectQueue(runtimeValidation);
        }

        var acceptance = await this.persistence.AcceptQueuedWorker(
            workerId,
            registeredWork,
            input,
            runtimePlan,
            storedRequestContext,
            DateTimeOffset.UtcNow,
            cancellationToken,
            workflowProvenance);

        if (!acceptance.Outcome.IsAccepted)
        {
            return this.RejectQueue(acceptance.Outcome);
        }

        fullCaptureRule?.Commit();

        if (acceptance.Handle is { } durableHandle)
        {
            return durableHandle;
        }

        var record = acceptance.Worker ?? throw new InvalidOperationException("Accepted queue operation did not include a worker.");

        this.workerEvents.Queued(record);
        var handle = new WorkerHandle(acceptance.Outcome, record);

        if (acceptance.ShouldScheduleStart)
        {
            this.ScheduleStart(record);
        }

        if (acceptance.ShouldDrainQueuedWorkers)
        {
            this.ScheduleConcurrencyDrain(registeredWork.Definition.Id);
        }

        await WaitForStartPolicy(record, runtimePlan.StartPolicy, cancellationToken);
        return handle;
    }

    internal WorkQueueOutcome? ValidateScheduledWorker(
        RegisteredWork registeredWork,
        WorkInput? input,
        WorkerOptions? options)
    {
        var runtimePlan = options is null
            ? registeredWork.DefaultRuntimePlan
            : RegisteredWorkRuntimePlan.Create(registeredWork.Definition, options);
        return this.ValidateRuntimePlan(runtimePlan, input);
    }

    private WorkQueueOutcome? ValidateRuntimePlan(
        RegisteredWorkRuntimePlan runtimePlan,
        WorkInput? input)
    {
        if (runtimePlan.ConfigurationErrors.Count > 0)
        {
            return WorkQueueOutcome.Invalid(runtimePlan.ConfigurationErrors);
        }

        if (runtimePlan.Configuration.Lifecycle.IsEnabled && this.lifecycle is null)
        {
            return WorkQueueOutcome.Invalid([WorkMessage.Error("workable.lifecycle.provider_required",
                "The persistence provider must support IWorkLifecycleStore.")]);
        }

        var persistenceStoreErrors = WorkConfigurationValidator.ValidatePersistenceStore(
            runtimePlan.Configuration,
            this.persistenceStoreAvailable);
        if (persistenceStoreErrors.Count > 0)
        {
            return WorkQueueOutcome.Invalid(persistenceStoreErrors);
        }

        if (this.executionDiagnostics is null &&
            runtimePlan.Configuration.ExecutionDiagnostics.IsEnabled == true)
        {
            return WorkQueueOutcome.Invalid(
                WorkConfigurationValidator.ValidateExecutionDiagnosticsRepository(
                    runtimePlan.Configuration,
                    repositoryAvailable: false));
        }

        var concurrencyInputErrors = WorkConfigurationValidator.ValidateConcurrencyInput(
            coordination: runtimePlan.Configuration.Coordination,
            input: input);
        return concurrencyInputErrors.Count > 0
            ? WorkQueueOutcome.Invalid(concurrencyInputErrors)
            : null;
    }

    private static WorkerOptions ForceFullProfileCapture(WorkerOptions? options)
        => ForceProfileCapture(options, WorkProfileCaptureMode.Full);

    private static WorkerOptions ForceProfileCapture(
        WorkerOptions? options,
        WorkProfileCaptureMode captureMode)
        => (options ?? WorkerOptions.Default) with
        {
            ProfilingEnabled = true,
            ProfilingCaptureMode = captureMode,
        };

    internal IWorkerHandle RejectQueue(WorkQueueOutcome rejection)
    {
        this.queueDiagnostics.RecordRejected(rejection);
        return WorkerHandle.Rejected(rejection);
    }

    private bool TryAcceptWork([NotNullWhen(false)] out WorkQueueOutcome? rejection)
    {
        lock (this.lifecycleSync)
        {
            var systemState = this.getSystemState();
            if (systemState is WorkSystemState.Stopping)
            {
                rejection = WorkQueueOutcome.Invalid(
                    [WorkMessage.Warning(
                        "workable.system.stopping",
                        "Workable is stopping and is not accepting new work.",
                        "system")]);
                return false;
            }

            if (systemState is not WorkSystemState.Started)
            {
                rejection = WorkQueueOutcome.Invalid(
                    [WorkMessage.Warning(
                        "workable.system.not_started",
                        $"Workable is '{systemState}' and is not accepting new work.",
                        "system")]);
                return false;
            }

            if (!this.acceptingWork)
            {
                rejection = WorkQueueOutcome.Invalid(
                    [WorkMessage.Warning(
                        "workable.system.stopping",
                        "Workable is stopping and is not accepting new work.",
                        "system")]);
                return false;
            }
        }

        if (this.GetNonFinalWorkerCount() >= this.capacity.MaximumWorkers)
        {
            rejection = WorkQueueOutcome.Invalid(
                [WorkMessage.Warning(
                    "workable.system.capacity_reached",
                    $"Workable has reached the configured maximum non-final worker count of {this.capacity.MaximumWorkers}.",
                    "system.capacity.maximumWorkers")]);
            return false;
        }

        rejection = null;
        return true;
    }

    private void RegisterIterationIfTracked(WorkerReadModelIterationUpdate iteration)
    {
        if (this.workers.ContainsKey(iteration.Worker.Id))
        {
            if (this.executionDiagnostics is not null &&
                this.workers.TryGetValue(iteration.Worker.Id, out var worker))
            {
                this.executionDiagnostics.ObserveIteration(worker, iteration.Snapshot);
            }

            var reference = iteration.Iteration.Reference;
            this.iterationStatusStream.Begin(reference, iteration.Worker.DefinitionName);
            if (this.TryRecordIterationStatus(reference, iteration.Iteration.Status))
            {
                this.metrics.IterationRecorded(iteration.Iteration.DefinitionId, iteration.Snapshot);
            }

            this.readModel.RecordIteration(iteration);
            if (iteration.Iteration.Status.IsFinal())
            {
                this.iterationStatusStream.Complete(new WorkIterationStatusCompletion(
                    reference.WorkerId,
                    iteration.Worker.Revision,
                    iteration.Worker.State,
                    iteration.Snapshot,
                    iteration.CancellationOrigin));
            }
        }
    }

    private void ForgetIterationIfTracked(WorkerIterationReference iteration)
    {
        if (this.workers.ContainsKey(iteration.WorkerId))
        {
            this.iterationStatuses.TryRemove(iteration, out _);
            this.iterationStatusStream.Forget(iteration);
            this.readModel.ForgetIteration(iteration);
        }
    }

    private bool TryRecordIterationStatus(
        WorkerIterationReference reference,
        WorkCompletionStatus status)
    {
        while (true)
        {
            if (!this.iterationStatuses.TryGetValue(reference, out var existing))
            {
                if (this.iterationStatuses.TryAdd(reference, status))
                {
                    return true;
                }

                continue;
            }

            if (existing == status)
            {
                return false;
            }

            if (this.iterationStatuses.TryUpdate(reference, status, existing))
            {
                return true;
            }
        }
    }

    private void AddIdentifier(WorkerRecord worker, WorkIdentifier _)
    {
        this.readModel.RecordWorker(worker.ToReadModelWorker());
    }

    private void AttachIndexCallbacks(WorkerRecord worker)
    {
        worker.IterationRecorded = this.RegisterIterationIfTracked;
        worker.IterationForgotten = this.ForgetIterationIfTracked;
    }

    internal TimeProvider DeadlineClock { get; set; } = TimeProvider.System;

    private void AcceptWorkerIntoMemory(WorkerRecord worker)
    {
        worker.DeadlineClock = this.DeadlineClock;
        this.AttachIndexCallbacks(worker);
        this.TrackWorker(worker);
        this.index.Register(worker);
    }

    private void SynchronizeWorkerIfTracked(WorkerRecord worker)
    {
        if (this.workers.ContainsKey(worker.Id))
        {
            this.index.Synchronize(worker);
        }
    }

    internal async Task StartDispatching(CancellationToken cancellationToken)
    {
        await this.PrepareDispatching(cancellationToken);
        this.StartPreparedWorkerExecution();
        this.StartPreparedBackgroundTasks();
    }

    internal async Task PrepareDispatching(CancellationToken cancellationToken)
    {
        lock (this.lifecycleSync)
        {
            if (this.systemExecutionLifetime.IsCancellationRequested)
            {
                this.retiredSystemExecutionLifetimes.Add(this.systemExecutionLifetime);
                this.systemExecutionLifetime = new CancellationTokenSource();
            }

            this.acceptingWork = true;
        }

        await this.persistence.InitializeAndDrain(
            [.. this.catalog.RegisteredWork.Select(work => work.Definition)],
            cancellationToken);
    }

    internal void StartPreparedWorkerExecution()
        => this.dispatcher.Start(this.GetSystemExecutionLifetimeToken());

    internal void StartPreparedBackgroundTasks()
    {
        this.failedWorkerAutoCancel.Start();
        this.retention.Start();
        this.persistence.StartBackgroundTasks();
        if (this.persistenceStoreAvailable && this.persistence.InspectClaim is { } inspect)
            this.workflowCancellationTask = this.WatchWorkflowCancellations(inspect, this.GetSystemExecutionLifetimeToken());
    }

    internal Task<WorkSystemStopResult> StopDispatching(CancellationToken cancellationToken)
        => this.StopDispatching(
            new WorkRequestContext(WorkOrigin.Create(WorkInvocationChannel.InProcess)),
            cancellationToken);

    internal async Task<WorkSystemStopResult> StopDispatching(
        WorkRequestContext requestContext,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(requestContext);

        lock (this.lifecycleSync)
        {
            this.acceptingWork = false;
        }

        this.persistence.CloseClaims();
        var interruptedWorkers = this.InterruptActiveForSystemStop();
        await this.dispatcher.Stop(cancellationToken);
        await this.failedWorkerAutoCancel.Stop(cancellationToken);
        await this.retention.Stop(cancellationToken);
        await this.WaitForInterruptedWorkers(interruptedWorkers, cancellationToken);
        var forceInterruptedWorkers = this.ForceInterruptRemaining(interruptedWorkers);
        lock (this.lifecycleSync)
        {
            this.systemExecutionLifetime.Cancel();
        }

        await this.workflowCancellationTask.WaitAsync(cancellationToken);
        // A terminal workflow child no longer participates in interruption.
        // Its receipt must finish before we flush the resulting queue deletion.
        Task drain;
        lock (this.lifecycleSync)
        {
            drain = this.workflowFinalizations == 0
                ? Task.CompletedTask
                : (this.workflowFinalizationsDrained ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
        await drain.WaitAsync(cancellationToken);
        await this.persistence.StopBackgroundTasks(cancellationToken);
        this.ClearWorkerMemory();
        return new WorkSystemStopResult(forceInterruptedWorkers)
        {
            CancellationRequestedWorkers = [.. interruptedWorkers.Select(worker => worker.ToSnapshot())],
            CancellationRequestedWorkerSummaries = [.. interruptedWorkers
                .Select(worker => WorkSystemShutdownWorker.From(worker.ToSnapshot()))],
            ForceInterruptedWorkerSummaries = [.. forceInterruptedWorkers
                .Select(WorkSystemShutdownWorker.From)],
            ShutdownGracePeriod = this.shutdownGracePeriod,
        };
    }

    public Task<WorkerSnapshot?> Get(WorkerId workerId, CancellationToken cancellationToken = default)
        => this.GetAuthoritative(workerId, cancellationToken);

    internal Task<WorkerSnapshot?> GetAuthoritative(WorkerId workerId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(this.workers.TryGetValue(workerId, out var worker)
            ? worker.ToSnapshot()
            : null);
    }

    internal async Task WaitForSuccessfulFinalization(WorkerId workerId, CancellationToken cancellationToken)
    {
        if (this.workers.TryGetValue(workerId, out var worker) && worker.State == WorkerState.Completed)
        {
            await worker.WaitForCompletion(cancellationToken);
        }
    }

    internal IWorkerHandle CreateHandle(WorkerId workerId)
        => this.persistence.CreateHandle(
            WorkQueueOutcome.Accepted(workerId),
            this.GetTrackedWorker);

    internal void NotifyDurableWorkAvailable()
        => this.persistence.NotifyDurableWorkAvailable();

    internal Task<WorkerIterationSnapshot?> GetIterationAuthoritative(
        WorkerIterationReference iteration,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(this.workers.TryGetValue(iteration.WorkerId, out var worker)
            ? worker.GetIterationSnapshot(iteration.Sequence)
            : null);
    }

    public Task<IReadOnlyList<WorkerSnapshot>> List(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(CreateSnapshotList(this.workers.Values));
    }

    public Task<IReadOnlyList<WorkerSnapshot>> List(WorkSubjectId subjectId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(this.GetSubjectWorkersLocked(subjectId));
    }

    public Task<IReadOnlyList<WorkerSnapshot>> List(
        WorkDefinitionId definitionId,
        WorkSubjectId subjectId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(this.GetSubjectWorkersLocked(definitionId, subjectId));
    }

    public Task<WorkActionOutcome> Execute(
        WorkerVersion worker,
        WorkAction action,
        CancellationToken cancellationToken = default)
        => this.Execute(worker, new WorkerActionRequest(action), cancellationToken);

    public Task<WorkActionOutcome> Execute(
        WorkerVersion worker,
        WorkerActionRequest request,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(request);
        return this.Execute(
            worker,
            request,
            WorkRequestContext.Create(WorkInvocationChannel.InProcess),
            cancellationToken);
    }

    internal Task<WorkActionOutcome> Execute(
        WorkerVersion worker,
        WorkerActionRequest request,
        WorkRequestContext requestContext,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(request);
        return this.ApplyAction(worker, request, requestContext, cancellationToken);
    }

    public Task<WorkerBulkActionOutcome> ExecuteAll(
        WorkAction action,
        WorkerBulkActionFilter? filter = null,
        CancellationToken cancellationToken = default)
        => this.ExecuteAll(
            action,
            filter,
            WorkRequestContext.Create(WorkInvocationChannel.InProcess),
            cancellationToken);

    internal Task<WorkerBulkActionOutcome> ExecuteAll(
        WorkAction action,
        WorkerBulkActionFilter? filter,
        WorkRequestContext requestContext,
        CancellationToken cancellationToken)
        => this.ExecuteAllCore(action, filter, requestContext, cancellationToken);

    private async Task<WorkerBulkActionOutcome> ExecuteAllCore(
        WorkAction action,
        WorkerBulkActionFilter? filter,
        WorkRequestContext requestContext,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(requestContext);

        filter ??= WorkerBulkActionFilter.All;
        var candidates = this.GetBulkActionCandidateRecords(filter, definitionIds: null);
        var outcomes = new List<WorkActionOutcome>(candidates.Count);
        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var version = candidate.ToSummary().Version;
            outcomes.Add(await this.ApplyAction(
                version,
                new WorkerActionRequest(action),
                requestContext,
                cancellationToken));
        }

        return new WorkerBulkActionOutcome(
            action,
            filter,
            candidates.Count,
            outcomes);
    }

    private async Task<WorkActionOutcome> ApplyAction(
        WorkerVersion worker,
        WorkerActionRequest request,
        WorkRequestContext requestContext,
        CancellationToken cancellationToken)
    {
        var action = request.Action;
        if (!this.workers.TryGetValue(worker.WorkerId, out var record))
        {
            return WorkActionOutcome.NotFound(action, worker.WorkerId);
        }

        if (!record.HasLifecycle)
        {
            return await this.ApplyWorkerAction(record, worker, request, requestContext, cancellationToken);
        }

        await record.LifecycleLock.WaitAsync(cancellationToken);
        try
        {
            return await this.ApplyWorkerAction(record, worker, request, requestContext, cancellationToken);
        }
        catch (WorkQueueDurabilityLeaseLostException error)
        {
            this.persistence.HandleLostLeases(error);
            throw;
        }
        finally
        {
            record.LifecycleLock.Release();
        }
    }

    private async Task<WorkActionOutcome> ApplyWorkerAction(WorkerRecord record, WorkerVersion worker,
        WorkerActionRequest request, WorkRequestContext requestContext, CancellationToken cancellationToken, bool fromDeadline = false)
    {
        var action = request.Action;
        var storedRequestContext = CreateStoredActionRequestContext(requestContext, request);
        WorkActionOutcome outcome;
        if (record.State == WorkerState.Running && record.Recovery.Suspension is not null)
        {
            return WorkActionOutcome.Conflict(action, record.ToSnapshot(),
                [WorkMessage.Error("workable.suspension.pending", "Suspension is being recorded. Refresh the worker.")]);
        }

        // A remote parent can finish between the last observation and a manual
        // restart or review. A late request must not reserve capacity or start a timer.
        if (action is WorkAction.Start or WorkAction.Push or WorkAction.Approve or WorkAction.Reject or WorkAction.Resolve &&
            record.WorkflowProvenance is { } child && record.CheckWorkflowExecution is not null &&
            this.persistence.InspectClaim is { } inspect && !record.IsFinal &&
            await inspect(child, record.Id, record.Work.Definition.Name, false, cancellationToken, null) == WorkflowClaimStatus.ParentCanceled)
        {
            return WorkActionOutcome.Invalid(action, record.ToSnapshot(),
                [WorkMessage.Error("workable.workflow.canceled", "This workflow has been canceled.")]);
        }

        if (action == WorkAction.Start && record.HasLifecycle && record.Revision == worker.Revision &&
            record.State is WorkerState.Queued or WorkerState.Paused or WorkerState.Failed)
        {
            // Retaining a failure clears its SQL execution bucket. Finish that write before
            // reserving a slot for another attempt, even if cleanup had to retry.
            await record.FailureRetention.WaitAsync(cancellationToken);
            if (!await record.ReserveExecution(cancellationToken))
            {
                return WorkActionOutcome.Invalid(action, record.ToSnapshot(),
                    [WorkMessage.Error("workable.concurrency.capacity_reached", "The execution group is full.")]);
            }
        }

        var decision = action is WorkAction.Approve or WorkAction.Reject or WorkAction.Resolve ||
            action == WorkAction.Cancel && record.State == WorkerState.Suspended;
        if (decision)
        {
            outcome = await record.Decide(request, worker.Revision, requestContext, this.approvalHistory, cancellationToken, fromDeadline);
        }
        else if (action == WorkAction.Purge)
        {
            await this.ObserveWorkflowChildFinalization(record, cancellationToken);
            outcome = this.Purge(record, worker.Revision);
        }
        else
        {
            outcome = action switch
            {
                WorkAction.Start => this.Start(record, worker.Revision, advancesRevision: true, bypassConcurrencyWhenFlexible: true),
                WorkAction.Pause => record.RequestPause(worker.Revision),
                WorkAction.Cancel => record.RequestCancel(worker.Revision, storedRequestContext),
                WorkAction.Push => record.Push(worker.Revision),
                _ => WorkActionOutcome.Invalid(action, record.ToSnapshot(), [WorkMessage.Error("workable.action.invalid", $"Action '{action}' is not supported.")]),
            };
        }

        if (outcome.IsAccepted && record.HasLifecycle && !decision && action != WorkAction.Purge)
        {
            var state = action switch
            {
                // Durable pause intent survives a crash, but a live executor still owns its slot.
                WorkAction.Pause => outcome.Worker!.State,
                WorkAction.Cancel => WorkerState.Canceled,
                _ => WorkerState.Running,
            };
            try
            {
                await record.Commit(record.Recovery with
                {
                    State = state, Revision = record.Revision, Sequence = record.StateSequence, DueAt = null,
                    Retry = action == WorkAction.Push ? record.Recovery.Retry : 0,
                }, null, action.ToString(), CancellationToken.None, this.GetSystemExecutionLifetimeToken());
            }
            catch when (!fromDeadline)
            {
                // Never let an executor proceed after a failed manual start.
                this.InterruptWorker(record, WorkInterruptionReason.LeaseLost);
                throw;
            }
        }

        record.RecordActionHistory(outcome, storedRequestContext);

        if (outcome.IsAccepted)
        {
            var guardRetention = action is not (WorkAction.Purge or WorkAction.Start) && record.IsFinal;
            if (guardRetention)
            {
                this.BeginFinalization(record);
                this.retention.Schedule(record);
            }

            try
            {
                if (action is not (WorkAction.Purge or WorkAction.Start))
                {
                    await this.ObserveWorkflowChildFinalization(record, cancellationToken);
                }

                this.HandleAcceptedWorkerChange(record, action);
                if (action != WorkAction.Purge)
                {
                    this.SynchronizeWorkerIfTracked(record);
                    // A running pause completes through the executor after cleanup. An immediate
                    // pause (including a deferred start) has no such completion to wait for.
                    if (outcome.Worker!.State != WorkerState.Pausing)
                    {
                        record.SignalCurrentCompletion();
                    }
                }
                else
                {
                    await this.ObserveWorkflowChildPurged(record, cancellationToken);
                }
            }
            finally
            {
                if (guardRetention)
                {
                    this.EndFinalization(record);
                    this.retention.Schedule(record);
                }
            }
        }

        this.workerEvents.ActionApplied(record, outcome, storedRequestContext);
        if (outcome.IsAccepted && record.State == WorkerState.Queued && (decision || action == WorkAction.Push && record.HasRecoveredDelay))
        {
            this.ScheduleEligible(record);
        }

        return outcome;
    }

    private void ScheduleEligible(WorkerRecord record)
    {
        if (record.ShouldStartWithoutConcurrency() ||
            record.ShouldStartWithConcurrency() && this.concurrency.QueueExistingWorkerForStart(record) == WorkConcurrencyReservationStatus.Reserved)
        {
            this.ScheduleStart(record);
        }
    }

    private static WorkRequestContext CreateStoredActionRequestContext(
        WorkRequestContext requestContext,
        WorkerActionRequest request)
    {
        var storedRequestContext = requestContext.WithoutAuthorization();
        return request.Reason is null
            ? storedRequestContext
            : storedRequestContext with { Description = request.Reason };
    }

    public Task<WorkActionOutcome> Reconfigure(
        WorkerVersion worker,
        WorkerReconfiguration changes,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return this.Reconfigure(
            worker,
            changes,
            WorkRequestContext.Create(WorkInvocationChannel.InProcess),
            cancellationToken);
    }

    internal async Task<WorkActionOutcome> Reconfigure(
        WorkerVersion worker,
        WorkerReconfiguration changes,
        WorkRequestContext requestContext,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!this.workers.TryGetValue(worker.WorkerId, out var record))
        {
            return WorkActionOutcome.NotFound(WorkAction.Start, worker.WorkerId);
        }

        WorkActionOutcome outcome;
        WorkCompletionStatus? stoppedRecurrence = null;
        await record.LifecycleLock.WaitAsync(cancellationToken);
        try
        {
            outcome = record.Reconfigure(changes, worker.Revision, this.persistenceStoreAvailable);
            if (outcome.IsAccepted && record.HasLifecycle)
            {
                // Restored waits have a deadline task instead of a live recurrence loop.
                var stop = record.HasRecoveredDelay && record.State == WorkerState.Waiting &&
                    !record.Configuration.Recurrence.IsEnabled;
                await record.SaveConfiguration(stop);
                if (stop)
                {
                    stoppedRecurrence = record.CompleteStoppedRecurrence();
                    outcome = outcome with { Worker = record.ToSnapshot() };
                }
            }
        }
        catch (WorkQueueDurabilityLeaseLostException error)
        {
            this.persistence.HandleLostLeases(error);
            throw;
        }
        finally
        {
            record.LifecycleLock.Release();
        }

        var storedRequestContext = requestContext.WithoutAuthorization();
        record.RecordReconfigurationHistory(changes, outcome, storedRequestContext);
        if (stoppedRecurrence is { } status)
        {
            this.workerEvents.CompletionRecorded(record, status);
            await this.FinalizeRecoveredWorker(record);
        }
        if (outcome.IsAccepted)
        {
            this.concurrency.Synchronize(record);
            this.SynchronizeFailedWorkerAutoCancel(record);

            this.ScheduleEligible(record);
            this.ScheduleConcurrencyDrain(record.Work.Definition.Id);
        }

        if (outcome.IsAccepted)
        {
            this.workerEvents.Reconfigured(record, changes, outcome, storedRequestContext);
        }

        return outcome;
    }

    IReadOnlyList<WorkerSnapshot> IAuthoritativeWorkerBulkCandidateSource.GetBulkActionCandidates(
        WorkerBulkActionFilter filter,
        IReadOnlySet<WorkDefinitionId>? definitionIds,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var candidates = this.GetBulkActionCandidateRecords(filter, definitionIds);
        var snapshots = new List<WorkerSnapshot>(candidates.Count);
        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            snapshots.Add(candidate.ToSnapshot());
        }

        return snapshots;
    }

    private IReadOnlyList<WorkerRecord> GetBulkActionCandidateRecords(
        WorkerBulkActionFilter filter,
        IReadOnlySet<WorkDefinitionId>? definitionIds)
    {
        if (definitionIds is { Count: 0 })
        {
            return [];
        }

        if (string.IsNullOrWhiteSpace(filter.Category) &&
            (definitionIds is null ||
                (definitionIds.Count == this.catalog.Definitions.Count &&
                    this.catalog.Definitions.All(definition => definitionIds.Contains(definition.Id)))))
        {
            return [.. this.workers.Values];
        }

        var definitions = string.IsNullOrWhiteSpace(filter.Category)
            ? this.catalog.Definitions
            : this.catalog.ListByCategory(filter.Category, filter.IncludeSubcategories);
        var candidateDefinitionIds = definitions
            .Where(definition => definitionIds is null || definitionIds.Contains(definition.Id))
            .Select(definition => definition.Id)
            .ToHashSet();
        if (candidateDefinitionIds.Count == 0)
        {
            return [];
        }

        return [.. candidateDefinitionIds
            .SelectMany(definitionId => this.index.ByDefinition(definitionId))
            .Distinct()
            .Select(workerId => this.workers.TryGetValue(workerId, out var worker) ? worker : null)
            .OfType<WorkerRecord>()];
    }

    private List<WorkerRecord> InterruptActiveForSystemStop()
    {
        var interruptedWorkers = new List<WorkerRecord>();
        foreach (var worker in this.workers.Values.Where(worker => ShouldInterruptForSystemStop(worker.State)))
        {
            if (worker.RequestInterruptForSystemStop())
            {
                interruptedWorkers.Add(worker);
                this.HandleAcceptedInterruption(worker);
            }
        }

        return interruptedWorkers;
    }

    private static bool ShouldInterruptForSystemStop(WorkerState state)
        => state is WorkerState.Queued or WorkerState.Running or WorkerState.Waiting or WorkerState.Retrying;

    private void ClearWorkerMemory()
    {
        this.workers.Clear();
        Volatile.Write(ref this.workerCount, 0);
        Volatile.Write(ref this.finalWorkerCount, 0);
        this.finalCapacityWorkers.Clear();
        this.index.Clear();
        this.iterationStatuses.Clear();
        this.readModel.Clear();
        this.concurrency.Clear();
        this.dispatcher.ClearScheduledWork();
        this.failedWorkerAutoCancel.Clear();
        this.retention.Clear();
    }

    private void TrackWorker(WorkerRecord worker)
    {
        if (this.workers.TryAdd(worker.Id, worker))
        {
            Interlocked.Increment(ref this.workerCount);
            this.persistence.SignalAccepted(worker);
        }
    }

    private WorkerRecord? GetTrackedWorker(WorkerId workerId)
        => this.workers.TryGetValue(workerId, out var worker) ? worker : null;

    private void InterruptWorker(WorkerRecord worker, WorkInterruptionReason reason)
    {
        if (reason == WorkInterruptionReason.LeaseLost && worker.State == WorkerState.Failed)
        {
            this.ForgetWorkerAfterLeaseLoss(worker);
            return;
        }

        if (worker.RequestInterrupt(reason))
        {
            this.HandleAcceptedInterruption(worker);
        }
    }

    private void ForgetWorkerAfterLeaseLoss(WorkerRecord worker)
    {
        if (!this.workers.TryRemove(new KeyValuePair<WorkerId, WorkerRecord>(worker.Id, worker)))
        {
            return;
        }

        this.UntrackWorkerCount(worker.Id);
        this.failedWorkerAutoCancel.Forget(worker.Id);
        this.retention.Forget(worker.Id);
        this.concurrency.Forget(worker);
        this.index.Forget(worker);
        this.ForgetIterationStatuses(worker.Id);
        this.readModel.ForgetWorkers([worker.Id]);
        this.ScheduleConcurrencyDrain(worker.Work.Definition.Id);
    }

    private void HandleAcceptedInterruption(WorkerRecord worker, bool signalCompletion = true)
    {
        this.concurrency.Synchronize(worker);
        this.failedWorkerAutoCancel.Forget(worker.Id);
        this.SynchronizeWorkerIfTracked(worker);
        if (signalCompletion && worker.SignalCurrentCompletion())
        {
            this.workerEvents.CompletionRecorded(worker, WorkCompletionStatus.Interrupted);
        }
    }

    private bool TryRemoveWorker(WorkerId workerId, [NotNullWhen(true)] out WorkerRecord? worker)
    {
        if (!this.workers.TryRemove(workerId, out worker))
        {
            return false;
        }

        this.UntrackWorkerCount(workerId);
        return true;
    }

    private void UntrackWorkerCount(WorkerId workerId)
    {
        Interlocked.Decrement(ref this.workerCount);
        if (this.finalCapacityWorkers.TryRemove(workerId, out _))
        {
            Interlocked.Decrement(ref this.finalWorkerCount);
        }
    }

    private long GetNonFinalWorkerCount()
        => Math.Max(
            0,
            Volatile.Read(ref this.workerCount) - Volatile.Read(ref this.finalWorkerCount));

    private void TrackFinalWorkerForCapacity(WorkerRecord worker)
    {
        if (worker.IsFinal && this.finalCapacityWorkers.TryAdd(worker.Id, 0))
        {
            Interlocked.Increment(ref this.finalWorkerCount);
        }
    }

    private async Task WaitForInterruptedWorkers(
        IReadOnlyList<WorkerRecord> interruptedWorkers,
        CancellationToken cancellationToken)
    {
        var pending = interruptedWorkers
            .Where(worker => !worker.IsCompletionSignaled)
            .Select(worker => worker.WaitForCompletion(CancellationToken.None))
            .ToArray();
        if (pending.Length == 0)
        {
            return;
        }

        try
        {
            await Task.WhenAll(pending).WaitAsync(this.shutdownGracePeriod, cancellationToken);
        }
        catch (TimeoutException)
        {
            return;
        }
    }

    private List<WorkerSnapshot> ForceInterruptRemaining(
        IReadOnlyList<WorkerRecord> interruptedWorkers)
    {
        var forceInterruptedWorkers = new List<WorkerSnapshot>();
        foreach (var worker in interruptedWorkers.Where(worker => !worker.IsCompletionSignaled))
        {
            var snapshot = worker.ForceInterruptForSystemStop();
            if (snapshot is null)
            {
                continue;
            }

            this.HandleAcceptedInterruption(worker, signalCompletion: false);
            this.workerEvents.CompletionRecorded(worker, WorkCompletionStatus.Interrupted);
            forceInterruptedWorkers.Add(snapshot);
        }

        return forceInterruptedWorkers;
    }

    public void Dispose()
    {
        lock (this.lifecycleSync)
        {
            this.systemExecutionLifetime.Cancel();
            this.dispatcher.Dispose();
            this.failedWorkerAutoCancel.Dispose();
            this.retention.Dispose();
            this.systemExecutionLifetime.Dispose();
            foreach (var retiredLifetime in this.retiredSystemExecutionLifetimes)
            {
                retiredLifetime.Dispose();
            }

            this.retiredSystemExecutionLifetimes.Clear();
        }
    }

    private WorkActionOutcome Start(
        WorkerRecord worker,
        long expectedRevision,
        bool advancesRevision,
        bool bypassConcurrencyWhenFlexible = false)
        => this.Start(worker, expectedRevision, advancesRevision, this.GetSystemExecutionLifetimeToken(), bypassConcurrencyWhenFlexible);

    private WorkActionOutcome Start(
        WorkerRecord worker,
        long expectedRevision,
        bool advancesRevision,
        CancellationToken systemExecutionCancellationToken,
        bool bypassConcurrencyWhenFlexible = false)
    {
        var outcome = worker.Configuration.Coordination.IsConcurrencyEnabled
            ? this.concurrency.TryStart(
                worker,
                expectedRevision,
                advancesRevision,
                bypassConcurrencyWhenFlexible,
                out var executionToken,
                systemExecutionCancellationToken)
            : worker.Start(expectedRevision, advancesRevision, out executionToken, systemExecutionCancellationToken);
        if (!outcome.IsAccepted)
        {
            return outcome;
        }

        this.iterationTransitions.RecordWorkerStarted(worker);
        worker.TrackCompletion(this.LaunchWorkerExecution(worker, executionToken));
        return outcome;
    }

    private void ScheduleStart(WorkerRecord worker)
        => this.dispatcher.Schedule(worker);

    private static Task WaitForStartPolicy(
        WorkerRecord worker,
        WorkStartPolicy startPolicy,
        CancellationToken cancellationToken)
        => startPolicy switch
        {
            WorkStartPolicy.StartAndReturnAfterStarted => worker.WaitForStarted(cancellationToken),
            WorkStartPolicy.StartAndReturnAfterCompleted => worker.WaitForCompletion(cancellationToken),
            _ => Task.CompletedTask,
        };

    private async Task DispatchQueuedWorker(WorkerRecord worker, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (worker.HasLifecycle)
        {
            await worker.LifecycleLock.WaitAsync(cancellationToken);
            try
            {
                if (worker.State == WorkerState.Queued)
                {
                    if (worker.Recovery.Generation > 0 && !await worker.ReserveExecution(cancellationToken))
                    {
                        _ = this.RetryDispatch(worker, cancellationToken);
                        return;
                    }

                    this.Start(worker, worker.Revision, advancesRevision: false, cancellationToken);
                }
            }
            catch (WorkQueueDurabilityLeaseLostException)
            {
                this.InterruptWorker(worker, WorkInterruptionReason.LeaseLost);
            }
            catch (Exception error) when (!cancellationToken.IsCancellationRequested && WorkerLifecycleExceptions.IsNonCritical(error))
            {
                this.logger.LogError(error, "Unable to reserve capacity for {WorkerId}", worker.Id);
                _ = this.RetryDispatch(worker, cancellationToken);
            }
            finally
            {
                worker.LifecycleLock.Release();
            }

            return;
        }

        this.Start(worker, worker.Revision, advancesRevision: false, cancellationToken);
    }

    private async Task RetryDispatch(WorkerRecord worker, CancellationToken token)
    {
        try
        {
            await Task.Delay(worker.Configuration.Coordination.Durability.FallbackPollingInterval, token);
            this.ScheduleStart(worker);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            this.logger.LogDebug("Canceled dispatch retry for worker {WorkerId} during shutdown.", worker.Id);
        }
    }

    private CancellationToken GetSystemExecutionLifetimeToken()
    {
        lock (this.lifecycleSync)
        {
            return this.systemExecutionLifetime.Token;
        }
    }

    private Task<WorkCompletion> LaunchWorkerExecution(WorkerRecord worker, CancellationToken cancellationToken)
    {
        using (ExecutionContext.SuppressFlow())
        {
            return Task.Run(() => this.ExecuteWorkerAndSchedulePurge(worker, cancellationToken), CancellationToken.None);
        }
    }

    private async Task<WorkCompletion> ExecuteWorkerAndSchedulePurge(WorkerRecord worker, CancellationToken cancellationToken)
    {
        if (worker.HasLifecycle)
        {
            await worker.LifecycleLock.WaitAsync(CancellationToken.None);
            worker.LifecycleLock.Release();
        }

        WorkCompletion completion;
        try
        {
            completion = await this.executionStrategy.Execute(worker, cancellationToken);
            if (completion.Status == WorkCompletionStatus.Paused && worker.HasLifecycle)
            {
                await worker.FinishPause();
            }
        }
        catch (WorkQueueDurabilityLeaseLostException error)
        {
            this.persistence.HandleLostLeases(error);
            completion = this.completionRecorder.CompleteCancellation(worker);
        }

        if (completion.Status == WorkCompletionStatus.Suspended)
        {
            this.ScheduleExpiry(worker);
        }

        await this.HandleWorkerExecutionCompleted(worker, cancellationToken);
        return completion;
    }

    private void HandleAcceptedWorkerChange(WorkerRecord worker, WorkAction action)
    {
        if (action != WorkAction.Purge)
        {
            this.concurrency.Synchronize(worker);
            this.TrackFinalWorkerForCapacity(worker);
        }

        if (action != WorkAction.Purge && worker.IsFinal)
        {
            this.persistence.SynchronizeWorkerState(worker);
        }

        this.SynchronizeFailedWorkerAutoCancel(worker);
        this.ScheduleConcurrencyDrain(worker.Work.Definition.Id);
    }

    private void BeginFinalization(WorkerRecord worker)
    {
        if (worker.WorkflowProvenance is not null)
        {
            lock (this.lifecycleSync)
            {
                this.workflowFinalizations++;
            }
        }
        this.finalizationInProgress[worker.Id] = 0;
    }

    private void EndFinalization(WorkerRecord worker)
    {
        this.finalizationInProgress.TryRemove(worker.Id, out _);
        if (worker.WorkflowProvenance is not null)
        {
            lock (this.lifecycleSync)
            {
                if (--this.workflowFinalizations == 0)
                {
                    this.workflowFinalizationsDrained?.TrySetResult();
                    this.workflowFinalizationsDrained = null;
                }
            }
        }
    }

    private async Task HandleWorkerExecutionCompleted(WorkerRecord worker, CancellationToken cancellationToken)
    {
        var guardRetention = worker.IsFinal;
        if (guardRetention)
        {
            this.BeginFinalization(worker);
            this.retention.Schedule(worker);
        }

        try
        {
            await this.ObserveWorkflowChildFinalization(worker, cancellationToken);
            this.concurrency.Synchronize(worker);
            this.TrackFinalWorkerForCapacity(worker);

            if (worker.HasLifecycle && worker.State == WorkerState.Failed)
            {
                // Serialize registration of the pending write with a concurrent Start.
                // SynchronizeWorkerState rechecks the state after acquiring the lock.
                await worker.LifecycleLock.WaitAsync(CancellationToken.None);
                try
                {
                    this.persistence.SynchronizeWorkerState(worker);
                }
                finally
                {
                    worker.LifecycleLock.Release();
                }
            }
            else
            {
                this.persistence.SynchronizeWorkerState(worker);
            }
            this.SynchronizeFailedWorkerAutoCancel(worker);

            this.ScheduleConcurrencyDrain(worker.Work.Definition.Id);
        }
        finally
        {
            if (guardRetention)
            {
                this.EndFinalization(worker);
                this.retention.Schedule(worker);
            }
        }
    }

    private WorkActionOutcome Purge(WorkerRecord worker, long expectedRevision)
    {
        var outcome = worker.Purge(expectedRevision);
        if (!outcome.IsAccepted)
        {
            return outcome;
        }

        this.TryRemoveWorker(worker.Id, out _);
        this.failedWorkerAutoCancel.Forget(worker.Id);
        this.retention.Forget(worker.Id);
        this.concurrency.Forget(worker);
        this.index.Forget(worker);
        this.ForgetIterationStatuses(worker.Id);
        this.ScheduleConcurrencyDrain(worker.Work.Definition.Id);
        this.persistence.SynchronizeWorkerState(worker);
        return outcome;
    }

    private void SynchronizeFailedWorkerAutoCancel(WorkerRecord worker)
    {
        if (worker.State == WorkerState.Failed)
        {
            this.failedWorkerAutoCancel.Schedule(worker);
            return;
        }

        this.failedWorkerAutoCancel.Forget(worker.Id);
    }

    internal int AutoCancelFailedWorkers(IReadOnlyList<FailedWorkerAutoCancelSchedule> schedules)
    {
        if (schedules.Count == 0)
        {
            return 0;
        }

        var autoCanceledCount = 0;
        var requestContext = WorkRequestContext.Create(
            WorkInvocationChannel.InProcess,
            description: "Workable auto-canceled a failed worker after the configured failed-state delay.");
        foreach (var schedule in schedules)
        {
            if (!this.workers.TryGetValue(schedule.WorkerId, out var worker) ||
                !worker.TryAutoCancelFailedWorker(schedule.StateSequence, requestContext, out var outcome) ||
                outcome is null)
            {
                continue;
            }

            worker.RecordActionHistory(outcome, requestContext);
            var guardRetention = worker.IsFinal;
            if (guardRetention)
            {
                this.BeginFinalization(worker);
                this.retention.Schedule(worker);
            }

            try
            {
                this.ObserveWorkflowChildFinalization(worker, CancellationToken.None)
                    .GetAwaiter()
                    .GetResult();
                this.HandleAcceptedWorkerChange(worker, WorkAction.Cancel);
                this.SynchronizeWorkerIfTracked(worker);
                worker.SignalCurrentCompletion();

                this.workerEvents.ActionApplied(worker, outcome, requestContext);
                autoCanceledCount++;
            }
            finally
            {
                if (guardRetention)
                {
                    this.EndFinalization(worker);
                    this.retention.Schedule(worker);
                }
            }
        }

        return autoCanceledCount;
    }

    private int PurgeFinalWorkersForRetention(
        IReadOnlyList<WorkerId> workerIds,
        WorkDefinitionId? requiredDefinitionId)
    {
        if (workerIds.Count == 0)
        {
            return 0;
        }

        Dictionary<WorkDefinitionId, (string DefinitionName, List<WorkerId> WorkerIds)>? purgedWorkerIdsByDefinition = null;
        List<WorkerId>? allPurgedWorkerIds = null;
        foreach (var workerId in workerIds)
        {
            if (!this.workers.TryGetValue(workerId, out var worker) ||
                !worker.IsFinal ||
                (requiredDefinitionId is not null && worker.Work.Definition.Id != requiredDefinitionId))
            {
                continue;
            }

            if (this.finalizationInProgress.ContainsKey(workerId))
            {
                continue;
            }

            if (this.ShouldRetryWorkflowChildFinalization(worker))
            {
                this.BeginFinalization(worker);
                try
                {
                    this.ObserveWorkflowChildFinalization(worker, CancellationToken.None)
                        .GetAwaiter()
                        .GetResult();
                    this.concurrency.Synchronize(worker);
                    this.TrackFinalWorkerForCapacity(worker);
                    this.persistence.SynchronizeWorkerState(worker);
                    this.SynchronizeFailedWorkerAutoCancel(worker);
                    this.ScheduleConcurrencyDrain(worker.Work.Definition.Id);
                }
                catch (Exception exception) when (WorkerLifecycleExceptions.IsNonCritical(exception))
                {
                    this.logger.LogWarning(
                        exception,
                        "Workflow child finalization failed for worker {WorkerId}; retention will be retried.",
                        worker.Id);
                    this.retention.ScheduleDeferred(worker);
                    continue;
                }
                finally
                {
                    this.EndFinalization(worker);
                }

                // Give worker-state persistence a full retention interval to settle before purging.
                this.retention.ScheduleDeferred(worker);
                continue;
            }

            if (this.ShouldKeepWorkflowChildWorker(worker))
            {
                // Workflow children can become purgeable later once the parent run reaches a final state.
                this.retention.ScheduleDeferred(worker);
                continue;
            }

            if (!this.TryRemoveWorker(workerId, out var removed))
            {
                continue;
            }

            this.ObserveWorkflowChildPurged(removed, CancellationToken.None)
                .GetAwaiter()
                .GetResult();

            this.concurrency.Forget(removed);
            this.index.Forget(removed);
            allPurgedWorkerIds ??= [];
            allPurgedWorkerIds.Add(workerId);

            var definition = removed.Work.Definition;
            purgedWorkerIdsByDefinition ??= [];
            if (!purgedWorkerIdsByDefinition.TryGetValue(definition.Id, out var definitionPurge))
            {
                definitionPurge = (definition.Name, []);
                purgedWorkerIdsByDefinition[definition.Id] = definitionPurge;
            }

            definitionPurge.WorkerIds.Add(workerId);
        }

        if (purgedWorkerIdsByDefinition is null)
        {
            return 0;
        }

        if (allPurgedWorkerIds is not null)
        {
            this.ForgetIterationStatuses(allPurgedWorkerIds);
        }

        var purgedCount = 0;
        foreach (var purgedWorkers in purgedWorkerIdsByDefinition)
        {
            purgedCount += purgedWorkers.Value.WorkerIds.Count;
            this.workerEvents.Purged(purgedWorkers.Value.WorkerIds, purgedWorkers.Key, purgedWorkers.Value.DefinitionName);
        }

        return purgedCount;
    }

    private void ForgetIterationStatuses(WorkerId workerId)
    {
        foreach (var reference in this.iterationStatuses.Keys.Where(reference => reference.WorkerId == workerId))
        {
            this.iterationStatuses.TryRemove(reference, out _);
        }

        this.iterationStatusStream.Forget(workerId);
    }

    private void ForgetIterationStatuses(List<WorkerId> workerIds)
    {
        if (workerIds.Count == 0)
        {
            return;
        }

        var workerIdSet = workerIds.Count > 4 ? workerIds.ToHashSet() : null;
        foreach (var reference in this.iterationStatuses.Keys
            .Where(reference => ContainsWorker(workerIds, workerIdSet, reference.WorkerId)))
        {
            this.iterationStatuses.TryRemove(reference, out _);
        }

        foreach (var workerId in workerIds)
        {
            this.iterationStatusStream.Forget(workerId);
        }
    }

    private async Task ObserveWorkflowChildFinalization(WorkerRecord worker, CancellationToken cancellationToken)
    {
        if (!worker.IsFinal || this.workflowChildFinalizationObserver is null)
        {
            return;
        }

        var snapshot = worker.ToSnapshot();
        if (snapshot.WorkflowProvenance is null)
        {
            return;
        }

        // CompleteDurably already checked the lease and deleted the queue row
        // in the successful executor's transaction. Cancellation still needs a fence.
        var lease = snapshot.State == WorkerState.Completed && worker.Configuration.Coordination.Durability.CompleteDurably
            ? null
            : worker.LifecycleLease;
        try
        {
            await this.workflowChildFinalizationObserver(snapshot, cancellationToken, lease, worker.HasCommittedWorkflowReceipt);
        }
        catch (WorkQueueDurabilityLeaseLostException error) when (lease is not null && error.Leases.Contains(lease))
        {
            // No durable receipt and no authority to delete the row. Stop renewing
            // this exact lease so another owner can recover it after expiry.
            this.persistence.HandleLostLeases(error);
            this.ForgetWorkerAfterLeaseLoss(worker);
            throw;
        }
    }

    private async Task ObserveWorkflowChildPurged(WorkerRecord worker, CancellationToken cancellationToken)
    {
        if (this.workflowChildPurgedObserver is null)
        {
            return;
        }

        var snapshot = worker.ToSnapshot();
        if (snapshot.WorkflowProvenance is null)
        {
            return;
        }

        await this.workflowChildPurgedObserver(snapshot, cancellationToken);
    }

    private bool ShouldKeepWorkflowChildWorker(WorkerRecord worker)
    {
        if (!worker.IsFinal || this.workflowChildRetentionGuard is null)
        {
            return false;
        }

        var snapshot = worker.ToSnapshot();
        if (snapshot.WorkflowProvenance is null)
        {
            return false;
        }

        // If the last child disappears before durable cleanup, the parent can observe
        // a queue row that vanishes after its last purge notification.
        return this.workflowChildRetentionGuard(snapshot) || this.persistence.HasLease(worker.Id);
    }

    private bool ShouldRetryWorkflowChildFinalization(WorkerRecord worker)
    {
        if (!worker.IsFinal || this.workflowChildFinalizationRetryGuard is null)
        {
            return false;
        }

        var snapshot = worker.ToSnapshot();
        return snapshot.WorkflowProvenance is not null &&
            this.workflowChildFinalizationRetryGuard(snapshot);
    }

    private static bool ContainsWorker(
        List<WorkerId> workerIds,
        HashSet<WorkerId>? workerIdSet,
        WorkerId workerId)
        => workerIdSet?.Contains(workerId) ?? workerIds.Contains(workerId);

    private IReadOnlyList<WorkerSnapshot> GetSubjectWorkersLocked(WorkSubjectId subjectId)
        => this.persistence.GetSubjectWorkers(subjectId);

    private IReadOnlyList<WorkerSnapshot> GetSubjectWorkersLocked(WorkDefinitionId definitionId, WorkSubjectId subjectId)
        => this.persistence.GetSubjectWorkers(definitionId, subjectId);

    private static IReadOnlyList<WorkerSnapshot> CreateSnapshotList(IEnumerable<WorkerRecord> workers)
        => [.. workers
            .Select(worker => worker.ToSnapshot())
            .OrderByDescending(worker => worker.CreatedAt)];

    private void ScheduleConcurrencyDrain(WorkDefinitionId definitionId)
    {
        lock (this.lifecycleSync)
        {
            if (!this.acceptingWork)
            {
                return;
            }
        }

        foreach (var worker in this.concurrency.ReserveDeferredStarts(definitionId))
        {
            this.ScheduleStart(worker);
        }
    }

    private async Task FinalizeRecoveredWorker(WorkerRecord worker)
    {
        await this.HandleWorkerExecutionCompleted(worker, CancellationToken.None);
        worker.SignalCurrentCompletion();
    }

    private Task OnPersistedWorkerMaterialized(
        WorkerPersistenceMaterializedWorker materialized,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var worker = materialized.Worker;
        if (worker.State is WorkerState.Canceled or WorkerState.Completed)
        {
            this.workerEvents.Restored(worker);
            return this.FinalizeRecoveredWorker(worker);
        }

        if (worker.State is WorkerState.Waiting or WorkerState.Retrying or WorkerState.Paused or WorkerState.Suspended)
        {
            this.concurrency.Synchronize(worker);
            worker.SignalCurrentCompletion();
            this.workerEvents.Restored(worker);
            if (worker.State is WorkerState.Waiting or WorkerState.Retrying)
            {
                _ = this.ResumeDue(worker, this.GetSystemExecutionLifetimeToken());
            }
            else
            {
                this.ScheduleExpiry(worker);
            }

            return Task.CompletedTask;
        }

        if (worker.State == WorkerState.Failed)
        {
            this.concurrency.Synchronize(worker);
            this.SynchronizeFailedWorkerAutoCancel(worker);
            this.workerEvents.Failed(worker);
            return Task.CompletedTask;
        }

        this.workerEvents.Queued(worker);

        if (materialized.ShouldScheduleStart)
        {
            this.ScheduleStart(worker);
        }

        if (materialized.ShouldDrainQueuedWorkers)
        {
            this.ScheduleConcurrencyDrain(worker.Work.Definition.Id);
        }

        return Task.CompletedTask;
    }

    // Suspended, delayed and retained workers may renew forever without entering
    // an executor. Keep parent reads independent of renewal and its deadlines.
    private async Task WatchWorkflowCancellations(InspectWorkflowClaim inspect, CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        try
        {
            while (await timer.WaitForNextTickAsync(token) && this.acceptingWork)
            {
                await this.persistence.CheckWorkflowCancellations(inspect, this.CancelWorkflowChild, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            this.logger.LogDebug("Stopped monitoring workflow cancellations during shutdown.");
        }
    }

    private Task CancelWorkflowChild(WorkerRecord worker, CancellationToken token)
        => this.acceptingWork
            ? this.ApplyAction(worker.ToSnapshot().Version, new WorkerActionRequest(WorkAction.Cancel, "Workflow canceled"),
                WorkRequestContext.Create(WorkInvocationChannel.InProcess), token)
            : Task.CompletedTask;

    private void ScheduleExpiry(WorkerRecord worker)
    {
        if (worker.Recovery.Suspension?.ExpiresAt is not null)
        {
            _ = this.ResumeDue(worker, this.GetSystemExecutionLifetimeToken());
        }
    }

    private async Task ResumeDue(WorkerRecord worker, CancellationToken token)
    {
        var expected = worker.Recovery;
        var due = expected.Suspension?.ExpiresAt ?? expected.DueAt;
        var changed = worker.WatchDeadline(expected);
        try
        {
            while (due > worker.DeadlineClock.GetUtcNow())
            {
                var delay = TimeSpan.FromMilliseconds(Math.Clamp((due.Value - worker.DeadlineClock.GetUtcNow()).TotalMilliseconds, 1, 86400000));
                try
                {
                    await changed.WaitAsync(delay, worker.DeadlineClock, token);
                    return;
                }
                catch (TimeoutException)
                {
                    // Long deadlines are checked in daily increments.
                }
            }

            await worker.LifecycleLock.WaitAsync(token);
            try
            {
                if (changed.IsCompleted || worker.State != expected.State)
                {
                    return;
                }

                if (expected.Suspension is not null)
                {
                    await this.ApplyWorkerAction(worker, worker.ToSnapshot().Version,
                        new WorkerActionRequest(WorkAction.Cancel, "Expired"),
                        WorkRequestContext.Create(WorkInvocationChannel.InProcess), token, fromDeadline: true);
                }
                else
                {
                    await this.ApplyWorkerAction(worker, worker.ToSnapshot().Version,
                        new WorkerActionRequest(WorkAction.Push, "Scheduled delay elapsed"),
                        WorkRequestContext.Create(WorkInvocationChannel.InProcess), token, fromDeadline: true);
                }
            }
            finally
            {
                worker.LifecycleLock.Release();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            this.logger.LogDebug("Canceled deadline for worker {WorkerId} during shutdown.", worker.Id);
        }
        catch (WorkQueueDurabilityLeaseLostException error)
        {
            this.persistence.HandleLostLeases(error);
        }
        catch (Exception ex) when (WorkerLifecycleExceptions.IsNonCritical(ex))
        {
            this.logger.LogError(ex, "Unable to resume or expire worker {WorkerId}", worker.Id);
        }
    }

    public Task<IReadOnlyList<WorkApprovalRecord>> ApprovalHistory(WorkerId workerId, CancellationToken cancellationToken = default)
        => this.lifecycle?.ApprovalHistory(this.logicalName, workerId, cancellationToken)
            ?? Task.FromResult<IReadOnlyList<WorkApprovalRecord>>([]);

    private bool IsAcceptingWork()
    {
        lock (this.lifecycleSync)
        {
            return this.acceptingWork;
        }
    }

}
