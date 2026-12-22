using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Workable;

namespace Workable.Tests;

[Trait("Category", "Queueing")]
public sealed class WorkerPersistenceCoordinatorShould
{
    [Fact]
    public async Task AcceptInMemoryWorkAfterPersistenceBackedIdempotencyReservationSucceeds()
    {
        var definition = CreateDefinition("persistence.idempotency.accepted", PersistentIdempotencyCoordination());
        var registeredWork = CreateRegisteredWork(definition);
        var store = new RecordingPersistenceStore();
        var coordinator = CreateCoordinator(
            registeredWork,
            store,
            out var acceptedWorkers);
        var workerId = WorkerId.New();
        var input = WorkInput.Empty.WithSubject(new WorkSubjectId("order", "accepted"));
        var origin = WorkOrigin.Create(WorkInvocationChannel.InProcess);
        var requestContext = new WorkRequestContext(origin);

        var acceptance = await coordinator.AcceptQueuedWorker(
            workerId,
            registeredWork,
            input,
            RegisteredWorkRuntimePlan.Create(definition, WorkerOptions.Default),
            requestContext,
            DateTimeOffset.UtcNow,
            CancellationToken.None);

        Assert.True(acceptance.Outcome.IsAccepted);
        Assert.NotNull(acceptance.Worker);
        Assert.Null(acceptance.Handle);
        Assert.True(acceptance.ShouldScheduleStart);
        Assert.Equal(workerId, acceptance.Worker.Id);
        Assert.Equal(acceptance.Worker, Assert.Single(acceptedWorkers));
        var reservation = Assert.Single(store.IdempotencyReservations);
        Assert.Equal(workerId, reservation.WorkerId);
        Assert.Equal(input.SubjectId, reservation.SubjectId);
        Assert.Equal(origin, reservation.Origin);
    }

    [Fact]
    public async Task RejectAndDoNotMaterializeInMemoryWorkWhenIdempotencyReservationFails()
    {
        var definition = CreateDefinition("persistence.idempotency.duplicate", PersistentIdempotencyCoordination());
        var registeredWork = CreateRegisteredWork(definition);
        var store = new RecordingPersistenceStore
        {
            RejectIdempotencyReservationsAsDuplicate = true,
        };
        var coordinator = CreateCoordinator(
            registeredWork,
            store,
            out var acceptedWorkers);

        var acceptance = await coordinator.AcceptQueuedWorker(
            WorkerId.New(),
            registeredWork,
            WorkInput.Empty.WithSubject(new WorkSubjectId("order", "duplicate")),
            RegisteredWorkRuntimePlan.Create(definition, WorkerOptions.Default),
            WorkRequestContext.Create(WorkInvocationChannel.InProcess),
            DateTimeOffset.UtcNow,
            CancellationToken.None);

        Assert.Equal(WorkQueueStatus.Invalid, acceptance.Outcome.Status);
        Assert.Null(acceptance.Worker);
        Assert.Null(acceptance.Handle);
        Assert.Empty(acceptedWorkers);
        Assert.Single(store.IdempotencyReservations);
        Assert.Contains(acceptance.Outcome.Messages, message =>
            message.Code == "workable.idempotency.duplicate_subject" &&
            message.Target == "input.subjectId");
    }

    [Fact]
    public async Task AcceptDurableQueuedWorkThroughAHandleWithoutMaterializingImmediately()
    {
        var definition = CreateDefinition("persistence.durable.accepted", DurableIdempotentCoordination());
        var registeredWork = CreateRegisteredWork(definition);
        var store = new RecordingPersistenceStore();
        var coordinator = CreateCoordinator(
            registeredWork,
            store,
            out var acceptedWorkers);
        var workerId = WorkerId.New();
        var input = WorkInput.Empty.WithSubject(new WorkSubjectId("order", "durable"));

        var acceptance = await coordinator.AcceptQueuedWorker(
            workerId,
            registeredWork,
            input,
            RegisteredWorkRuntimePlan.Create(definition, WorkerOptions.Default),
            WorkRequestContext.Create(WorkInvocationChannel.InProcess),
            DateTimeOffset.UtcNow,
            CancellationToken.None);

        Assert.True(acceptance.Outcome.IsAccepted);
        Assert.Null(acceptance.Worker);
        Assert.NotNull(acceptance.Handle);
        Assert.Equal(workerId, acceptance.Handle.WorkerId);
        Assert.False(acceptance.ShouldScheduleStart);
        Assert.Empty(acceptedWorkers);
        var request = Assert.Single(store.EnqueueRequests);
        Assert.Equal(workerId, request.WorkerId);
        Assert.Equal(definition.Id, request.Definition.Id);
        Assert.Equal(input.SubjectId, request.Idempotency?.SubjectId);
    }

    [Fact]
    public async Task SignalDurableReaderOnlyForDurableEnqueueWithoutCallerOwnedTransaction()
    {
        var definition = CreateDefinition("persistence.durable.signals", DurableIdempotentCoordination());
        var registeredWork = CreateRegisteredWork(definition);
        var ownTransactionCoordinator = CreateCoordinator(
            registeredWork,
            new RecordingPersistenceStore(),
            out _);
        var callerTransactionCoordinator = CreateCoordinator(
            registeredWork,
            new RecordingPersistenceStore(),
            out _);

        await ownTransactionCoordinator.AcceptQueuedWorker(
            WorkerId.New(),
            registeredWork,
            WorkInput.Empty.WithSubject(new WorkSubjectId("order", "own-transaction")),
            RegisteredWorkRuntimePlan.Create(definition, WorkerOptions.Default),
            WorkRequestContext.Create(WorkInvocationChannel.InProcess),
            DateTimeOffset.UtcNow,
            CancellationToken.None);
        await callerTransactionCoordinator.AcceptQueuedWorker(
            WorkerId.New(),
            registeredWork,
            WorkInput.Empty.WithSubject(new WorkSubjectId("order", "caller-transaction")),
            RegisteredWorkRuntimePlan.Create(
                definition,
                WorkerOptions.Default with { QueueDurabilityTransaction = new TestQueueDurabilityTransaction() }),
            WorkRequestContext.Create(WorkInvocationChannel.InProcess),
            DateTimeOffset.UtcNow,
            CancellationToken.None);

        Assert.Equal(1, ownTransactionCoordinator.DurableReaderSignals);
        Assert.Equal(0, callerTransactionCoordinator.DurableReaderSignals);
    }

