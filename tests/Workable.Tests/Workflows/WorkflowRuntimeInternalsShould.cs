using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using Workable;

namespace Workable.Tests;

[Trait("Category", "Workflows")]
public sealed class WorkflowRuntimeInternalsShould
{
    [Fact]
    public async Task RecoverDurableRunsSkipsMismatchedRecordsAndDuplicateRunIds()
    {
        var workerId = WorkerId.New();
        var definition = WorkflowDefinition.Create(
            "workflow.durable.recover",
            coordination: WorkflowCoordinationConfiguration.Durable);
        var workflow = CreateWorkflow(
            definition,
            Dispatch("dispatch", "sample.dispatch"),
            new JoinWorkflowStepDefinition("join"));
        var mismatchedRun = CreatePersistedRun(
            "different-system",
            WorkflowRunId.New(),
            definition,
            workerId);
        var recoveredRun = CreatePersistedRun(
            "workflow-tests",
            WorkflowRunId.New(),
            definition,
            workerId);
        var store = new RawWorkflowPersistenceStore([mismatchedRun, recoveredRun]);
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([workflow]),
            persistenceStore: store,
            systemName: "workflow-tests",
            createSession: _ => throw new NotSupportedException(),
            createWorkerHandle: id => new PendingWorkerHandle(id));

        await runtime.RecoverDurableRuns(CancellationToken.None);
        await TestEventually.Until(
            () => runtime.Get(recoveredRun.RunId) is not null,
            "Expected the matching durable run to be rehydrated.");

        await runtime.RecoverDurableRuns(CancellationToken.None);

        Assert.Null(runtime.Get(mismatchedRun.RunId));
        Assert.NotNull(runtime.Get(recoveredRun.RunId));
        Assert.Equal(2, store.ListCalls);