    [Fact]
    public async Task RejectDurableQueuedWorkWhenThePersistenceStoreRejectsTheEnqueue()
    {
        var definition = CreateDefinition("persistence.durable.duplicate", DurableIdempotentCoordination());
        var registeredWork = CreateRegisteredWork(definition);
        var store = new RecordingPersistenceStore
        {
            RejectEnqueuesAsDuplicate = true,
        };
        var coordinator = CreateCoordinator(
            registeredWork,
            store,
            out var acceptedWorkers);

        var acceptance = await coordinator.AcceptQueuedWorker(
            WorkerId.New(),
            registeredWork,
            WorkInput.Empty.WithSubject(new WorkSubjectId("order", "durable-duplicate")),
            RegisteredWorkRuntimePlan.Create(definition, WorkerOptions.Default),
            WorkRequestContext.Create(WorkInvocationChannel.InProcess),
            DateTimeOffset.UtcNow,
            CancellationToken.None);

        Assert.Equal(WorkQueueStatus.Invalid, acceptance.Outcome.Status);
        Assert.Null(acceptance.Worker);
        Assert.Null(acceptance.Handle);
        Assert.Empty(acceptedWorkers);
        Assert.Single(store.EnqueueRequests);
        Assert.Contains(acceptance.Outcome.Messages, message =>
            message.Code == "workable.queue_durability.duplicate" &&
            message.Target == "input.subjectId");
    }

    [Fact]
    public async Task WorkflowChildRejectsAQueueOnlyTransactionBeforeDeletion()
    {
        var definition = CreateDefinition("transactional", DurableIdempotentCoordination() with
        {
            Durability = WorkQueueDurabilityConfiguration.Default with { IsEnabled = true, CompleteDurably = true },
        });
        var work = CreateRegisteredWork(definition);
        var store = new RecordingPersistenceStore();
        var coordinator = CreateCoordinator(work, store, out _);
        var worker = new WorkerRecord(WorkerId.New(), work, WorkInput.Empty, WorkerOptions.Default, definition.Configuration,
            WorkRequestContext.Create(WorkInvocationChannel.InProcess), WorkerState.Running, false, [],
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, new WorkflowProvenance(WorkflowRunId.New(), "checkout", "charge"));

        await Assert.ThrowsAsync<NotSupportedException>(() =>
            coordinator.CompleteDurably(worker, new TestQueueDurabilityTransaction(), CancellationToken.None));
        Assert.Equal(0, store.TransactionalDeletes);
        Assert.Equal(WorkerState.Running, worker.State);
    }