        runtime.CancelExecutionLifetime();
    }

    [Fact]
    public async Task RecoverDurableRunsSkipsMissingAndNonDurableDefinitions()
    {
        var durableWorkerId = WorkerId.New();
        var nonDurableWorkerId = WorkerId.New();
        var missingWorkerId = WorkerId.New();
        var durableDefinition = WorkflowDefinition.Create(
            "workflow.durable.recover.valid",
            coordination: WorkflowCoordinationConfiguration.Durable);
        var nonDurableDefinition = WorkflowDefinition.Create("workflow.durable.recover.non-durable");
        var durableWorkflow = CreateWorkflow(
            durableDefinition,
            Dispatch("dispatch", "sample.dispatch"),
            new JoinWorkflowStepDefinition("join"));
        var nonDurableWorkflow = CreateWorkflow(
            nonDurableDefinition,
            Dispatch("dispatch", "sample.dispatch"),
            new JoinWorkflowStepDefinition("join"));
        var missingRun = CreatePersistedRun(
            "workflow-tests",
            WorkflowRunId.New(),
            WorkflowDefinition.Create(
                "workflow.durable.recover.missing",
                coordination: WorkflowCoordinationConfiguration.Durable),
            missingWorkerId);
        var nonDurableRun = CreatePersistedRun(
            "workflow-tests",
            WorkflowRunId.New(),
            nonDurableDefinition,
            nonDurableWorkerId);
        var durableRun = CreatePersistedRun(
            "workflow-tests",
            WorkflowRunId.New(),
            durableDefinition,
            durableWorkerId);
        var store = new RawWorkflowPersistenceStore([missingRun, nonDurableRun, durableRun]);
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([durableWorkflow, nonDurableWorkflow]),
            persistenceStore: store,
            systemName: "workflow-tests",
            createSession: _ => throw new NotSupportedException(),
            createWorkerHandle: id => new PendingWorkerHandle(id));

        await runtime.RecoverDurableRuns(CancellationToken.None);
        await TestEventually.Until(
            () => runtime.Get(durableRun.RunId) is not null,
            "Expected the matching durable run to be rehydrated.");

        Assert.Null(runtime.Get(missingRun.RunId));
        Assert.Null(runtime.Get(nonDurableRun.RunId));
        Assert.NotNull(runtime.Get(durableRun.RunId));

        runtime.CancelExecutionLifetime();
    }

    [Fact]
    public async Task RecoverDurableRunsFailsOnceAtTheStoredRevisionWhenTheDefinitionFingerprintDoesNotMatch()
    {
        var definitionId = WorkflowDefinitionId.New();
        var persistedDefinition = WorkflowDefinition.Create(
            "workflow.durable.recover.changed",
            id: definitionId,
            coordination: WorkflowCoordinationConfiguration.Durable);
        var currentDefinition = WorkflowDefinition.Create(
            persistedDefinition.Name,
            id: definitionId,
            coordination: WorkflowCoordinationConfiguration.Durable);
        var currentWorkflow = CreateWorkflow(
            currentDefinition,
            Dispatch("dispatch", "sample.dispatch"),
            Dispatch("archive", "sample.archive"),
            new JoinWorkflowStepDefinition("join"));
        var persistedRun = CreatePersistedRun(
            "workflow-tests",
            WorkflowRunId.New(),
            persistedDefinition,
            WorkerId.New()) with { RunRevision = 9 };
        var store = new RawWorkflowPersistenceStore([persistedRun, persistedRun]);
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([currentWorkflow]),
            persistenceStore: store,
            systemName: "workflow-tests",
            createSession: _ => throw new NotSupportedException(),
            createWorkerHandle: id => new PendingWorkerHandle(id));

        await runtime.RecoverDurableRuns(CancellationToken.None);

        await TestEventually.Until(
            () => runtime.Get(persistedRun.RunId)?.Status == WorkflowRunStatus.Failed,
            "Expected the mismatched durable workflow run to be marked failed instead of being resumed.");
        var snapshot = runtime.Get(persistedRun.RunId)
            ?? throw new InvalidOperationException("Expected failed workflow snapshot.");

        Assert.Contains(snapshot.Messages, message => message.Code == "workable.workflow.definition_mismatch");
        var write = Assert.Single(store.UpsertedRuns);
        Assert.Equal(9, write.RunRevision);
        Assert.Equal(WorkflowRunStatus.Failed, write.Status);
        Assert.Empty(store.DeletedRuns);
    }

    [Theory]
    [InlineData(WorkflowRunStatus.Completed)]
    [InlineData(WorkflowRunStatus.Canceled)]
    [InlineData(WorkflowRunStatus.Failed)]
    public async Task LoadDurableRunsPreservesHistoricalFinalOutcomesAfterDefinitionChange(WorkflowRunStatus status)
    {
        var definition = WorkflowDefinition.Create("workflow.changed", coordination: WorkflowCoordinationConfiguration.Durable);
        var current = CreateWorkflow(definition, Dispatch("replacement", "sample.replacement"));
        var saved = CreatePersistedRun("workflow-tests", WorkflowRunId.New(), definition, WorkerId.New()) with
        {
            Status = status,
            CompletedAt = DateTimeOffset.UtcNow,
            RunRevision = 9,
        };
        var store = new RawWorkflowPersistenceStore([saved]);
        var runtime = CreateRuntime(new WorkflowCatalog([current]), store, "workflow-tests",
            _ => throw new NotSupportedException(), _ => throw new NotSupportedException());

        Assert.Equal(saved.RunId, Assert.Single(await runtime.LoadDurableRuns(CancellationToken.None)));
        var run = Assert.IsType<WorkflowRunSnapshot>(runtime.Get(saved.RunId));
        Assert.Equal(status, run.Status);
        Assert.Equal(saved.CompletedAt, run.CompletedAt);
        Assert.Equal(saved.Steps.Select(s => s.Name), run.Steps.Select(s => s.Name));
        var dispatch = saved.Steps.Single(s => s.Name == "dispatch");
        Assert.Equal(WorkflowClaimStatus.Incompatible, await runtime.InspectChildClaim(
            new(saved.RunId, saved.DefinitionName, dispatch.Name), Assert.Single(dispatch.WorkerIds),
            "sample.dispatch", true, CancellationToken.None));
        Assert.Empty(store.UpsertedRuns);
        Assert.Empty(store.DeletedRuns);
    }

    [Fact]
    public async Task RecoverDurableRunsResumesAndCompletesMatchingRunWithARealSession()
    {
        var workerId = WorkerId.New();
        var definition = WorkflowDefinition.Create(
            "workflow.durable.recover.complete",
            coordination: WorkflowCoordinationConfiguration.Durable);
        var workflow = CreateWorkflow(
            definition,
            Dispatch("dispatch", "sample.dispatch"),
            new JoinWorkflowStepDefinition("join"));
        var persistedRun = CreatePersistedRun(
            "workflow-tests",
            WorkflowRunId.New(),
            definition,
            workerId);
        var store = new RawWorkflowPersistenceStore([persistedRun]);
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([workflow]),
            persistenceStore: store,
            systemName: "workflow-tests",
            createSession: _ => new TestWorkSystemSession(
                new DelegateQueueService((_, _, _, _) => throw new NotSupportedException()),
                query: new DelegateQueryService(id => Task.FromResult(id == workerId ? CreateSnapshot(workerId, WorkerState.Completed) : null))),
            createWorkerHandle: _ => throw new InvalidOperationException("Expected authoritative recovery to avoid worker-handle waits."));

        await runtime.RecoverDurableRuns(CancellationToken.None);

        await TestEventually.Until(
            () => runtime.Get(persistedRun.RunId)?.Status == WorkflowRunStatus.Completed,
            "Expected the recovered durable workflow run to resume and complete with a real session.");
        Assert.Empty(store.DeletedRuns);
    }

    [Fact]
    public async Task RecoverDurableBlockedRunCancelsForRetainedCancelWorkflowChildReceipt()
    {
        var loadWorkerId = WorkerId.New();
        var canceledWorkerId = WorkerId.New();
        var runningWorkerId = WorkerId.New();
        var definition = WorkflowDefinition.Create(
            "workflow.durable.recover.dispatch-each-canceled",
            coordination: WorkflowCoordinationConfiguration.Durable);
        var workflow = CreateWorkflow(
            definition,
            Dispatch("load", "sample.load"),
            new DispatchEachWorkflowStepDefinition(
                "fan-out",
                new WorkflowStepReference<object?>("load"),
                WorkDefinition.Create("sample.process"),
                new WorkflowOutputSelector("/items"),
                WorkflowCanceledChildBehavior.CancelWorkflow),
            new JoinWorkflowStepDefinition("join"),
            Dispatch("after-cancel", "sample.after-cancel"));
        var now = DateTimeOffset.UtcNow;
        var persistedRun = new WorkflowRunPersistenceRecord(
            "workflow-tests",
            WorkflowRunId.New(),
            definition.Version,
            definition.Name,
            null,
            WorkRequestContext.Create(WorkInvocationChannel.InProcess),
            WorkflowRunStatus.Blocked,
            [
                new WorkflowStepPersistenceRecord(
                    "load",
                    WorkflowStepKind.DispatchWork,
                    WorkflowStepRunStatus.Completed,
                    [loadWorkerId],
                    now,
                    now,
                    []),
                new WorkflowStepPersistenceRecord(
                    "fan-out",
                    WorkflowStepKind.DispatchEach,
                    WorkflowStepRunStatus.Completed,
                    [canceledWorkerId, runningWorkerId],
                    now,
                    now,
                    []),
                new WorkflowStepPersistenceRecord(
                    "join",
                    WorkflowStepKind.Join,
                    WorkflowStepRunStatus.Running,
                    [canceledWorkerId, runningWorkerId],
                    now,
                    null,
                    []),
                new WorkflowStepPersistenceRecord(
                    "after-cancel",
                    WorkflowStepKind.DispatchWork,
                    WorkflowStepRunStatus.Pending,
                    [],
                    null,
                    null,
                    []),
            ],
            now,
            now,
            null,
            [],
            [
                new WorkflowChildReceipt(
                    canceledWorkerId,
                    "fan-out",
                    "sample.process",
                    WorkerState.Canceled,
                    now,
                    [],
                    null),
            ],
            WorkflowDefinitionFingerprint.Create(workflow));
        var store = new RawWorkflowPersistenceStore([persistedRun]);
        var workerOperations = new BlockingRecordingWorkerOperations();
        var snapshots = new Dictionary<WorkerId, WorkerSnapshot>
        {
            [loadWorkerId] = CreateSnapshot(loadWorkerId, WorkerState.Completed),
            [canceledWorkerId] = CreateSnapshot(canceledWorkerId, WorkerState.Canceled),
            [runningWorkerId] = CreateSnapshot(runningWorkerId, WorkerState.Running),
        };
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([workflow]),
            persistenceStore: store,
            systemName: "workflow-tests",
            createSession: _ => new TestWorkSystemSession(
                new DelegateQueueService((_, _, _, _) => throw new NotSupportedException()),
                workers: workerOperations,
                query: new DelegateQueryService(id => Task.FromResult(snapshots.GetValueOrDefault(id)))),
            createWorkerHandle: _ => throw new InvalidOperationException("Recovery should cancel from retained worker state."));

        var recovery = runtime.RecoverDurableRuns(CancellationToken.None);
        await workerOperations.ExecutionStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            Assert.Equal(WorkflowRunStatus.Blocked, runtime.Get(persistedRun.RunId)?.Status);
            Assert.Empty(workerOperations.Executions);
            Assert.DoesNotContain(store.UpsertedRuns, run => run.Status == WorkflowRunStatus.Canceled);
            Assert.False(recovery.IsCompleted);
        }
        finally
        {
            workerOperations.ReleaseExecution.TrySetResult();
        }

        await recovery.WaitAsync(TimeSpan.FromSeconds(5));

        var recovered = runtime.Get(persistedRun.RunId);
        Assert.Equal(WorkflowRunStatus.Canceled, recovered!.Status);
        Assert.Contains(
            workerOperations.Executions,
            execution => execution == (runningWorkerId, WorkAction.Cancel));
        Assert.DoesNotContain(
            workerOperations.Executions,
            execution => execution.WorkerId == canceledWorkerId);
        Assert.Contains(store.UpsertedRuns, run => run.Status == WorkflowRunStatus.Canceled);
        Assert.Equal(
            WorkflowStepRunStatus.Pending,
            recovered.Steps.Single(step => step.Name == "after-cancel").Status);
    }

    [Fact]
    public async Task RecoverDurableRunIgnoresForgedCancelWorkflowChildReceipt()
    {
        var loadWorkerId = WorkerId.New();
        var legitimateChildId = WorkerId.New();
        var forgedWorkerId = WorkerId.New();
        var workflow = CreateWorkflow(
            WorkflowDefinition.Create(
                "workflow.durable.recover.forged-child-receipt",
                coordination: WorkflowCoordinationConfiguration.Durable),
            Dispatch("load", "sample.load"),
            new DispatchEachWorkflowStepDefinition(
                "fan-out",
                new WorkflowStepReference<object?>("load"),
                WorkDefinition.Create("sample.process"),
                new WorkflowOutputSelector("/items"),
                WorkflowCanceledChildBehavior.CancelWorkflow),
            new JoinWorkflowStepDefinition("join"));
        var run = WorkflowRunState.Create(
            workflow,
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        run.MarkStepCompleted("load", [loadWorkerId]);
        run.MarkStepCompleted("fan-out", [legitimateChildId]);
        run.RecordChildReceipt(new WorkflowChildReceipt(
            forgedWorkerId,
            "fan-out",
            "sample.process",
            WorkerState.Canceled,
            DateTimeOffset.UtcNow,
            [],
            null));
        run.Pause();
        var store = new RawWorkflowPersistenceStore([run.ToPersistenceRecord("workflow-tests")]);
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([workflow]),
            persistenceStore: store,
            systemName: "workflow-tests",
            createSession: _ => throw new InvalidOperationException(
                "A forged retained receipt must not cancel the recovered workflow."),
            createWorkerHandle: _ => throw new NotSupportedException());

        await runtime.RecoverDurableRuns(CancellationToken.None);

        Assert.Equal(WorkflowRunStatus.Paused, runtime.Get(run.Id)!.Status);
        Assert.Empty(runtime.Get(run.Id)!.ChildReceipts);
    }

    [Fact]
    public async Task RecoverDurableRunsHonorsPersistedCancelRequestAndCancelsOutstandingChildren()
    {
        var workerId = WorkerId.New();
        var definition = WorkflowDefinition.Create(
            "workflow.durable.recover.cancel",
            coordination: WorkflowCoordinationConfiguration.Durable);
        var workflow = CreateWorkflow(
            definition,
            Dispatch("dispatch", "sample.dispatch"),
            new JoinWorkflowStepDefinition("join"));
        var persistedRun = CreatePersistedRun(
            "workflow-tests",
            WorkflowRunId.New(),
            definition,
            workerId,
            WorkflowAction.Cancel.ToString());
        var workerOperations = new BlockingRecordingWorkerOperations();
        var store = new RawWorkflowPersistenceStore([persistedRun]);
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([workflow]),
            persistenceStore: store,
            systemName: "workflow-tests",
            createSession: _ => new TestWorkSystemSession(
                new DelegateQueueService((_, _, _, _) => throw new NotSupportedException()),
                workers: workerOperations,
                query: new DelegateQueryService(id => Task.FromResult(id == workerId ? CreateSnapshot(workerId, WorkerState.Running) : null))),
            createWorkerHandle: id => new PendingWorkerHandle(id));

        await runtime.RecoverDurableRuns(CancellationToken.None);

        await workerOperations.ExecutionStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var executionCompletion = runtime.WaitForExecutions(CancellationToken.None);
        try
        {
            Assert.Equal(WorkflowRunStatus.Running, runtime.Get(persistedRun.RunId)?.Status);
            Assert.Empty(workerOperations.Executions);
            Assert.DoesNotContain(store.UpsertedRuns, run => run.Status == WorkflowRunStatus.Canceled);
            Assert.False(executionCompletion.IsCompleted);
        }
        finally
        {
            workerOperations.ReleaseExecution.TrySetResult();
        }

        await executionCompletion.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Contains(workerOperations.Executions, execution =>
            execution.WorkerId == workerId && execution.Action == WorkAction.Cancel);
        Assert.Equal(WorkflowRunStatus.Canceled, runtime.Get(persistedRun.RunId)?.Status);
        Assert.Contains(store.UpsertedRuns, run => run.Status == WorkflowRunStatus.Canceled);
        Assert.Empty(store.DeletedRuns);
    }

    [Fact]
    public async Task RecoverDurableRunsHonorsPersistedPauseRequestAndSkipsDownstreamDispatch()
    {
        var workerId = WorkerId.New();
        var dispatchedAfterJoin = 0;
        var definition = WorkflowDefinition.Create(
            "workflow.durable.recover.stop",
            coordination: WorkflowCoordinationConfiguration.Durable);
        var workflow = CreateWorkflow(
            definition,
            Dispatch("dispatch", "sample.dispatch"),
            new JoinWorkflowStepDefinition("join"),
            Dispatch("archive", "sample.archive"));
        var persistedRun = new WorkflowRunPersistenceRecord(
            "workflow-tests",
            WorkflowRunId.New(),
            definition.Version,
            definition.Name,
            null,
            WorkRequestContext.Create(WorkInvocationChannel.InProcess),
            WorkflowRunStatus.Running,
            [
                new WorkflowStepPersistenceRecord(
                    "dispatch",
                    WorkflowStepKind.DispatchWork,
                    WorkflowStepRunStatus.Completed,
                    [workerId],
                    DateTimeOffset.UtcNow,
                    DateTimeOffset.UtcNow,
                    []),
                new WorkflowStepPersistenceRecord(
                    "join",
                    WorkflowStepKind.Join,
                    WorkflowStepRunStatus.Pending,
                    [],
                    null,
                    null,
                    []),
                new WorkflowStepPersistenceRecord(
                    "archive",
                    WorkflowStepKind.DispatchWork,
                    WorkflowStepRunStatus.Pending,
                    [],
                    null,
                    null,
                    []),
            ],
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            null,
            [],
            [],
            WorkflowDefinitionFingerprint.Create(workflow),
            WorkflowAction.Pause.ToString());
        var store = new RawWorkflowPersistenceStore([persistedRun]);
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([workflow]),
            persistenceStore: store,
            systemName: "workflow-tests",
            createSession: _ => new TestWorkSystemSession(
                new DelegateQueueService((_, _, _, _) =>
                {
                    Interlocked.Increment(ref dispatchedAfterJoin);
                    throw new InvalidOperationException("Recovered pause request should skip downstream dispatch.");
                }),
                query: new DelegateQueryService(id => Task.FromResult(id == workerId ? CreateSnapshot(workerId, WorkerState.Completed) : null))),
            createWorkerHandle: _ => throw new InvalidOperationException("Expected authoritative recovery to avoid worker-handle waits."));

        await runtime.RecoverDurableRuns(CancellationToken.None);

        await TestEventually.Until(
            () => runtime.Get(persistedRun.RunId)?.Status == WorkflowRunStatus.Paused,
            "Expected the recovered durable workflow run to honor the persisted pause request.",
            timeout: TimeSpan.FromSeconds(10));

        Assert.Equal(0, Volatile.Read(ref dispatchedAfterJoin));
        Assert.Empty(store.DeletedRuns);
    }

    [Fact]
    public async Task RecoverDurableRunsStartsMultipleMatchingRunsForTheSameSystem()
    {
        var definition = WorkflowDefinition.Create(
            "workflow.durable.recover.multiple",
            coordination: WorkflowCoordinationConfiguration.Durable);
        var workflow = CreateWorkflow(
            definition,
            Dispatch("dispatch", "sample.dispatch"),
            new JoinWorkflowStepDefinition("join"));
        var firstRun = CreatePersistedRun(
            "workflow-tests",
            WorkflowRunId.New(),
            definition,
            WorkerId.New());
        var secondRun = CreatePersistedRun(
            "workflow-tests",
            WorkflowRunId.New(),
            definition,
            WorkerId.New());
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([workflow]),
            persistenceStore: new RawWorkflowPersistenceStore([firstRun, secondRun]),
            systemName: "workflow-tests",
            createSession: _ => throw new NotSupportedException(),
            createWorkerHandle: id => new PendingWorkerHandle(id));

        await runtime.RecoverDurableRuns(CancellationToken.None);
        await TestEventually.Until(
            () =>
            {
                var first = runtime.Get(firstRun.RunId);
                var second = runtime.Get(secondRun.RunId);
                return first is not null &&
                    second is not null &&
                    first.Steps.Single(step => step.Name == "join").Status == WorkflowStepRunStatus.Running &&
                    second.Steps.Single(step => step.Name == "join").Status == WorkflowStepRunStatus.Running;
            },
            "Expected all matching durable runs to be recovered and resumed.",
            timeout: TimeSpan.FromSeconds(15));

        runtime.CancelExecutionLifetime();
    }

    [Fact]
    public async Task RecoverDurableRunsPurgesFinalRunsAfterTheirChildrenDisappear()
    {
        var workerId = WorkerId.New();
        var definition = WorkflowDefinition.Create(
            "workflow.durable.recover.final",
            coordination: WorkflowCoordinationConfiguration.Durable);
        var workflow = CreateWorkflow(
            definition,
            Dispatch("dispatch", "sample.dispatch"),
            new JoinWorkflowStepDefinition("join"));
        var persistedRun = CreatePersistedRun(
            "workflow-tests",
            WorkflowRunId.New(),
            definition,
            workerId) with
        {
            Status = WorkflowRunStatus.Completed,
        };
        var store = new RawWorkflowPersistenceStore([persistedRun]);
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([workflow]),
            persistenceStore: store,
            systemName: "workflow-tests",
            createSession: _ => throw new NotSupportedException(),
            createWorkerHandle: _ => throw new NotSupportedException(),
            getAuthoritativeWorker: (_, _) => Task.FromResult<WorkerSnapshot?>(null));

        await runtime.RecoverDurableRuns(CancellationToken.None);

        Assert.Null(runtime.Get(persistedRun.RunId));
        Assert.Equal([persistedRun.RunId], store.DeletedRuns);
    }

    [Fact]
    public async Task RecoverDurableRunsAutoResumesBlockedRunsWhoseChildrenCompletedOffline()
    {
        var workerId = WorkerId.New();
        var definition = WorkflowDefinition.Create(
            "workflow.durable.recover.blocked",
            coordination: WorkflowCoordinationConfiguration.Durable);
        var workflow = CreateWorkflow(
            definition,
            Dispatch("dispatch", "sample.dispatch"),
            new JoinWorkflowStepDefinition("join"));
        var persistedRun = CreatePersistedRun(
            "workflow-tests",
            WorkflowRunId.New(),
            definition,
            workerId) with
        {
            Status = WorkflowRunStatus.Blocked,
        };
        var store = new RawWorkflowPersistenceStore([persistedRun]);
        var completedWorker = CreateSnapshot(workerId, WorkerState.Completed);
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([workflow]),
            persistenceStore: store,
            systemName: "workflow-tests",
            createSession: _ => new TestWorkSystemSession(
                new DelegateQueueService((_, _, _, _) => throw new NotSupportedException()),
                query: new DelegateQueryService(id => Task.FromResult(id == workerId ? completedWorker : null))),
            createWorkerHandle: _ => throw new InvalidOperationException("Offline completion should be resolved authoritatively."));

        await runtime.RecoverDurableRuns(CancellationToken.None);

        await TestEventually.Until(
            () => runtime.Get(persistedRun.RunId)?.Status == WorkflowRunStatus.Completed,
            "Expected the recovered blocked run to auto-resume after confirming its child completed.");
        Assert.Contains(store.UpsertedRuns, run => run.RunId == persistedRun.RunId && run.Status == WorkflowRunStatus.Running);
    }

    [Fact]
    public async Task KeepBlockedRunUnchangedWhenAutoResumePersistenceFails()
    {
        var workerId = WorkerId.New();
        var definition = WorkflowDefinition.Create(
            "workflow.durable.auto-resume.persistence-failure",
            coordination: WorkflowCoordinationConfiguration.Durable);
        var workflow = CreateWorkflow(
            definition,
            Dispatch("dispatch", "sample.dispatch"),
            new JoinWorkflowStepDefinition("join"));
        var run = WorkflowRunState.Create(
            workflow,
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        run.MarkStepCompleted("dispatch", [workerId]);
        run.Block([WorkMessage.Error("sample.blocked", "Blocked before auto-resume.")]);
        var completedWorker = CreateSnapshot(
            workerId,
            WorkerState.Completed,
            new HashSet<WorkIdentifier>
            {
                new("workflow-run", run.Id.Value.ToString("D")),
            },
            new WorkflowProvenance(run.Id, run.DefinitionName, "dispatch"));
        var store = new RawWorkflowPersistenceStore(
            [],
            persisted => persisted.Status == WorkflowRunStatus.Running
                ? Task.FromException(new InvalidOperationException("auto-resume persistence failed"))
                : Task.CompletedTask);
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([workflow]),
            persistenceStore: store,
            systemName: "workflow-tests",
            createSession: _ => throw new NotSupportedException(),
            createWorkerHandle: _ => throw new NotSupportedException(),
            getAuthoritativeWorker: (id, _) => Task.FromResult<WorkerSnapshot?>(
                id == workerId ? completedWorker : null));
        GetRuns(runtime).TryAdd(run.Id, run);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            runtime.TryAutoResumeBlockedRunForCompletedWorker(workerId, CancellationToken.None));

        Assert.Equal("auto-resume persistence failed", exception.Message);
        Assert.Equal(WorkflowRunStatus.Blocked, run.GetStatus());
        Assert.Empty(GetExecutions(runtime));
        Assert.Equal(0, GetActionGateCount(runtime));
    }

    [Fact]
    public async Task RetryLiveAutoResumeAfterTransientPersistenceFailure()
    {
        var workerId = WorkerId.New();
        var runningWriteAttempts = 0;
        var executionSessions = 0;
        var definition = WorkflowDefinition.Create(
            "workflow.durable.auto-resume.transient-persistence-failure",
            coordination: WorkflowCoordinationConfiguration.Durable);
        var workflow = CreateWorkflow(
            definition,
            Dispatch("dispatch", "sample.dispatch"),
            new JoinWorkflowStepDefinition("join"));
        var run = WorkflowRunState.Create(
            workflow,
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        run.MarkStepCompleted("dispatch", [workerId]);
        run.Block([WorkMessage.Error("sample.blocked", "Blocked before auto-resume.")]);
        var completedWorker = CreateSnapshot(
            workerId,
            WorkerState.Completed,
            new HashSet<WorkIdentifier>
            {
                new("workflow-run", run.Id.Value.ToString("D")),
            },
            new WorkflowProvenance(run.Id, run.DefinitionName, "dispatch"));
        var store = new RawWorkflowPersistenceStore(
            [],
            persisted =>
            {
                if (persisted.Status == WorkflowRunStatus.Running &&
                    persisted.Steps.Single(step => step.Name == "join").Status == WorkflowStepRunStatus.Pending &&
                    Interlocked.Increment(ref runningWriteAttempts) == 1)
                {
                    return Task.FromException(new InvalidOperationException("transient auto-resume persistence failure"));
                }

                return Task.CompletedTask;
            });
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([workflow]),
            persistenceStore: store,
            systemName: "workflow-tests",
            createSession: _ =>
            {
                Interlocked.Increment(ref executionSessions);
                return new TestWorkSystemSession(
                    new DelegateQueueService((_, _, _, _) => throw new NotSupportedException()),
                    query: new DelegateQueryService(id => Task.FromResult<WorkerSnapshot?>(
                        id == workerId ? completedWorker : null)));
            },
            createWorkerHandle: _ => throw new InvalidOperationException(
                "The authoritative completed child should settle without a worker handle."),
            getAuthoritativeWorker: (id, _) => Task.FromResult<WorkerSnapshot?>(
                id == workerId ? completedWorker : null));
        GetRuns(runtime).TryAdd(run.Id, run);

        await runtime.ObserveFinalWorkflowChild(completedWorker, CancellationToken.None);
        var completion = await run.WaitForCompletion().WaitAsync(TimeSpan.FromSeconds(5));
        await runtime.WaitForExecutions(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        await runtime.StopBackgroundTasks(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(completion.IsCompletedSuccessfully);
        Assert.Equal(2, Volatile.Read(ref runningWriteAttempts));
        Assert.Equal(1, Volatile.Read(ref executionSessions));
        Assert.Equal(0, GetActionGateCount(runtime));
    }

    [Fact]
    public async Task HandOffAutoResumeRequestWhenAnExistingRetryRetires()
    {
        var workerId = WorkerId.New();
        var runningWriteAttempts = 0;
        var executionSessions = 0;
        var authoritativeLookupStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseAuthoritativeLookup = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var definition = WorkflowDefinition.Create(
            "workflow.durable.auto-resume.retry-retirement-handoff",
            coordination: WorkflowCoordinationConfiguration.Durable);
        var workflow = CreateWorkflow(
            definition,
            Dispatch("dispatch", "sample.dispatch"),
            new JoinWorkflowStepDefinition("join"));
        var run = WorkflowRunState.Create(
            workflow,
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        run.MarkStepCompleted("dispatch", [workerId]);
        run.Block([WorkMessage.Error("sample.blocked", "Blocked before auto-resume.")]);
        var runningWorker = CreateSnapshot(workerId, WorkerState.Running);
        var completedWorker = CreateSnapshot(
            workerId,
            WorkerState.Completed,
            new HashSet<WorkIdentifier>
            {
                new("workflow-run", run.Id.Value.ToString("D")),
            },
            new WorkflowProvenance(run.Id, run.DefinitionName, "dispatch"));
        var store = new RawWorkflowPersistenceStore(
            [],
            persisted =>
            {
                if (persisted.Status == WorkflowRunStatus.Running &&
                    persisted.Steps.Single(step => step.Name == "join").Status == WorkflowStepRunStatus.Pending &&
                    Interlocked.Increment(ref runningWriteAttempts) == 1)
                {
                    return Task.FromException(new InvalidOperationException(
                        "transient auto-resume persistence failure during retry retirement"));
                }

                return Task.CompletedTask;
            });
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([workflow]),
            persistenceStore: store,
            systemName: "workflow-tests",
            createSession: _ =>
            {
                Interlocked.Increment(ref executionSessions);
                return new TestWorkSystemSession(
                    new DelegateQueueService((_, _, _, _) => throw new NotSupportedException()),
                    query: new DelegateQueryService(id => Task.FromResult<WorkerSnapshot?>(
                        id == workerId ? completedWorker : null)));
            },
            createWorkerHandle: _ => throw new InvalidOperationException(
                "The authoritative completed child should settle without a worker handle."),
            getAuthoritativeWorker: async (id, cancellationToken) =>
            {
                if (id != workerId)
                {
                    return null;
                }

                authoritativeLookupStarted.TrySetResult();
                await releaseAuthoritativeLookup.Task.WaitAsync(cancellationToken);
                return runningWorker;
            });
        GetRuns(runtime).TryAdd(run.Id, run);
        var scheduleRetry = typeof(WorkflowRuntime).GetMethod(
            "ScheduleAutoResumeRetry",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Expected auto-resume retry scheduler.");

        scheduleRetry.Invoke(runtime, [run.Id]);
        await authoritativeLookupStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await runtime.ObserveFinalWorkflowChild(completedWorker, CancellationToken.None);
        releaseAuthoritativeLookup.TrySetResult();

        var completion = await run.WaitForCompletion().WaitAsync(TimeSpan.FromSeconds(5));
        await runtime.WaitForExecutions(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        await runtime.StopBackgroundTasks(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(completion.IsCompletedSuccessfully);
        Assert.Equal(2, Volatile.Read(ref runningWriteAttempts));
        Assert.Equal(1, Volatile.Read(ref executionSessions));
        Assert.Equal(0, GetAutoResumeRetryCount(runtime));
        Assert.Equal(0, GetActionGateCount(runtime));
    }

    [Fact]
    public async Task RetireHandedOffAutoResumeRequestWhenRunIsNoLongerBlocked()
    {
        var workerId = WorkerId.New();
        var authoritativeLookupStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseAuthoritativeLookup = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var workflow = CreateWorkflow(
            WorkflowDefinition.Create("workflow.auto-resume.retry-retirement-running"),
            Dispatch("dispatch", "sample.dispatch"),
            new JoinWorkflowStepDefinition("join"));
        var run = WorkflowRunState.Create(
            workflow,
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        run.MarkStepCompleted("dispatch", [workerId]);
        run.Block([WorkMessage.Error("sample.blocked", "Blocked before auto-resume.")]);
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([workflow]),
            persistenceStore: null,
            systemName: null,
            createSession: _ => throw new NotSupportedException(),
            createWorkerHandle: _ => throw new NotSupportedException(),
            getAuthoritativeWorker: async (id, cancellationToken) =>
            {
                if (id != workerId)
                {
                    return null;
                }

                authoritativeLookupStarted.TrySetResult();
                await releaseAuthoritativeLookup.Task.WaitAsync(cancellationToken);
                return CreateSnapshot(workerId, WorkerState.Running);
            });
        GetRuns(runtime).TryAdd(run.Id, run);
        var scheduleRetry = typeof(WorkflowRuntime).GetMethod(
            "ScheduleAutoResumeRetry",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Expected auto-resume retry scheduler.");

        scheduleRetry.Invoke(runtime, [run.Id]);
        await authoritativeLookupStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        run.MarkRunning();
        scheduleRetry.Invoke(runtime, [run.Id]);
        releaseAuthoritativeLookup.TrySetResult();
        await runtime.StopBackgroundTasks(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(WorkflowRunStatus.Running, run.GetStatus());
        Assert.Equal(0, GetAutoResumeRetryCount(runtime));
    }

    [Fact]
    public async Task ContinueAutoResumeRetryAfterCompetingCancellationFails()
    {
        var workerId = WorkerId.New();
        var runningWriteAttempts = 0;
        var definition = WorkflowDefinition.Create(
            "workflow.durable.auto-resume.failed-competing-cancellation",
            coordination: WorkflowCoordinationConfiguration.Durable);
        var workflow = CreateWorkflow(
            definition,
            Dispatch("dispatch", "sample.dispatch"),
            new JoinWorkflowStepDefinition("join"));
        var run = WorkflowRunState.Create(
            workflow,
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        run.MarkStepCompleted("dispatch", [workerId]);
        run.Block([WorkMessage.Error("sample.blocked", "Blocked before auto-resume.")]);
        var completedWorker = CreateSnapshot(
            workerId,
            WorkerState.Completed,
            new HashSet<WorkIdentifier>
            {
                new("workflow-run", run.Id.Value.ToString("D")),
            },
            new WorkflowProvenance(run.Id, run.DefinitionName, "dispatch"));
        var store = new RawWorkflowPersistenceStore(
            [],
            persisted =>
            {
                if (persisted.Status == WorkflowRunStatus.Running &&
                    persisted.Steps.Single(step => step.Name == "join").Status == WorkflowStepRunStatus.Pending &&
                    Interlocked.Increment(ref runningWriteAttempts) == 1)
                {
                    return Task.FromException(new InvalidOperationException(
                        "transient auto-resume persistence failure"));
                }

                return Task.CompletedTask;
            });
        var workerOperations = new BlockingRejectingWorkerOperations();
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([workflow]),
            persistenceStore: store,
            systemName: "workflow-tests",
            createSession: _ => new TestWorkSystemSession(
                new DelegateQueueService((_, _, _, _) => throw new NotSupportedException()),
                workerOperations,
                new DelegateQueryService(_ => Task.FromResult<WorkerSnapshot?>(
                    CreateSnapshot(workerId, WorkerState.Running)))),
            createWorkerHandle: _ => throw new InvalidOperationException(
                "The retained child receipt should settle without a worker handle."),
            getAuthoritativeWorker: (_, _) => Task.FromResult<WorkerSnapshot?>(
                CreateSnapshot(workerId, WorkerState.Running)));
        GetRuns(runtime).TryAdd(run.Id, run);

        await runtime.ObserveFinalWorkflowChild(completedWorker, CancellationToken.None);
        var cancellation = runtime.Execute(
            run.Id,
            WorkflowAction.Cancel,
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        await workerOperations.ExecutionStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(TimeSpan.FromMilliseconds(500));

        Assert.Equal(1, GetAutoResumeRetryCount(runtime));
        Assert.Equal(1, Volatile.Read(ref runningWriteAttempts));

        workerOperations.ReleaseExecution.TrySetResult();
        var cancellationOutcome = await cancellation.WaitAsync(TimeSpan.FromSeconds(5));
        var completion = await run.WaitForCompletion().WaitAsync(TimeSpan.FromSeconds(5));
        await runtime.WaitForExecutions(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        await runtime.StopBackgroundTasks(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(WorkflowActionStatus.Invalid, cancellationOutcome.Status);
        Assert.True(completion.IsCompletedSuccessfully);
        Assert.Equal(2, Volatile.Read(ref runningWriteAttempts));
        Assert.Equal(0, GetAutoResumeRetryCount(runtime));
        Assert.Equal(0, GetActionGateCount(runtime));
    }

    [Fact]
    public async Task StopLiveAutoResumeRetryWhenExecutionLifetimeIsCanceled()
    {
        var workerId = WorkerId.New();
        var runningWriteAttempts = 0;
        var definition = WorkflowDefinition.Create(
            "workflow.durable.auto-resume.retry-shutdown",
            coordination: WorkflowCoordinationConfiguration.Durable);
        var workflow = CreateWorkflow(
            definition,
            Dispatch("dispatch", "sample.dispatch"),
            new JoinWorkflowStepDefinition("join"));
        var run = WorkflowRunState.Create(
            workflow,
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        run.MarkStepCompleted("dispatch", [workerId]);
        run.Block([WorkMessage.Error("sample.blocked", "Blocked before auto-resume.")]);
        var completedWorker = CreateSnapshot(
            workerId,
            WorkerState.Completed,
            new HashSet<WorkIdentifier>
            {
                new("workflow-run", run.Id.Value.ToString("D")),
            },
            new WorkflowProvenance(run.Id, run.DefinitionName, "dispatch"));
        var store = new RawWorkflowPersistenceStore(
            [],
            persisted =>
            {
                if (persisted.Status == WorkflowRunStatus.Running)
                {
                    Interlocked.Increment(ref runningWriteAttempts);
                    return Task.FromException(new InvalidOperationException(
                        "persistent auto-resume persistence failure"));
                }

                return Task.CompletedTask;
            });
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([workflow]),
            persistenceStore: store,
            systemName: "workflow-tests",
            createSession: _ => throw new NotSupportedException(),
            createWorkerHandle: _ => throw new NotSupportedException(),
            getAuthoritativeWorker: (id, _) => Task.FromResult<WorkerSnapshot?>(
                id == workerId ? completedWorker : null));
        GetRuns(runtime).TryAdd(run.Id, run);

        await runtime.ObserveFinalWorkflowChild(completedWorker, CancellationToken.None);
        await TestEventually.Until(
            () => Task.FromResult(Volatile.Read(ref runningWriteAttempts) >= 2),
            "Expected the blocked run to retry auto-resume after the initial failure.");
        Assert.Equal(1, GetAutoResumeRetryCount(runtime));

        runtime.CancelExecutionLifetime();
        await runtime.StopBackgroundTasks(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        var attemptsAfterStop = Volatile.Read(ref runningWriteAttempts);
        await Task.Delay(TimeSpan.FromMilliseconds(250));

        Assert.Equal(attemptsAfterStop, Volatile.Read(ref runningWriteAttempts));
        Assert.Equal(0, GetAutoResumeRetryCount(runtime));
        Assert.Equal(WorkflowRunStatus.Blocked, run.GetStatus());
        Assert.Equal(0, GetActionGateCount(runtime));
    }

    [Theory]
    [InlineData(WorkflowCanceledChildBehavior.Continue, WorkflowRunStatus.Completed)]
    [InlineData(WorkflowCanceledChildBehavior.Block, WorkflowRunStatus.Blocked)]
    [InlineData(WorkflowCanceledChildBehavior.CancelWorkflow, WorkflowRunStatus.Blocked)]
    public async Task AutoResumeBlockedRunOnlyWhenAuthoritativeCanceledSiblingPolicyContinues(
        WorkflowCanceledChildBehavior canceledChildBehavior,
        WorkflowRunStatus expectedStatus)
    {
        var completedWorkerId = WorkerId.New();
        var canceledWorkerId = WorkerId.New();
        var definition = WorkflowDefinition.Create(
            $"workflow.durable.auto-resume.canceled-{canceledChildBehavior.ToString().ToLowerInvariant()}",
            coordination: WorkflowCoordinationConfiguration.Durable);
        var workflow = CreateWorkflow(
            definition,
            new DispatchEachWorkflowStepDefinition(
                "fan-out",
                new WorkflowStepReference<object?>("source"),
                WorkDefinition.Create("sample.process"),
                new WorkflowOutputSelector("/items"),
                canceledChildBehavior));
        var run = WorkflowRunState.Create(
            workflow,
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        run.MarkStepCompleted("fan-out", [completedWorkerId, canceledWorkerId]);
        run.Block([WorkMessage.Error("sample.blocked", "Blocked before auto-resume.")]);
        var completedWorker = CreateSnapshot(
            completedWorkerId,
            WorkerState.Completed,
            new HashSet<WorkIdentifier>
            {
                new("workflow-run", run.Id.Value.ToString("D")),
            },
            new WorkflowProvenance(run.Id, run.DefinitionName, "fan-out"));
        WorkerSnapshot? canceledWorker = null;
        var store = new RawWorkflowPersistenceStore([]);
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([workflow]),
            persistenceStore: store,
            systemName: "workflow-tests",
            createSession: _ => new TestWorkSystemSession(
                new DelegateQueueService((_, _, _, _) => throw new NotSupportedException()),
                query: new DelegateQueryService(workerId => Task.FromResult<WorkerSnapshot?>(workerId switch
                {
                    var id when id == completedWorkerId => completedWorker,
                    var id when id == canceledWorkerId => canceledWorker,
                    _ => null,
                }))),
            createWorkerHandle: _ => throw new InvalidOperationException(
                "Authoritative final snapshots should settle the recovered workflow without worker handles."),
            getAuthoritativeWorker: (workerId, _) => Task.FromResult<WorkerSnapshot?>(workerId switch
            {
                var id when id == completedWorkerId => completedWorker,
                var id when id == canceledWorkerId => canceledWorker,
                _ => null,
            }));
        GetRuns(runtime).TryAdd(run.Id, run);

        // Completion can arrive before the new owner can see the sibling.
        // Even Continue needs evidence of its final state.
        await runtime.TryAutoResumeBlockedRunForCompletedWorker(completedWorkerId, CancellationToken.None);
        Assert.Equal(WorkflowRunStatus.Blocked, runtime.Get(run.Id)?.Status);
        Assert.Empty(store.UpsertedRuns);
        Assert.Empty(GetExecutions(runtime));

        canceledWorker = CreateSnapshot(
            canceledWorkerId,
            WorkerState.Canceled,
            new HashSet<WorkIdentifier>
            {
                new("workflow-run", run.Id.Value.ToString("D")),
            },
            new WorkflowProvenance(run.Id, run.DefinitionName, "fan-out"));
        await runtime.TryAutoResumeBlockedRunForCompletedWorker(completedWorkerId, CancellationToken.None);

        if (expectedStatus == WorkflowRunStatus.Completed)
        {
            await TestEventually.Until(
                () => runtime.Get(run.Id)?.Status == expectedStatus,
                "Expected Continue to treat the authoritative canceled sibling as settled.");
            return;
        }

        Assert.Equal(expectedStatus, runtime.Get(run.Id)?.Status);
        Assert.Empty(GetExecutions(runtime));
    }

    [Fact]
    public async Task AutoResumeReceiptPersistenceCannotRestoreTheBlockedState()
    {
        var workerId = WorkerId.New();
        var runningWriteEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRunningWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstRunningWrite = 0;
        var definition = WorkflowDefinition.Create(
            "workflow.durable.auto-resume.receipt-race",
            coordination: WorkflowCoordinationConfiguration.Durable);
        var workflow = CreateWorkflow(
            definition,
            Dispatch("dispatch", "sample.dispatch"),
            new JoinWorkflowStepDefinition("join"));
        var store = new RawWorkflowPersistenceStore(
            [],
            async persisted =>
            {
                if (persisted.Status == WorkflowRunStatus.Running &&
                    Interlocked.CompareExchange(ref firstRunningWrite, 1, 0) == 0)
                {
                    runningWriteEntered.TrySetResult();
                    await releaseRunningWrite.Task;
                }
            });
        var run = WorkflowRunState.Create(
            workflow,
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        run.MarkStepCompleted("dispatch", [workerId]);
        run.Block([WorkMessage.Error("sample.blocked", "Blocked before auto-resume.")]);
        var completedWorker = CreateSnapshot(
            workerId,
            WorkerState.Completed,
            new HashSet<WorkIdentifier>
            {
                new("workflow-run", run.Id.Value.ToString("D")),
            },
            new WorkflowProvenance(run.Id, run.DefinitionName, "dispatch"));
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([workflow]),
            persistenceStore: store,
            systemName: "workflow-tests",
            createSession: _ => throw new NotSupportedException(),
            createWorkerHandle: _ => throw new NotSupportedException(),
            getAuthoritativeWorker: (id, _) => Task.FromResult<WorkerSnapshot?>(
                id == workerId ? completedWorker : null));
        GetRuns(runtime).TryAdd(run.Id, run);

        var autoResume = runtime.TryAutoResumeBlockedRunForCompletedWorker(workerId, CancellationToken.None);
        await runningWriteEntered.Task.WaitAsync(TimeSpan.FromSeconds(1));
        var receiptPersistence = runtime.ObserveFinalWorkflowChild(completedWorker, CancellationToken.None);
        await Task.Delay(TimeSpan.FromMilliseconds(50));
        Assert.False(receiptPersistence.IsCompleted);

        releaseRunningWrite.TrySetResult();
        await Task.WhenAll(autoResume, receiptPersistence).WaitAsync(TimeSpan.FromSeconds(5));
        await runtime.WaitForExecutions(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.DoesNotContain(
            store.UpsertedRuns,
            persisted => persisted.ChildReceipts.Count > 0 && persisted.Status == WorkflowRunStatus.Blocked);
        Assert.Contains(
            store.UpsertedRuns,
            persisted => persisted.ChildReceipts.Any(receipt => receipt.WorkerId == workerId) &&
                persisted.Status is WorkflowRunStatus.Running or WorkflowRunStatus.Completed);
    }

    [Fact]
    public async Task IgnoreCompletedWorkersThatCannotIdentifyAWorkflowRun()
    {
        var workerId = WorkerId.New();
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([]),
            persistenceStore: null,
            systemName: null,
            createSession: _ => throw new NotSupportedException(),
            createWorkerHandle: _ => throw new NotSupportedException(),
            getAuthoritativeWorker: (id, _) => Task.FromResult(
                id == workerId ? CreateSnapshot(workerId, WorkerState.Completed) : null));

        await runtime.TryAutoResumeBlockedRunForCompletedWorker(WorkerId.New(), CancellationToken.None);
        await runtime.TryAutoResumeBlockedRunForCompletedWorker(workerId, CancellationToken.None);

        Assert.Equal(0, runtime.Version);
    }

    [Fact]
    public async Task ClearRunsCancelsHandlesAndDisposesActiveExecutionControls()
    {
        var workerId = WorkerId.New();
        var workflow = CreateWorkflow(
            WorkflowDefinition.Create("workflow.runtime.clear"),
            Dispatch("dispatch", "sample.dispatch"));
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([workflow]),
            persistenceStore: null,
            systemName: null,
            createSession: _ => new TestWorkSystemSession(new DelegateQueueService((_, _, _, _) =>
                Task.FromResult<IWorkerHandle>(new PendingWorkerHandle(workerId)))),
            createWorkerHandle: id => new PendingWorkerHandle(id));
        var handle = await runtime.Start(
            workflow.Definition.Name,
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        await TestEventually.Until(
            () => runtime.Get(handle.RunId!.Value)?.Steps.Single().Status == WorkflowStepRunStatus.Completed,
            "Expected the workflow to enter its pending child execution before clearing runtime state.");

        runtime.ClearRuns();
        var completion = await handle.WaitForCompletion().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(WorkflowRunStatus.Canceled, completion.Status);
        Assert.Null(runtime.Get(handle.RunId!.Value));
    }

    [Fact]
    public async Task IgnoreUnrelatedAndNonFinalWorkersAtWorkflowRetentionBoundaries()
    {
        var childId = WorkerId.New();
        var workflow = CreateWorkflow(
            WorkflowDefinition.Create("workflow.runtime.worker-boundaries"),
            Dispatch("dispatch", "sample.dispatch"));
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([workflow]),
            persistenceStore: null,
            systemName: null,
            createSession: _ => new TestWorkSystemSession(new DelegateQueueService((_, _, _, _) =>
                Task.FromResult<IWorkerHandle>(new PendingWorkerHandle(childId)))),
            createWorkerHandle: id => new PendingWorkerHandle(id));
        var handle = await runtime.Start(
            workflow.Definition.Name,
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        await TestEventually.Until(
            () => runtime.Get(handle.RunId!.Value)?.Steps.Single().WorkerIds.Count == 1,
            "Expected the workflow child to be registered before exercising retention boundaries.");
        var unrelated = CreateSnapshot(WorkerId.New(), WorkerState.Completed);
        var runningChild = CreateSnapshot(
            childId,
            WorkerState.Running,
            new HashSet<WorkIdentifier>
            {
                new("workflow-run", handle.RunId!.Value.Value.ToString("D")),
            },
            new WorkflowProvenance(handle.RunId.Value, workflow.Definition.Name, "dispatch"));

        Assert.False(runtime.ShouldKeepWorkflowChildWorker(unrelated));
        await runtime.ObserveFinalWorkflowChild(unrelated, CancellationToken.None);
        await runtime.ObservePurgedWorkflowChild(unrelated, CancellationToken.None);
        await runtime.ObserveFinalWorkflowChild(runningChild, CancellationToken.None);

        Assert.True(runtime.ShouldKeepWorkflowChildWorker(runningChild));
        Assert.Equal(WorkflowRunStatus.Running, runtime.Get(handle.RunId.Value)!.Status);
        runtime.ClearRuns();
    }

    [Fact]
    public async Task RecordFastChildReceiptWhenQueueAcceptanceRegistersTheChild()
    {
        var id = WorkerId.New();
        var workflow = CreateWorkflow(WorkflowDefinition.Create("early-result"), Dispatch("dispatch", "sample.dispatch"));
        WorkflowRuntime runtime = null!;
        WorkerSnapshot? child = null;
        var queue = new DelegateQueueService(async (_, _, _, token) =>
        {
            var run = Assert.Single(GetRuns(runtime).Values);
            child = CreateSnapshot(id, WorkerState.Completed,
                new HashSet<WorkIdentifier> { new("workflow-run", run.Id.ToString()) },
                new WorkflowProvenance(run.Id, run.DefinitionName, "dispatch"));
            await runtime.ObserveFinalWorkflowChild(child, token);
            Assert.Empty(run.ToSnapshot().ChildReceipts);
            return new TestWorkerHandle(WorkQueueOutcome.Accepted(id), id,
                Task.FromResult(new WorkCompletion(WorkCompletionStatus.Completed, child, null, [])));
        });
        runtime = CreateRuntime(new WorkflowCatalog([workflow]), null, null,
            _ => new TestWorkSystemSession(queue), _ => throw new NotSupportedException(),
            getAuthoritativeWorker: (_, _) => Task.FromResult(child));
        var handle = await runtime.Start(workflow.Definition.Name, WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        var completion = await handle.WaitForCompletion().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(WorkflowRunStatus.Completed, completion.Status);
        Assert.Equal(id, Assert.Single(completion.Run!.ChildReceipts).WorkerId);
        Assert.False(runtime.ShouldRetryWorkflowChildFinalization(child!));
    }

    [Fact]
    public async Task RecordChildWhenRegistrationWinsDuringProvenanceValidation()
    {
        var workflow = CreateWorkflow(WorkflowDefinition.Create("registration-race"), Dispatch("dispatch", "sample.dispatch"));
        var runtime = CreateRuntime(new WorkflowCatalog([workflow]), null, null,
            _ => throw new NotSupportedException(), _ => throw new NotSupportedException());
        var run = WorkflowRunState.Create(workflow, WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        GetRuns(runtime).TryAdd(run.Id, run);
        run.MarkStepRunning("dispatch");
        var id = WorkerId.New();
        // The observer has already missed the worker ID. Complete registration
        // before it can publish the pending receipt for the executor to pick up.
        var identifiers = new RegisterOnRead(() => run.MarkStepCompleted("dispatch", [id]))
        {
            new("workflow-run", run.Id.ToString()),
        };
        var child = CreateSnapshot(id, WorkerState.Completed, identifiers,
            new WorkflowProvenance(run.Id, run.DefinitionName, "dispatch"));

        await runtime.ObserveFinalWorkflowChild(child, CancellationToken.None);

        Assert.Equal(id, Assert.Single(run.GetChildReceipts()).WorkerId);
        Assert.False(runtime.ShouldRetryWorkflowChildFinalization(child));
        Assert.False(runtime.ShouldKeepWorkflowChildWorker(child));
    }

    private sealed class RegisterOnRead(Action register) : HashSet<WorkIdentifier>, IReadOnlySet<WorkIdentifier>
    {
        IEnumerator<WorkIdentifier> IEnumerable<WorkIdentifier>.GetEnumerator()
        {
            register();
            return base.GetEnumerator();
        }
    }

    [Fact]
    public async Task RetainFastFinalChildUntilWorkflowStepRegistrationCatchesUp()
    {
        var childId = WorkerId.New();
        var workflow = CreateWorkflow(
            WorkflowDefinition.Create("workflow.runtime.fast-child-registration"),
            Dispatch("dispatch", "sample.dispatch"));
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([workflow]),
            persistenceStore: null,
            systemName: null,
            createSession: _ => throw new NotSupportedException(),
            createWorkerHandle: _ => throw new NotSupportedException());
        var run = WorkflowRunState.Create(
            workflow,
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        run.MarkStepRunning("dispatch");
        GetRuns(runtime).TryAdd(run.Id, run);
        var forgedChild = CreateSnapshot(
            WorkerId.New(),
            WorkerState.Completed,
            new HashSet<WorkIdentifier>
            {
                new("workflow-run", WorkflowRunId.New().ToString()),
            },
            workflowProvenance: new WorkflowProvenance(run.Id, run.DefinitionName, "dispatch"));
        var child = CreateSnapshot(
            childId,
            WorkerState.Completed,
            new HashSet<WorkIdentifier>
            {
                new("workflow-run", run.Id.Value.ToString("D")),
            },
            new WorkflowProvenance(run.Id, run.DefinitionName, "dispatch"));

        await runtime.ObserveFinalWorkflowChild(forgedChild, CancellationToken.None);
        await runtime.ObserveFinalWorkflowChild(child, CancellationToken.None);

        Assert.False(runtime.ShouldKeepWorkflowChildWorker(forgedChild));
        Assert.True(runtime.ShouldKeepWorkflowChildWorker(child));
        Assert.False(runtime.ShouldRetryWorkflowChildFinalization(child));
        Assert.Empty(runtime.Get(run.Id)!.ChildReceipts);

        run.MarkStepCompleted("dispatch", [childId]);

        Assert.True(runtime.ShouldRetryWorkflowChildFinalization(child));
        await runtime.ObserveFinalWorkflowChild(child, CancellationToken.None);

        Assert.False(runtime.ShouldRetryWorkflowChildFinalization(child));
        Assert.False(runtime.ShouldKeepWorkflowChildWorker(child));
        Assert.Contains(runtime.Get(run.Id)!.ChildReceipts, receipt => receipt.WorkerId == childId);
        runtime.ClearRuns();
    }

    [Theory]
    [InlineData("success")]
    [InlineData("unknown-workflow")]
    [InlineData("other-run")]
    [InlineData("other-definition")]
    [InlineData("other-fingerprint")]
    [InlineData("other-child")]
    [InlineData("other-step")]
    [InlineData("other-work")]
    [InlineData("canceled")]
    [InlineData("not-dispatched")]
    [InlineData("mismatch-failure")]
    [InlineData("other-failure")]
    [InlineData("parent-canceled")]
    [InlineData("canceled-wrong-work")]
    [InlineData("canceled-other-receipt")]
    [InlineData("canceled-other-name")]
    [InlineData("canceled-sibling")]
    [InlineData("canceled-receipt")]
    [InlineData("canceled-no-revision")]
    [InlineData("pending-cancel")]
    [InlineData("other-system")]
    public async Task ClassifyReclaimedChildrenByDispatchCompatibilityAndSuccessfulReceipt(string scenario)
    {
        var workflow = CreateWorkflow(
            WorkflowDefinition.Create("workflow.runtime.reclaim", coordination: WorkflowCoordinationConfiguration.Durable),
            Dispatch("dispatch", "sample.dispatch"));
        var run = WorkflowRunState.Create(workflow, WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        var id = WorkerId.New();
        run.MarkStepCompleted("dispatch", [scenario == "not-dispatched" ? WorkerId.New() : id]);
        var receipt = new WorkflowChildReceipt(
            scenario == "other-child" ? WorkerId.New() : id,
            scenario == "other-step" ? "other" : "dispatch",
            scenario == "other-work" ? "other" : "sample.dispatch",
            scenario == "canceled" ? WorkerState.Canceled : WorkerState.Completed,
            DateTimeOffset.UtcNow, [], null);
        var saved = run.ToPersistenceRecord("workflow-tests") with { ChildReceipts = [receipt], RunRevision = 2 };
        saved = scenario switch
        {
            "mismatch-failure" or "other-failure" => saved with
            {
                Status = WorkflowRunStatus.Failed,
                Messages = [WorkMessage.Error(scenario == "mismatch-failure" ? "workable.workflow.definition_mismatch" : "other", "Stopped.")],
                ChildReceipts = [],
            },
            "other-definition" => saved with { DefinitionName = "other" },
            "other-system" => saved with { WorkSystemName = "another-host" },
            "parent-canceled" or "canceled-wrong-work" => saved with { Status = WorkflowRunStatus.Canceled, ChildReceipts = [] },
            "canceled-sibling" => saved with { Status = WorkflowRunStatus.Canceled, ChildReceipts = [receipt with { WorkerId = WorkerId.New() }] },
            "canceled-other-name" => saved with { Status = WorkflowRunStatus.Canceled, ChildReceipts = [receipt with { State = WorkerState.Canceled, DefinitionName = "other" }] },
            "canceled-other-receipt" or "canceled-receipt" => saved with
            {
                Status = WorkflowRunStatus.Canceled,
                ChildReceipts = [receipt with { State = WorkerState.Canceled, StepName = scenario == "canceled-receipt" ? "dispatch" : "other" }],
            },
            "canceled-no-revision" => saved with { Status = WorkflowRunStatus.Canceled, RunRevision = null, ChildReceipts = [] },
            "pending-cancel" => saved with { PendingControlAction = "Cancel", ChildReceipts = [] },
            "other-fingerprint" => saved with { DefinitionFingerprint = "other" },
            "other-run" => saved with { RunId = WorkflowRunId.New() },
            _ => saved,
        };
        var store = new RawWorkflowPersistenceStore([saved], _ => throw new NotSupportedException());
        var runtime = CreateRuntime(new WorkflowCatalog([workflow]), store, "workflow-tests",
            _ => throw new NotSupportedException(), _ => throw new NotSupportedException());
        var entry = new WorkQueueDurabilityEntry(new WorkQueueDurabilityLease(id, "peer", "lease"),
            scenario == "canceled-wrong-work" ? "another" : "sample.dispatch", null, WorkerOptions.Default, WorkConfiguration.Default, saved.RequestContext, saved.CreatedAt)
        {
            WorkflowProvenance = new WorkflowProvenance(run.Id,
                scenario == "unknown-workflow" ? "other" : run.DefinitionName, "dispatch"),
        };
        var expected = scenario switch
        {
            "success" => WorkflowClaimStatus.AlreadyCompleted,
            "unknown-workflow" or "other-run" or "other-definition" or "other-fingerprint" or
                "not-dispatched" or "mismatch-failure" or "canceled-wrong-work" or "pending-cancel" or
                "canceled-other-receipt" or "canceled-other-name" or "canceled-no-revision" or "other-system" => WorkflowClaimStatus.Incompatible,
            "parent-canceled" or "canceled-receipt" or "canceled-sibling" => WorkflowClaimStatus.ParentCanceled,
            _ => WorkflowClaimStatus.Compatible,
        };
        Assert.Equal(expected, await runtime.InspectChildClaim(entry.WorkflowProvenance, id, entry.DefinitionName, false, CancellationToken.None));
        Assert.Null(runtime.Get(run.Id));
        Assert.Empty(store.UpsertedRuns);
    }

    [Theory]
    [InlineData("match")]
    [InlineData("fingerprint")]
    [InlineData("identifier")]
    [InlineData("different-worker")]
    [InlineData("different-step")]
    [InlineData("lease")]
    [InlineData("unversioned")]
    [InlineData("conflict")]
    [InlineData("unavailable")]
    public async Task RemoteChildCanPublishOnlyItsOwnLeasedResultWithoutAdoptingTheParent(string scenario)
    {
        var workflow = CreateWorkflow(
            WorkflowDefinition.Create("workflow.runtime.remote", coordination: WorkflowCoordinationConfiguration.Durable),
            Dispatch("dispatch", "sample.dispatch"), new JoinWorkflowStepDefinition("ready"));
        var run = WorkflowRunState.Create(workflow, WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        var id = WorkerId.New();
        run.MarkStepCompleted("dispatch", [scenario == "different-worker" ? WorkerId.New() : id]);
        var saved = run.ToPersistenceRecord("workflow-tests") with { RunRevision = scenario == "unversioned" ? null : 3 };
        if (scenario == "fingerprint") saved = saved with { DefinitionFingerprint = "old" };
        var attempts = 0;
        var store = new RawWorkflowPersistenceStore([saved], _ =>
        {
            if (++attempts == 1)
            {
                if (scenario == "conflict") throw new WorkflowPersistenceConflictException(run.Id);
                if (scenario == "unavailable")
                    throw new WorkPersistenceStoreUnavailableException("Receipt unavailable", new TimeoutException());
            }
            return Task.CompletedTask;
        });
        var runtime = CreateRuntime(new WorkflowCatalog([workflow]), store, "workflow-tests",
            _ => throw new NotSupportedException(), _ => throw new NotSupportedException());
        var child = CreateSnapshot(id, WorkerState.Completed,
            new HashSet<WorkIdentifier> { new("workflow-run", scenario == "identifier" ? "bad" : run.Id.ToString()) },
            new WorkflowProvenance(run.Id, run.DefinitionName, scenario == "different-step" ? "ready" : "dispatch"));
        var lease = new WorkQueueDurabilityLease(scenario == "lease" ? WorkerId.New() : id, "peer", "lease");
        var publication = runtime.ObserveFinalWorkflowChild(child, CancellationToken.None, lease);
        if (scenario is not ("match" or "unavailable"))
        {
            var rejected = await Assert.ThrowsAsync<WorkQueueDurabilityLeaseLostException>(() => publication);
            Assert.Equal(lease, Assert.Single(rejected.Leases));
            Assert.Null(runtime.Get(run.Id));
            if (scenario == "conflict")
            {
                Assert.Single(store.UpsertedRuns);
                Assert.Equal(2, store.ListCalls);
            }
            else Assert.Empty(store.UpsertedRuns);
            return;
        }

        await publication;
        Assert.Null(runtime.Get(run.Id));
        if (scenario == "unavailable")
        {
            Assert.Equal(3, store.ListCalls);
            Assert.Equal(2, store.UpsertedRuns.Count);
            Assert.Equal(store.UpsertedRuns[0].ChildReceipts, store.UpsertedRuns[1].ChildReceipts);
            Assert.Equal(store.UpsertedRuns[0].ReceiptLeases, store.UpsertedRuns[1].ReceiptLeases);
        }
        else Assert.Single(store.UpsertedRuns);
        var written = store.UpsertedRuns.Last();
        Assert.Equal(3, written.RunRevision);
        Assert.Equal(saved.Steps, written.Steps);
        Assert.Equal(saved.Status, written.Status);
        Assert.Equal(lease, Assert.Single(written.ReceiptLeases));
        Assert.Equal(id, Assert.Single(written.ChildReceipts).WorkerId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReconcileRunningJoinOnlyWhenTheRemovedMemberHasASavedSuccess(bool removeUnfinished)
    {
        var workflow = CreateWorkflow(
            WorkflowDefinition.Create("workflow.runtime.siblings", coordination: WorkflowCoordinationConfiguration.Durable),
            Dispatch("dispatch", "sample.dispatch"), new JoinWorkflowStepDefinition("ready"));
        var run = WorkflowRunState.Create(workflow, WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        var mine = WorkerId.New();
        var peer = WorkerId.New();
        run.MarkStepCompleted("dispatch", [mine, peer]);
        run.MarkStepRunning("ready", [mine, peer]);
        var original = run.ToPersistenceRecord("workflow-tests");
        var saved = original with
        {
            RunRevision = 1,
            Steps = [original.Steps[0], original.Steps[1] with { WorkerIds = [removeUnfinished ? peer : mine] }],
            ChildReceipts = [new WorkflowChildReceipt(peer, "dispatch", "sample.dispatch", WorkerState.Completed,
                DateTimeOffset.UtcNow, [], WorkOutput.FromValue("peer result"))],
        };
        var store = new RawWorkflowPersistenceStore([saved], row => row.RunRevision == 0
            ? throw new WorkflowPersistenceConflictException(run.Id) : Task.CompletedTask);
        var runtime = CreateRuntime(new WorkflowCatalog([workflow]), store, "workflow-tests",
            _ => throw new NotSupportedException(), _ => throw new NotSupportedException());
        GetRuns(runtime).TryAdd(run.Id, run);
        var child = CreateSnapshot(mine, WorkerState.Completed,
            workflowProvenance: new WorkflowProvenance(run.Id, run.DefinitionName, "dispatch"));
        var write = runtime.ObserveFinalWorkflowChild(child, CancellationToken.None,
            new WorkQueueDurabilityLease(mine, "local", "lease"));
        if (removeUnfinished)
        {
            await Assert.ThrowsAsync<WorkflowPersistenceConflictException>(() => write);
            Assert.Single(store.UpsertedRuns);
            Assert.Null(runtime.Get(run.Id));
            return;
        }

        await write;
        Assert.Equal(2, store.UpsertedRuns.Count);
        var committed = store.UpsertedRuns.Last();
        Assert.Equal(1, committed.RunRevision);
        Assert.Equal(mine, Assert.Single(committed.Steps[1].WorkerIds));
        Assert.Equal(2, committed.ChildReceipts.Count);
        Assert.True(run.TryGetChildReceipt(peer, out var imported));
        Assert.Equal("peer result", imported.Output!.ToValue<string>());
        Assert.Empty(run.ToPersistenceRecord("workflow-tests").ReceiptLeases);
    }

    [Fact]
    public async Task LosingAReceiptWriteRetiresTheLocalRunAndFaultsItsWaiter()
    {
        var workflow = CreateWorkflow(
            WorkflowDefinition.Create("workflow.runtime.conflict", coordination: WorkflowCoordinationConfiguration.Durable),
            Dispatch("dispatch", "sample.dispatch"));
        var run = WorkflowRunState.Create(workflow, WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        var id = WorkerId.New();
        run.MarkStepCompleted("dispatch", [id]);
        var conflict = new WorkflowPersistenceConflictException(run.Id);
        var store = new RawWorkflowPersistenceStore([], _ => throw conflict);
        var runtime = CreateRuntime(
            new WorkflowCatalog([workflow]), store, "workflow-tests",
            _ => throw new NotSupportedException(), _ => throw new NotSupportedException());
        GetRuns(runtime).TryAdd(run.Id, run);
        var child = CreateSnapshot(id, WorkerState.Completed,
            workflowProvenance: new WorkflowProvenance(run.Id, run.DefinitionName, "dispatch"));
        var lease = new WorkQueueDurabilityLease(id, "old", "lease");
        var waiting = run.WaitForCompletion();

        await Assert.ThrowsAsync<WorkflowPersistenceConflictException>(() =>
            runtime.ObserveFinalWorkflowChild(child, CancellationToken.None, lease));

        Assert.Same(conflict, await Assert.ThrowsAsync<WorkflowPersistenceConflictException>(
            () => waiting.WaitAsync(TimeSpan.FromSeconds(1))));
        Assert.Null(runtime.Get(run.Id));
        Assert.Equal(lease, Assert.Single(Assert.Single(store.UpsertedRuns).ReceiptLeases));
        Assert.False(runtime.ShouldRetryWorkflowChildFinalization(child));
    }

    [Fact]
    public async Task AwaitInFlightDurableReceiptPersistenceForDuplicateObservation()
    {
        var childId = WorkerId.New();
        var writeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workflow = CreateWorkflow(
            WorkflowDefinition.Create(
                "workflow.runtime.duplicate-receipt",
                coordination: WorkflowCoordinationConfiguration.Durable),
            Dispatch("dispatch", "sample.dispatch"));
        var store = new RawWorkflowPersistenceStore(
            [],
            async _ =>
            {
                writeEntered.TrySetResult();
                await releaseWrite.Task;
            });
        var other = CreateWorkflow(
            WorkflowDefinition.Create("workflow.other", coordination: WorkflowCoordinationConfiguration.Durable),
            Dispatch("dispatch", "sample.dispatch"));
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([workflow, other]),
            persistenceStore: store,
            systemName: "workflow-tests",
            createSession: _ => throw new NotSupportedException(),
            createWorkerHandle: _ => throw new NotSupportedException());
        var run = WorkflowRunState.Create(
            workflow,
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        run.MarkStepCompleted("dispatch", [childId]);
        GetRuns(runtime).TryAdd(run.Id, run);
        var child = CreateSnapshot(
            childId,
            WorkerState.Completed,
            new HashSet<WorkIdentifier>
            {
                new("workflow-run", run.Id.Value.ToString("D")),
            },
            new WorkflowProvenance(run.Id, run.DefinitionName, "dispatch"));

        var lease = new WorkQueueDurabilityLease(childId, "current", "lease");
        var firstObservation = runtime.ObserveFinalWorkflowChild(child, CancellationToken.None, lease);
        await writeEntered.Task.WaitAsync(TimeSpan.FromSeconds(1));
        var duplicateObservation = runtime.ObserveFinalWorkflowChild(child, CancellationToken.None);

        Assert.False(duplicateObservation.IsCompleted);
        var provenance = child.WorkflowProvenance!;
        Assert.Equal(lease, Assert.Single(run.ToPersistenceRecord("workflow-tests").ReceiptLeases));
        Assert.False(runtime.HasSuccessfulReceipt(provenance, childId, child.DefinitionName));
        releaseWrite.TrySetResult();
        await Task.WhenAll(firstObservation, duplicateObservation).WaitAsync(TimeSpan.FromSeconds(1));

        var persisted = Assert.Single(store.UpsertedRuns);
        Assert.Contains(persisted.ChildReceipts, receipt => receipt.WorkerId == childId);
        Assert.Equal(lease, Assert.Single(persisted.ReceiptLeases));
        Assert.Empty(run.ToPersistenceRecord("workflow-tests").ReceiptLeases);
        Assert.True(runtime.HasSuccessfulReceipt(provenance, childId, child.DefinitionName));
        Assert.Equal(WorkflowClaimStatus.AlreadyCompleted,
            await runtime.InspectChildClaim(provenance, childId, child.DefinitionName, false, CancellationToken.None));
        Assert.Equal(WorkflowClaimStatus.Incompatible, await runtime.InspectChildClaim(
            provenance with { DefinitionName = other.Definition.Name }, childId,
            child.DefinitionName, false, CancellationToken.None));
        Assert.False(runtime.HasSuccessfulReceipt(provenance with { RunId = WorkflowRunId.New() }, childId, child.DefinitionName));
        Assert.False(runtime.HasSuccessfulReceipt(provenance with { DefinitionName = "other" }, childId, child.DefinitionName));
        Assert.False(runtime.HasSuccessfulReceipt(provenance with { StepName = "other" }, childId, child.DefinitionName));
        Assert.False(runtime.HasSuccessfulReceipt(provenance, WorkerId.New(), child.DefinitionName));
        Assert.False(runtime.HasSuccessfulReceipt(provenance, childId, "other"));
    }

    [Fact]
    public async Task PreserveFinalDurableStateWhenAChildReceiptArrivesDuringFinalPersistence()
    {
        var childId = WorkerId.New();
        var finalWriteEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFinalWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workflow = CreateWorkflow(
            WorkflowDefinition.Create(
                "workflow.runtime.final-receipt-race",
                coordination: WorkflowCoordinationConfiguration.Durable),
            Dispatch("dispatch", "sample.dispatch"));
        var store = new RawWorkflowPersistenceStore(
            [],
            async persisted =>
            {
                if (persisted.Status == WorkflowRunStatus.Completed && persisted.ChildReceipts.Count == 0)
                {
                    finalWriteEntered.TrySetResult();
                    await releaseFinalWrite.Task;
                }
            });
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([workflow]),
            persistenceStore: store,
            systemName: "workflow-tests",
            createSession: _ => throw new NotSupportedException(),
            createWorkerHandle: _ => throw new NotSupportedException());
        var run = WorkflowRunState.Create(
            workflow,
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        run.MarkStepCompleted("dispatch", [childId]);
        GetRuns(runtime).TryAdd(run.Id, run);
        var child = CreateSnapshot(
            childId,
            WorkerState.Completed,
            new HashSet<WorkIdentifier>
            {
                new("workflow-run", run.Id.Value.ToString("D")),
            },
            new WorkflowProvenance(run.Id, run.DefinitionName, "dispatch"));
        var settleFinal = typeof(WorkflowRuntime).GetMethod(
            "TryPersistAndSetFinalCompletionWithActionGate",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Expected final workflow settlement method.");
        var finalPersistence = Assert.IsAssignableFrom<Task<bool>>(settleFinal.Invoke(
            runtime,
            [run, run.CreateFinalCompletion(WorkflowRunStatus.Completed), true]));

        await finalWriteEntered.Task.WaitAsync(TimeSpan.FromSeconds(1));
        var receiptPersistence = runtime.ObserveFinalWorkflowChild(child, CancellationToken.None);
        await Task.Delay(TimeSpan.FromMilliseconds(50));
        Assert.False(receiptPersistence.IsCompleted);

        releaseFinalWrite.TrySetResult();
        Assert.True(await finalPersistence.WaitAsync(TimeSpan.FromSeconds(1)));
        await receiptPersistence.WaitAsync(TimeSpan.FromSeconds(1));

        var persisted = store.UpsertedRuns[^1];
        Assert.Equal(WorkflowRunStatus.Completed, persisted.Status);
        Assert.Contains(persisted.ChildReceipts, receipt => receipt.WorkerId == childId);
        Assert.Equal(WorkflowRunStatus.Completed, run.GetStatus());
    }

    [Fact]
    public async Task KeepChildForRetentionAndRequestFinalizationRetryAfterReceiptPersistenceFails()
    {
        var childId = WorkerId.New();
        var attempts = 0;
        var workflow = CreateWorkflow(
            WorkflowDefinition.Create(
                "workflow.runtime.failed-receipt-retry",
                coordination: WorkflowCoordinationConfiguration.Durable),
            Dispatch("dispatch", "sample.dispatch"));
        var store = new RawWorkflowPersistenceStore(
            [],
            _ => Interlocked.Increment(ref attempts) == 1
                ? Task.FromException(new InvalidOperationException("receipt persistence failed"))
                : Task.CompletedTask);
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([workflow]),
            persistenceStore: store,
            systemName: "workflow-tests",
            createSession: _ => throw new NotSupportedException(),
            createWorkerHandle: _ => throw new NotSupportedException());
        var run = WorkflowRunState.Create(
            workflow,
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        run.MarkStepCompleted("dispatch", [childId]);
        GetRuns(runtime).TryAdd(run.Id, run);
        var child = CreateSnapshot(
            childId,
            WorkerState.Completed,
            new HashSet<WorkIdentifier>
            {
                new("workflow-run", run.Id.Value.ToString("D")),
            },
            new WorkflowProvenance(run.Id, run.DefinitionName, "dispatch"));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            runtime.ObserveFinalWorkflowChild(child, CancellationToken.None));

        Assert.Equal("receipt persistence failed", exception.Message);
        Assert.False(runtime.HasSuccessfulReceipt(child.WorkflowProvenance!, childId, child.DefinitionName));
        Assert.True(runtime.ShouldKeepWorkflowChildWorker(child));
        Assert.True(runtime.ShouldRetryWorkflowChildFinalization(child));

        await runtime.ObserveFinalWorkflowChild(child, CancellationToken.None);

        Assert.False(runtime.ShouldRetryWorkflowChildFinalization(child));
        Assert.False(runtime.ShouldKeepWorkflowChildWorker(child));
        Assert.Equal(2, attempts);
        Assert.Contains(
            store.UpsertedRuns,
            persisted => persisted.ChildReceipts.Any(receipt => receipt.WorkerId == childId));
    }

    [Fact]
    public async Task IgnoreCancelWorkflowPolicyForWorkerWithForgedWorkflowIdentifiers()
    {
        var loadWorkerId = WorkerId.New();
        var legitimateChildId = WorkerId.New();
        var forgedWorkerId = WorkerId.New();
        var workflow = CreateWorkflow(
            WorkflowDefinition.Create(
                "workflow.runtime.forged-child-identifiers",
                coordination: WorkflowCoordinationConfiguration.Durable),
            Dispatch("load", "sample.load"),
            new DispatchEachWorkflowStepDefinition(
                "fan-out",
                new WorkflowStepReference<object?>("load"),
                WorkDefinition.Create("sample.process"),
                new WorkflowOutputSelector("/items"),
                WorkflowCanceledChildBehavior.CancelWorkflow),
            new JoinWorkflowStepDefinition("join"));
        var store = new RawWorkflowPersistenceStore([]);
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([workflow]),
            persistenceStore: store,
            systemName: "workflow-tests",
            createSession: _ => throw new InvalidOperationException(
                "A worker that is not recorded against the workflow must not cancel it."),
            createWorkerHandle: _ => throw new NotSupportedException());
        var run = WorkflowRunState.Create(
            workflow,
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        run.MarkStepCompleted("load", [loadWorkerId]);
        run.MarkStepCompleted("fan-out", [legitimateChildId]);
        run.Pause();
        GetRuns(runtime).TryAdd(run.Id, run);
        var forgedWorker = CreateSnapshot(
            forgedWorkerId,
            WorkerState.Canceled,
            new HashSet<WorkIdentifier>
            {
                new("workflow-run", run.Id.Value.ToString("D")),
            });

        await runtime.ObserveFinalWorkflowChild(forgedWorker, CancellationToken.None);

        Assert.Equal(WorkflowRunStatus.Paused, runtime.Get(run.Id)!.Status);
        Assert.Empty(runtime.Get(run.Id)!.ChildReceipts);
        Assert.Empty(store.UpsertedRuns);
        Assert.False(runtime.ShouldKeepWorkflowChildWorker(forgedWorker));
    }

    [Fact]
    public async Task IgnoreForgedWorkflowChildWhenConsideringBlockedRunAutoResume()
    {
        var legitimateChildId = WorkerId.New();
        var forgedWorkerId = WorkerId.New();
        var workflow = CreateWorkflow(
            WorkflowDefinition.Create(
                "workflow.runtime.forged-child-auto-resume",
                coordination: WorkflowCoordinationConfiguration.Durable),
            Dispatch("dispatch", "sample.dispatch"),
            new JoinWorkflowStepDefinition("join"));
        var run = WorkflowRunState.Create(
            workflow,
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        run.MarkStepCompleted("dispatch", [legitimateChildId]);
        run.Block([WorkMessage.Error("workflow.child.blocked", "A child blocked the workflow.")]);
        var forgedWorker = CreateSnapshot(
            forgedWorkerId,
            WorkerState.Completed,
            new HashSet<WorkIdentifier>
            {
                new("workflow-run", run.Id.Value.ToString("D")),
            });
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([workflow]),
            persistenceStore: null,
            systemName: null,
            createSession: _ => throw new InvalidOperationException(
                "A forged child must not resume the workflow."),
            createWorkerHandle: _ => throw new NotSupportedException(),
            getAuthoritativeWorker: (workerId, _) => Task.FromResult<WorkerSnapshot?>(
                workerId == forgedWorkerId ? forgedWorker : null));
        GetRuns(runtime).TryAdd(run.Id, run);

        await runtime.TryAutoResumeBlockedRunForCompletedWorker(forgedWorkerId, CancellationToken.None);

        Assert.Equal(WorkflowRunStatus.Blocked, runtime.Get(run.Id)!.Status);
    }

    [Theory]
    [InlineData("Cancel", WorkAction.Cancel, WorkflowRunStatus.Canceled)]
    [InlineData("Pause", WorkAction.Pause, WorkflowRunStatus.Paused)]
    public async Task InterruptActiveExecutionAndForwardControlToOutstandingChildren(
        string workflowActionName,
        WorkAction childAction,
        WorkflowRunStatus expectedStatus)
    {
        var workflowAction = Enum.Parse<WorkflowAction>(workflowActionName);
        var childId = WorkerId.New();
        var workflow = CreateWorkflow(
            WorkflowDefinition.Create($"workflow.runtime.control.{workflowAction.ToString().ToLowerInvariant()}"),
            Dispatch("dispatch", "sample.dispatch"));
        var workerOperations = new RecordingWorkerOperations();
        var sessionContexts = new ConcurrentQueue<WorkRequestContext>();
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([workflow]),
            persistenceStore: null,
            systemName: null,
            createSession: context =>
            {
                sessionContexts.Enqueue(context);
                return new TestWorkSystemSession(
                    new DelegateQueueService((_, _, _, _) =>
                        Task.FromResult<IWorkerHandle>(new PendingWorkerHandle(childId))),
                    workers: workerOperations,
                    query: new DelegateQueryService(id => Task.FromResult(
                        id == childId ? CreateSnapshot(childId, WorkerState.Running) : null)));
            },
            createWorkerHandle: id => new PendingWorkerHandle(id));
        var startContext = WorkRequestContext.Create(
            WorkInvocationChannel.InProcess,
            new WorkActor("workflow-starter", "Workflow Starter"));
        var operatorContext = WorkRequestContext.Create(
            WorkInvocationChannel.HttpApi,
            new WorkActor("workflow-operator", "Workflow Operator"),
            description: "Cancel for deployment",
            isAuthenticated: true) with
        {
            Authorization = WorkAuthorizationSnapshot.CreateForSystem(
                systemName: null,
                new WorkActor("workflow-operator", "Workflow Operator"),
                ["operators"],
                []),
        };
        var handle = await runtime.Start(workflow.Definition.Name, startContext);
        await TestEventually.Until(
            () => runtime.Get(handle.RunId!.Value)?.Steps.Single().WorkerIds.Contains(childId) == true,
            "Expected the workflow to wait on its child before applying operator control.");

        var outcome = await runtime.Execute(handle.RunId!.Value, workflowAction, operatorContext);
        if (expectedStatus == WorkflowRunStatus.Canceled)
        {
            var completion = await handle.WaitForCompletion().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(expectedStatus, completion.Status);
        }
        else
        {
            await TestEventually.Until(
                () => runtime.Get(handle.RunId.Value)?.Status == expectedStatus,
                "Expected the non-final workflow control state to become visible.");
        }

        Assert.True(outcome.IsAccepted);
        Assert.Equal(expectedStatus, runtime.Get(handle.RunId.Value)!.Status);
        Assert.Contains(workerOperations.Executions, execution =>
            execution.WorkerId == childId && execution.Action == childAction);
        if (workflowAction == WorkflowAction.Cancel)
        {
            Assert.Contains(sessionContexts, context =>
                context.Actor.Id == "workflow-operator" &&
                context.Description == "Cancel for deployment" &&
                context.Authorization is null);
        }
    }

    [Fact]
    public async Task RecoverPendingDurableCancellationWithItsOperatorContext()
    {
        var childId = WorkerId.New();
        var definition = WorkflowDefinition.Create(
            "workflow.runtime.recovered-cancel-context",
            coordination: WorkflowCoordinationConfiguration.Durable);
        var workflow = CreateWorkflow(
            definition,
            Dispatch("dispatch", "sample.dispatch"),
            new JoinWorkflowStepDefinition("join"));
        var cancellationContext = WorkRequestContext.Create(
            WorkInvocationChannel.HttpApi,
            new WorkActor("recovered-operator", "Recovered Operator"),
            description: "Cancel recovered workflow",
            isAuthenticated: true);
        var persistedRun = CreatePersistedRun(
            "workflow-tests",
            WorkflowRunId.New(),
            definition,
            childId,
            WorkflowAction.Cancel.ToString(),
            cancellationContext);
        var store = new RawWorkflowPersistenceStore([persistedRun]);
        var workerOperations = new RecordingWorkerOperations();
        var sessionContexts = new ConcurrentQueue<WorkRequestContext>();
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([workflow]),
            persistenceStore: store,
            systemName: "workflow-tests",
            createSession: context =>
            {
                sessionContexts.Enqueue(context);
                return new TestWorkSystemSession(
                    new DelegateQueueService((_, _, _, _) => throw new NotSupportedException()),
                    workerOperations,
                    new DelegateQueryService(id => Task.FromResult<WorkerSnapshot?>(
                        id == childId ? CreateSnapshot(childId, WorkerState.Running) : null)));
            },
            createWorkerHandle: id => new PendingWorkerHandle(id));

        await runtime.RecoverDurableRuns(CancellationToken.None);
        await TestEventually.Until(
            () => runtime.Get(persistedRun.RunId)?.Status == WorkflowRunStatus.Canceled,
            "Expected the recovered cancellation intent to settle the workflow.");

        Assert.Contains(workerOperations.Executions, execution =>
            execution.WorkerId == childId && execution.Action == WorkAction.Cancel);
        Assert.Contains(sessionContexts, context =>
            context.Actor.Id == "recovered-operator" &&
            context.Description == "Cancel recovered workflow");
    }

    [Theory]
    [InlineData("Pause")]
    [InlineData("Cancel")]
    public async Task DoNotApplyActiveControlWhenDurableIntentPersistenceFails(string actionName)
    {
        var action = Enum.Parse<WorkflowAction>(actionName);
        var childId = WorkerId.New();
        var workflow = CreateWorkflow(
            WorkflowDefinition.Create(
                $"workflow.runtime.control-persistence-{action.ToString().ToLowerInvariant()}",
                coordination: WorkflowCoordinationConfiguration.Durable),
            Dispatch("dispatch", "sample.dispatch"));
        var store = new RawWorkflowPersistenceStore(
            [],
            persisted => persisted.PendingControlAction is not null
                ? Task.FromException(new InvalidOperationException("control intent persistence failed"))
                : Task.CompletedTask);
        var workerOperations = new RecordingWorkerOperations();
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([workflow]),
            persistenceStore: store,
            systemName: "workflow-tests",
            createSession: _ => new TestWorkSystemSession(
                new DelegateQueueService((_, _, _, _) =>
                    Task.FromResult<IWorkerHandle>(new PendingWorkerHandle(childId))),
                workerOperations,
                new DelegateQueryService(id => Task.FromResult<WorkerSnapshot?>(
                    id == childId ? CreateSnapshot(childId, WorkerState.Running) : null))),
            createWorkerHandle: id => new PendingWorkerHandle(id),
            getRegisteredWork: CreateRegisteredWork);
        var requestContext = WorkRequestContext.Create(WorkInvocationChannel.InProcess);
        var handle = await runtime.Start(workflow.Definition.Name, requestContext);
        await TestEventually.Until(
            () => runtime.Get(handle.RunId!.Value)?.Steps.Single().WorkerIds.Contains(childId) == true,
            "Expected the durable workflow to be waiting on its child.");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            runtime.Execute(handle.RunId!.Value, action, requestContext));

        Assert.Equal("control intent persistence failed", exception.Message);
        Assert.Equal(WorkflowRunStatus.Running, runtime.Get(handle.RunId!.Value)?.Status);
        Assert.Null(GetRuns(runtime)[handle.RunId.Value].GetPendingControlAction());
        Assert.Empty(workerOperations.Executions);

        runtime.CancelExecutionLifetime();
        await runtime.WaitForExecutions(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(1));
    }

    [Theory]
    [InlineData("Cancel", true, WorkflowRunStatus.Canceled)]
    [InlineData("Pause", true, WorkflowRunStatus.Paused)]
    [InlineData("Cancel", false, WorkflowRunStatus.Completed)]
    [InlineData("Pause", false, WorkflowRunStatus.Completed)]
    [InlineData("Cancel", true, WorkflowRunStatus.Canceled, true)]
    public async Task SerializeParentActionWithLastChildObservation(string actionName, bool controlFirst,
        WorkflowRunStatus expected, bool remoteCleanup = false)
    {
        var action = Enum.Parse<WorkflowAction>(actionName);
        var writeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource<WorkerSnapshot?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var id = WorkerId.New();
        var dispatches = 0;
        var workflow = CreateWorkflow(WorkflowDefinition.Create("parent-action",
            coordination: WorkflowCoordinationConfiguration.Durable), Dispatch("child", "sample.dispatch"));
        var store = new RawWorkflowPersistenceStore([], async row =>
        {
            if (controlFirst ? row.PendingControlAction == actionName : row.Status == WorkflowRunStatus.Completed)
            {
                writeStarted.TrySetResult();
                await releaseWrite.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
        });
        var runtime = CreateRuntime(new WorkflowCatalog([workflow]), store, "workflow-tests",
            _ => new TestWorkSystemSession(new DelegateQueueService((_, _, _, _) =>
            {
                Interlocked.Increment(ref dispatches);
                return Task.FromResult<IWorkerHandle>(new PendingWorkerHandle(id));
            })), _ => new PendingWorkerHandle(id),
            getAuthoritativeWorker: (_, _) =>
            {
                waiting.TrySetResult();
                return finish.Task;
            }, getRegisteredWork: CreateRegisteredWork);
        var context = WorkRequestContext.Create(WorkInvocationChannel.InProcess);
        var handle = await runtime.Start(workflow.Definition.Name, context);
        var run = handle.RunId!.Value;
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var success = CreateSnapshot(id, WorkerState.Completed);
        Task<WorkflowActionOutcome> request;
        try
        {
            if (controlFirst)
            {
                request = runtime.Execute(run, action, context);
                await writeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                finish.SetResult(remoteCleanup ? null : success);
            }
            else
            {
                finish.SetResult(success);
                await writeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                request = runtime.Execute(run, action, context);
            }

            // Both operations have reached the same action gate. One is in its
            // write, the other has produced its candidate and is waiting to commit.
            await TestEventually.Until(() => ActionGateReferences(runtime, run) == 2,
                "Expected the competing operation to queue behind the first write.");
            Assert.False(request.IsCompleted);
            Assert.False(handle.WaitForCompletion().IsCompleted);
        }
        finally
        {
            releaseWrite.TrySetResult();
        }

        Assert.Equal(controlFirst, (await request).IsAccepted);
        await runtime.WaitForExecutions(default).WaitAsync(TimeSpan.FromSeconds(5));
        if (remoteCleanup)
        {
            Assert.Null(runtime.Get(run));
            Assert.Equal(run, Assert.Single(store.DeletedRuns));
        }
        else Assert.Equal(expected, runtime.Get(run)!.Status);
        Assert.Equal(expected, store.UpsertedRuns.Last().Status);
        Assert.Null(store.UpsertedRuns.Last().PendingControlAction);
        if (expected == WorkflowRunStatus.Paused)
        {
            Assert.False(handle.WaitForCompletion().IsCompleted);
            Assert.True((await runtime.Execute(run, WorkflowAction.Start, context)).IsAccepted);
            expected = WorkflowRunStatus.Completed;
        }
        Assert.Equal(expected, (await handle.WaitForCompletion().WaitAsync(TimeSpan.FromSeconds(5))).Status);
        Assert.Equal(1, dispatches);
    }

    private static int ActionGateReferences(WorkflowRuntime runtime, WorkflowRunId run)
    {
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var gates = (System.Collections.IDictionary)typeof(WorkflowRuntime).GetField("actionGates", flags)!.GetValue(runtime)!;
        var gate = gates[run]!;
        return (int)gate.GetType().GetProperty("References")!.GetValue(gate)!;
    }

    [Fact]
    public async Task RejectPauseWhileAcceptedDurableCancellationIsSettling()
    {
        var childId = WorkerId.New();
        var workflow = CreateWorkflow(
            WorkflowDefinition.Create(
                "workflow.runtime.cancel-dominates-pause",
                coordination: WorkflowCoordinationConfiguration.Durable),
            Dispatch("dispatch", "sample.dispatch"));
        var store = new RawWorkflowPersistenceStore([]);
        var workerOperations = new BlockingRecordingWorkerOperations();
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([workflow]),
            persistenceStore: store,
            systemName: "workflow-tests",
            createSession: _ => new TestWorkSystemSession(
                new DelegateQueueService((_, _, _, _) =>
                    Task.FromResult<IWorkerHandle>(new PendingWorkerHandle(childId))),
                workerOperations,
                new DelegateQueryService(id => Task.FromResult<WorkerSnapshot?>(
                    id == childId ? CreateSnapshot(childId, WorkerState.Running) : null))),
            createWorkerHandle: id => new PendingWorkerHandle(id),
            getRegisteredWork: CreateRegisteredWork);
        var cancelContext = WorkRequestContext.Create(
            WorkInvocationChannel.HttpApi,
            new WorkActor("cancel-operator", "Cancel Operator"),
            description: "Cancel before maintenance",
            isAuthenticated: true);
        var pauseContext = WorkRequestContext.Create(
            WorkInvocationChannel.HttpApi,
            new WorkActor("pause-operator", "Pause Operator"),
            description: "Pause during cancellation",
            isAuthenticated: true);
        var handle = await runtime.Start(workflow.Definition.Name, cancelContext);
        await TestEventually.Until(
            () => runtime.Get(handle.RunId!.Value)?.Steps.Single().WorkerIds.Contains(childId) == true,
            "Expected the durable workflow to be waiting on its child.");

        var cancel = await runtime.Execute(handle.RunId!.Value, WorkflowAction.Cancel, cancelContext);
        await workerOperations.ExecutionStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var pause = await runtime.Execute(handle.RunId.Value, WorkflowAction.Pause, pauseContext);
        var persistedIntent = store.UpsertedRuns.Last(run => run.PendingControlAction is not null);

        Assert.True(cancel.IsAccepted);
        Assert.Equal(WorkflowActionStatus.Invalid, pause.Status);
        Assert.Contains(pause.Messages, message => message.Code == "workable.workflow.run.cancellation_pending");
        Assert.Equal(WorkflowAction.Cancel.ToString(), persistedIntent.PendingControlAction);
        Assert.Equal("cancel-operator", persistedIntent.PendingControlRequestContext?.Actor.Id);
        Assert.Equal("Cancel before maintenance", persistedIntent.PendingControlRequestContext?.Description);

        workerOperations.ReleaseExecution.TrySetResult();
        var completion = await handle.WaitForCompletion().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(WorkflowRunStatus.Canceled, completion.Status);
        await runtime.WaitForExecutions(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, GetActionGateCount(runtime));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectCancelWhileAcceptedPauseIsSettling(bool isDurable)
    {
        var childId = WorkerId.New();
        var workflow = CreateWorkflow(
            WorkflowDefinition.Create(
                $"workflow.runtime.pause-settling.{(isDurable ? "durable" : "in-memory")}",
                coordination: isDurable
                    ? WorkflowCoordinationConfiguration.Durable
                    : WorkflowCoordinationConfiguration.Default),
            Dispatch("dispatch", "sample.dispatch"));
        var store = new RawWorkflowPersistenceStore([]);
        var workerOperations = new BlockingRecordingWorkerOperations();
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([workflow]),
            persistenceStore: store,
            systemName: "workflow-tests",
            createSession: _ => new TestWorkSystemSession(
                new DelegateQueueService((_, _, _, _) =>
                    Task.FromResult<IWorkerHandle>(new PendingWorkerHandle(childId))),
                workerOperations,
                new DelegateQueryService(id => Task.FromResult<WorkerSnapshot?>(
                    id == childId ? CreateSnapshot(childId, WorkerState.Running) : null))),
            createWorkerHandle: id => new PendingWorkerHandle(id),
            getRegisteredWork: CreateRegisteredWork);
        var pauseContext = WorkRequestContext.Create(
            WorkInvocationChannel.HttpApi,
            new WorkActor("pause-operator", "Pause Operator"),
            description: "Pause for maintenance",
            isAuthenticated: true);
        var cancelContext = WorkRequestContext.Create(
            WorkInvocationChannel.HttpApi,
            new WorkActor("cancel-operator", "Cancel Operator"),
            description: "Cancel while pausing",
            isAuthenticated: true);
        var handle = await runtime.Start(workflow.Definition.Name, pauseContext);
        await TestEventually.Until(
            () => runtime.Get(handle.RunId!.Value)?.Steps.Single().WorkerIds.Contains(childId) == true,
            "Expected the workflow to be waiting on its child.");

        var pause = await runtime.Execute(handle.RunId!.Value, WorkflowAction.Pause, pauseContext);
        await workerOperations.ExecutionStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var cancel = await runtime.Execute(handle.RunId.Value, WorkflowAction.Cancel, cancelContext);
        var repeatedPause = await runtime.Execute(handle.RunId.Value, WorkflowAction.Pause, cancelContext);

        Assert.True(pause.IsAccepted);
        Assert.True(repeatedPause.IsAccepted);
        Assert.Equal(WorkflowActionStatus.Invalid, cancel.Status);
        Assert.Contains(cancel.Messages, message => message.Code == "workable.workflow.run.pause_pending");
        if (isDurable)
        {
            var persistedIntent = store.UpsertedRuns.Last(run => run.PendingControlAction is not null);
            Assert.Equal(WorkflowAction.Pause.ToString(), persistedIntent.PendingControlAction);
            Assert.Equal("pause-operator", persistedIntent.PendingControlRequestContext?.Actor.Id);
            Assert.Equal("Pause for maintenance", persistedIntent.PendingControlRequestContext?.Description);
        }

        workerOperations.ReleaseExecution.TrySetResult();
        await TestEventually.Until(
            () => runtime.Get(handle.RunId.Value)?.Status == WorkflowRunStatus.Paused,
            "Expected the accepted pause to settle without being replaced by cancellation.");
        await runtime.WaitForExecutions(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(WorkflowRunStatus.Paused, runtime.Get(handle.RunId.Value)?.Status);
        Assert.Single(workerOperations.Executions);
        Assert.Equal(WorkAction.Pause, workerOperations.Executions[0].Action);
        Assert.DoesNotContain(store.UpsertedRuns, persisted => persisted.Status == WorkflowRunStatus.Canceled);
        Assert.Equal(0, GetActionGateCount(runtime));
    }

    [Fact]
    public async Task PreserveFirstDurableCancellationContextWhenCancellationIsRepeated()
    {
        var childId = WorkerId.New();
        var workflow = CreateWorkflow(
            WorkflowDefinition.Create(
                "workflow.runtime.repeated-cancel-context",
                coordination: WorkflowCoordinationConfiguration.Durable),
            Dispatch("dispatch", "sample.dispatch"));
        var store = new RawWorkflowPersistenceStore([]);
        var workerOperations = new BlockingRecordingWorkerOperations();
        var sessionContexts = new ConcurrentQueue<WorkRequestContext>();
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([workflow]),
            persistenceStore: store,
            systemName: "workflow-tests",
            createSession: context =>
            {
                sessionContexts.Enqueue(context);
                return new TestWorkSystemSession(
                    new DelegateQueueService((_, _, _, _) =>
                        Task.FromResult<IWorkerHandle>(new PendingWorkerHandle(childId))),
                    workerOperations,
                    new DelegateQueryService(id => Task.FromResult<WorkerSnapshot?>(
                        id == childId ? CreateSnapshot(childId, WorkerState.Running) : null)));
            },
            createWorkerHandle: id => new PendingWorkerHandle(id),
            getRegisteredWork: CreateRegisteredWork);
        var startContext = WorkRequestContext.Create(
            WorkInvocationChannel.InProcess,
            new WorkActor("workflow-starter", "Workflow Starter"));
        var firstCancelContext = WorkRequestContext.Create(
            WorkInvocationChannel.HttpApi,
            new WorkActor("first-cancel-operator", "First Cancel Operator"),
            description: "First accepted cancellation",
            isAuthenticated: true);
        var repeatedCancelContext = WorkRequestContext.Create(
            WorkInvocationChannel.HttpApi,
            new WorkActor("repeated-cancel-operator", "Repeated Cancel Operator"),
            description: "Repeated cancellation",
            isAuthenticated: true);
        var handle = await runtime.Start(workflow.Definition.Name, startContext);
        await TestEventually.Until(
            () => runtime.Get(handle.RunId!.Value)?.Steps.Single().WorkerIds.Contains(childId) == true,
            "Expected the durable workflow to be waiting on its child.");

        var firstCancellation = await runtime.Execute(
            handle.RunId!.Value,
            WorkflowAction.Cancel,
            firstCancelContext);
        await workerOperations.ExecutionStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var repeatedCancellation = await runtime.Execute(
            handle.RunId.Value,
            WorkflowAction.Cancel,
            repeatedCancelContext);
        var persistedIntents = store.UpsertedRuns
            .Where(run => run.PendingControlAction is not null)
            .ToArray();

        Assert.True(firstCancellation.IsAccepted);
        Assert.True(repeatedCancellation.IsAccepted);
        var persistedIntent = Assert.Single(persistedIntents);
        Assert.Equal(WorkflowAction.Cancel.ToString(), persistedIntent.PendingControlAction);
        Assert.Equal("first-cancel-operator", persistedIntent.PendingControlRequestContext?.Actor.Id);
        Assert.Equal("First accepted cancellation", persistedIntent.PendingControlRequestContext?.Description);

        workerOperations.ReleaseExecution.TrySetResult();
        var completion = await handle.WaitForCompletion().WaitAsync(TimeSpan.FromSeconds(5));

        // Completion can be observed before the execution releases its action gate.
        await runtime.WaitForExecutions(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(WorkflowRunStatus.Canceled, completion.Status);
        Assert.Contains(sessionContexts, context =>
            context.Actor.Id == "first-cancel-operator" &&
            context.Description == "First accepted cancellation");
        Assert.DoesNotContain(sessionContexts, context => context.Actor.Id == "repeated-cancel-operator");
        Assert.Equal(0, GetActionGateCount(runtime));
    }

    [Theory]
    [InlineData(false, "Cancel", false, false, false)]
    [InlineData(true, "Cancel", false, false, false)]
    [InlineData(false, "Cancel", false, true, false)]
    [InlineData(true, "Cancel", false, true, false)]
    [InlineData(false, "Cancel", true, true, false)]
    [InlineData(true, "Cancel", true, true, false)]
    [InlineData(false, "Pause", false, false, false)]
    [InlineData(true, "Pause", false, false, false)]
    [InlineData(false, "Cancel", false, true, true)]
    [InlineData(true, "Cancel", false, true, true)]
    public async Task SettleInterruptedChildControlWithoutLosingContextOrFinalState(
        bool isDurable,
        string actionName,
        bool rejectCancellation,
        bool includeOperatorContext,
        bool completedBeforeRetry)
    {
        var action = Enum.Parse<WorkflowAction>(actionName);
        var childId = WorkerId.New();
        var workflow = CreateWorkflow(
            WorkflowDefinition.Create(
                "workflow.runtime.interrupted-control",
                coordination: isDurable ? WorkflowCoordinationConfiguration.Durable : WorkflowCoordinationConfiguration.Default),
            Dispatch("dispatch", "sample.dispatch"));
        var startContext = WorkRequestContext.Create(WorkInvocationChannel.InProcess, new WorkActor("starter"));
        var operatorContext = WorkRequestContext.Create(
            WorkInvocationChannel.HttpApi, new WorkActor("cancel-operator"), description: "Keep this cancellation actor");
        var run = WorkflowRunState.Create(workflow, startContext);
        run.MarkStepCompleted("dispatch", [childId]);
        var firstFailure = WorkMessage.Error("workflow.first_failure", "Already settled before cancellation retried.");
        var workers = new InterruptingWorkerOperations(rejectCancellation, () =>
        {
            if (completedBeforeRetry)
            {
                Assert.True(run.TrySetCompletion(run.Fail([firstFailure])));
            }
        });
        var store = new RawWorkflowPersistenceStore([]);
        var sessionContexts = new List<WorkRequestContext>();
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([workflow]),
            persistenceStore: store,
            systemName: "workflow-tests",
            createSession: context =>
            {
                sessionContexts.Add(context);
                return new TestWorkSystemSession(
                    new DelegateQueueService((_, _, _, _) => throw new InvalidOperationException("No dispatch expected.")),
                    workers,
                    new DelegateQueryService(_ => Task.FromResult<WorkerSnapshot?>(CreateSnapshot(childId, WorkerState.Running))));
            },
            createWorkerHandle: id => new PendingWorkerHandle(id),
            getRegisteredWork: CreateRegisteredWork);
        var controlType = typeof(WorkflowRuntime).GetNestedType("WorkflowExecutionControl", BindingFlags.NonPublic)!;
        using var control = (IDisposable)Activator.CreateInstance(controlType, [CancellationToken.None])!;
        if (action == WorkflowAction.Pause)
        {
            controlType.GetMethod("RequestPause")!.Invoke(control, null);
        }
        else if (includeOperatorContext)
        {
            controlType.GetMethod("RequestCancelWithContext")!.Invoke(control, [operatorContext]);
        }
        else
        {
            controlType.GetMethod("RequestCancel")!.Invoke(control, null);
        }
        var execute = typeof(WorkflowRuntime).GetMethod(
            "RunExecution", BindingFlags.Instance | BindingFlags.NonPublic, binder: null,
            types: [typeof(WorkflowRunState), typeof(RegisteredWorkflow), controlType, typeof(bool), typeof(WorkAuthorizationSnapshot)],
            modifiers: null)!;

        var completion = await Assert.IsType<Task<WorkflowRunCompletion>>(
            execute.Invoke(runtime, [run, workflow, control, false, null])).WaitAsync(TimeSpan.FromSeconds(5));

        var expectedStatus = completedBeforeRetry ? WorkflowRunStatus.Failed
            : action == WorkflowAction.Pause ? WorkflowRunStatus.Paused
            : rejectCancellation ? WorkflowRunStatus.Blocked : WorkflowRunStatus.Canceled;
        Assert.Equal(expectedStatus, completion.Status);
        Assert.Equal(expectedStatus, run.GetStatus());
        Assert.Equal(2, workers.Executions.Count);
        Assert.All(workers.Executions, execution =>
        {
            Assert.Equal(childId, execution.WorkerId);
            Assert.Equal(action == WorkflowAction.Pause ? WorkAction.Pause : WorkAction.Cancel, execution.Action);
        });
        var expectedContext = includeOperatorContext ? operatorContext : startContext;
        var forwardedContexts = sessionContexts.Skip(1).Take(action == WorkflowAction.Pause ? 1 : 2).ToArray();
        Assert.Equal(action == WorkflowAction.Pause ? 1 : 2, forwardedContexts.Length);
        Assert.All(forwardedContexts, context =>
        {
            Assert.Equal(expectedContext.Actor, context.Actor);
            Assert.Equal(expectedContext.Description, context.Description);
        });
        if (completedBeforeRetry)
        {
            Assert.Same(firstFailure, Assert.Single(completion.Messages));
            Assert.Empty(store.UpsertedRuns);
            Assert.Same(completion, await run.WaitForCompletion());
        }
        else if (isDurable)
        {
            Assert.Equal(expectedStatus, Assert.Single(store.UpsertedRuns).Status);
        }
        else
        {
            Assert.Empty(store.UpsertedRuns);
        }
        if (rejectCancellation)
        {
            Assert.Contains(completion.Messages, message => message.Code == "workable.workflow.child_cancel_rejected");
            Assert.False(completion.IsFinal);
        }
        Assert.Equal(0, GetActionGateCount(runtime));
    }

    [Fact]
    public void StartExecutionThrowsWhenTheRunIsAlreadyExecuting()
    {
        var workerId = WorkerId.New();
        var workflow = CreateWorkflow(
            WorkflowDefinition.Create("workflow.duplicate.execution"),
            Dispatch("dispatch", "sample.dispatch"));
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([workflow]),
            persistenceStore: null,
            systemName: null,
            createSession: _ => new TestWorkSystemSession(new DelegateQueueService((_, _, _, _) =>
                Task.FromResult<IWorkerHandle>(new PendingWorkerHandle(workerId)))),
            createWorkerHandle: id => new PendingWorkerHandle(id));
        var run = WorkflowRunState.Create(workflow, WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        var startExecution = typeof(WorkflowRuntime).GetMethod(
            "StartExecution",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Expected StartExecution method.");

        startExecution.Invoke(runtime, [run, workflow, false, null]);
        var exception = Assert.Throws<TargetInvocationException>(() => startExecution.Invoke(runtime, [run, workflow, false, null]));

        Assert.IsType<InvalidOperationException>(exception.InnerException);
        Assert.Contains("already executing", exception.InnerException!.Message, StringComparison.Ordinal);

        runtime.CancelExecutionLifetime();
    }

    [Fact]
    public async Task StartWaitsForInitialDurablePersistenceBeforeReturningAcceptedHandle()
    {
        var workerId = WorkerId.New();
        var workflow = CreateWorkflow(
            WorkflowDefinition.Create(
                "workflow.durable.accepted.after.persist",
                coordination: WorkflowCoordinationConfiguration.Durable),
            Dispatch("dispatch", "sample.dispatch"));
        var store = new BlockingWorkflowPersistenceStore();
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([workflow]),
            persistenceStore: store,
            systemName: "workflow-tests",
            createSession: _ => new TestWorkSystemSession(new DelegateQueueService((_, _, _, _) =>
                Task.FromResult<IWorkerHandle>(new PendingWorkerHandle(workerId)))),
            createWorkerHandle: id => new PendingWorkerHandle(id));
        var requestContext = WorkRequestContext.Create(WorkInvocationChannel.InProcess);

        var startTask = Task.Run(() => runtime.Start(workflow.Definition.Name, requestContext));
        await store.FirstUpsertStarted.Task.WaitAsync(CancellationToken.None);

        Assert.False(startTask.IsCompleted, "Expected durable workflow start to wait for the initial persisted run.");
        Assert.Empty(await runtime.ListVisible(requestContext, includeFinal: true));

        store.ReleaseFirstUpsert.TrySetResult();
        var handle = await startTask.WaitAsync(CancellationToken.None);

        Assert.True(handle.StartOutcome.IsAccepted);
        Assert.NotNull(handle.RunId);

        runtime.CancelExecutionLifetime();
        await runtime.WaitForExecutions(CancellationToken.None);
    }

    [Fact]
    public async Task StartDoesNotRegisterRunWhenInitialDurablePersistenceFails()
    {
        var workerId = WorkerId.New();
        var workflow = CreateWorkflow(
            WorkflowDefinition.Create(
                "workflow.durable.persist.failure",
                coordination: WorkflowCoordinationConfiguration.Durable),
            Dispatch("dispatch", "sample.dispatch"));
        var store = new ThrowingWorkflowPersistenceStore(new InvalidOperationException("boom"));
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([workflow]),
            persistenceStore: store,
            systemName: "workflow-tests",
            createSession: _ => new TestWorkSystemSession(new DelegateQueueService((_, _, _, _) =>
                Task.FromResult<IWorkerHandle>(new PendingWorkerHandle(workerId)))),
            createWorkerHandle: id => new PendingWorkerHandle(id));
        var requestContext = WorkRequestContext.Create(WorkInvocationChannel.InProcess);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => runtime.Start(workflow.Definition.Name, requestContext));

        Assert.Equal("boom", exception.Message);
        Assert.Empty(await runtime.ListVisible(requestContext, includeFinal: true));
    }

    [Fact]
    public async Task RunExecutionReturnsFailureWhenInternalExecutionThrows()
    {
        var workflow = CreateWorkflow(
            WorkflowDefinition.Create(
                "workflow.runtime.exception",
                coordination: WorkflowCoordinationConfiguration.Durable),
            Dispatch("dispatch", "sample.dispatch"));
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([workflow]),
            persistenceStore: null,
            systemName: null,
            createSession: _ => throw new NotSupportedException(),
            createWorkerHandle: _ => throw new NotSupportedException());
        var run = WorkflowRunState.Create(workflow, WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        var runExecution = typeof(WorkflowRuntime).GetMethod(
            "RunExecution",
            BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null,
            types: [typeof(WorkflowRunState), typeof(RegisteredWorkflow), typeof(CancellationToken)],
            modifiers: null)
            ?? throw new InvalidOperationException("Expected RunExecution method.");

        var task = Assert.IsType<Task<WorkflowRunCompletion>>(
            runExecution.Invoke(runtime, [run, workflow, CancellationToken.None]));
        var completion = await task;

        Assert.Equal(WorkflowRunStatus.Failed, completion.Status);
        Assert.Contains(completion.Messages, message => message.Code == "workable.workflow.execution_exception");
    }

    [Fact]
    public async Task RunExecutionReturnsCanceledCompletionWhenCancellationIsRequested()
    {
        var workerId = WorkerId.New();
        var workflow = CreateWorkflow(
            WorkflowDefinition.Create("workflow.runtime.canceled"),
            Dispatch("dispatch", "sample.dispatch"));
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([workflow]),
            persistenceStore: null,
            systemName: null,
            createSession: _ => new TestWorkSystemSession(new DelegateQueueService((_, _, _, _) =>
                Task.FromResult<IWorkerHandle>(new PendingWorkerHandle(workerId)))),
            createWorkerHandle: id => new PendingWorkerHandle(id));
        var run = WorkflowRunState.Create(workflow, WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        var runExecution = typeof(WorkflowRuntime).GetMethod(
            "RunExecution",
            BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null,
            types: [typeof(WorkflowRunState), typeof(RegisteredWorkflow), typeof(CancellationToken)],
            modifiers: null)
            ?? throw new InvalidOperationException("Expected RunExecution method.");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var task = Assert.IsType<Task<WorkflowRunCompletion>>(
            runExecution.Invoke(runtime, [run, workflow, cancellation.Token]));
        var completion = await task;

        Assert.Equal(WorkflowRunStatus.Canceled, completion.Status);
        Assert.Equal(WorkflowRunStatus.Canceled, run.ToSnapshot().Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectControlWhenTheRegisteredWorkflowDisappearsOrTheExecutionIsOrphaned(bool requiresAuthorization)
    {
        var workflow = CreateWorkflow(
            WorkflowDefinition.Create("workflow.runtime.control.orphaned"),
            Dispatch("dispatch", "sample.dispatch"));
        var requestContext = WorkRequestContext.Create(WorkInvocationChannel.InProcess);
        var missingDefinitionRuntime = CreateRuntime(
            catalog: new WorkflowCatalog([]),
            persistenceStore: null,
            systemName: null,
            createSession: _ => throw new NotSupportedException(),
            createWorkerHandle: _ => throw new NotSupportedException(),
            requiresAuthorization: requiresAuthorization);
        var missingDefinitionRun = WorkflowRunState.Create(workflow, requestContext);
        GetRuns(missingDefinitionRuntime).TryAdd(missingDefinitionRun.Id, missingDefinitionRun);

        var missingDefinition = await missingDefinitionRuntime.Execute(
            missingDefinitionRun.Id,
            WorkflowAction.Cancel,
            requestContext);

        var orphanedRuntime = CreateRuntime(
            catalog: new WorkflowCatalog([workflow]),
            persistenceStore: null,
            systemName: null,
            createSession: _ => throw new NotSupportedException(),
            createWorkerHandle: _ => throw new NotSupportedException());
        var orphanedRun = WorkflowRunState.Create(workflow, requestContext);
        GetRuns(orphanedRuntime).TryAdd(orphanedRun.Id, orphanedRun);

        var orphaned = await orphanedRuntime.Execute(
            orphanedRun.Id,
            WorkflowAction.Cancel,
            requestContext);

        Assert.Equal(requiresAuthorization ? WorkflowActionStatus.NotFound : WorkflowActionStatus.Invalid, missingDefinition.Status);
        if (requiresAuthorization)
        {
            Assert.Null(missingDefinition.Run);
            Assert.DoesNotContain(missingDefinition.Messages, message => message.Code == "workable.workflow.definition.not_found");
        }
        else
        {
            Assert.Contains(missingDefinition.Messages, message => message.Code == "workable.workflow.definition.not_found");
        }
        Assert.Equal(WorkflowActionStatus.Invalid, orphaned.Status);
        Assert.Contains(orphaned.Messages, message => message.Code == "workable.workflow.run.not_executing");
    }

    [Fact]
    public async Task RejectResumeWhenPausedRunStillHasExecutionBookkeeping()
    {
        var workflow = CreateWorkflow(
            WorkflowDefinition.Create("workflow.runtime.resume.executing"),
            Dispatch("dispatch", "sample.dispatch"));
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([workflow]),
            persistenceStore: null,
            systemName: null,
            createSession: _ => throw new NotSupportedException(),
            createWorkerHandle: _ => throw new NotSupportedException());
        var requestContext = WorkRequestContext.Create(WorkInvocationChannel.InProcess);
        var run = WorkflowRunState.Create(workflow, requestContext);
        run.Pause();
        GetRuns(runtime).TryAdd(run.Id, run);
        GetExecutions(runtime).TryAdd(
            run.Id,
            Task.FromResult(new WorkflowRunCompletion(WorkflowRunStatus.Paused, run.ToSnapshot(), [])));

        var outcome = await runtime.Execute(run.Id, WorkflowAction.Start, requestContext);

        Assert.Equal(WorkflowActionStatus.Invalid, outcome.Status);
        Assert.Contains(outcome.Messages, message => message.Code == "workable.workflow.run.executing");
    }

    [Fact]
    public async Task KeepPausedRunUnchangedWhenManualResumePersistenceFails()
    {
        var workflow = CreateWorkflow(
            WorkflowDefinition.Create(
                "workflow.runtime.resume-persistence-failure",
                coordination: WorkflowCoordinationConfiguration.Durable));
        var store = new RawWorkflowPersistenceStore(
            [],
            persisted => persisted.Status == WorkflowRunStatus.Running
                ? Task.FromException(new InvalidOperationException("resume persistence failed"))
                : Task.CompletedTask);
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([workflow]),
            persistenceStore: store,
            systemName: "workflow-tests",
            createSession: _ => new TestWorkSystemSession(new DelegateQueueService((_, _, _, _) =>
                throw new InvalidOperationException("A failed resume must not execute."))),
            createWorkerHandle: _ => throw new NotSupportedException());
        var requestContext = WorkRequestContext.Create(WorkInvocationChannel.InProcess);
        var run = WorkflowRunState.Create(workflow, requestContext);
        run.Pause();
        GetRuns(runtime).TryAdd(run.Id, run);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            runtime.Execute(run.Id, WorkflowAction.Start, requestContext));

        Assert.Equal("resume persistence failed", exception.Message);
        Assert.Equal(WorkflowRunStatus.Paused, run.GetStatus());
        Assert.Empty(GetExecutions(runtime));
        Assert.Equal(0, GetActionGateCount(runtime));
    }

    [Fact]
    public async Task PersistDurableCancellationAppliedDirectlyToAPausedRun()
    {
        var workflow = CreateWorkflow(
            WorkflowDefinition.Create(
                "workflow.runtime.paused.cancel",
                coordination: WorkflowCoordinationConfiguration.Durable),
            Dispatch("dispatch", "sample.dispatch"));
        var store = new RawWorkflowPersistenceStore([]);
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([workflow]),
            persistenceStore: store,
            systemName: "workflow-tests",
            createSession: _ => new TestWorkSystemSession(new DelegateQueueService((_, _, _, _) =>
                throw new InvalidOperationException("No child should be queued while canceling a paused run."))),
            createWorkerHandle: _ => throw new NotSupportedException());
        var requestContext = WorkRequestContext.Create(WorkInvocationChannel.InProcess);
        var run = WorkflowRunState.Create(workflow, requestContext);
        run.Pause();
        GetRuns(runtime).TryAdd(run.Id, run);

        var outcome = await runtime.Execute(run.Id, WorkflowAction.Cancel, requestContext);

        Assert.True(outcome.IsAccepted);
        Assert.Equal(WorkflowRunStatus.Canceled, run.ToSnapshot().Status);
        Assert.Contains(store.UpsertedRuns, persisted =>
            persisted.RunId == run.Id && persisted.Status == WorkflowRunStatus.Canceled);
    }

    [Fact]
    public async Task KeepBlockedWorkflowNonFinalWhenChildCancellationIsRejected()
    {
        var workerId = WorkerId.New();
        var workflow = CreateWorkflow(
            WorkflowDefinition.Create(
                "workflow.runtime.rejected-child-cancel",
                coordination: WorkflowCoordinationConfiguration.Durable),
            Dispatch("dispatch", "sample.dispatch"));
        var workers = new RejectingWorkerOperations();
        var store = new RawWorkflowPersistenceStore([]);
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([workflow]),
            persistenceStore: store,
            systemName: "workflow-tests",
            createSession: _ => new TestWorkSystemSession(
                new DelegateQueueService((_, _, _, _) => throw new InvalidOperationException("No dispatch expected.")),
                workers,
                new DelegateQueryService(_ => Task.FromResult<WorkerSnapshot?>(CreateSnapshot(workerId, WorkerState.Running)))),
            createWorkerHandle: _ => throw new NotSupportedException());
        var requestContext = WorkRequestContext.Create(WorkInvocationChannel.InProcess);
        var run = WorkflowRunState.Create(workflow, requestContext);
        run.MarkStepCompleted("dispatch", [workerId]);
        run.Block([WorkMessage.Error("sample.blocked", "Blocked before cancellation.")]);
        GetRuns(runtime).TryAdd(run.Id, run);

        var outcome = await runtime.Execute(run.Id, WorkflowAction.Cancel, requestContext);

        Assert.False(outcome.IsAccepted);
        Assert.Equal(WorkflowActionStatus.Invalid, outcome.Status);
        Assert.Equal(WorkflowRunStatus.Blocked, run.GetStatus());
        Assert.Contains(outcome.Messages, message => message.Code == "workable.workflow.child_cancel_rejected");
        Assert.Single(workers.Executions);
    }

    [Theory]
    [InlineData("Cancel", WorkflowRunStatus.Canceled)]
    [InlineData("Pause", WorkflowRunStatus.Paused)]
    public async Task SettleDurableExecutionWhenControlIsRequestedBeforeTheExecutorObservesIt(
        string actionName,
        WorkflowRunStatus expectedStatus)
    {
        var action = Enum.Parse<WorkflowAction>(actionName);
        var workflow = CreateWorkflow(
            WorkflowDefinition.Create(
                $"workflow.runtime.preemptive.{action.ToString().ToLowerInvariant()}",
                coordination: WorkflowCoordinationConfiguration.Durable),
            Dispatch("dispatch", "sample.dispatch"));
        var store = new RawWorkflowPersistenceStore([]);
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([workflow]),
            persistenceStore: store,
            systemName: "workflow-tests",
            createSession: _ => new TestWorkSystemSession(new DelegateQueueService((_, _, _, _) =>
                throw new InvalidOperationException("A preemptively canceled execution must not queue work."))),
            createWorkerHandle: _ => throw new NotSupportedException());
        var run = WorkflowRunState.Create(workflow, WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        var controlType = typeof(WorkflowRuntime).GetNestedType(
            "WorkflowExecutionControl",
            BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Expected workflow execution control type.");
        var control = Activator.CreateInstance(
            controlType,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null,
            args: [CancellationToken.None],
            culture: null)
            ?? throw new InvalidOperationException("Expected workflow execution control instance.");
        controlType.GetMethod(action == WorkflowAction.Cancel ? "RequestCancel" : "RequestPause")!
            .Invoke(control, null);
        var runExecution = typeof(WorkflowRuntime).GetMethod(
            "RunExecution",
            BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null,
            types: [typeof(WorkflowRunState), typeof(RegisteredWorkflow), controlType, typeof(bool), typeof(WorkAuthorizationSnapshot)],
            modifiers: null)
            ?? throw new InvalidOperationException("Expected controlled RunExecution method.");

        try
        {
            var task = Assert.IsType<Task<WorkflowRunCompletion>>(
                runExecution.Invoke(runtime, [run, workflow, control, false, null]));
            var completion = await task;

            Assert.Equal(expectedStatus, completion.Status);
            Assert.Contains(store.UpsertedRuns, persisted =>
                persisted.RunId == run.Id && persisted.Status == expectedStatus);
        }
        finally
        {
            ((IDisposable)control).Dispose();
        }
    }

    [Fact]
    public async Task BlockCanceledExecutionWhenOutstandingChildRejectsCancellation()
    {
        var workerId = WorkerId.New();
        var workflow = CreateWorkflow(
            WorkflowDefinition.Create(
                "workflow.runtime.active-rejected-child-cancel",
                coordination: WorkflowCoordinationConfiguration.Durable),
            Dispatch("dispatch", "sample.dispatch"));
        var workers = new RejectingWorkerOperations();
        var store = new RawWorkflowPersistenceStore([]);
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([workflow]),
            persistenceStore: store,
            systemName: "workflow-tests",
            createSession: _ => new TestWorkSystemSession(
                new DelegateQueueService((_, _, _, _) => throw new InvalidOperationException("No dispatch expected.")),
                workers,
                new DelegateQueryService(_ => Task.FromResult<WorkerSnapshot?>(CreateSnapshot(workerId, WorkerState.Running)))),
            createWorkerHandle: _ => throw new NotSupportedException());
        var run = WorkflowRunState.Create(workflow, WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        run.MarkStepCompleted("dispatch", [workerId]);
        var controlType = typeof(WorkflowRuntime).GetNestedType(
            "WorkflowExecutionControl",
            BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Expected workflow execution control type.");
        var control = Activator.CreateInstance(
            controlType,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null,
            args: [CancellationToken.None],
            culture: null)
            ?? throw new InvalidOperationException("Expected workflow execution control instance.");
        controlType.GetMethod("RequestCancel")!.Invoke(control, null);
        var runExecution = typeof(WorkflowRuntime).GetMethod(
            "RunExecution",
            BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null,
            types: [typeof(WorkflowRunState), typeof(RegisteredWorkflow), controlType, typeof(bool), typeof(WorkAuthorizationSnapshot)],
            modifiers: null)
            ?? throw new InvalidOperationException("Expected controlled RunExecution method.");

        try
        {
            var task = Assert.IsType<Task<WorkflowRunCompletion>>(
                runExecution.Invoke(runtime, [run, workflow, control, false, null]));
            var completion = await task;

            Assert.Equal(WorkflowRunStatus.Blocked, completion.Status);
            Assert.False(completion.IsFinal);
            Assert.Contains(completion.Messages, message => message.Code == "workable.workflow.child_cancel_rejected");
            Assert.Contains(store.UpsertedRuns, persisted =>
                persisted.RunId == run.Id && persisted.Status == WorkflowRunStatus.Blocked);
        }
        finally
        {
            ((IDisposable)control).Dispose();
        }
    }

    [Fact]
    public async Task BlockNonDurableCanceledExecutionWhenOutstandingChildRejectsCancellation()
    {
        var workerId = WorkerId.New();
        var workflow = CreateWorkflow(
            WorkflowDefinition.Create("workflow.runtime.non-durable-rejected-child-cancel"),
            Dispatch("dispatch", "sample.dispatch"));
        var workers = new RejectingWorkerOperations();
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([workflow]),
            persistenceStore: null,
            systemName: null,
            createSession: _ => new TestWorkSystemSession(
                new DelegateQueueService((_, _, _, _) => throw new InvalidOperationException("No dispatch expected.")),
                workers,
                new DelegateQueryService(_ => Task.FromResult<WorkerSnapshot?>(CreateSnapshot(workerId, WorkerState.Running)))),
            createWorkerHandle: id => new PendingWorkerHandle(id));
        var run = WorkflowRunState.Create(workflow, WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        run.MarkStepCompleted("dispatch", [workerId]);
        var controlType = typeof(WorkflowRuntime).GetNestedType(
            "WorkflowExecutionControl",
            BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Expected workflow execution control type.");
        var control = Activator.CreateInstance(
            controlType,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null,
            args: [CancellationToken.None],
            culture: null)
            ?? throw new InvalidOperationException("Expected workflow execution control instance.");
        controlType.GetMethod("RequestCancel")!.Invoke(control, null);
        var runExecution = typeof(WorkflowRuntime).GetMethod(
            "RunExecution",
            BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null,
            types: [typeof(WorkflowRunState), typeof(RegisteredWorkflow), controlType, typeof(bool), typeof(WorkAuthorizationSnapshot)],
            modifiers: null)
            ?? throw new InvalidOperationException("Expected controlled RunExecution method.");

        try
        {
            var task = Assert.IsType<Task<WorkflowRunCompletion>>(
                runExecution.Invoke(runtime, [run, workflow, control, false, null]));
            var completion = await task;

            Assert.Equal(WorkflowRunStatus.Blocked, completion.Status);
            Assert.False(completion.IsFinal);
            Assert.Equal(WorkflowRunStatus.Blocked, run.GetStatus());
            Assert.Contains(completion.Messages, message => message.Code == "workable.workflow.child_cancel_rejected");
            Assert.Single(workers.Executions);
        }
        finally
        {
            ((IDisposable)control).Dispose();
        }
    }

    [Fact]
    public async Task BlockNonDurableCancelWorkflowPolicyWhenSiblingCancellationIsRejected()
    {
        var canceledWorkerId = WorkerId.New();
        var runningWorkerId = WorkerId.New();
        var workflow = CreateWorkflow(
            WorkflowDefinition.Create("workflow.runtime.non-durable-policy-rejected-child-cancel"),
            new DispatchEachWorkflowStepDefinition(
                "fan-out",
                new WorkflowStepReference<object?>("load"),
                WorkDefinition.Create("sample.process"),
                new WorkflowOutputSelector("/items"),
                WorkflowCanceledChildBehavior.CancelWorkflow));
        var workers = new RejectingWorkerOperations();
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([workflow]),
            persistenceStore: null,
            systemName: null,
            createSession: _ => new TestWorkSystemSession(
                new DelegateQueueService((_, _, _, _) => throw new InvalidOperationException("No dispatch expected.")),
                workers,
                new DelegateQueryService(workerId => Task.FromResult<WorkerSnapshot?>(
                    CreateSnapshot(
                        workerId,
                        workerId == canceledWorkerId ? WorkerState.Canceled : WorkerState.Running)))),
            createWorkerHandle: workerId => workerId == canceledWorkerId
                ? new TestWorkerHandle(
                    WorkQueueOutcome.Accepted(workerId),
                    workerId,
                    Task.FromResult(new WorkCompletion(WorkCompletionStatus.Canceled, null, null, [])))
                : new PendingWorkerHandle(workerId));
        var run = WorkflowRunState.Create(workflow, WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        run.MarkStepCompleted("fan-out", [canceledWorkerId, runningWorkerId]);
        var controlType = typeof(WorkflowRuntime).GetNestedType(
            "WorkflowExecutionControl",
            BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Expected workflow execution control type.");
        var control = Activator.CreateInstance(
            controlType,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null,
            args: [CancellationToken.None],
            culture: null)
            ?? throw new InvalidOperationException("Expected workflow execution control instance.");
        var runExecution = typeof(WorkflowRuntime).GetMethod(
            "RunExecution",
            BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null,
            types: [typeof(WorkflowRunState), typeof(RegisteredWorkflow), controlType, typeof(bool), typeof(WorkAuthorizationSnapshot)],
            modifiers: null)
            ?? throw new InvalidOperationException("Expected controlled RunExecution method.");

        try
        {
            var task = Assert.IsType<Task<WorkflowRunCompletion>>(
                runExecution.Invoke(runtime, [run, workflow, control, false, null]));
            var completion = await task.WaitAsync(TimeSpan.FromSeconds(1));

            Assert.Equal(WorkflowRunStatus.Blocked, completion.Status);
            Assert.False(completion.IsFinal);
            Assert.Equal(WorkflowRunStatus.Blocked, run.GetStatus());
            Assert.Contains(completion.Messages, message => message.Code == "workable.workflow.child_cancel_rejected");
            Assert.Equal([(runningWorkerId, WorkAction.Cancel)], workers.Executions);
        }
        finally
        {
            ((IDisposable)control).Dispose();
        }
    }

    [Fact]
    public async Task BlockCanceledChildPolicyWhenSiblingCancellationIsRejected()
    {
        var workerId = WorkerId.New();
        var workflow = CreateWorkflow(
            WorkflowDefinition.Create(
                "workflow.runtime.policy-rejected-child-cancel",
                coordination: WorkflowCoordinationConfiguration.Durable),
            Dispatch("dispatch", "sample.dispatch"));
        var store = new RawWorkflowPersistenceStore([]);
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([workflow]),
            persistenceStore: store,
            systemName: "workflow-tests",
            createSession: _ => new TestWorkSystemSession(
                new DelegateQueueService((_, _, _, _) => throw new InvalidOperationException("No dispatch expected.")),
                new RejectingWorkerOperations(),
                new DelegateQueryService(_ => Task.FromResult<WorkerSnapshot?>(
                    CreateSnapshot(workerId, WorkerState.Running)))),
            createWorkerHandle: _ => throw new NotSupportedException());
        var run = WorkflowRunState.Create(workflow, WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        run.MarkStepCompleted("dispatch", [workerId]);
        run.Pause();
        GetRuns(runtime).TryAdd(run.Id, run);
        var applyCancellation = typeof(WorkflowRuntime).GetMethod(
            "ApplyCanceledChildWorkflowCancellation",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Expected canceled-child policy handler.");

        var task = Assert.IsAssignableFrom<Task>(applyCancellation.Invoke(
            runtime,
            [run, workflow, CancellationToken.None]));
        await task;

        Assert.Equal(WorkflowRunStatus.Blocked, run.GetStatus());
        Assert.Contains(run.ToSnapshot().Messages, message => message.Code == "workable.workflow.child_cancel_rejected");
        Assert.Contains(store.UpsertedRuns, persisted => persisted.Status == WorkflowRunStatus.Blocked);
        Assert.Equal(0, GetActionGateCount(runtime));
    }

    [Fact]
    public async Task FinalRunPurgeIgnoresANonFinalRun()
    {
        var workflow = CreateWorkflow(WorkflowDefinition.Create("workflow.runtime.non-final-purge"));
        var store = new RawWorkflowPersistenceStore([]);
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([workflow]),
            persistenceStore: store,
            systemName: "workflow-tests",
            createSession: _ => throw new NotSupportedException(),
            createWorkerHandle: _ => throw new NotSupportedException());
        var run = WorkflowRunState.Create(workflow, WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        var tryPurge = typeof(WorkflowRuntime).GetMethod(
            "TryPurgeFinalRunIfChildrenGone",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Expected final workflow purge method.");

        var task = Assert.IsAssignableFrom<Task>(tryPurge.Invoke(
            runtime,
            [run, CancellationToken.None, null]));
        await task;

        Assert.Empty(store.DeletedRuns);
        Assert.Equal(WorkflowRunStatus.Running, run.GetStatus());
    }

    [Fact]
    public async Task FinalRunPurgeBatchesDurableChildExistenceChecks()
    {
        var workerIds = Enumerable.Range(0, 4).Select(_ => WorkerId.New()).ToArray();
        var definition = WorkflowDefinition.Create(
            "workflow.runtime.final-purge-batch",
            coordination: WorkflowCoordinationConfiguration.Durable);
        var workflow = CreateWorkflow(
            definition,
            Dispatch("dispatch", "sample.dispatch"));
        var store = new RawWorkflowPersistenceStore([]);
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([workflow]),
            persistenceStore: store,
            systemName: "workflow-tests",
            createSession: _ => throw new NotSupportedException(),
            createWorkerHandle: _ => throw new NotSupportedException(),
            getAuthoritativeWorker: (_, _) => Task.FromResult<WorkerSnapshot?>(null));
        var run = WorkflowRunState.Create(
            workflow,
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        run.MarkStepCompleted("dispatch", workerIds);
        run.CommitFinalCompletion(run.CreateFinalCompletion(WorkflowRunStatus.Completed));
        GetRuns(runtime).TryAdd(run.Id, run);
        var tryPurge = typeof(WorkflowRuntime).GetMethod(
            "TryPurgeFinalRunIfChildrenGone",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Expected final workflow purge method.");

        var task = Assert.IsAssignableFrom<Task>(tryPurge.Invoke(
            runtime,
            [run, CancellationToken.None, null]));
        await task;

        Assert.Equal(0, store.DurableWorkerExistsCalls);
        var lookup = Assert.Single(store.DurableWorkerLookupBatches);
        Assert.Equal(workerIds.OrderBy(id => id.Value), lookup.OrderBy(id => id.Value));
        Assert.Equal([run.Id], store.DeletedRuns);
    }

    [Fact]
    public async Task WaitForExecutionsReturnsAfterCancelingTheExecutionLifetime()
    {
        var workerId = WorkerId.New();
        var workflow = CreateWorkflow(
            WorkflowDefinition.Create("workflow.runtime.wait"),
            Dispatch("dispatch", "sample.dispatch"));
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([workflow]),
            persistenceStore: null,
            systemName: null,
            createSession: _ => new TestWorkSystemSession(new DelegateQueueService((_, _, _, _) =>
                Task.FromResult<IWorkerHandle>(new PendingWorkerHandle(workerId)))),
            createWorkerHandle: id => new PendingWorkerHandle(id));
        var run = WorkflowRunState.Create(workflow, WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        var startExecution = typeof(WorkflowRuntime).GetMethod(
            "StartExecution",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Expected StartExecution method.");

        startExecution.Invoke(runtime, [run, workflow, false, null]);
        runtime.CancelExecutionLifetime();
        await runtime.WaitForExecutions(CancellationToken.None);
        var completion = await run.WaitForCompletion();

        Assert.Equal(WorkflowRunStatus.Canceled, completion.Status);
    }

    [Fact]
    public async Task WaitForExecutionsWaitsForRunningExecutionsToFinish()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workerId = WorkerId.New();
        var workflow = CreateWorkflow(
            WorkflowDefinition.Create("workflow.runtime.wait.complete"),
            Dispatch("dispatch", "sample.dispatch"));
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([workflow]),
            persistenceStore: null,
            systemName: null,
            createSession: _ => new TestWorkSystemSession(new DelegateQueueService((_, _, _, _) =>
                Task.FromResult<IWorkerHandle>(new TestWorkerHandle(
                    WorkQueueOutcome.Accepted(workerId),
                    workerId,
                    release.Task.ContinueWith(
                        _ => new WorkCompletion(WorkCompletionStatus.Completed, null, null, []),
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default))))),
            createWorkerHandle: _ => throw new NotSupportedException());
        var run = WorkflowRunState.Create(workflow, WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        var startExecution = typeof(WorkflowRuntime).GetMethod(
            "StartExecution",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Expected StartExecution method.");

        startExecution.Invoke(runtime, [run, workflow, false, null]);
        var waitTask = runtime.WaitForExecutions(CancellationToken.None);
        Assert.False(waitTask.IsCompleted);

        release.TrySetResult();
        await waitTask;

        var completion = await run.WaitForCompletion();
        Assert.True(completion.IsCompletedSuccessfully);
    }

    [Fact]
    public void StartExecutionRejectsDuplicateExecutionBookkeeping()
    {
        var workflow = CreateWorkflow(
            WorkflowDefinition.Create("workflow.runtime.duplicate-execution"),
            Dispatch("dispatch", "sample.dispatch"));
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([workflow]),
            persistenceStore: null,
            systemName: null,
            createSession: _ => throw new NotSupportedException(),
            createWorkerHandle: _ => throw new NotSupportedException());
        var run = WorkflowRunState.Create(workflow, WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        GetExecutions(runtime).TryAdd(
            run.Id,
            Task.FromResult(new WorkflowRunCompletion(WorkflowRunStatus.Running, run.ToSnapshot(), [])));
        var startExecution = typeof(WorkflowRuntime).GetMethod(
            "StartExecution",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Expected StartExecution method.");

        var exception = Assert.Throws<TargetInvocationException>(() =>
            startExecution.Invoke(runtime, [run, workflow, false, null]));

        Assert.IsType<InvalidOperationException>(exception.InnerException);
    }

    [Fact]
    public void StartExecutionRejectsDuplicateControlBookkeepingAndUnknownActions()
    {
        var workflow = CreateWorkflow(
            WorkflowDefinition.Create("workflow.runtime.duplicate-control"),
            Dispatch("dispatch", "sample.dispatch"));
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([workflow]),
            persistenceStore: null,
            systemName: null,
            createSession: _ => throw new NotSupportedException(),
            createWorkerHandle: _ => throw new NotSupportedException());
        var run = WorkflowRunState.Create(workflow, WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        var controlType = typeof(WorkflowRuntime).GetNestedType(
            "WorkflowExecutionControl",
            BindingFlags.NonPublic)!;
        var control = Activator.CreateInstance(
            controlType,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null,
            args: [CancellationToken.None],
            culture: null)!;
        var controls = typeof(WorkflowRuntime).GetField(
            "controls",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(runtime)!;
        Assert.True((bool)controls.GetType().GetMethod("TryAdd")!.Invoke(controls, [run.Id, control])!);
        var startExecution = typeof(WorkflowRuntime).GetMethod(
            "StartExecution",
            BindingFlags.Instance | BindingFlags.NonPublic)!;

        var duplicate = Assert.Throws<TargetInvocationException>(() =>
            startExecution.Invoke(runtime, [run, workflow, false, null]));
        var toOperateAction = typeof(WorkflowRuntime).GetMethod(
            "ToOperateAction",
            BindingFlags.Static | BindingFlags.NonPublic)!;
        var invalidAction = Assert.Throws<TargetInvocationException>(() =>
            toOperateAction.Invoke(null, [(WorkflowAction)int.MaxValue]));

        Assert.IsType<InvalidOperationException>(duplicate.InnerException);
        Assert.IsType<InvalidOperationException>(invalidAction.InnerException);
        ((IDisposable)control).Dispose();
    }

    [Fact]
    public async Task ImmediateExecutionsLeaveNoStaleBookkeeping()
    {
        var workflow = CreateWorkflow(WorkflowDefinition.Create("workflow.runtime.immediate"));
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([workflow]),
            persistenceStore: null,
            systemName: null,
            createSession: _ => new TestWorkSystemSession(new DelegateQueueService((_, _, _, _) =>
                throw new InvalidOperationException("An empty workflow must not dispatch work."))),
            createWorkerHandle: _ => throw new NotSupportedException());
        var requestContext = WorkRequestContext.Create(WorkInvocationChannel.InProcess);

        var handles = await Task.WhenAll(Enumerable.Range(0, 128)
            .Select(_ => runtime.Start(workflow.Definition.Name, requestContext))
            .ToArray());
        await Task.WhenAll(handles.Select(handle => handle.WaitForCompletion()));
        await runtime.WaitForExecutions(CancellationToken.None);

        Assert.Empty(GetExecutions(runtime));
    }

    [Fact]
    public async Task ActionGatesAreReleasedForMissingRuns()
    {
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([]),
            persistenceStore: null,
            systemName: null,
            createSession: _ => throw new NotSupportedException(),
            createWorkerHandle: _ => throw new NotSupportedException());
        var requestContext = WorkRequestContext.Create(WorkInvocationChannel.InProcess);

        var outcomes = await Task.WhenAll(Enumerable.Range(0, 128).Select(_ =>
            runtime.Execute(WorkflowRunId.New(), WorkflowAction.Cancel, requestContext)));

        Assert.All(outcomes, outcome => Assert.Equal(WorkflowActionStatus.NotFound, outcome.Status));
        Assert.Equal(0, GetActionGateCount(runtime));
    }

    [Fact]
    public async Task ResumeWaitsForAFaultedPriorExecutionToLeaveBookkeeping()
    {
        var workflow = CreateWorkflow(WorkflowDefinition.Create("workflow.runtime.resume-after-fault"));
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([workflow]),
            persistenceStore: null,
            systemName: null,
            createSession: _ => new TestWorkSystemSession(new DelegateQueueService((_, _, _, _) =>
                throw new InvalidOperationException("An empty workflow must not dispatch work."))),
            createWorkerHandle: _ => throw new NotSupportedException());
        var requestContext = WorkRequestContext.Create(WorkInvocationChannel.InProcess);
        var run = WorkflowRunState.Create(workflow, requestContext);
        run.Pause();
        GetRuns(runtime).TryAdd(run.Id, run);
        var priorExecution = new TaskCompletionSource<WorkflowRunCompletion>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        GetExecutions(runtime).TryAdd(run.Id, priorExecution.Task);

        var resume = runtime.Execute(run.Id, WorkflowAction.Start, requestContext);
        Assert.False(resume.IsCompleted);
        GetExecutions(runtime).TryRemove(run.Id, out _);
        priorExecution.TrySetException(new InvalidOperationException("Prior execution failed after pausing."));

        var outcome = await resume.WaitAsync(TimeSpan.FromSeconds(1));
        var completion = await run.WaitForCompletion().WaitAsync(TimeSpan.FromSeconds(1));

        Assert.True(outcome.IsAccepted);
        Assert.True(completion.IsCompletedSuccessfully);
        Assert.Equal(0, GetActionGateCount(runtime));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RegisteredExecutionCleansUpWhenFinalPersistenceDoesNotComplete(bool isCanceled)
    {
        var failedWriteEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFailedWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Exception persistenceFailure = isCanceled
            ? new OperationCanceledException("Persistence canceled.", new CancellationToken(canceled: true))
            : new InvalidOperationException("Persistence failed.");
        var store = new RawWorkflowPersistenceStore(
            [],
            async run =>
            {
                if (run.Status == WorkflowRunStatus.Failed)
                {
                    failedWriteEntered.TrySetResult();
                    await releaseFailedWrite.Task;
                    throw persistenceFailure;
                }
            });
        var workflow = CreateWorkflow(
            WorkflowDefinition.Create(
                $"workflow.runtime.persistence-{(isCanceled ? "canceled" : "failed")}",
                coordination: WorkflowCoordinationConfiguration.Durable));
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([workflow]),
            persistenceStore: store,
            systemName: "workflow-tests",
            createSession: _ => throw new InvalidOperationException("Expected execution failure."),
            createWorkerHandle: _ => throw new NotSupportedException());
        var requestContext = WorkRequestContext.Create(WorkInvocationChannel.InProcess);

        var handle = await runtime.Start(workflow.Definition.Name, requestContext);
        var execution = GetExecutions(runtime)[handle.RunId!.Value];
        var publicCompletion = handle.WaitForCompletion();
        try
        {
            // Start schedules execution on the thread pool. Assert ordering independently of dispatch latency.
            // Keep a separate watchdog for stalled runs.
            var first = await Task.WhenAny(failedWriteEntered.Task, execution, publicCompletion)
                .WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Same(failedWriteEntered.Task, first);
            Assert.False(execution.IsCompleted);
            Assert.False(publicCompletion.IsCompleted);
            Assert.Equal(WorkflowRunStatus.Running, runtime.Get(handle.RunId.Value)?.Status);
        }
        finally
        {
            releaseFailedWrite.TrySetResult();
        }

        if (isCanceled)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => execution);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => publicCompletion);
        }
        else
        {
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => execution);
            var publicException = await Assert.ThrowsAsync<InvalidOperationException>(() => publicCompletion);
            Assert.Equal("Persistence failed.", exception.Message);
            Assert.Equal("Persistence failed.", publicException.Message);
        }

        Assert.Empty(GetExecutions(runtime));
        Assert.Equal(0, GetActionGateCount(runtime));
        Assert.Equal(WorkflowRunStatus.Running, runtime.Get(handle.RunId.Value)?.Status);
        Assert.Null(runtime.Get(handle.RunId.Value)?.CompletedAt);
    }

    [Fact]
    public async Task SuccessfulDurableCompletionFaultsWhenItsFinalPersistenceFails()
    {
        var finalWriteEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFinalWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new RawWorkflowPersistenceStore(
            [],
            async run =>
            {
                if (run.Status == WorkflowRunStatus.Completed)
                {
                    finalWriteEntered.TrySetResult();
                    await releaseFinalWrite.Task;
                    throw new InvalidOperationException("Final workflow persistence failed.");
                }
            });
        var workflow = CreateWorkflow(
            WorkflowDefinition.Create(
                "workflow.runtime.successful-final-persistence-failure",
                coordination: WorkflowCoordinationConfiguration.Durable));
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([workflow]),
            persistenceStore: store,
            systemName: "workflow-tests",
            createSession: _ => new TestWorkSystemSession(new DelegateQueueService((_, _, _, _) =>
                throw new InvalidOperationException("An empty workflow must not dispatch work."))),
            createWorkerHandle: _ => throw new NotSupportedException());
        var requestContext = WorkRequestContext.Create(WorkInvocationChannel.InProcess);

        var handle = await runtime.Start(workflow.Definition.Name, requestContext);
        await finalWriteEntered.Task.WaitAsync(TimeSpan.FromSeconds(1));
        var execution = GetExecutions(runtime)[handle.RunId!.Value];
        var publicCompletion = handle.WaitForCompletion();
        Assert.False(publicCompletion.IsCompleted);
        Assert.Equal(WorkflowRunStatus.Running, runtime.Get(handle.RunId.Value)?.Status);
        Assert.Null(runtime.Get(handle.RunId.Value)?.CompletedAt);
        releaseFinalWrite.TrySetResult();

        var publicFailure = await Assert.ThrowsAsync<InvalidOperationException>(() => publicCompletion);
        var executionFailure = await Assert.ThrowsAsync<InvalidOperationException>(() => execution);

        Assert.Equal("Final workflow persistence failed.", publicFailure.Message);
        Assert.Equal("Final workflow persistence failed.", executionFailure.Message);
        Assert.Empty(GetExecutions(runtime));
        Assert.Equal(WorkflowRunStatus.Running, runtime.Get(handle.RunId.Value)?.Status);
        Assert.Null(runtime.Get(handle.RunId.Value)?.CompletedAt);

        var persistedRunning = Assert.Single(
            store.UpsertedRuns,
            run => run.Status == WorkflowRunStatus.Running);
        var recoveredFinalWriteEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRecoveredFinalWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recoveryStore = new RawWorkflowPersistenceStore(
            [persistedRunning],
            async run =>
            {
                if (run.Status == WorkflowRunStatus.Completed)
                {
                    recoveredFinalWriteEntered.TrySetResult();
                    await releaseRecoveredFinalWrite.Task;
                }
            });
        var recoveredRuntime = CreateRuntime(
            catalog: new WorkflowCatalog([workflow]),
            persistenceStore: recoveryStore,
            systemName: "workflow-tests",
            createSession: _ => new TestWorkSystemSession(new DelegateQueueService((_, _, _, _) =>
                throw new InvalidOperationException("An empty workflow must not dispatch work."))),
            createWorkerHandle: _ => throw new NotSupportedException());

        await recoveredRuntime.RecoverDurableRuns(CancellationToken.None);
        await recoveredFinalWriteEntered.Task.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(WorkflowRunStatus.Running, recoveredRuntime.Get(handle.RunId.Value)?.Status);
        releaseRecoveredFinalWrite.TrySetResult();
        await recoveredRuntime.WaitForExecutions(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(1));

        Assert.Null(recoveredRuntime.Get(handle.RunId.Value));
        Assert.Contains(
            recoveryStore.UpsertedRuns,
            run => run.Status == WorkflowRunStatus.Completed && run.RunId == handle.RunId.Value);
        Assert.Contains(handle.RunId.Value, recoveryStore.DeletedRuns);
    }

    [Fact]
    public async Task ExposeCriticalFinalPersistenceFailureAndReleaseExecutionBookkeeping()
    {
        var store = new RawWorkflowPersistenceStore(
            [],
            run => run.Status == WorkflowRunStatus.Completed
                ? Task.FromException(new BadImageFormatException("Critical final persistence failure."))
                : Task.CompletedTask);
        var workflow = CreateWorkflow(
            WorkflowDefinition.Create(
                "workflow.runtime.critical-final-persistence-failure",
                coordination: WorkflowCoordinationConfiguration.Durable));
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([workflow]),
            persistenceStore: store,
            systemName: "workflow-tests",
            createSession: _ => new TestWorkSystemSession(new DelegateQueueService((_, _, _, _) =>
                throw new InvalidOperationException("An empty workflow must not dispatch work."))),
            createWorkerHandle: _ => throw new NotSupportedException());

        var handle = await runtime.Start(
            workflow.Definition.Name,
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        var exception = await Assert.ThrowsAsync<BadImageFormatException>(async () =>
            await handle.WaitForCompletion().WaitAsync(TimeSpan.FromSeconds(2)));
        await TestEventually.Until(
            () => GetExecutions(runtime).Count == 0,
            "Expected critical workflow failure cleanup to release execution bookkeeping.");

        Assert.Equal("Critical final persistence failure.", exception.Message);
        Assert.Equal(0, GetActionGateCount(runtime));
        Assert.Equal(WorkflowRunStatus.Running, runtime.Get(handle.RunId!.Value)?.Status);
    }

    [Fact]
    public async Task DoNotReturnAStaleBlockedCompletionAfterManualCancellation()
    {
        var workerId = WorkerId.New();
        var blockedWriteEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBlockedWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new RawWorkflowPersistenceStore(
            [],
            async run =>
            {
                if (run.Status == WorkflowRunStatus.Blocked)
                {
                    blockedWriteEntered.TrySetResult();
                    await releaseBlockedWrite.Task;
                }
            });
        var workflow = CreateWorkflow(
            WorkflowDefinition.Create(
                "workflow.runtime.blocked-cancel-race",
                coordination: WorkflowCoordinationConfiguration.Durable),
            Dispatch("dispatch", "sample.dispatch"));
        var failedCompletion = Task.FromResult(new WorkCompletion(
            WorkCompletionStatus.Failed,
            null,
            null,
            [WorkMessage.Error("sample.failed", "Expected child failure.")]));
        var runtime = CreateRuntime(
            catalog: new WorkflowCatalog([workflow]),
            persistenceStore: store,
            systemName: "workflow-tests",
            createSession: _ => new TestWorkSystemSession(
                new DelegateQueueService((_, _, _, _) => Task.FromResult<IWorkerHandle>(
                    new TestWorkerHandle(WorkQueueOutcome.Accepted(workerId), workerId, failedCompletion))),
                query: new DelegateQueryService(id => Task.FromResult<WorkerSnapshot?>(
                    id == workerId ? CreateSnapshot(workerId, WorkerState.Failed) : null))),
            createWorkerHandle: _ => new TestWorkerHandle(
                WorkQueueOutcome.Accepted(workerId),
                workerId,
                failedCompletion),
            getRegisteredWork: CreateRegisteredWork);
        var requestContext = WorkRequestContext.Create(WorkInvocationChannel.InProcess);

        var handle = await runtime.Start(workflow.Definition.Name, requestContext);
        await blockedWriteEntered.Task.WaitAsync(TimeSpan.FromSeconds(1));
        var execution = GetExecutions(runtime)[handle.RunId!.Value];
        var cancellation = runtime.Execute(handle.RunId.Value, WorkflowAction.Cancel, requestContext);
        releaseBlockedWrite.TrySetResult();

        var action = await cancellation.WaitAsync(TimeSpan.FromSeconds(1));
        var executionCompletion = await execution.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.True(action.IsAccepted);
        Assert.Equal(WorkflowRunStatus.Canceled, executionCompletion.Status);
        Assert.Equal(WorkflowRunStatus.Canceled, runtime.Get(handle.RunId.Value)?.Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectUnsupportedReceiptStoreBeforeCreatingTheRun(bool transactionalFanOut)
    {
        var definition = WorkflowDefinition.Create("checkout", coordination: WorkflowCoordinationConfiguration.Durable);
        var work = WorkDefinition.Create("charge", configuration: WorkConfiguration.Default with
        {
            Coordination = WorkCoordinationConfiguration.Default with
            {
                IsEnabled = true,
                Storage = WorkCoordinationStorage.Persistent,
                Durability = WorkQueueDurabilityConfiguration.Default with { IsEnabled = true, CompleteDurably = true },
            },
        });
        var workflow = CreateWorkflow(definition, new ParallelWorkflowStepDefinition("parallel",
        [
            new BranchWorkflowStepDefinition("branch",
            [
                Dispatch("load", transactionalFanOut ? "ordinary" : "charge"),
                new JoinWorkflowStepDefinition("ready"),
                new DispatchEachWorkflowStepDefinition("send", new WorkflowStepReference<object?>("load"),
                    transactionalFanOut ? work : WorkDefinition.Create("ordinary"), new WorkflowOutputSelector("/items")),
            ]),
        ]));
        var store = new BlockingWorkflowPersistenceStore();
        store.ReleaseFirstUpsert.TrySetResult();
        var runtime = CreateRuntime(new WorkflowCatalog([workflow]), store, "workflow-tests",
            _ => throw new NotSupportedException(), _ => throw new NotSupportedException(),
            getRegisteredWork: name => name == "charge" ? new RegisteredWork(work, _ => throw new NotSupportedException(), []) : null);

        var handle = await runtime.Start(definition.Name, WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        Assert.False(handle.StartOutcome.IsAccepted);
        Assert.Equal("workable.workflow.transactional_receipts_required", Assert.Single(handle.StartOutcome.Messages).Code);
        Assert.False(store.FirstUpsertStarted.Task.IsCompleted);
        Assert.Empty(GetRuns(runtime));
    }

    private sealed record ChildTransaction(IWorkflowPersistenceTransaction WorkflowTransaction, WorkExecutionResult? Result)
        : IWorkflowChildCompletionTransaction;

    [Theory]
    [InlineData("local")]
    [InlineData("remote")]
    [InlineData("unknown")]
    [InlineData("wrong-work")]
    [InlineData("missing-identifier")]
    [InlineData("failed")]
    [InlineData("legacy-local")]
    [InlineData("legacy-remote")]
    [InlineData("empty")]
    [InlineData("wrong-selector")]
    [InlineData("not-array")]
    [InlineData("invalid-json")]
    [InlineData("no-transaction")]
    [InlineData("unsupported-store")]
    public async Task TransactionalChildStagesOnlyItsOwnSuccessfulResult(string scenario)
    {
        var workflow = CreateWorkflow(
            WorkflowDefinition.Create("workflow.transactional", coordination: WorkflowCoordinationConfiguration.Durable),
            Dispatch("load", "sample.load"),
            new DispatchEachWorkflowStepDefinition("fan", new WorkflowStepReference<object?>("load"),
                WorkDefinition.Create("sample.process"), new WorkflowOutputSelector("/items")));
        var run = WorkflowRunState.Create(workflow, WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        var id = WorkerId.New();
        run.MarkStepCompleted("load", [id]);
        var rows = new[] { run.ToPersistenceRecord("workflow-tests") with { RunRevision = 7 } };
        var store = new RawWorkflowPersistenceStore(rows);
        var runtime = CreateRuntime(new WorkflowCatalog([workflow]),
            scenario == "unsupported-store" ? new BlockingWorkflowPersistenceStore() : store, "workflow-tests",
            _ => throw new NotSupportedException(), _ => throw new NotSupportedException());
        if (scenario is "local" or "legacy-local")
        {
            await runtime.LoadDurableRuns(CancellationToken.None);
        }

        var child = new WorkflowProvenance(run.Id, scenario == "unknown" ? "missing" : run.DefinitionName, "load");
        var worker = new WorkerRecord(id, CreateRegisteredWork(scenario == "wrong-work" ? "other" : "sample.load"),
            scenario == "missing-identifier" ? WorkInput.Empty : WorkflowExecutionSupport.AddWorkflowRunIdentifier(null, run.Id),
            WorkerOptions.Default, WorkConfiguration.Default, run.RequestContext, WorkerState.Running, false, [],
            run.CreatedAt, run.CreatedAt, child);
        await using var transaction = await store.BeginWorkflowTransaction(new("workflow-tests"));
        var result = scenario switch
        {
            "legacy-local" or "legacy-remote" => null,
            "empty" => WorkExecutionResult.Success(),
            "wrong-selector" => WorkExecutionResult.Success(WorkOutput.FromValue(new { other = 1 })),
            "not-array" => WorkExecutionResult.Success(WorkOutput.FromValue(new { items = 1 })),
            "invalid-json" => WorkExecutionResult.Success(WorkOutput.FromJson("{")),
            "failed" => WorkExecutionResult.Failure([WorkMessage.Error("error", "failed")]),
            _ => WorkExecutionResult.Success(WorkOutput.FromValue(new { items = new[] { "a", "b" } })),
        };
        WorkflowReceiptPlan Prepare() => runtime.PrepareWorkflowReceipt(worker,
            new ChildTransaction(scenario == "no-transaction" ? null! : transaction, result), CancellationToken.None);
        if (scenario is "unknown" or "wrong-work" or "missing-identifier")
            Assert.Throws<WorkflowPersistenceConflictException>(() => { Prepare(); });
        else if (scenario == "unsupported-store")
            Assert.Throws<NotSupportedException>(() => { Prepare(); });
        else if (scenario is not ("local" or "remote"))
            Assert.Throws<InvalidOperationException>(() => { Prepare(); });

        if (scenario is not ("local" or "remote"))
        {
            Assert.Empty(store.UpsertedRuns);
            Assert.False(worker.HasCommittedWorkflowReceipt);
            return;
        }

        var plan = Prepare();
        await plan.Stage();
        Assert.Null(await plan.ReadCommitted());
        var staged = Assert.Single(store.UpsertedRuns);
        Assert.Equal(result!.Output, Assert.Single(staged.ChildReceipts).Output);
        Assert.Empty(rows[0].ChildReceipts);
        if (scenario == "local") Assert.Empty(GetRuns(runtime)[run.Id].GetChildReceipts());
        rows[0] = staged with { RunRevision = 8 };
        Assert.Equal(result.Output, (await plan.ReadCommitted())!.Output);
        var completed = CreateSnapshot(id, WorkerState.Completed, workflowProvenance: child) with { DefinitionName = "sample.load" };
        await runtime.ObserveFinalWorkflowChild(completed, CancellationToken.None, stagedReceipt: true);
        Assert.Single(store.UpsertedRuns);
        if (scenario == "local")
            Assert.Equal(result.Output, Assert.Single(GetRuns(runtime)[run.Id].GetChildReceipts()).Output);
        else
            Assert.Null(runtime.Get(run.Id));
    }

    private static WorkflowRuntime CreateRuntime(
        WorkflowCatalog catalog,
        IWorkPersistenceStore? persistenceStore,
        string? systemName,
        Func<WorkRequestContext, IWorkSystemSession> createSession,
        Func<WorkerId, IWorkerHandle> createWorkerHandle,
        Func<WorkerId, CancellationToken, Task<WorkerSnapshot?>>? getAuthoritativeWorker = null,
        Func<string, RegisteredWork?>? getRegisteredWork = null,
        bool requiresAuthorization = false)
        => new(
            systemName,
            requiresAuthorization,
            catalog,
            getRegisteredWork ?? (_ => null),
            (requestContext, _) => ValueTask.FromResult(createSession(requestContext)),
            createWorkerHandle,
            getAuthoritativeWorker,
            new WorkflowPersistenceCoordinator(persistenceStore, systemName),
            WorkSystemAuthorizationConfiguration.Default,
            new WorkAuthorizationGroupResolver([], new EmptyGroupProvider()));

    private static RegisteredWork CreateRegisteredWork(string name)
        => new(
            WorkDefinition.Create(name),
            _ => throw new NotSupportedException(),
            []);

    private static ConcurrentDictionary<WorkflowRunId, WorkflowRunState> GetRuns(WorkflowRuntime runtime)
        => (ConcurrentDictionary<WorkflowRunId, WorkflowRunState>)(typeof(WorkflowRuntime).GetField(
            "runs",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?.GetValue(runtime)
            ?? throw new InvalidOperationException("Expected workflow run registry."));

    private static ConcurrentDictionary<WorkflowRunId, Task<WorkflowRunCompletion>> GetExecutions(
        WorkflowRuntime runtime)
        => (ConcurrentDictionary<WorkflowRunId, Task<WorkflowRunCompletion>>)(typeof(WorkflowRuntime).GetField(
            "executions",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?.GetValue(runtime)
            ?? throw new InvalidOperationException("Expected workflow execution registry."));

    private static int GetActionGateCount(WorkflowRuntime runtime)
    {
        var gates = typeof(WorkflowRuntime).GetField(
            "actionGates",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?.GetValue(runtime)
            ?? throw new InvalidOperationException("Expected workflow action gate registry.");
        return (int)(gates.GetType().GetProperty("Count")?.GetValue(gates)
            ?? throw new InvalidOperationException("Expected workflow action gate count."));
    }

    private static int GetAutoResumeRetryCount(WorkflowRuntime runtime)
    {
        var retries = typeof(WorkflowRuntime).GetField(
            "autoResumeRetries",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?.GetValue(runtime)
            ?? throw new InvalidOperationException("Expected workflow auto-resume retry registry.");
        return (int)(retries.GetType().GetProperty("Count")?.GetValue(retries)
            ?? throw new InvalidOperationException("Expected workflow auto-resume retry count."));
    }

    private static RegisteredWorkflow CreateWorkflow(
        WorkflowDefinition definition,
        params WorkflowStepDefinition[] steps)
        => new(
            definition,
            steps,
            WorkOperateAuthorizationConfiguration.None);

    private static WorkflowRunPersistenceRecord CreatePersistedRun(
        string systemName,
        WorkflowRunId runId,
        WorkflowDefinition definition,
        WorkerId workerId,
        string? pendingControlAction = null,
        WorkRequestContext? pendingControlRequestContext = null)
    {
        var workflow = CreateWorkflow(
            definition,
            Dispatch("dispatch", "sample.dispatch"),
            new JoinWorkflowStepDefinition("join"));
        return new WorkflowRunPersistenceRecord(
            systemName,
            runId,
            definition.Version,
            definition.Name,
            null,
            WorkRequestContext.Create(WorkInvocationChannel.InProcess),
            WorkflowRunStatus.Running,
            [
                new WorkflowStepPersistenceRecord(
                    "dispatch",
                    WorkflowStepKind.DispatchWork,
                    WorkflowStepRunStatus.Completed,
                    [workerId],
                    DateTimeOffset.UtcNow,
                    DateTimeOffset.UtcNow,
                    []),
                new WorkflowStepPersistenceRecord(
                    "join",
                    WorkflowStepKind.Join,
                    WorkflowStepRunStatus.Running,
                    [],
                    DateTimeOffset.UtcNow,
                    null,
                    []),
            ],
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            null,
            [],
            [],
            WorkflowDefinitionFingerprint.Create(workflow),
            pendingControlAction,
            pendingControlRequestContext);
    }

    private static WorkerSnapshot CreateSnapshot(
        WorkerId workerId,
        WorkerState state,
        IReadOnlySet<WorkIdentifier>? identifiers = null,
        WorkflowProvenance? workflowProvenance = null)
        => new WorkerSnapshot(
            workerId,
            Revision: 1,
            StateSequence: 1,
            DefinitionName: "sample.dispatch",
            DefinitionCategory: string.Empty,
            SubjectId: null,
            ConcurrencyKey: null,
            Identifiers: identifiers ?? new HashSet<WorkIdentifier>(),
            RequestContext: WorkRequestContext.Create(WorkInvocationChannel.InProcess),
            State: state,
            Input: null,
            Output: null,
            Options: WorkerOptions.Default,
            Configuration: WorkConfiguration.Default,
            Messages: [],
            InterruptionReason: null,
            CreatedAt: DateTimeOffset.UtcNow,
            StateChangedAt: DateTimeOffset.UtcNow,
            UpdatedAt: DateTimeOffset.UtcNow)
        {
            WorkflowProvenance = workflowProvenance,
        };

    private sealed class EmptyGroupProvider : IWorkAuthorizationGroupProvider
    {
        public ValueTask<IReadOnlySet<string>> GetGroups(
            WorkActor actor,
            string? systemName,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlySet<string>>(
                new HashSet<string>(StringComparer.OrdinalIgnoreCase));
    }

    private sealed class TestWorkSystemSession(
        IWorkQueueService queue,
        IWorkerOperations? workers = null,
        IWorkQueryService? query = null) : IWorkSystemSession
    {
        public string? SystemName => "workflow-tests";

        public WorkSystemState SystemState => WorkSystemState.Started;

        public WorkSystemCapabilities Capabilities => WorkSystemCapabilities.None;

        public IWorkSystemDiagnostics Diagnostics => throw new NotSupportedException();

        public IWorkCatalog Catalog => throw new NotSupportedException();

        public IWorkQueueService Queue { get; } = queue;

        public IWorkerOperations Workers { get; } = workers ?? new RecordingWorkerOperations();

        public IWorkQueryService Query { get; } = query ?? new DelegateQueryService(_ => Task.FromResult<WorkerSnapshot?>(null));

        public IWorkEventStream Events => throw new NotSupportedException();

        public IWorkChangeStream Changes => throw new NotSupportedException();
    }

    private sealed class DelegateQueueService(
        Func<string, WorkInput?, WorkerOptions?, CancellationToken, Task<IWorkerHandle>> enqueue)
        : IWorkQueueService
    {
        public void NotifyDurableWorkAvailable()
        {
        }

        public Task<IWorkerHandle> Enqueue(
            string name,
            WorkInput? input = null,
            WorkerOptions? options = null,
            CancellationToken cancellationToken = default)
            => enqueue(name, input, options, cancellationToken);

        public Task<IWorkerHandle> Enqueue<TInput>(
            string name,
            TInput input,
            WorkerOptions? options = null,
            CancellationToken cancellationToken = default)
            => enqueue(name, WorkInput.FromValue(input), options, cancellationToken);
    }

    private sealed class DelegateQueryService(
        Func<WorkerId, Task<WorkerSnapshot?>> worker)
        : IWorkQueryService
    {
        public Task<WorkerSnapshot?> Worker(WorkerId workerId, CancellationToken cancellationToken = default)
            => worker(workerId);

        public Task<WorkerIterationSnapshot?> WorkerIteration(WorkerIterationReference iteration, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<WorkerQueryResult> Workers(WorkerCriteria? criteria = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<WorkerIterationQueryResult> WorkerIterations(WorkerIterationCriteria? criteria = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<WorkInfo?> WorkInfo(string name, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<WorkDefinitionQueryResult> WorkDefinitions(WorkDefinitionCriteria? criteria = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<WorkerKeyQueryResult> WorkerKeys(WorkerKeyCriteria? criteria = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<WorkerKeyTypeQueryResult> WorkerKeyTypes(WorkerKeyTypeCriteria? criteria = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<WorkIterationKeyQueryResult> WorkIterationKeys(WorkIterationKeyCriteria? criteria = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<WorkIterationKeyTypeQueryResult> WorkIterationKeyTypes(WorkIterationKeyTypeCriteria? criteria = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<WorkerStatusSummary> WorkerStatusSummary(WorkerCriteria? criteria = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<WorkSystemDetails> SystemDetails(WorkSystemCriteria? criteria = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<WorkSystemThroughput> SystemThroughput(WorkSystemCriteria? criteria = null, WorkThroughputCriteria? throughput = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<WorkSystemThroughputSummary> SystemThroughputSummary(WorkSystemCriteria? criteria = null, WorkThroughputCriteria? throughput = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<WorkSystemWorkerCounts> SystemWorkerCounts(WorkSystemCriteria? criteria = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<WorkSystemIterationCounts> SystemIterationCounts(WorkSystemCriteria? criteria = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<WorkIterationKeyTypeFacetQueryResult> SystemCommonKeyTypes(WorkSystemCriteria? criteria = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<WorkSystemFailedWorkers> SystemFailedWorkers(WorkSystemCriteria? criteria = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<WorkerIterationOverviewQueryResult> SystemFailedIterations(WorkSystemCriteria? criteria = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<WorkerIterationOverviewQueryResult> SystemCompletedIterations(WorkSystemCriteria? criteria = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class RecordingWorkerOperations : IWorkerOperations
    {
        public List<(WorkerId WorkerId, WorkAction Action)> Executions { get; } = [];

        public Task<WorkActionOutcome> Execute(WorkerVersion worker, WorkAction action, CancellationToken cancellationToken = default)
        {
            this.Executions.Add((worker.WorkerId, action));
            return Task.FromResult(WorkActionOutcome.Accepted(action, CreateSnapshot(worker.WorkerId, WorkerState.Canceled), []));
        }

        public Task<WorkActionOutcome> Execute(WorkerVersion worker, WorkerActionRequest request, CancellationToken cancellationToken = default)
            => this.Execute(worker, request.Action, cancellationToken);

        public Task<WorkerBulkActionOutcome> ExecuteAll(WorkAction action, WorkerBulkActionFilter? filter = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<WorkActionOutcome> Reconfigure(WorkerVersion worker, WorkerReconfiguration changes, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class RejectingWorkerOperations : IWorkerOperations
    {
        public List<(WorkerId WorkerId, WorkAction Action)> Executions { get; } = [];

        public Task<WorkActionOutcome> Execute(
            WorkerVersion worker,
            WorkAction action,
            CancellationToken cancellationToken = default)
        {
            this.Executions.Add((worker.WorkerId, action));
            return Task.FromResult(WorkActionOutcome.Unauthorized(action, worker.WorkerId));
        }

        public Task<WorkActionOutcome> Execute(
            WorkerVersion worker,
            WorkerActionRequest request,
            CancellationToken cancellationToken = default)
            => this.Execute(worker, request.Action, cancellationToken);

        public Task<WorkerBulkActionOutcome> ExecuteAll(
            WorkAction action,
            WorkerBulkActionFilter? filter = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<WorkActionOutcome> Reconfigure(
            WorkerVersion worker,
            WorkerReconfiguration changes,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class InterruptingWorkerOperations(bool rejectCancellation, Action onInterrupt) : IWorkerOperations
    {
        public List<(WorkerId WorkerId, WorkAction Action)> Executions { get; } = [];

        public Task<WorkActionOutcome> Execute(WorkerVersion worker, WorkAction action, CancellationToken cancellationToken = default)
        {
            this.Executions.Add((worker.WorkerId, action));
            if (this.Executions.Count == 1)
            {
                onInterrupt();
                throw new OperationCanceledException("Child control interrupted during workflow cancellation.");
            }

            return Task.FromResult(rejectCancellation
                ? WorkActionOutcome.Unauthorized(action, worker.WorkerId)
                : WorkActionOutcome.Accepted(action, CreateSnapshot(worker.WorkerId, WorkerState.Canceled), []));
        }

        public Task<WorkActionOutcome> Execute(WorkerVersion worker, WorkerActionRequest request, CancellationToken cancellationToken = default)
            => this.Execute(worker, request.Action, cancellationToken);

        public Task<WorkerBulkActionOutcome> ExecuteAll(WorkAction action, WorkerBulkActionFilter? filter = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<WorkActionOutcome> Reconfigure(WorkerVersion worker, WorkerReconfiguration changes, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class BlockingRecordingWorkerOperations : IWorkerOperations
    {
        public List<(WorkerId WorkerId, WorkAction Action)> Executions { get; } = [];

        public TaskCompletionSource ExecutionStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ReleaseExecution { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<WorkActionOutcome> Execute(
            WorkerVersion worker,
            WorkAction action,
            CancellationToken cancellationToken = default)
            => this.Execute(worker, new WorkerActionRequest(action), cancellationToken);

        public async Task<WorkActionOutcome> Execute(
            WorkerVersion worker,
            WorkerActionRequest request,
            CancellationToken cancellationToken = default)
        {
            this.ExecutionStarted.TrySetResult();
            await this.ReleaseExecution.Task.WaitAsync(cancellationToken);
            this.Executions.Add((worker.WorkerId, request.Action));
            return WorkActionOutcome.Accepted(
                request.Action,
                CreateSnapshot(worker.WorkerId, WorkerState.Canceled),
                []);
        }

        public Task<WorkerBulkActionOutcome> ExecuteAll(
            WorkAction action,
            WorkerBulkActionFilter? filter = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<WorkActionOutcome> Reconfigure(
            WorkerVersion worker,
            WorkerReconfiguration changes,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class BlockingRejectingWorkerOperations : IWorkerOperations
    {
        public TaskCompletionSource ExecutionStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ReleaseExecution { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<WorkActionOutcome> Execute(
            WorkerVersion worker,
            WorkAction action,
            CancellationToken cancellationToken = default)
            => this.Execute(worker, new WorkerActionRequest(action), cancellationToken);

        public async Task<WorkActionOutcome> Execute(
            WorkerVersion worker,
            WorkerActionRequest request,
            CancellationToken cancellationToken = default)
        {
            this.ExecutionStarted.TrySetResult();
            await this.ReleaseExecution.Task.WaitAsync(cancellationToken);
            return WorkActionOutcome.Unauthorized(request.Action, worker.WorkerId);
        }

        public Task<WorkerBulkActionOutcome> ExecuteAll(
            WorkAction action,
            WorkerBulkActionFilter? filter = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<WorkActionOutcome> Reconfigure(
            WorkerVersion worker,
            WorkerReconfiguration changes,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class PendingWorkerHandle(WorkerId workerId) : IWorkerHandle
    {
        public WorkQueueOutcome QueueOutcome { get; } = WorkQueueOutcome.Accepted(workerId);

        public WorkerId? WorkerId { get; } = workerId;

        public async Task<WorkCompletion> WaitForCompletion(CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new WorkCompletion(WorkCompletionStatus.Completed, null, null, []);
        }

        public async Task<WorkCompletion<TOutput>> WaitForCompletion<TOutput>(CancellationToken cancellationToken = default)
            => (await this.WaitForCompletion(cancellationToken)).ToTyped<TOutput>();
    }

    private sealed class TestWorkerHandle(
        WorkQueueOutcome queueOutcome,
        WorkerId? workerId,
        Task<WorkCompletion> completion) : IWorkerHandle
    {
        public WorkQueueOutcome QueueOutcome { get; } = queueOutcome;

        public WorkerId? WorkerId { get; } = workerId;

        public Task<WorkCompletion> WaitForCompletion(CancellationToken cancellationToken = default)
            => completion;

        public async Task<WorkCompletion<TOutput>> WaitForCompletion<TOutput>(CancellationToken cancellationToken = default)
            => (await this.WaitForCompletion(cancellationToken)).ToTyped<TOutput>();
    }

    private sealed class RawWorkflowPersistenceStore(
        IReadOnlyList<WorkflowRunPersistenceRecord> runs,
        Func<WorkflowRunPersistenceRecord, Task>? upsertHandler = null) : ITransactionalWorkflowReceiptStore
    {
        public Task StageWorkflowChildReceipt(WorkflowRunPersistenceRecord run,
            IWorkflowPersistenceTransaction transaction, CancellationToken cancellationToken)
            => this.UpsertWorkflowRun(run, transaction, cancellationToken);

        public int ListCalls { get; private set; }

        public List<WorkflowRunId> DeletedRuns { get; } = [];

        public List<WorkflowRunPersistenceRecord> UpsertedRuns { get; } = [];

        public int DurableWorkerExistsCalls { get; private set; }

        public List<IReadOnlyCollection<WorkerId>> DurableWorkerLookupBatches { get; } = [];

        public Task Initialize(WorkQueueDurabilityInitializationContext context, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task Enqueue(WorkQueueDurabilityEnqueueRequest request, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task ReserveIdempotency(WorkIdempotencyPersistenceRequest request, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public async IAsyncEnumerable<WorkQueueDurabilityEntry> ClaimReady(
            WorkQueueDurabilityClaimRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public Task RenewLeases(
            IReadOnlyList<WorkQueueDurabilityLease> leases,
            TimeSpan leaseDuration,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task RetainFailed(
            IReadOnlyList<WorkQueueDurabilityCleanupRequest> workers,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task DeleteFinal(
            IReadOnlyList<WorkQueueDurabilityCleanupRequest> workers,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task DeleteFinal(
            IReadOnlyList<WorkQueueDurabilityCleanupRequest> workers,
            IWorkQueueDurabilityTransaction transaction,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<bool> DurableWorkerExists(
            WorkerId workerId,
            CancellationToken cancellationToken = default)
        {
            this.DurableWorkerExistsCalls++;
            return Task.FromResult(false);
        }

        public Task<IReadOnlySet<WorkerId>> DurableWorkersExist(
            IReadOnlyCollection<WorkerId> workerIds,
            CancellationToken cancellationToken = default)
        {
            this.DurableWorkerLookupBatches.Add(workerIds.ToArray());
            return Task.FromResult<IReadOnlySet<WorkerId>>(new HashSet<WorkerId>());
        }

        public Task<IWorkflowPersistenceTransaction> BeginWorkflowTransaction(
            WorkflowPersistenceTransactionRequest request,
            CancellationToken cancellationToken = default)
            => Task.FromResult<IWorkflowPersistenceTransaction>(new RawWorkflowTransaction());

        public async IAsyncEnumerable<WorkflowRunPersistenceRecord> ListWorkflowRuns(
            WorkflowPersistenceReadRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            this.ListCalls++;
            foreach (var run in runs)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return run;
            }

            await Task.CompletedTask;
        }

        public async Task UpsertWorkflowRun(
            WorkflowRunPersistenceRecord run,
            CancellationToken cancellationToken = default)
        {
            this.UpsertedRuns.Add(run);
            if (upsertHandler is not null)
            {
                await upsertHandler(run);
            }
        }

        public async Task UpsertWorkflowRun(
            WorkflowRunPersistenceRecord run,
            IWorkflowPersistenceTransaction transaction,
            CancellationToken cancellationToken = default)
        {
            this.UpsertedRuns.Add(run);
            if (upsertHandler is not null)
            {
                await upsertHandler(run);
            }
        }

        public Task DeleteWorkflowRun(
            WorkflowPersistenceDeleteRequest request,
            CancellationToken cancellationToken = default)
        {
            this.DeletedRuns.Add(request.RunId);
            return Task.CompletedTask;
        }

        public Task DeleteWorkflowRun(
            WorkflowPersistenceDeleteRequest request,
            IWorkflowPersistenceTransaction transaction,
            CancellationToken cancellationToken = default)
        {
            this.DeletedRuns.Add(request.RunId);
            return Task.CompletedTask;
        }

        private sealed class RawWorkflowTransaction : IWorkflowPersistenceTransaction
        {
            public ValueTask DisposeAsync()
                => ValueTask.CompletedTask;

            public Task Commit(CancellationToken cancellationToken = default)
                => Task.CompletedTask;
        }
    }

    private sealed class BlockingWorkflowPersistenceStore : IWorkPersistenceStore
    {
        public TaskCompletionSource FirstUpsertStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ReleaseFirstUpsert { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Initialize(WorkQueueDurabilityInitializationContext context, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task Enqueue(WorkQueueDurabilityEnqueueRequest request, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task ReserveIdempotency(WorkIdempotencyPersistenceRequest request, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public async IAsyncEnumerable<WorkQueueDurabilityEntry> ClaimReady(
            WorkQueueDurabilityClaimRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public Task RenewLeases(
            IReadOnlyList<WorkQueueDurabilityLease> leases,
            TimeSpan leaseDuration,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task RetainFailed(
            IReadOnlyList<WorkQueueDurabilityCleanupRequest> workers,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task DeleteFinal(
            IReadOnlyList<WorkQueueDurabilityCleanupRequest> workers,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task DeleteFinal(
            IReadOnlyList<WorkQueueDurabilityCleanupRequest> workers,
            IWorkQueueDurabilityTransaction transaction,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<IWorkflowPersistenceTransaction> BeginWorkflowTransaction(
            WorkflowPersistenceTransactionRequest request,
            CancellationToken cancellationToken = default)
            => Task.FromResult<IWorkflowPersistenceTransaction>(new NoopWorkflowPersistenceTransaction());

        public async IAsyncEnumerable<WorkflowRunPersistenceRecord> ListWorkflowRuns(
            WorkflowPersistenceReadRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public async Task UpsertWorkflowRun(
            WorkflowRunPersistenceRecord run,
            CancellationToken cancellationToken = default)
        {
            this.FirstUpsertStarted.TrySetResult();
            await this.ReleaseFirstUpsert.Task.WaitAsync(cancellationToken);
        }

        public Task UpsertWorkflowRun(
            WorkflowRunPersistenceRecord run,
            IWorkflowPersistenceTransaction transaction,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task DeleteWorkflowRun(
            WorkflowPersistenceDeleteRequest request,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task DeleteWorkflowRun(
            WorkflowPersistenceDeleteRequest request,
            IWorkflowPersistenceTransaction transaction,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<bool> DurableWorkerExists(WorkerId workerId, CancellationToken cancellationToken = default)
            => Task.FromResult(false);
    }

    private sealed class ThrowingWorkflowPersistenceStore(Exception exception) : IWorkPersistenceStore
    {
        public Task Initialize(WorkQueueDurabilityInitializationContext context, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task Enqueue(WorkQueueDurabilityEnqueueRequest request, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task ReserveIdempotency(WorkIdempotencyPersistenceRequest request, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public async IAsyncEnumerable<WorkQueueDurabilityEntry> ClaimReady(
            WorkQueueDurabilityClaimRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public Task RenewLeases(
            IReadOnlyList<WorkQueueDurabilityLease> leases,
            TimeSpan leaseDuration,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task RetainFailed(
            IReadOnlyList<WorkQueueDurabilityCleanupRequest> workers,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task DeleteFinal(
            IReadOnlyList<WorkQueueDurabilityCleanupRequest> workers,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task DeleteFinal(
            IReadOnlyList<WorkQueueDurabilityCleanupRequest> workers,
            IWorkQueueDurabilityTransaction transaction,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<IWorkflowPersistenceTransaction> BeginWorkflowTransaction(
            WorkflowPersistenceTransactionRequest request,
            CancellationToken cancellationToken = default)
            => Task.FromResult<IWorkflowPersistenceTransaction>(new NoopWorkflowPersistenceTransaction());

        public async IAsyncEnumerable<WorkflowRunPersistenceRecord> ListWorkflowRuns(
            WorkflowPersistenceReadRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public Task UpsertWorkflowRun(
            WorkflowRunPersistenceRecord run,
            CancellationToken cancellationToken = default)
            => Task.FromException(exception);

        public Task UpsertWorkflowRun(
            WorkflowRunPersistenceRecord run,
            IWorkflowPersistenceTransaction transaction,
            CancellationToken cancellationToken = default)
            => Task.FromException(exception);

        public Task DeleteWorkflowRun(
            WorkflowPersistenceDeleteRequest request,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task DeleteWorkflowRun(
            WorkflowPersistenceDeleteRequest request,
            IWorkflowPersistenceTransaction transaction,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<bool> DurableWorkerExists(WorkerId workerId, CancellationToken cancellationToken = default)
            => Task.FromResult(false);
    }

    private sealed class NoopWorkflowPersistenceTransaction : IWorkflowPersistenceTransaction
    {
        public ValueTask DisposeAsync()
            => ValueTask.CompletedTask;

        public Task Commit(CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private static DispatchWorkflowStepDefinition Dispatch(
        string stepName,
        string workDefinitionName,
        WorkInput? input = null)
        => new(stepName, WorkDefinition.Create(workDefinitionName), input);
}