    [Theory]
    [InlineData("active", false)]
    [InlineData("shutdown", false)]
    [InlineData("unwinding", false)]
    [InlineData("unsettled", false)]
    [InlineData("ready", true)]
    [InlineData("failed", true)]
    public async Task ReclaimOnlySettledLeaseLossOnTheSameHost(string scenario, bool replace)
    {
        var definition = CreateDefinition("reclaimed", DurableIdempotentCoordination());
        var store = new RecordingPersistenceStore();
        var coordinator = CreateCoordinator(CreateRegisteredWork(definition), store, out var accepted);
        var id = WorkerId.New();
        var request = WorkRequestContext.Create(WorkInvocationChannel.InProcess);
        var now = DateTimeOffset.UtcNow;
        var entry = new WorkQueueDurabilityEntry(new(id, "host", "first"), definition.Name, WorkInput.Empty,
            WorkerOptions.Default, definition.Configuration, request, now);
        store.Ready = entry;
        await coordinator.InitializeAndDrain([definition], CancellationToken.None);
        var original = Assert.Single(accepted);
        var execution = new TaskCompletionSource<WorkCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (scenario == "unwinding") original.TrackCompletion(execution.Task);
        if (scenario != "active")
        {
            Assert.True(original.RequestInterrupt(scenario == "shutdown"
                ? WorkInterruptionReason.Shutdown : WorkInterruptionReason.LeaseLost));
            if (scenario != "unsettled") Assert.True(original.SignalCurrentCompletion());
        }

        var lease = new WorkQueueDurabilityLease(id, "host", "second");
        if (scenario == "failed")
            store.Failed = new(lease, definition.Name, WorkInput.Empty, WorkerOptions.Default,
                definition.Configuration, request, now, now, [WorkMessage.Error("failed", "Failed remotely.")]);
        else
            store.Ready = entry with { Lease = lease };
        await coordinator.InitializeAndDrain([definition], CancellationToken.None);
        execution.TrySetCanceled();

        Assert.Equal(replace ? 2 : 1, accepted.Count);
        if (!replace)
        {
            Assert.Same(original, accepted.Single());
            return;
        }
        var current = accepted.Last();
        Assert.Equal(original.Id, current.Id);
        Assert.Equal(WorkerState.Interrupted, original.State);
        Assert.True(current.Revision > original.Revision);
        Assert.True(current.StateSequence > original.StateSequence);
        Assert.Equal(scenario == "failed" ? WorkerState.Failed : WorkerState.Queued, current.State);
        if (scenario == "failed") Assert.Equal("failed", Assert.Single(current.Messages).Code);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LeaveIncompatibleClaimsUntrackedAndKeepTheCompatibleLease(bool incompatibleReady)
    {
        var definition = CreateDefinition("upgrade", DurableIdempotentCoordination());
        var store = new DelayedRecoveryStore();
        using var logs = new CapturingLoggerProvider();
        var coordinator = CreateCoordinator(CreateRegisteredWork(definition), store, out var accepted,
            logs.CreateLogger(nameof(WorkerPersistenceCoordinator)));
        var ready = WorkerId.New();
        var failed = WorkerId.New();
        var current = definition.Configuration;
        var older = current with { Lifecycle = new WorkLifecycleConfiguration(Checkpoints: true) };
        var request = WorkRequestContext.Create(WorkInvocationChannel.InProcess);
        var now = DateTimeOffset.UtcNow;
        store.Ready = new(new(ready, "host", "ready"), definition.Name, WorkInput.Empty,
            WorkerOptions.Default, incompatibleReady ? older : current, request, now);
        store.Failed = new(new(failed, "host", "failed"), definition.Name, WorkInput.Empty, WorkerOptions.Default,
            incompatibleReady ? current : older, request, now, now, [WorkMessage.Error("failed", "Failed remotely.")]);

        await coordinator.InitializeAndDrain([definition], CancellationToken.None);

        var worker = Assert.Single(accepted);
        Assert.Equal(incompatibleReady ? failed : ready, worker.Id);
        Assert.Equal(incompatibleReady ? WorkerState.Failed : WorkerState.Queued, worker.State);
        Assert.True(coordinator.HasLease(worker.Id));
        var skipped = incompatibleReady ? ready : failed;
        Assert.False(coordinator.HasLease(skipped));
        var error = Assert.Single(logs.Entries, entry => entry.Exception is WorkerRecoveryIncompatibleException);
        Assert.Contains(skipped.Value.ToString("D"), error.Message);
        Assert.Contains(definition.Name, error.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CloseClaimsDuringParentReadFencesBothReadyAndRetainedWorkersUntilRestart(bool committed)
    {
        var definition = CreateDefinition("workflow.child", DurableIdempotentCoordination());
        var store = new RecordingPersistenceStore();
        var coordinator = CreateCoordinator(CreateRegisteredWork(definition), store, out var accepted);
        var request = WorkRequestContext.Create(WorkInvocationChannel.InProcess);
        var now = DateTimeOffset.UtcNow;
        var ready = WorkerId.New();
        var retained = WorkerId.New();
        var parent = WorkflowRunId.New();
        void Seed(string lease)
        {
            store.Ready = new(new(ready, "host", lease), definition.Name, WorkInput.Empty,
                WorkerOptions.Default, definition.Configuration, request, now)
            {
                WorkflowProvenance = new(parent, "workflow", "first"),
            };
            store.Failed = new(new(retained, "host", lease), definition.Name, WorkInput.Empty,
                WorkerOptions.Default, definition.Configuration, request, now, now, [WorkMessage.Error("failed", "Retained.")])
            {
                WorkflowProvenance = new(parent, "workflow", "second"),
            };
        }

        var status = committed ? WorkflowClaimStatus.AlreadyCompleted : WorkflowClaimStatus.Compatible;
        Seed("stopping");
        coordinator.InspectClaim = (_, _, _, _, _, _) =>
        {
            coordinator.CloseClaims();
            return ValueTask.FromResult(status);
        };
        await coordinator.InitializeAndDrain([definition], default);
        Assert.Empty(accepted);
        Assert.False(coordinator.HasLease(ready));
        Assert.False(coordinator.HasLease(retained));
        Assert.Equal(0, coordinator.DurabilityDiagnostics.PendingCleanupCount);

        Seed("reclaimed");
        coordinator.InspectClaim = (_, _, _, _, _, _) => ValueTask.FromResult(status);
        await coordinator.InitializeAndDrain([definition], default);
        if (committed)
        {
            Assert.Empty(accepted);
            Assert.Equal(2, coordinator.DurabilityDiagnostics.PendingCleanupCount);
        }
        else
        {
            Assert.Equal(WorkerState.Queued, Assert.Single(accepted, w => w.Id == ready).State);
            Assert.Equal(WorkerState.Failed, Assert.Single(accepted, w => w.Id == retained).State);
        }
        Assert.True(coordinator.HasLease(ready));
        Assert.True(coordinator.HasLease(retained));
    }

    [Fact]
    public async Task QueueCleanupOnlyForTheReclaimedChildWithAConfirmedReceipt()
    {
        var definition = CreateDefinition("workflow.child", DurableIdempotentCoordination());
        var store = new RecordingPersistenceStore();
        using var logs = new CapturingLoggerProvider();
        var coordinator = CreateCoordinator(CreateRegisteredWork(definition), store, out var accepted,
            logs.CreateLogger(nameof(WorkerPersistenceCoordinator)));
        var ready = WorkerId.New();
        var retained = WorkerId.New();
        var changedRun = WorkflowRunId.New();
        var request = WorkRequestContext.Create(WorkInvocationChannel.InProcess);
        var now = DateTimeOffset.UtcNow;
        store.Ready = new(new(ready, "host", "ready"), definition.Name, WorkInput.Empty,
            WorkerOptions.Default, definition.Configuration, request, now)
        {
            WorkflowProvenance = new(WorkflowRunId.New(), "compatible", "send"),
        };
        store.Failed = new(new(retained, "host", "failed"), definition.Name, WorkInput.Empty, WorkerOptions.Default,
            definition.Configuration, request, now, now, [WorkMessage.Error("failed", "Retained.")])
        {
            WorkflowProvenance = new(changedRun, "changed", "send"),
        };
        coordinator.InspectClaim = (child, _, _, _, _, _) => ValueTask.FromResult(child.DefinitionName == "compatible"
            ? WorkflowClaimStatus.AlreadyCompleted : WorkflowClaimStatus.Incompatible);

        await coordinator.InitializeAndDrain([definition], CancellationToken.None);

        Assert.Empty(accepted);
        Assert.False(coordinator.HasLease(retained));
        Assert.True(coordinator.HasLease(ready));
        Assert.Equal(1, coordinator.DurabilityDiagnostics.PendingCleanupCount);
        var error = Assert.Single(logs.Entries, entry => entry.Level == Microsoft.Extensions.Logging.LogLevel.Error);
        Assert.Contains(retained.Value.ToString("D"), error.Message);
        Assert.Contains(changedRun.Value.ToString("D"), error.Message);
        Assert.Contains("changed", error.Message);
    }

    [Theory]
    [InlineData("lifecycle")]
    [InlineData("child")]
    [InlineData("missing")]
    [InlineData("timeout")]
    [InlineData("shutdown")]
    [InlineData("compatible")]
    public async Task OnlyReturnTheReservationOfARejectedReadyClaim(string scenario)
    {
        var definition = CreateDefinition("limited", DurableIdempotentCoordination() with
        {
            Concurrency = WorkConcurrencyConfiguration.Default with
            {
                IsEnabled = true,
                MaximumCapacity = 1,
                BlockingMode = WorkConcurrencyBlockingMode.WhileExecuting,
                LimitReachedBehavior = WorkConcurrencyLimitReachedBehavior.DeferStart,
            },
        });
        using var lifetime = new CancellationTokenSource();
        var store = new ReservationStore
        {
            LoseReply = scenario is "timeout" or "child",
            OnRelease = scenario == "shutdown" ? lifetime.Cancel : null,
        };
        using var logs = new CapturingLoggerProvider();
        var coordinator = CreateCoordinator(CreateRegisteredWork(definition), store, out var accepted,
            scenario == "timeout" ? logs.CreateLogger(nameof(WorkerPersistenceCoordinator)) : null);
        var lease = new WorkQueueDurabilityLease(WorkerId.New(), "host", "first");
        var current = definition.Configuration;
        var invalid = current with { Lifecycle = new WorkLifecycleConfiguration(Checkpoints: true) };
        var request = WorkRequestContext.Create(WorkInvocationChannel.InProcess);
        coordinator.InspectClaim = (_, _, _, _, _, _) => ValueTask.FromResult(WorkflowClaimStatus.Incompatible);
        store.Ready = new(lease, scenario == "missing" ? "old-name" : definition.Name, WorkInput.Empty,
            WorkerOptions.Default, scenario is "lifecycle" or "timeout" or "shutdown" ? invalid : current, request, DateTimeOffset.UtcNow)
        {
            WorkflowProvenance = scenario == "child" ? new(WorkflowRunId.New(), "changed", "step") : null,
        };
        var tail = new WorkQueueDurabilityLease(WorkerId.New(), "host", "second");
        store.NextReady = new(tail, definition.Name, WorkInput.Empty, WorkerOptions.Default,
            current, request, DateTimeOffset.UtcNow);

        if (scenario == "shutdown")
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                coordinator.InitializeAndDrain([definition], lifetime.Token));
            Assert.Equal(lease, Assert.Single(store.Releases));
            Assert.Empty(accepted);
            Assert.False(coordinator.HasLease(lease.WorkerId));
            Assert.False(coordinator.HasLease(tail.WorkerId));
            return;
        }

        await coordinator.InitializeAndDrain([definition], lifetime.Token);
        if (scenario == "compatible") Assert.Empty(store.Releases);
        else Assert.Equal(lease, Assert.Single(store.Releases));
        Assert.Equal(scenario == "compatible", coordinator.HasLease(lease.WorkerId));
        Assert.Equal(tail.WorkerId, accepted.Last().Id);
        Assert.True(coordinator.HasLease(tail.WorkerId));
        Assert.Equal(0, coordinator.DurabilityDiagnostics.PendingCleanupCount);
        if (scenario == "timeout")
        {
            var warning = Assert.Single(logs.Entries, e => e.Exception is TimeoutException);
            Assert.Contains(lease.WorkerId.Value.ToString("D"), warning.Message);
        }
    }

    [Theory]
    [InlineData("batch-timeout")]
    [InlineData("expired")]
    [InlineData("missing")]
    [InlineData("canceled")]
    [InlineData("terminal")]
    [InlineData("start-timeout")]
    [InlineData("single")]
    [InlineData("fallback")]
    [InlineData("read-timeout")]
    public async Task RequireFreshPermissionForEveryStartOfAClaimedChild(string change)
    {
        var definition = CreateDefinition("send", DurableIdempotentCoordination() with
        {
            Concurrency = WorkConcurrencyConfiguration.Default with
            {
                IsEnabled = true,
                MaximumCapacity = 2,
                BlockingMode = WorkConcurrencyBlockingMode.WhileExecuting,
                LimitReachedBehavior = WorkConcurrencyLimitReachedBehavior.DeferStart,
            },
        });
        var batch = new ClaimStore();
        ReservationStore store = change == "fallback" ? new ReservationStore() : batch;
        using var logs = new CapturingLoggerProvider();
        var coordinator = CreateCoordinator(CreateRegisteredWork(definition), store, out var accepted,
            logs.CreateLogger(nameof(WorkerPersistenceCoordinator)));
        var run = WorkflowRunId.New();
        WorkQueueDurabilityEntry Entry(string lease) => new(new(WorkerId.New(), "host", lease), definition.Name,
            WorkInput.Empty, WorkerOptions.Default, definition.Configuration,
            WorkRequestContext.Create(WorkInvocationChannel.InProcess), DateTimeOffset.UtcNow)
        {
            WorkflowProvenance = new(run, "graph", "dispatch"),
        };
        var first = store.Ready = Entry("first");
        var second = store.NextReady = Entry("second");
        var single = change is "single" or "fallback" or "read-timeout";
        if (single) store.NextReady = second with { WorkflowProvenance = null };
        coordinator.InspectClaim = (_, _, _, _, _, observed) =>
            change == "read-timeout" ? throw new TimeoutException("Single parent unavailable.") :
            ValueTask.FromResult((observed?.Status ?? batch.Status) == WorkflowRunStatus.Canceled
                ? change == "terminal" ? WorkflowClaimStatus.ParentCanceled : WorkflowClaimStatus.Incompatible
                : WorkflowClaimStatus.Compatible);
        batch.Timeout = change == "batch-timeout";
        await coordinator.InitializeAndDrain([definition], default);
        if (change == "read-timeout")
        {
            Assert.Equal(second.Lease.WorkerId, Assert.Single(accepted).Id);
            Assert.Equal(first.Lease, Assert.Single(store.Releases));
            Assert.Contains(logs.Entries, e => e.Exception is TimeoutException);
            Assert.False(coordinator.HasLease(first.Lease.WorkerId));
            return;
        }
        if (batch.Timeout)
        {
            Assert.Empty(accepted);
            Assert.Equal([first.Lease, second.Lease], store.Releases);
            Assert.Contains(logs.Entries, e => e.Exception is TimeoutException);
            return;
        }

        Assert.Equal(2, accepted.Count);
        Assert.Empty(store.Releases);
        var children = accepted.Where(w => w.WorkflowProvenance is not null).ToArray();
        Assert.Equal(single ? 1 : 2, children.Length);
        await Task.WhenAll(children.Select(w => w.CheckWorkflowExecution!(default)));
        Assert.Empty(store.Releases);
        batch.Timeout = change == "start-timeout";
        batch.Omit = change == "missing";
        batch.Remaining = change == "expired" ? 0 : 60000;
        if (change is "canceled" or "fallback" or "single" or "terminal") batch.Status = WorkflowRunStatus.Canceled;
        var canceled = new List<WorkerId>();
        Task Observe() => coordinator.CheckWorkflowCancellations(coordinator.InspectClaim, (w, _) =>
        {
            canceled.Add(w.Id);
            return Task.CompletedTask;
        }, default);
        await Observe();
        if (change == "terminal")
        {
            Assert.Equal(children.Select(w => w.Id).OrderBy(id => id.Value), canceled.OrderBy(id => id.Value));
            foreach (var worker in children)
            {
                var conflict = await Assert.ThrowsAsync<WorkflowPersistenceConflictException>(() => worker.CheckWorkflowExecution!(default));
                Assert.Equal(worker.Id, conflict.CanceledChild);
            }
            await coordinator.CheckWorkflowCancellations(coordinator.InspectClaim, (w, _) =>
                w == children[0] ? throw new TimeoutException("withdrawal failed") : Task.CompletedTask, default);
            Assert.Contains(logs.Entries, e => e.Exception is TimeoutException);
            Assert.Empty(store.Releases);
            return;
        }
        Assert.Empty(canceled);
        foreach (var worker in children)
            await Assert.ThrowsAsync<WorkQueueDurabilityLeaseLostException>(() => worker.CheckWorkflowExecution!(default));
        Assert.Equal(children.Select(w => w.Id), store.Releases.Select(l => l.WorkerId));
        Assert.Equal(0, coordinator.DurabilityDiagnostics.PendingCleanupCount);
        if (batch.Timeout) Assert.Contains(logs.Entries, e => e.Exception is TimeoutException);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IsolateCallerCancellationAndProviderFailuresFromTheNextClaimBatch(bool cancel)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<IReadOnlyDictionary<WorkerId, WorkflowClaimObservation>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var lifetime = new CancellationTokenSource();
        using var caller = new CancellationTokenSource();
        var store = new ClaimStore();
        var observedToken = CancellationToken.None;
        store.PendingRead = token =>
        {
            observedToken = token;
            entered.TrySetResult();
            return release.Task;
        };
        var checks = new WorkflowExecutionChecks(store, "races", lifetime.Token);
        var claim = new WorkflowChildClaim(WorkflowRunId.New(), new(WorkerId.New(), "host", "first"));
        var waiting = checks.Read(claim, caller.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(lifetime.Token, observedToken);
        store.PendingRead = null;
        store.Status = WorkflowRunStatus.Canceled;
        var next = await checks.Read(claim, default).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(WorkflowRunStatus.Canceled, next!.Run.Status);
        Assert.False(waiting.IsCompleted);
        if (cancel)
        {
            caller.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.False(observedToken.IsCancellationRequested);
            release.SetResult(new Dictionary<WorkerId, WorkflowClaimObservation>());
        }
        else
        {
            var failure = new InvalidOperationException("Provider rejected the batch.");
            release.SetException(failure);
            Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(
                () => waiting.WaitAsync(TimeSpan.FromSeconds(5))));
        }

        store.Status = WorkflowRunStatus.Running;
        Assert.Equal(WorkflowRunStatus.Running, (await checks.Read(claim, default))!.Run.Status);
    }

    private sealed class ClaimStore : ReservationStore, IWorkflowClaimStore
    {
        public WorkflowRunStatus Status { get; set; } = WorkflowRunStatus.Running;
        public bool Timeout { get; set; }
        public bool Omit { get; set; }
        public int Remaining { get; set; } = 60000;
        public Func<CancellationToken, Task<IReadOnlyDictionary<WorkerId, WorkflowClaimObservation>>>? PendingRead { get; set; }

        public Task<IReadOnlyDictionary<WorkerId, WorkflowClaimObservation>> ReadWorkflowClaims(
            string systemName, IReadOnlyList<WorkflowChildClaim> claims, CancellationToken token)
        {
            if (this.PendingRead is { } pending) return pending(token);
            if (this.Timeout) throw new TimeoutException();
            var rows = new Dictionary<WorkerId, WorkflowClaimObservation>();
            if (!this.Omit)
                foreach (var claim in claims)
                    rows.Add(claim.Lease.WorkerId, new(new(systemName, claim.RunId,
                        WorkflowDefinition.Create("graph").Version, "graph", null,
                        WorkRequestContext.Create(WorkInvocationChannel.InProcess), this.Status,
                        [], DateTimeOffset.UtcNow, null, null, [], []),
                        System.Diagnostics.Stopwatch.GetTimestamp(), this.Remaining));
            return Task.FromResult<IReadOnlyDictionary<WorkerId, WorkflowClaimObservation>>(rows);
        }
    }

    private class ReservationStore : DelayedRecoveryStore, IUnusedWorkReservationStore
    {
        public List<WorkQueueDurabilityLease> Releases { get; } = [];
        public bool LoseReply { get; init; }
        public Action? OnRelease { get; init; }

        public Task ReleaseUnusedReservation(WorkQueueDurabilityLease lease, CancellationToken token)
        {
            this.Releases.Add(lease);
            this.OnRelease?.Invoke();
            token.ThrowIfCancellationRequested();
            if (this.LoseReply) throw new TimeoutException("Reservation release not acknowledged.");
            return Task.CompletedTask;
        }
    }

    private static WorkerPersistenceCoordinator CreateCoordinator(
        RegisteredWork registeredWork,
        IWorkPersistenceStore store,
        out List<WorkerRecord> acceptedWorkers,
        Microsoft.Extensions.Logging.ILogger? logger = null)
    {
        var catalog = new WorkSystemCatalog([registeredWork], persistenceStoreAvailable: true);
        var workers = new ConcurrentDictionary<WorkerId, WorkerRecord>();
        var index = new WorkerIndex();
        var accepted = new List<WorkerRecord>();
        acceptedWorkers = accepted;

        return new WorkerPersistenceCoordinator(
            catalog,
            workers,
            index,
            new WorkConcurrencyCoordinator(),
            WorkSystemId.New(),
            "persistence-tests",
            store,
            new WorkSystemIdempotencyDiagnosticsTracker(),
            isAcceptingWork: () => true,
            getSystemExecutionToken: () => CancellationToken.None,
            acceptWorkerIntoMemory: worker =>
            {
                accepted.Add(worker);
                workers[worker.Id] = worker;
                index.Register(worker);
            },
            getTrackedWorker: workerId => workers.TryGetValue(workerId, out var worker) ? worker : null,
            persistedWorkerMaterialized: (_, _) => Task.CompletedTask,
            interruptWorker: (_, _) => { },
            forgetAfterLeaseLoss: worker => { workers.TryRemove(worker.Id, out _); index.Forget(worker); },
            logger: logger,
            durabilityOptions: WorkQueueDurabilityRuntimeOptions.Default);
    }

    private static WorkDefinition CreateDefinition(
        string name,
        WorkCoordinationConfiguration coordination)
        => WorkDefinition.Create(
            name,
            configuration: WorkConfiguration.Default with
            {
                Coordination = coordination,
            });

    private static RegisteredWork CreateRegisteredWork(WorkDefinition definition)
        => new(definition, _ => new NoopExecutor(), []);

    private static WorkCoordinationConfiguration PersistentIdempotencyCoordination()
        => WorkCoordinationConfiguration.Default with
        {
            IsEnabled = true,
            Storage = WorkCoordinationStorage.Persistent,
            Idempotency = WorkIdempotencyConfiguration.Default with
            {
                IsEnabled = true,
            },
        };

    private static WorkCoordinationConfiguration DurableIdempotentCoordination()
        => PersistentIdempotencyCoordination() with
        {
            Durability = WorkQueueDurabilityConfiguration.Default with
            {
                IsEnabled = true,
            },
        };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DiscardLateRecoveryWhenAnotherClaimAlreadyReplacedTheInterruptedWorker(bool failed)
    {
        var definition = CreateDefinition("late-claim", DurableIdempotentCoordination());
        var store = new DelayedRecoveryStore();
        var coordinator = CreateCoordinator(CreateRegisteredWork(definition), store, out var accepted);
        var id = WorkerId.New();
        var request = WorkRequestContext.Create(WorkInvocationChannel.InProcess);
        var now = DateTimeOffset.UtcNow;
        var entry = new WorkQueueDurabilityEntry(new(id, "host", "original"), definition.Name,
            WorkInput.Empty, WorkerOptions.Default, definition.Configuration, request, now);
        store.Ready = entry;
        await coordinator.InitializeAndDrain([definition], CancellationToken.None);
        var original = Assert.Single(accepted);
        Assert.True(original.RequestInterrupt(WorkInterruptionReason.LeaseLost));
        Assert.True(original.SignalCurrentCompletion());

        var delayed = new WorkQueueDurabilityLease(id, "host", "delayed");
        if (failed)
            store.Failed = new(delayed, definition.Name, WorkInput.Empty, WorkerOptions.Default,
                definition.Configuration, request, now, now, [WorkMessage.Error("old", "Old failure.")]);
        else
            store.Ready = entry with { Lease = delayed };
        var late = coordinator.InitializeAndDrain([definition], CancellationToken.None);
        try
        {
            await store.Read.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Single(accepted);
            store.Ready = entry with { Lease = new(id, "host", "winner") };
            await coordinator.InitializeAndDrain([definition], CancellationToken.None);
        }
        finally
        {
            store.Deliver.TrySetResult();
        }
        await late;

        Assert.Equal(2, accepted.Count);
        var winner = accepted.Last();
        Assert.Equal("winner", winner.LifecycleLease!.LeaseId);
        Assert.Equal(WorkerState.Queued, winner.State);
        Assert.Empty(winner.Messages);
        Assert.True(coordinator.HasLease(id));
    }

    [Fact]
    public async Task DelayedCancellationObservationCannotControlTheReplacementLease()
    {
        var definition = CreateDefinition("handoff", DurableIdempotentCoordination());
        var store = new DelayedRecoveryStore();
        var coordinator = CreateCoordinator(CreateRegisteredWork(definition), store, out var accepted);
        coordinator.InspectClaim = (_, _, _, _, _, _) => ValueTask.FromResult(WorkflowClaimStatus.Compatible);
        var id = WorkerId.New();
        var entry = new WorkQueueDurabilityEntry(new(id, "host", "original"), definition.Name,
            WorkInput.Empty, WorkerOptions.Default, definition.Configuration,
            WorkRequestContext.Create(WorkInvocationChannel.InProcess), DateTimeOffset.UtcNow)
        {
            WorkflowProvenance = new(WorkflowRunId.New(), "workflow", "step"),
        };
        store.Ready = entry;
        await coordinator.InitializeAndDrain([definition], default);
        var original = Assert.Single(accepted);
        var cancellations = new List<WorkerRecord>();
        Task Observe() => coordinator.CheckWorkflowCancellations(async (_, _, _, _, _, _) =>
        {
            store.Read.TrySetResult();
            await store.Deliver.Task;
            return WorkflowClaimStatus.ParentCanceled;
        }, (worker, _) =>
        {
            cancellations.Add(worker);
            return Task.CompletedTask;
        }, default);
        var first = Observe();
        try
        {
            await store.Read.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(original.RequestInterrupt(WorkInterruptionReason.LeaseLost));
            Assert.True(original.SignalCurrentCompletion());
            store.Ready = entry with { Lease = new(id, "host", "replacement") };
            await coordinator.InitializeAndDrain([definition], default);
        }
        finally { store.Deliver.TrySetResult(); }
        await first;
        Assert.Empty(cancellations);
        await Observe();
        Assert.Equal("replacement", Assert.Single(cancellations).LifecycleLease!.LeaseId);
    }

    private class DelayedRecoveryStore : RecordingPersistenceStore, IWorkLifecycleStore
    {
        public TaskCompletionSource Read { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Deliver { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<WorkRecovery?> Load(WorkQueueDurabilityLease lease, CancellationToken token)
        {
            if (lease.LeaseId == "delayed")
            {
                this.Read.TrySetResult();
                await this.Deliver.Task.WaitAsync(token);
            }
            return null;
        }

        public List<WorkRecovery> Writes { get; } = [];
        public WorkApprovalRecord? Audit { get; private set; }
        public bool FailSave { get; set; }

        public Task Save(WorkQueueDurabilityLease lease, WorkRecovery next, WorkApprovalRecord? audit, CancellationToken token)
        {
            if (this.FailSave) throw new WorkQueueDurabilityLeaseLostException(lease);
            this.Audit = audit;
            this.Writes.Add(next);
            return Task.CompletedTask;
        }
        public Task<IReadOnlyList<WorkApprovalRecord>> ApprovalHistory(string? name, WorkerId id, CancellationToken token)
            => throw new NotSupportedException();
        public Task<int> DeleteExpiredApprovals(string? name, CancellationToken token)
            => throw new NotSupportedException();
        public Task<bool> TryReserveExecution(WorkQueueDurabilityLease lease, CancellationToken token)
            => throw new NotSupportedException();
    }

    private class RecordingPersistenceStore : IWorkPersistenceStore
    {
        public List<WorkQueueDurabilityEnqueueRequest> EnqueueRequests { get; } = [];

        public List<WorkIdempotencyPersistenceRequest> IdempotencyReservations { get; } = [];

        public bool RejectEnqueuesAsDuplicate { get; set; }

        public bool RejectIdempotencyReservationsAsDuplicate { get; set; }

        public Task Initialize(
            WorkQueueDurabilityInitializationContext context,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task Enqueue(
            WorkQueueDurabilityEnqueueRequest request,
            CancellationToken cancellationToken = default)
        {
            this.EnqueueRequests.Add(request);
            if (this.RejectEnqueuesAsDuplicate)
            {
                throw new WorkQueueDurabilityDuplicateException("Duplicate durable enqueue.");
            }

            return Task.CompletedTask;
        }

        public Task ReserveIdempotency(
            WorkIdempotencyPersistenceRequest request,
            CancellationToken cancellationToken = default)
        {
            this.IdempotencyReservations.Add(request);
            if (this.RejectIdempotencyReservationsAsDuplicate)
            {
                throw new WorkQueueDurabilityDuplicateException("Duplicate idempotency reservation.");
            }

            return Task.CompletedTask;
        }

        public WorkQueueDurabilityEntry? Ready { get; set; }
        public WorkQueueDurabilityEntry? NextReady { get; set; }
        public WorkQueueDurabilityFailedEntry? Failed { get; set; }
        public bool SupportsFailedWorkerRecovery => this.Failed is not null;

        public async IAsyncEnumerable<WorkQueueDurabilityFailedEntry> ClaimFailed(
            WorkQueueDurabilityClaimRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            if (this.Failed is { } entry)
            {
                this.Failed = null;
                yield return entry;
            }
        }

        public async IAsyncEnumerable<WorkQueueDurabilityEntry> ClaimReady(
            WorkQueueDurabilityClaimRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            if (this.Ready is { } entry)
            {
                this.Ready = null;
                yield return entry;
            }
            if (this.NextReady is { } next)
            {
                this.NextReady = null;
                yield return next;
            }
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

        public int TransactionalDeletes { get; private set; }

        public Task DeleteFinal(
            IReadOnlyList<WorkQueueDurabilityCleanupRequest> workers,
            IWorkQueueDurabilityTransaction transaction,
            CancellationToken cancellationToken = default)
        {
            this.TransactionalDeletes++;
            return Task.CompletedTask;
        }
    }

    private sealed class NoopExecutor : IWorkExecutor
    {
        public Task<WorkExecutionResult> Execute(
            IWorkExecutionContext context,
            WorkInput? input,
            CancellationToken cancellationToken)
            => Task.FromResult(WorkExecutionResult.Success());
    }

    private sealed class TestQueueDurabilityTransaction : IWorkQueueDurabilityTransaction;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HonorParentCancellationWithoutOptionalLifecycleStorage(bool atClaim)
    {
        var definition = CreateDefinition("send", DurableIdempotentCoordination());
        var store = new RecordingPersistenceStore();
        var coordinator = CreateCoordinator(CreateRegisteredWork(definition), store, out var accepted);
        var lease = new WorkQueueDurabilityLease(WorkerId.New(), "owner", "lease");
        store.Ready = new(lease, definition.Name, WorkInput.Empty, WorkerOptions.Default, definition.Configuration,
            WorkRequestContext.Create(WorkInvocationChannel.InProcess), DateTimeOffset.UtcNow)
        {
            WorkflowProvenance = new(WorkflowRunId.New(), "workflow", "dispatch"),
        };
        var status = atClaim ? WorkflowClaimStatus.ParentCanceled : WorkflowClaimStatus.Compatible;
        coordinator.InspectClaim = (_, _, _, _, _, _) => ValueTask.FromResult(status);
        await coordinator.InitializeAndDrain([definition], default);
        var worker = Assert.Single(accepted);
        if (atClaim)
        {
            Assert.Equal(WorkerState.Canceled, worker.State);
            return;
        }
        Assert.Equal(WorkerState.Queued, worker.State);
        Assert.NotNull(worker.CheckWorkflowExecution);
        await worker.CheckWorkflowExecution(default);
        status = WorkflowClaimStatus.ParentCanceled;
        var conflict = await Assert.ThrowsAsync<WorkflowPersistenceConflictException>(() => worker.CheckWorkflowExecution(default));
        Assert.Equal(worker.Id, conflict.CanceledChild);
        var canceled = new List<WorkerId>();
        await coordinator.CheckWorkflowCancellations(coordinator.InspectClaim, (child, _) =>
        {
            canceled.Add(child.Id);
            return Task.CompletedTask;
        }, default);
        Assert.Equal(worker.Id, Assert.Single(canceled));
    }

    [Theory]
    [InlineData("reclaimed")]
    [InlineData("first")]
    [InlineData("unknown")]
    [InlineData("checkpoint")]
    [InlineData("approval")]
    [InlineData("version")]
    [InlineData("external")]
    [InlineData("registration-changed")]
    [InlineData("unregistered")]
    [InlineData("retained")]
    [InlineData("completed")]
    [InlineData("already-canceled")]
    [InlineData("withdraw")]
    [InlineData("lease-lost")]
    public async Task CancelEveryCompatibleUnfinishedClaimWhenItsParentCanceled(string scenario)
    {
        var coordination = DurableIdempotentCoordination();
        var definition = CreateDefinition("publish", coordination with
        {
            Durability = coordination.Durability with { CompleteDurably = scenario != "registration-changed" },
        });
        var store = new ReservationStore();
        var coordinator = CreateCoordinator(CreateRegisteredWork(definition), store, out var accepted);
        coordinator.InspectClaim = (_, _, _, _, _, _) => ValueTask.FromResult(WorkflowClaimStatus.ParentCanceled);
        store.FailSave = scenario == "lease-lost";
        var lease = new WorkQueueDurabilityLease(WorkerId.New(), "owner", "lease");
        var request = WorkRequestContext.Create(WorkInvocationChannel.InProcess);
        var child = new WorkflowProvenance(WorkflowRunId.New(), "publication", "publish");
        var now = DateTimeOffset.UtcNow;
        var configuration = definition.Configuration with
        {
            Lifecycle = scenario switch
            {
                "approval" => new WorkLifecycleConfiguration(RequireApproval: true),
                "version" => new WorkLifecycleConfiguration(Version: 2),
                _ => definition.Configuration.Lifecycle,
            },
            Coordination = coordination with
            {
                Durability = coordination.Durability with { CompleteDurably = scenario != "external" },
            },
        };
        if (scenario == "retained")
            store.Failed = new(lease, definition.Name, WorkInput.Empty, WorkerOptions.Default,
                configuration, request, now, now, [WorkMessage.Error("failed", "Retain this failure.")])
                { WorkflowProvenance = child };
        else
            store.Ready = new(lease, scenario == "unregistered" ? "other" : definition.Name,
                WorkInput.Empty, WorkerOptions.Default, configuration, request, now)
            {
                WorkflowProvenance = child,
                IsFirstClaim = scenario == "first",
                Recovery = scenario switch
                {
                    "unknown" => null,
                    "withdraw" or "lease-lost" => new WorkRecovery(Generation: 1, State: WorkerState.Suspended,
                        Suspension: new WorkSuspension(Guid.NewGuid(), "Review effect", true, now, null)),
                    "completed" => new WorkRecovery(Generation: 1, State: WorkerState.Completed),
                    "already-canceled" => new WorkRecovery(Generation: 1, State: WorkerState.Canceled),
                    "checkpoint" => new WorkRecovery(Generation: 1, Checkpoint: "original"),
                    _ => new WorkRecovery(),
                },
            };

        await coordinator.InitializeAndDrain([definition], default);
        if (scenario is "approval" or "version" or "unregistered" or "lease-lost")
        {
            Assert.Empty(accepted);
            Assert.Empty(store.Writes);
            Assert.False(coordinator.HasLease(lease.WorkerId));
            return;
        }
        Assert.Equal(scenario == "withdraw" ? "Withdrawn" : null, store.Audit?.Decision);
        var settled = Assert.Single(accepted);
        Assert.Equal(scenario == "completed" ? WorkerState.Completed : WorkerState.Canceled, settled.State);
        Assert.True(coordinator.HasLease(lease.WorkerId));
        if (scenario is "completed" or "already-canceled") Assert.Empty(store.Writes);
        else
        {
            var saved = Assert.Single(store.Writes);
            Assert.Equal(WorkerState.Canceled, saved.State);
            Assert.Equal(scenario == "checkpoint" ? "original" : null, saved.Checkpoint);
        }
    }
}
