using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using Workable;

namespace Workable.Tests;

[Trait("Category", "Workflows")]
public sealed class WorkflowPersistenceCoordinatorShould
{
    [Fact]
    public async Task SkipPersistenceWhenWorkflowOrSystemIdentityIsMissing()
    {
        var store = new RecordingWorkflowPersistenceStore();
        var named = new WorkflowPersistenceCoordinator(store, "workflow-persistence-tests");
        var unnamed = new WorkflowPersistenceCoordinator(store, workSystemName: " ");

        await named.Initialize([], CancellationToken.None);
        await unnamed.Initialize(
            [WorkflowDefinition.Create(
                "workflow.durable.unnamed",
                coordination: WorkflowCoordinationConfiguration.Durable)],
            CancellationToken.None);
        var unnamedRuns = new List<WorkflowRunPersistenceRecord>();
        await foreach (var run in unnamed.ListRuns(CancellationToken.None))
        {
            unnamedRuns.Add(run);
        }
        IWorkflowPersistenceTransaction? observedTransaction = null;
        var transactionActionInvoked = false;
        await unnamed.ExecuteTransaction(
            WorkflowRunId.New(),
            (transaction, options, _) =>
            {
                transactionActionInvoked = true;
                observedTransaction = transaction;
                Assert.Equal(WorkerOptions.Default, options);
                return Task.CompletedTask;
            },
            CancellationToken.None);

        Assert.Empty(store.WorkflowInitializations);
        Assert.Empty(store.WorkflowReadRequests);
        Assert.Empty(unnamedRuns);
        Assert.True(transactionActionInvoked);
        Assert.Null(observedTransaction);
    }

    [Fact]
    public async Task InitializeForwardsOnlyDurableWorkflowDefinitionsToTheStore()
    {
        var store = new RecordingWorkflowPersistenceStore();
        var coordinator = new WorkflowPersistenceCoordinator(
            store,
            "workflow-persistence-tests");
        var definitions = new[]
        {
            WorkflowDefinition.Create("workflow.one"),
            WorkflowDefinition.Create(
                "workflow.two",
                coordination: WorkflowCoordinationConfiguration.Durable),
        };

        await coordinator.Initialize(definitions, CancellationToken.None);

        var initialization = Assert.Single(store.WorkflowInitializations);
        Assert.Equal("workflow-persistence-tests", initialization.WorkSystemName);
        Assert.Single(initialization.Definitions);
        Assert.Equal("workflow.two", initialization.Definitions[0].Name);
    }

    [Fact]
    public async Task InitializeDoesNothingWhenNoDurableWorkflowDefinitionsExist()
    {
        var store = new RecordingWorkflowPersistenceStore();
        var coordinator = new WorkflowPersistenceCoordinator(
            store,
            "workflow-persistence-tests");

        await coordinator.Initialize(
            [
                WorkflowDefinition.Create("workflow.one"),
                WorkflowDefinition.Create("workflow.two"),
            ],
            CancellationToken.None);

        Assert.Empty(store.WorkflowInitializations);
    }

    [Fact]
    public async Task ListRunsForwardsTheSystemIdentity()
    {
        var store = new RecordingWorkflowPersistenceStore
        {
            IncompleteRuns =
            [
                CreateRun("workflow-persistence-tests", "workflow.one"),
            ],
        };
        var coordinator = new WorkflowPersistenceCoordinator(
            store,
            "workflow-persistence-tests");

        var runs = new List<WorkflowRunPersistenceRecord>();
        await foreach (var run in coordinator.ListRuns(CancellationToken.None))
        {
            runs.Add(run);
        }

        var request = Assert.Single(store.WorkflowReadRequests);
        Assert.Equal("workflow-persistence-tests", request.WorkSystemName);
        Assert.Single(runs);
        Assert.Equal("workflow.one", runs[0].DefinitionName);
    }

    [Fact]
    public async Task UpsertAndDeleteForwardToTheStore()
    {
        var store = new RecordingWorkflowPersistenceStore();
        var coordinator = new WorkflowPersistenceCoordinator(
            store,
            "workflow-persistence-tests");
        var run = CreateRun("workflow-persistence-tests", "workflow.one");

        await coordinator.UpsertRun(run, CancellationToken.None);
        await coordinator.DeleteRun(run.RunId, CancellationToken.None);

        Assert.Equal(run with { RunRevision = 0 }, Assert.Single(store.UpsertedRuns));
        Assert.Equal(new WorkflowPersistenceDeleteRequest(run.RunId) { RunRevision = 1 }, Assert.Single(store.DeletedRuns));
    }

    [Fact]
    public async Task SerializeRunWritesAndCreateSnapshotsAfterEnteringTheRunGate()
    {
        var firstWriteEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var activeWrites = 0;
        var maximumActiveWrites = 0;
        var store = new RecordingWorkflowPersistenceStore
        {
            UpsertHandler = async (_, _) =>
            {
                var active = Interlocked.Increment(ref activeWrites);
                var observedMaximum = Volatile.Read(ref maximumActiveWrites);
                while (active > observedMaximum &&
                    Interlocked.CompareExchange(ref maximumActiveWrites, active, observedMaximum) != observedMaximum)
                {
                    observedMaximum = Volatile.Read(ref maximumActiveWrites);
                }
                if (firstWriteEntered.TrySetResult())
                {
                    await releaseFirstWrite.Task;
                }

                Interlocked.Decrement(ref activeWrites);
            },
        };
        var coordinator = new WorkflowPersistenceCoordinator(store, "workflow-persistence-tests");
        var run = CreateRun("workflow-persistence-tests", "workflow.one");
        var status = WorkflowRunStatus.Running;

        var first = coordinator.UpsertRun(run.RunId, () => run with { Status = status }, CancellationToken.None);
        await firstWriteEntered.Task.WaitAsync(TimeSpan.FromSeconds(1));
        status = WorkflowRunStatus.Completed;
        var second = coordinator.UpsertRun(run.RunId, () => run with { Status = status }, CancellationToken.None);
        releaseFirstWrite.TrySetResult();
        await Task.WhenAll(first, second);

        Assert.Equal(1, maximumActiveWrites);
        Assert.Equal(
            [WorkflowRunStatus.Running, WorkflowRunStatus.Completed],
            store.UpsertedRuns.Select(record => record.Status));
    }

    [Fact]
    public async Task HoldTheRunGateUntilATransactionCommits()
    {
        var commitEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCommit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new RecordingWorkflowPersistenceStore
        {
            TransactionCommitHandler = async _ =>
            {
                commitEntered.TrySetResult();
                await releaseCommit.Task;
            },
        };
        var coordinator = new WorkflowPersistenceCoordinator(store, "workflow-persistence-tests");
        var run = CreateRun("workflow-persistence-tests", "workflow.one");

        var transactionalWrite = coordinator.ExecuteTransaction(
            run.RunId,
            (transaction, _, cancellationToken) => coordinator.UpsertRun(
                run.RunId,
                () => run with { Status = WorkflowRunStatus.Running },
                transaction,
                cancellationToken),
            CancellationToken.None);
        await commitEntered.Task.WaitAsync(TimeSpan.FromSeconds(1));
        var laterWrite = coordinator.UpsertRun(
            run.RunId,
            () => run with { Status = WorkflowRunStatus.Completed },
            CancellationToken.None);

        Assert.False(laterWrite.IsCompleted);
        releaseCommit.TrySetResult();
        await Task.WhenAll(transactionalWrite, laterWrite);

        Assert.Equal(
            [WorkflowRunStatus.Running, WorkflowRunStatus.Completed],
            store.CommittedRuns.Select(record => record.Status));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyAppendToTheParentValidatedInTheBorrowedTransaction(bool cancel)
    {
        var pending = PendingSiblingReceipt();
        var receipt = pending.ChildReceipts[0];
        var parent = pending with
        {
            ChildReceipts = [], ReceiptLeases = [],
            PendingControlAction = cancel ? nameof(WorkflowAction.Cancel) : null,
        };
        var store = new AppendingStore { IncompleteRuns = [parent] };
        var coordinator = new WorkflowPersistenceCoordinator(store, parent.WorkSystemName);
        await using var tx = await store.BeginWorkflowTransaction(new(parent.WorkSystemName!));
        var stage = coordinator.StageChildReceipt(new(parent.RunId, parent.DefinitionName, receipt.StepName),
            parent.DefinitionFingerprint, receipt, tx, default);
        if (cancel)
        {
            await Assert.ThrowsAsync<WorkflowPersistenceConflictException>(() => stage);
            Assert.Null(store.Staged);
        }
        else
        {
            await stage;
            var staged = Assert.IsType<WorkflowChildReceipt>(store.Staged);
            Assert.Same(receipt, staged);
            Assert.Same(parent, store.Parent);
            Assert.Same(tx, store.Transaction);
        }
        Assert.Same(tx, Assert.Single(store.WorkflowReadRequests).Transaction);
        Assert.Empty(store.TransactionalUpserts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShareOnlyReadsThatStartAfterEverySubmittedChildCommitted(bool cancel)
    {
        var parent = PendingSiblingReceipt() with { ReceiptLeases = [] };
        var ids = parent.Steps[0].WorkerIds;
        var receipts = ids.Select(id => parent.ChildReceipts[0] with { WorkerId = id }).ToArray();
        var rows = new[] { parent };
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new RecordingWorkflowPersistenceStore { IncompleteRuns = rows, ReadCompletion = release.Task };
        var coordinator = new WorkflowPersistenceCoordinator(store, parent.WorkSystemName);
        coordinator.RestoreRevision(parent with { RunRevision = 6, ChildReceipts = [] });
        var imported = new List<WorkerId>();
        var retired = new List<WorkflowRunId>();
        coordinator.SiblingCommitted += (_, receipt) => imported.Add(receipt.WorkerId);
        coordinator.Conflict += (id, _) => retired.Add(id);

        var first = coordinator.ObserveCommittedChild(parent.RunId, ids[0]);
        Assert.Single(store.WorkflowReadRequests);
        rows[0] = parent with
        {
            RunRevision = 9,
            ChildReceipts = receipts,
            PendingControlAction = cancel ? nameof(WorkflowAction.Cancel) : null,
        };
        var second = coordinator.ObserveCommittedChild(parent.RunId, ids[1]);
        var third = coordinator.ObserveCommittedChild(parent.RunId, ids[2]);
        release.SetResult();
        await Task.WhenAll(first, second, third).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(2, store.WorkflowReadRequests.Count);
        if (cancel)
        {
            Assert.Equal(ids[0], Assert.Single(imported));
            Assert.Equal(parent.RunId, Assert.Single(retired));
        }
        else
        {
            Assert.Equal(ids, imported);
            Assert.Empty(retired);
        }
    }

    [Fact]
    public async Task RetirePayloadAndFenceQueuedWritesAfterLosingOwnership()
    {
        var run = PendingSiblingReceipt();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new RecordingWorkflowPersistenceStore
        {
            UpsertHandler = async (_, _) =>
            {
                entered.TrySetResult();
                await release.Task;
                throw new WorkflowPersistenceConflictException(run.RunId);
            },
        };
        var coordinator = new WorkflowPersistenceCoordinator(store, run.WorkSystemName);
        coordinator.RestoreRevision(run);
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        var checkpoints = Assert.IsType<ConcurrentDictionary<WorkflowRunId, WorkflowRunPersistenceRecord?>>(
            typeof(WorkflowPersistenceCoordinator).GetField("checkpoints", flags)!.GetValue(coordinator));
        Assert.Same(run, checkpoints[run.RunId]);
        var first = coordinator.UpsertRun(run, default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var queued = coordinator.UpsertRun(run, default);
        release.TrySetResult();
        await Assert.ThrowsAsync<WorkflowPersistenceConflictException>(() => first);
        await Assert.ThrowsAsync<WorkflowPersistenceConflictException>(() => queued);
        // Inspect the retired entry directly. It must keep only the key as a fence.
        Assert.Null(checkpoints[run.RunId]);
        // A new insert at revision zero could resurrect a run deleted by the winner.
        await Assert.ThrowsAsync<WorkflowPersistenceConflictException>(() => coordinator.DeleteRun(run.RunId, default));
        Assert.Empty(store.DeletedRuns);
        Assert.Single(store.UpsertedRuns);
        coordinator.ClearRuns();
        coordinator.RestoreRevision(run);
        await coordinator.DeleteRun(run.RunId, default);
        Assert.Equal(run.RunRevision, Assert.Single(store.DeletedRuns).RunRevision);
    }

    [Theory]
    [InlineData("same")]
    [InlineData("requester")]
    [InlineData("cancel")]
    [InlineData("dispatch")]
    public async Task MergeReceiptsOnlyForTheSameAcceptedPause(string change)
    {
        var child = PendingSiblingReceipt();
        var prior = child with
        {
            Status = WorkflowRunStatus.Running, ChildReceipts = [], ReceiptLeases = [],
            PendingControlAction = "Pause",
            PendingControlRequestContext = WorkRequestContext.Create(WorkInvocationChannel.InProcess),
        };
        var current = prior with { RunRevision = 8, ChildReceipts = child.ChildReceipts };
        current = change switch
        {
            "requester" => current with { PendingControlRequestContext = null },
            "cancel" => current with { PendingControlAction = "Cancel" },
            "dispatch" => current with { Steps = [prior.Steps[0] with { WorkerIds = [child.ChildReceipts[0].WorkerId] }] },
            _ => current,
        };
        var store = new RecordingWorkflowPersistenceStore
        {
            IncompleteRuns = [current],
            UpsertHandler = (row, _) => row.RunRevision == 7
                ? throw new WorkflowPersistenceConflictException(row.RunId)
                : Task.CompletedTask,
        };
        var coordinator = new WorkflowPersistenceCoordinator(store, prior.WorkSystemName);
        coordinator.RestoreRevision(prior);
        var write = coordinator.UpsertRun(prior with
        {
            Status = WorkflowRunStatus.Paused, PendingControlAction = null, PendingControlRequestContext = null,
        }, default);
        if (change != "same")
        {
            await Assert.ThrowsAsync<WorkflowPersistenceConflictException>(() => write);
            Assert.Single(store.UpsertedRuns);
            return;
        }

        await write;
        Assert.Equal(2, store.UpsertedRuns.Count);
        var paused = store.UpsertedRuns.Last();
        Assert.Equal(8, paused.RunRevision);
        Assert.Equal(WorkflowRunStatus.Paused, paused.Status);
        Assert.Null(paused.PendingControlAction);
        Assert.Equal(child.ChildReceipts, paused.ChildReceipts);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("definition")]
    [InlineData("graph")]
    [InlineData("dispatch")]
    [InlineData("unversioned")]
    [InlineData("canceling")]
    [InlineData("canceled")]
    [InlineData("cancel-accepted")]
    public async Task ForbidRemoteCleanupWithoutAReceiptOrConfirmedCancellation(string change)
    {
        var child = PendingSiblingReceipt();
        var receipt = child.ChildReceipts[0];
        var parent = child with { DefinitionFingerprint = "graph", ChildReceipts = [], ReceiptLeases = [] };
        var current = change switch
        {
            "definition" => parent with { DefinitionName = "other" },
            "graph" => parent with { DefinitionFingerprint = "changed" },
            "dispatch" => parent with { Steps = [] },
            "unversioned" => parent with { RunRevision = null },
            "canceled" => parent with { Status = WorkflowRunStatus.Canceled },
            _ => parent with { PendingControlAction = "Cancel" },
        };
        var store = new RecordingWorkflowPersistenceStore { IncompleteRuns = change == "missing" ? [] : [current] };
        var coordinator = new WorkflowPersistenceCoordinator(store, parent.WorkSystemName);
        var provenance = new WorkflowProvenance(parent.RunId, parent.DefinitionName, receipt.StepName);
        var canceled = change is "canceled" or "cancel-accepted";
        var publish = coordinator.PublishClaimedChild(provenance, "graph",
            canceled ? receipt with { State = WorkerState.Canceled, Output = null } : receipt, child.ReceiptLeases[0]);
        if (canceled)
            await publish;
        else
        {
            var error = await Assert.ThrowsAsync<WorkQueueDurabilityLeaseLostException>(() => publish);
            Assert.Equal(child.ReceiptLeases, error.Leases);
        }
        Assert.Empty(store.UpsertedRuns);
    }

    private static WorkflowRunPersistenceRecord PendingSiblingReceipt()
    {
        var run = CreateRun("workflow-persistence-tests", "split");
        var workers = new[] { WorkerId.New(), WorkerId.New(), WorkerId.New() };
        return run with
        {
            RunRevision = 7,
            Status = WorkflowRunStatus.Blocked,
            Steps = [run.Steps[0] with { WorkerIds = workers, Status = WorkflowStepRunStatus.Completed }],
            ChildReceipts = [new WorkflowChildReceipt(workers[0], "dispatch", "item", WorkerState.Completed,
                DateTimeOffset.UtcNow, [], WorkOutput.FromValue("local"))],
            ReceiptLeases = [new WorkQueueDurabilityLease(workers[0], "host", "current")],
        };
    }

    [Theory]
    [InlineData("receipt")]
    [InlineData("control")]
    [InlineData("redispatch")]
    [InlineData("restarted")]
    [InlineData("unknown")]
    [InlineData("overlap")]
    [InlineData("no-progress")]
    public async Task PreserveStagedDispatchOnlyWhenAPeerAddedIndependentReceipts(string change)
    {
        var local = PendingSiblingReceipt() with { Status = WorkflowRunStatus.Running };
        var prior = local with { ChildReceipts = [], ReceiptLeases = [] };
        var step = prior.Steps[0];
        var peer = local.ChildReceipts[0] with { WorkerId = step.WorkerIds[1] };
        var current = prior with { RunRevision = 8, ChildReceipts = [peer] };
        current = change switch
        {
            "control" => current with { PendingControlAction = "Cancel" },
            "redispatch" => current with { Steps = [step with { WorkerIds = [WorkerId.New(), peer.WorkerId] }] },
            "restarted" => current with { Steps = [step with { StartedAt = step.StartedAt!.Value.AddSeconds(1) }] },
            "unknown" => current with { ChildReceipts = [peer with { WorkerId = WorkerId.New() }] },
            "overlap" => current with { ChildReceipts = local.ChildReceipts },
            "no-progress" => current with { ChildReceipts = [] },
            _ => current,
        };
        var store = new RecordingWorkflowPersistenceStore
        {
            IncompleteRuns = [current],
            TransactionalWrite = row =>
            {
                if (row.RunRevision == 7) throw new WorkflowPersistenceConflictException(row.RunId);
            },
        };
        var coordinator = new WorkflowPersistenceCoordinator(store, local.WorkSystemName);
        coordinator.RestoreRevision(prior);
        var imported = new List<WorkflowChildReceipt>();
        coordinator.SiblingCommitted += (_, receipt) => imported.Add(receipt);
        var next = step with { Name = "publish", Kind = WorkflowStepKind.DispatchEach, WorkerIds = [WorkerId.New()] };
        var write = coordinator.ExecuteTransaction(local.RunId, (tx, options, token) =>
        {
            store.RecordDispatch(options);
            return coordinator.UpsertRun(local with { Steps = [step, next] }, tx, token);
        }, CancellationToken.None);

        if (change != "receipt")
        {
            await Assert.ThrowsAsync<WorkflowPersistenceConflictException>(() => write);
            Assert.Single(store.TransactionalUpserts);
            Assert.Empty(store.CommittedRuns);
            Assert.Empty(imported);
            return;
        }

        await write;
        var transaction = Assert.Single(store.Transactions);
        Assert.Same(transaction, Assert.Single(store.WorkflowReadRequests).Transaction);
        Assert.Equal(transaction.Id, Assert.Single(store.Dispatches).TransactionId);
        Assert.Equal(2, store.TransactionalUpserts.Count);
        var committed = Assert.Single(store.CommittedRuns);
        Assert.Equal(8, committed.RunRevision);
        Assert.Equal(next, committed.Steps[1]);
        Assert.Equal(local.ReceiptLeases, committed.ReceiptLeases);
        Assert.Equal([local.ChildReceipts[0], peer], committed.ChildReceipts);
        Assert.Equal(peer, Assert.Single(imported));
        await coordinator.DeleteRun(local.RunId, CancellationToken.None);
        Assert.Equal(9, Assert.Single(store.DeletedRuns).RunRevision);
    }

    [Theory]
    [InlineData("acknowledged")]
    [InlineData("lease-lost")]
    [InlineData("canceling")]
    [InlineData("different-output")]
    public async Task VerifyRemoteReceiptAfterAmbiguousWrite(string outcome)
    {
        var local = PendingSiblingReceipt();
        var prior = local with { Status = WorkflowRunStatus.Running, ChildReceipts = [], ReceiptLeases = [] };
        var saved = prior with { RunRevision = 8, ChildReceipts = local.ChildReceipts };
        saved = outcome switch
        {
            "lease-lost" => prior,
            "canceling" => saved with { ChildReceipts = [], PendingControlAction = "Cancel" },
            "different-output" => saved with { ChildReceipts = [local.ChildReceipts[0] with { Output = null }] },
            _ => saved with { Status = WorkflowRunStatus.Completed },
        };
        var store = new RecordingWorkflowPersistenceStore
        {
            IncompleteRuns = [saved],
            UpsertHandler = (_, _) => throw new TimeoutException(),
        };
        var coordinator = new WorkflowPersistenceCoordinator(store, prior.WorkSystemName);
        var publish = coordinator.PublishRemoteReceipts(prior, local.ChildReceipts, local.ReceiptLeases);
        if (outcome == "lease-lost")
            await Assert.ThrowsAsync<TimeoutException>(() => publish);
        else
            Assert.Equal(outcome == "acknowledged", await publish);
        Assert.Equal(local.ReceiptLeases, Assert.Single(store.UpsertedRuns).ReceiptLeases);
        Assert.Single(store.WorkflowReadRequests);
    }

    [Theory]
    [InlineData("commit")]
    [InlineData("rollback")]
    [InlineData("other-definition")]
    [InlineData("other-fingerprint")]
    [InlineData("other-dispatch")]
    [InlineData("not-versioned")]
    [InlineData("already-completed")]
    [InlineData("canceled")]
    [InlineData("canceling")]
    [InlineData("canceled-other-dispatch")]
    [InlineData("accepted-cancel")]
    [InlineData("canceled-completed")]
    [InlineData("failed-parent")]
    [InlineData("missing-parent")]
    public async Task StageTransactionalReceiptOnlyForTheCurrentDispatch(string scenario)
    {
        var child = PendingSiblingReceipt();
        var receipt = child.ChildReceipts[0];
        var provenance = new WorkflowProvenance(child.RunId, child.DefinitionName, receipt.StepName);
        var prior = child with { ChildReceipts = [], ReceiptLeases = [] };
        var rows = new[] { scenario switch
        {
            "other-definition" => prior with { DefinitionName = "other" },
            "other-fingerprint" => prior with { DefinitionFingerprint = "other" },
            "other-dispatch" => prior with { Steps = [] },
            "not-versioned" => prior with { RunRevision = null },
            "already-completed" => prior with { ChildReceipts = [receipt] },
            "canceled" => prior with { Status = WorkflowRunStatus.Canceled },
            "canceling" => prior with { PendingControlAction = "Cancel" },
            "accepted-cancel" => prior with { Status = WorkflowRunStatus.Running, PendingControlAction = "Cancel" },
            "canceled-other-dispatch" => prior with { Status = WorkflowRunStatus.Canceled, Steps = [] },
            "canceled-completed" => prior with { Status = WorkflowRunStatus.Canceled, ChildReceipts = [receipt] },
            "failed-parent" => prior with { Status = WorkflowRunStatus.Failed },
            _ => prior,
        } };
        var store = new RecordingWorkflowPersistenceStore { IncompleteRuns = scenario == "missing-parent" ? [] : rows };
        var coordinator = new WorkflowPersistenceCoordinator(store, child.WorkSystemName);
        coordinator.RestoreRevision(prior);
        var imported = new List<WorkflowChildReceipt>();
        coordinator.SiblingCommitted += (_, value) => imported.Add(value);
        await using var tx = await store.BeginWorkflowTransaction(new(child.WorkSystemName!));
        var stage = coordinator.StageChildReceipt(provenance, child.DefinitionFingerprint, receipt, tx, CancellationToken.None);
        if (scenario is not ("commit" or "rollback"))
        {
            var conflict = await Assert.ThrowsAsync<WorkflowPersistenceConflictException>(() => stage);
            Assert.Equal(scenario is "canceled" or "accepted-cancel" ? receipt.WorkerId : (WorkerId?)null, conflict.CanceledChild);
            Assert.Empty(store.TransactionalUpserts);
            return;
        }

        await stage;
        Assert.Same(tx, Assert.Single(store.WorkflowReadRequests).Transaction);
        var staged = Assert.Single(store.TransactionalUpserts);
        Assert.Equal(Assert.Single(store.Transactions).Id, staged.TransactionId);
        Assert.Equal(7, staged.Run.RunRevision);
        Assert.Equal(receipt, Assert.Single(staged.Run.ChildReceipts));
        Assert.Empty(staged.Run.ReceiptLeases);
        Assert.Empty(imported);
        Assert.Empty(store.CommittedRuns);
        if (scenario == "commit")
        {
            await tx.Commit();
            rows[0] = Assert.Single(store.CommittedRuns) with { RunRevision = 8 };
            await coordinator.ObserveCommittedChild(child.RunId, receipt.WorkerId);
            Assert.Equal(receipt, Assert.Single(imported));
        }
        await coordinator.DeleteRun(child.RunId, CancellationToken.None);
        Assert.Equal(scenario == "commit" ? 8 : 7, Assert.Single(store.DeletedRuns).RunRevision);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("older")]
    [InlineData("replacement")]
    [InlineData("definition")]
    [InlineData("fingerprint")]
    [InlineData("advanced")]
    [InlineData("no-result")]
    [InlineData("wrong-child")]
    [InlineData("canceled")]
    [InlineData("lost-sibling")]
    public async Task LateTransactionalReturnCannotClaimAnotherOwnersGraph(string change)
    {
        var child = PendingSiblingReceipt();
        var receipt = child.ChildReceipts[0];
        var sibling = receipt with { WorkerId = child.Steps[0].WorkerIds[1] };
        var prior = child with { ChildReceipts = [sibling], ReceiptLeases = [] };
        var saved = prior with { RunRevision = 8, ChildReceipts = [sibling, receipt] };
        saved = change switch
        {
            "missing" => saved with { RunId = WorkflowRunId.New() },
            "older" => saved with { RunRevision = 6 },
            "replacement" => saved with { CreatedAt = saved.CreatedAt.AddSeconds(1) },
            "definition" => saved with { DefinitionName = "new" },
            "fingerprint" => saved with { DefinitionFingerprint = "new" },
            "advanced" => saved with { Status = WorkflowRunStatus.Completed },
            "no-result" => saved with { ChildReceipts = [sibling] },
            "wrong-child" => saved with { ChildReceipts = [sibling, receipt with { StepName = "unknown" }] },
            "canceled" => saved with { ChildReceipts = [sibling, receipt with { State = WorkerState.Canceled }] },
            _ => saved with { ChildReceipts = [receipt] },
        };
        var store = new RecordingWorkflowPersistenceStore { IncompleteRuns = [saved] };
        var coordinator = new WorkflowPersistenceCoordinator(store, child.WorkSystemName);
        coordinator.RestoreRevision(prior);
        var retired = new List<WorkflowRunId>();
        coordinator.Conflict += (id, _) => retired.Add(id);
        coordinator.SiblingCommitted += (_, _) => throw new InvalidOperationException("Unexpected import.");
        await coordinator.ObserveCommittedChild(child.RunId, receipt.WorkerId);

        Assert.Equal(child.RunId, Assert.Single(retired));
        Assert.Empty(store.UpsertedRuns);
        Assert.Empty(store.DeletedRuns);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("unversioned")]
    [InlineData("definition")]
    [InlineData("fingerprint")]
    [InlineData("dispatch")]
    [InlineData("state")]
    [InlineData("step")]
    [InlineData("work")]
    [InlineData("attempt")]
    [InlineData("output")]
    public async Task DoNotTreatIncompatibleReadbackAsCommitOrRollback(string scenario)
    {
        var run = PendingSiblingReceipt();
        var expected = run.ChildReceipts[0];
        var provenance = new WorkflowProvenance(run.RunId, run.DefinitionName, expected.StepName);
        var saved = scenario switch
        {
            "missing" => run with { RunId = WorkflowRunId.New() },
            "unversioned" => run with { RunRevision = null },
            "definition" => run with { DefinitionName = "other" },
            "fingerprint" => run with { DefinitionFingerprint = "other" },
            "dispatch" => run with { Steps = [] },
            "state" => run with { ChildReceipts = [expected with { State = WorkerState.Canceled }] },
            "step" => run with { ChildReceipts = [expected with { StepName = "other" }] },
            "work" => run with { ChildReceipts = [expected with { DefinitionName = "other" }] },
            "attempt" => run with { ChildReceipts = [expected with { CompletedAt = expected.CompletedAt.AddMinutes(1) }] },
            _ => run with { ChildReceipts = [expected with { Output = null }] },
        };
        var store = new RecordingWorkflowPersistenceStore { IncompleteRuns = [saved] };
        var coordinator = new WorkflowPersistenceCoordinator(store, run.WorkSystemName);
        await Assert.ThrowsAsync<WorkflowPersistenceConflictException>(() =>
            coordinator.ReadCommittedChild(provenance, run.DefinitionFingerprint, expected));
        Assert.Null(Assert.Single(store.WorkflowReadRequests).Transaction);
        Assert.Empty(store.UpsertedRuns);
    }

    [Fact]
    public async Task ReconcileTwoSuccessiveSiblingCommitsBeforePublishingTheLastOutput()
    {
        var local = PendingSiblingReceipt();
        var ids = local.Steps[0].WorkerIds;
        var saved = new[] { local with { RunId = WorkflowRunId.New() }, local with { ChildReceipts = [], ReceiptLeases = [] } };
        var store = new RecordingWorkflowPersistenceStore
        {
            IncompleteRuns = saved,
            UpsertHandler = (row, _) =>
            {
                var count = saved[1].ChildReceipts.Count;
                Assert.Equal(saved[1].RunRevision, row.RunRevision);
                Assert.Equal(local.ReceiptLeases, row.ReceiptLeases);
                if (count == 2) return Task.CompletedTask;

                var sibling = local.ChildReceipts[0] with
                {
                    WorkerId = ids[count + 1],
                    Output = WorkOutput.FromValue(count + 1),
                };
                saved[1] = saved[1] with
                {
                    RunRevision = saved[1].RunRevision + 1,
                    ChildReceipts = [.. saved[1].ChildReceipts, sibling],
                };
                throw new WorkflowPersistenceConflictException(local.RunId);
            },
        };
        var coordinator = new WorkflowPersistenceCoordinator(store, local.WorkSystemName);
        coordinator.RestoreRevision(local);
        var imported = new List<WorkflowChildReceipt>();
        coordinator.SiblingCommitted += (_, receipt) => imported.Add(receipt);
        await coordinator.UpsertRunCoalesced(local.RunId, () => local, CancellationToken.None);

        Assert.Equal(3, store.UpsertedRuns.Count);
        Assert.Equal(saved[1].ChildReceipts, imported);
        var committed = Assert.Single(store.CommittedRuns);
        Assert.Equal(9, committed.RunRevision);
        Assert.Equal([.. imported, local.ChildReceipts[0]], committed.ChildReceipts);
        Assert.All(store.WorkflowReadRequests, read => Assert.Equal(local.RunId, read.RunId));
        await coordinator.DeleteRun(local.RunId, CancellationToken.None);
        Assert.Equal(10, Assert.Single(store.DeletedRuns).RunRevision);
    }

    [Theory]
    [InlineData("deleted")]
    [InlineData("unchanged")]
    [InlineData("canceling")]
    [InlineData("paused")]
    [InlineData("definition")]
    [InlineData("replacement")]
    [InlineData("other-output")]
    [InlineData("other-state")]
    [InlineData("other-attempt")]
    [InlineData("other-step")]
    [InlineData("other-work")]
    [InlineData("different-system")]
    [InlineData("advanced-step")]
    [InlineData("no-sibling")]
    [InlineData("lost-history")]
    [InlineData("local-control")]
    [InlineData("peer-cancel")]
    [InlineData("both-running")]
    public async Task NeverRebaseAReceiptOverIncompatibleProgress(string change)
    {
        var local = PendingSiblingReceipt();
        var step = local.Steps[0];
        var receipt = local.ChildReceipts[0];
        var other = receipt with { WorkerId = step.WorkerIds[1] };
        var saved = local with { RunRevision = 8, ChildReceipts = [other], ReceiptLeases = [] };
        saved = change switch
        {
            "deleted" => saved with { RunId = WorkflowRunId.New() },
            "unchanged" => saved with { RunRevision = 7 },
            "local-control" => saved with { Status = WorkflowRunStatus.Running },
            "peer-cancel" or "both-running" => saved with { Status = WorkflowRunStatus.Running, PendingControlAction = "Cancel" },
            "canceling" => saved with { PendingControlAction = "Cancel" },
            "paused" => saved with { Status = WorkflowRunStatus.Paused },
            "definition" => saved with { DefinitionFingerprint = "changed" },
            "replacement" => saved with { Steps = [step with { WorkerIds = [WorkerId.New(), .. step.WorkerIds.Skip(1)] }] },
            "other-output" => saved with { ChildReceipts = [other, receipt with { Output = WorkOutput.FromValue("different") }] },
            "other-state" => saved with { ChildReceipts = [other, receipt with { State = WorkerState.Canceled }] },
            "other-attempt" => saved with { ChildReceipts = [other, receipt with { CompletedAt = receipt.CompletedAt.AddSeconds(1) }] },
            "other-step" => saved with { ChildReceipts = [other, receipt with { StepName = "replacement" }] },
            "other-work" => saved with { ChildReceipts = [other, receipt with { DefinitionName = "replacement" }] },
            "different-system" => saved with { WorkSystemName = "other" },
            "advanced-step" => saved with { Steps = [step with { Status = WorkflowStepRunStatus.Failed }] },
            "no-sibling" => saved with { ChildReceipts = [] },
            _ => saved,
        };
        if (change == "local-control") local = local with { PendingControlAction = "Pause" };
        if (change == "both-running") local = local with { Status = WorkflowRunStatus.Running };
        if (change == "lost-history")
        {
            local = local with { ChildReceipts = [receipt, other with { WorkerId = step.WorkerIds[2] }] };
        }

        var store = new RecordingWorkflowPersistenceStore
        {
            IncompleteRuns = [saved],
            UpsertHandler = (_, _) => throw new WorkflowPersistenceConflictException(local.RunId),
        };
        var coordinator = new WorkflowPersistenceCoordinator(store, local.WorkSystemName);
        coordinator.RestoreRevision(local);
        await Assert.ThrowsAsync<WorkflowPersistenceConflictException>(() =>
            coordinator.UpsertRunCoalesced(local.RunId, () => local, CancellationToken.None));
        Assert.Single(store.UpsertedRuns);
        Assert.Empty(store.CommittedRuns);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VerifyCommittedReceiptAfterLostAcknowledgmentWithoutRepeatingTheWrite(bool peerFinished)
    {
        var local = PendingSiblingReceipt();
        var saved = local with
        {
            RunRevision = 8,
            Status = peerFinished ? WorkflowRunStatus.Completed : local.Status,
            ReceiptLeases = [],
        };
        var store = new RecordingWorkflowPersistenceStore
        {
            IncompleteRuns = [saved],
            UpsertHandler = (_, _) => throw new WorkPersistenceStoreUnavailableException("lost acknowledgment", new TimeoutException()),
        };
        var coordinator = new WorkflowPersistenceCoordinator(store, local.WorkSystemName);
        coordinator.RestoreRevision(local);
        WorkflowRunId? retired = null;
        coordinator.Conflict += (id, _) => retired = id;
        WorkflowRunPersistenceRecord? acknowledged = null;
        coordinator.ReceiptsCommitted += row => acknowledged = row;
        await coordinator.UpsertRunCoalesced(local.RunId, () => local, CancellationToken.None);
        Assert.Single(store.UpsertedRuns);
        Assert.Equal(local.ReceiptLeases, acknowledged!.ReceiptLeases);
        Assert.Equal(peerFinished ? local.RunId : (WorkflowRunId?)null, retired);
        if (!peerFinished)
        {
            await coordinator.DeleteRun(local.RunId, CancellationToken.None);
            Assert.Equal(8, Assert.Single(store.DeletedRuns).RunRevision);
        }
    }

    [Fact]
    public async Task RollbackKeepsRecoveredRevisionForTheNextCheckpoint()
    {
        var store = new RecordingWorkflowPersistenceStore
        {
            TransactionCommitHandler = _ => throw new InvalidOperationException("rollback"),
        };
        var coordinator = new WorkflowPersistenceCoordinator(store, "workflow-persistence-tests");
        var run = CreateRun("workflow-persistence-tests", "workflow.one") with { RunRevision = 7 };
        coordinator.RestoreRevision(run);

        await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.ExecuteTransaction(
            run.RunId,
            (transaction, _, token) => coordinator.UpsertRun(run, transaction, token),
            CancellationToken.None));

        Assert.Empty(store.CommittedRuns);
        await coordinator.UpsertRunCoalesced(run.RunId, () => run, CancellationToken.None);
        await coordinator.DeleteRun(run.RunId, CancellationToken.None);
        Assert.Equal(7, Assert.Single(store.CommittedRuns).RunRevision);
        Assert.Equal(8, Assert.Single(store.DeletedRuns).RunRevision);
    }

    [Fact]
    public async Task CoalesceConcurrentReceiptCheckpointsForOneRun()
    {
        var store = new RecordingWorkflowPersistenceStore();
        var coordinator = new WorkflowPersistenceCoordinator(store, "workflow-persistence-tests");
        var run = CreateRun("workflow-persistence-tests", "workflow.one");
        var checkpoints = Enumerable.Range(0, 64)
            .Select(_ => coordinator.UpsertRunCoalesced(run.RunId, () => run, CancellationToken.None))
            .ToArray();

        await Task.WhenAll(checkpoints);

        Assert.InRange(store.UpsertedRuns.Count, 1, 2);
    }

    [Fact]
    public async Task PropagateCoalescedWriteFailuresAndAcceptALaterCheckpoint()
    {
        var attempts = 0;
        var store = new RecordingWorkflowPersistenceStore
        {
            UpsertHandler = (_, _) => Interlocked.Increment(ref attempts) == 1
                ? Task.FromException(new InvalidOperationException("checkpoint failed"))
                : Task.CompletedTask,
        };
        var coordinator = new WorkflowPersistenceCoordinator(store, "workflow-persistence-tests");
        var run = CreateRun("workflow-persistence-tests", "workflow.one");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            coordinator.UpsertRunCoalesced(run.RunId, () => run, CancellationToken.None));
        await coordinator.UpsertRunCoalesced(run.RunId, () => run, CancellationToken.None);

        Assert.Equal("checkpoint failed", exception.Message);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task PropagateCriticalCoalescedWriteFailuresAndAcceptALaterCheckpoint()
    {
        var attempts = 0;
        var store = new RecordingWorkflowPersistenceStore
        {
            UpsertHandler = (_, _) => Interlocked.Increment(ref attempts) == 1
                ? Task.FromException(new BadImageFormatException("Critical checkpoint failure."))
                : Task.CompletedTask,
        };
        var coordinator = new WorkflowPersistenceCoordinator(store, "workflow-persistence-tests");
        var run = CreateRun("workflow-persistence-tests", "workflow.one");

        var exception = await Assert.ThrowsAsync<BadImageFormatException>(async () =>
            await coordinator.UpsertRunCoalesced(run.RunId, () => run, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(1)));
        await coordinator.UpsertRunCoalesced(run.RunId, () => run, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(1));

        Assert.Equal("Critical checkpoint failure.", exception.Message);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task ContinueCoalescedPumpWhenCheckpointArrivesDuringAWrite()
    {
        var firstWriteEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        var store = new RecordingWorkflowPersistenceStore
        {
            UpsertHandler = async (_, _) =>
            {
                if (Interlocked.Increment(ref attempts) == 1)
                {
                    firstWriteEntered.TrySetResult();
                    await releaseFirstWrite.Task;
                }
            },
        };
        var coordinator = new WorkflowPersistenceCoordinator(store, "workflow-persistence-tests");
        var run = CreateRun("workflow-persistence-tests", "workflow.one");

        var first = coordinator.UpsertRunCoalesced(run.RunId, () => run, CancellationToken.None);
        await firstWriteEntered.Task.WaitAsync(TimeSpan.FromSeconds(1));
        var second = coordinator.UpsertRunCoalesced(run.RunId, () => run, CancellationToken.None);
        releaseFirstWrite.TrySetResult();
        await Task.WhenAll(first, second);

        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task DrainAcceptedCoalescedCheckpointBeforeDeletingRun()
    {
        var store = new RecordingWorkflowPersistenceStore();
        var coordinator = new WorkflowPersistenceCoordinator(store, "workflow-persistence-tests");
        var run = CreateRun("workflow-persistence-tests", "workflow.one");

        var checkpoint = coordinator.UpsertRunCoalesced(run.RunId, () => run, CancellationToken.None);
        var deletion = coordinator.DeleteRun(run.RunId, CancellationToken.None);
        await Task.WhenAll(checkpoint, deletion);

        Assert.Equal(["upsert", "delete"], store.RunOperations);
        Assert.Equal(run with { RunRevision = 0 }, Assert.Single(store.CommittedRuns));
        Assert.Equal(run.RunId, Assert.Single(store.DeletedRuns).RunId);
    }

    [Fact]
    public async Task CoalescedUpsertHonorsMissingStoreAndCanceledCaller()
    {
        var run = CreateRun("workflow-persistence-tests", "workflow.one");
        var unavailable = new WorkflowPersistenceCoordinator(null, "workflow-persistence-tests");
        await unavailable.UpsertRunCoalesced(run.RunId, () => run, CancellationToken.None);

        var available = new WorkflowPersistenceCoordinator(
            new RecordingWorkflowPersistenceStore(),
            "workflow-persistence-tests");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            available.UpsertRunCoalesced(run.RunId, () => run, cancellation.Token));
    }

    [Fact]
    public async Task BoundParallelismInTheDefaultDurableWorkerExistenceFallback()
    {
        var active = 0;
        var maximumActive = 0;
        var store = new RecordingWorkflowPersistenceStore
        {
            DurableWorkerExistsHandler = async (_, cancellationToken) =>
            {
                var current = Interlocked.Increment(ref active);
                var observedMaximum = Volatile.Read(ref maximumActive);
                while (current > observedMaximum &&
                    Interlocked.CompareExchange(ref maximumActive, current, observedMaximum) != observedMaximum)
                {
                    observedMaximum = Volatile.Read(ref maximumActive);
                }

                await Task.Delay(10, cancellationToken);
                Interlocked.Decrement(ref active);
                return true;
            },
        };
        var coordinator = new WorkflowPersistenceCoordinator(store, "workflow-persistence-tests");
        var workerIds = Enumerable.Range(0, 64).Select(_ => WorkerId.New()).ToArray();

        var existing = await coordinator.DurableWorkersExist(workerIds, CancellationToken.None);

        Assert.Equal(workerIds.OrderBy(id => id.Value), existing.OrderBy(id => id.Value));
        Assert.InRange(maximumActive, 2, 16);
    }

    [Fact]
    public async Task ListRunsWithoutStoreReturnsAnEmptySequence()
    {
        var coordinator = new WorkflowPersistenceCoordinator(
            store: null,
            "workflow-persistence-tests");
        var runs = new List<WorkflowRunPersistenceRecord>();

        await foreach (var run in coordinator.ListRuns(CancellationToken.None))
        {
            runs.Add(run);
        }

        Assert.Empty(runs);
    }

    [Fact]
    public async Task UpsertAndDeleteWithoutStoreAreNoOpsAndDurableWorkerChecksReturnFalse()
    {
        var coordinator = new WorkflowPersistenceCoordinator(
            store: null,
            "workflow-persistence-tests");
        var run = CreateRun("workflow-persistence-tests", "workflow.one");

        await coordinator.UpsertRun(run, CancellationToken.None);
        await coordinator.DeleteRun(run.RunId, CancellationToken.None);
        var exists = await coordinator.DurableWorkerExists(WorkerId.New(), CancellationToken.None);

        Assert.False(exists);
    }

    [Fact]
    public async Task ApplyInMemoryCompletionWithoutCreatingPersistenceSnapshotsWhenNoStoreExists()
    {
        var coordinator = new WorkflowPersistenceCoordinator(null, "workflow-persistence-tests");
        var run = CreateRun("workflow-persistence-tests", "workflow.without-store");
        var snapshotsCreated = 0;
        var appliedStatus = WorkflowRunStatus.Running;
        WorkflowRunPersistenceRecord CreateSnapshot()
        {
            snapshotsCreated++;
            return run;
        }

        await coordinator.Initialize(
            [WorkflowDefinition.Create("workflow.without-store", coordination: WorkflowCoordinationConfiguration.Durable)],
            CancellationToken.None);
        await coordinator.UpsertRun(run.RunId, CreateSnapshot, CancellationToken.None);
        await coordinator.UpsertRun(run.RunId, CreateSnapshot, transaction: null, CancellationToken.None);
        await coordinator.UpsertRunAndApply(
            run.RunId, CreateSnapshot, () => appliedStatus = WorkflowRunStatus.Canceled, CancellationToken.None);
        var retainedWorkers = await coordinator.DurableWorkersExist([WorkerId.New()], CancellationToken.None);

        Assert.False(coordinator.IsAvailable);
        Assert.Equal(0, snapshotsCreated);
        Assert.Equal(WorkflowRunStatus.Canceled, appliedStatus);
        Assert.Empty(retainedWorkers);
    }

    [Fact]
    public async Task ExecuteTransactionWithoutStoreUsesDefaultOptionsAndNullTransaction()
    {
        var coordinator = new WorkflowPersistenceCoordinator(
            store: null,
            "workflow-persistence-tests");
        IWorkflowPersistenceTransaction? observedTransaction = null;
        WorkerOptions? observedOptions = null;

        await coordinator.ExecuteTransaction(
            WorkflowRunId.New(),
            (transaction, options, _) =>
            {
                observedTransaction = transaction;
                observedOptions = options;
                return Task.CompletedTask;
            },
            CancellationToken.None);

        Assert.Null(observedTransaction);
        Assert.Equal(WorkerOptions.Default, observedOptions);
    }

    [Fact]
    public async Task UpsertRunWithNullTransactionFallsBackToTheNonTransactionalStoreMethod()
    {
        var store = new RecordingWorkflowPersistenceStore();
        var coordinator = new WorkflowPersistenceCoordinator(
            store,
            "workflow-persistence-tests");
        var run = CreateRun("workflow-persistence-tests", "workflow.one");

        await coordinator.UpsertRun(run, transaction: null, CancellationToken.None);

        Assert.Equal(run with { RunRevision = 0 }, Assert.Single(store.UpsertedRuns));
        Assert.Empty(store.TransactionalUpserts);
    }

    [Fact]
    public async Task DeleteRunWithNullTransactionFallsBackToTheNonTransactionalStoreMethod()
    {
        var store = new RecordingWorkflowPersistenceStore();
        var coordinator = new WorkflowPersistenceCoordinator(
            store,
            "workflow-persistence-tests");
        var run = CreateRun("workflow-persistence-tests", "workflow.one");

        await coordinator.DeleteRun(run.RunId, transaction: null, CancellationToken.None);

        Assert.Equal(run.RunId, Assert.Single(store.DeletedRuns).RunId);
        Assert.Empty(store.TransactionalDeletes);
    }

    [Fact]
    public async Task ExecuteTransactionUsesOneTransactionForRunUpsertAndWorkerEnqueue()
    {
        var store = new RecordingWorkflowPersistenceStore();
        var coordinator = new WorkflowPersistenceCoordinator(
            store,
            "workflow-persistence-tests");
        var run = CreateRun("workflow-persistence-tests", "workflow.one");
        WorkerOptions? dispatchOptions = null;

        await coordinator.ExecuteTransaction(
            run.RunId,
            async (transaction, options, transactionCancellationToken) =>
            {
                await coordinator.UpsertRun(run, transaction, transactionCancellationToken);
                dispatchOptions = options;
                store.RecordDispatch(options);
                await Task.CompletedTask;
            },
            CancellationToken.None);

        var transaction = Assert.Single(store.Transactions);
        Assert.True(transaction.Committed);
        Assert.Same(transaction, Assert.IsAssignableFrom<IWorkflowPersistenceTransaction>(dispatchOptions!.QueueDurabilityTransaction));
        Assert.Equal(transaction.Id, Assert.Single(store.TransactionalUpserts).TransactionId);
        Assert.Equal(transaction.Id, Assert.Single(store.Dispatches).TransactionId);
    }

    [Fact]
    public async Task ExecuteTransactionDoesNotCommitWhenActionThrows()
    {
        var store = new RecordingWorkflowPersistenceStore();
        var coordinator = new WorkflowPersistenceCoordinator(
            store,
            "workflow-persistence-tests");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            coordinator.ExecuteTransaction(
                WorkflowRunId.New(),
                (_, _, _) => throw new InvalidOperationException("transaction failed"),
                CancellationToken.None));

        var transaction = Assert.Single(store.Transactions);
        Assert.False(transaction.Committed);
    }

    [Fact]
    public async Task DeleteRunWithinTransactionUsesOneTransactionForCleanup()
    {
        var store = new RecordingWorkflowPersistenceStore();
        var coordinator = new WorkflowPersistenceCoordinator(
            store,
            "workflow-persistence-tests");
        var run = CreateRun("workflow-persistence-tests", "workflow.one");

        await coordinator.ExecuteTransaction(
            run.RunId,
            (transaction, _, transactionCancellationToken) =>
                coordinator.DeleteRun(run.RunId, transaction, transactionCancellationToken),
            CancellationToken.None);

        var transaction = Assert.Single(store.Transactions);
        Assert.True(transaction.Committed);
        Assert.Equal(transaction.Id, Assert.Single(store.TransactionalDeletes).TransactionId);
    }

    private static WorkflowRunPersistenceRecord CreateRun(
        string? systemName,
        string definitionName)
        => new(
            systemName,
            WorkflowRunId.New(),
            WorkflowDefinition.Create(definitionName).Version,
            definitionName,
            null,
            WorkRequestContext.Create(WorkInvocationChannel.InProcess),
            WorkflowRunStatus.Running,
            [new WorkflowStepPersistenceRecord(
                "dispatch",
                WorkflowStepKind.DispatchWork,
                WorkflowStepRunStatus.Running,
                [],
                DateTimeOffset.UtcNow,
                null,
                [])],
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            null,
            [],
            []);

    private sealed class AppendingStore : RecordingWorkflowPersistenceStore, IWorkflowReceiptAppender
    {
        public WorkflowRunPersistenceRecord? Parent { get; private set; }
        public WorkflowChildReceipt? Staged { get; private set; }
        public IWorkflowPersistenceTransaction? Transaction { get; private set; }

        public Task AppendReceipt(WorkflowRunPersistenceRecord parent, WorkflowChildReceipt receipt,
            IWorkflowPersistenceTransaction transaction, CancellationToken token)
        {
            (this.Parent, this.Staged, this.Transaction) = (parent, receipt, transaction);
            return Task.CompletedTask;
        }
    }

    private class RecordingWorkflowPersistenceStore : ITransactionalWorkflowReceiptStore
    {
        public Task StageWorkflowChildReceipt(WorkflowRunPersistenceRecord run,
            IWorkflowPersistenceTransaction transaction, CancellationToken cancellationToken)
            => this.UpsertWorkflowRun(run, transaction, cancellationToken);

        public List<WorkflowPersistenceInitializationContext> WorkflowInitializations { get; } = [];

        public List<WorkflowPersistenceReadRequest> WorkflowReadRequests { get; } = [];

        public List<WorkflowRunPersistenceRecord> UpsertedRuns { get; } = [];

        public List<WorkflowRunPersistenceRecord> CommittedRuns { get; } = [];

        public List<WorkflowPersistenceDeleteRequest> DeletedRuns { get; } = [];

        public List<(Guid TransactionId, WorkflowRunPersistenceRecord Run)> TransactionalUpserts { get; } = [];

        public List<(Guid TransactionId, WorkflowPersistenceDeleteRequest Request)> TransactionalDeletes { get; } = [];

        public List<(Guid TransactionId, WorkerOptions Options)> Dispatches { get; } = [];

        public List<RecordingWorkflowPersistenceTransaction> Transactions { get; } = [];

        public ConcurrentQueue<string> RunOperations { get; } = [];

        public IReadOnlyList<WorkflowRunPersistenceRecord> IncompleteRuns { get; init; } = [];
        public Task ReadCompletion { get; init; } = Task.CompletedTask;

        public Func<WorkflowRunPersistenceRecord, CancellationToken, Task>? UpsertHandler { get; init; }

        public Action<WorkflowRunPersistenceRecord>? TransactionalWrite { get; init; }

        public Func<CancellationToken, Task>? TransactionCommitHandler { get; init; }

        public Func<WorkerId, CancellationToken, Task<bool>>? DurableWorkerExistsHandler { get; init; }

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

        public Task<bool> DurableWorkerExists(
            WorkerId workerId,
            CancellationToken cancellationToken = default)
            => this.DurableWorkerExistsHandler?.Invoke(workerId, cancellationToken)
                ?? Task.FromResult(false);

        public Task DeleteFinal(
            IReadOnlyList<WorkQueueDurabilityCleanupRequest> workers,
            IWorkQueueDurabilityTransaction transaction,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task InitializeWorkflows(
            WorkflowPersistenceInitializationContext context,
            CancellationToken cancellationToken = default)
        {
            this.WorkflowInitializations.Add(context);
            return Task.CompletedTask;
        }

        public Task<IWorkflowPersistenceTransaction> BeginWorkflowTransaction(
            WorkflowPersistenceTransactionRequest request,
            CancellationToken cancellationToken = default)
        {
            var transaction = new RecordingWorkflowPersistenceTransaction(
                this.CommittedRuns,
                this.TransactionCommitHandler);
            this.Transactions.Add(transaction);
            return Task.FromResult<IWorkflowPersistenceTransaction>(transaction);
        }

        public async IAsyncEnumerable<WorkflowRunPersistenceRecord> ListWorkflowRuns(
            WorkflowPersistenceReadRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            this.WorkflowReadRequests.Add(request);
            foreach (var run in this.IncompleteRuns)
            {
                await this.ReadCompletion;
                cancellationToken.ThrowIfCancellationRequested();
                yield return run;
            }

            await Task.CompletedTask;
        }

        public async Task UpsertWorkflowRun(
            WorkflowRunPersistenceRecord run,
            CancellationToken cancellationToken = default)
        {
            this.RunOperations.Enqueue("upsert");
            this.UpsertedRuns.Add(run);
            if (this.UpsertHandler is not null)
            {
                await this.UpsertHandler(run, cancellationToken);
            }

            this.CommittedRuns.Add(run);
        }

        public Task UpsertWorkflowRun(
            WorkflowRunPersistenceRecord run,
            IWorkflowPersistenceTransaction transaction,
            CancellationToken cancellationToken = default)
        {
            var recordingTransaction = (RecordingWorkflowPersistenceTransaction)transaction;
            this.TransactionalUpserts.Add((recordingTransaction.Id, run));
            this.TransactionalWrite?.Invoke(run);
            recordingTransaction.Stage(run);
            return Task.CompletedTask;
        }

        public Task DeleteWorkflowRun(
            WorkflowPersistenceDeleteRequest request,
            CancellationToken cancellationToken = default)
        {
            this.RunOperations.Enqueue("delete");
            this.DeletedRuns.Add(request);
            return Task.CompletedTask;
        }

        public Task DeleteWorkflowRun(
            WorkflowPersistenceDeleteRequest request,
            IWorkflowPersistenceTransaction transaction,
            CancellationToken cancellationToken = default)
        {
            this.TransactionalDeletes.Add((((RecordingWorkflowPersistenceTransaction)transaction).Id, request));
            return Task.CompletedTask;
        }

        public void RecordDispatch(WorkerOptions options)
        {
            var transaction = Assert.IsType<RecordingWorkflowPersistenceTransaction>(options.QueueDurabilityTransaction);
            this.Dispatches.Add((transaction.Id, options));
        }

        public sealed class RecordingWorkflowPersistenceTransaction(
            List<WorkflowRunPersistenceRecord> committedRuns,
            Func<CancellationToken, Task>? commitHandler) : IWorkflowPersistenceTransaction
        {
            private readonly List<WorkflowRunPersistenceRecord> pendingRuns = [];

            public Guid Id { get; } = Guid.NewGuid();

            public bool Committed { get; private set; }

            public ValueTask DisposeAsync()
                => ValueTask.CompletedTask;

            public void Stage(WorkflowRunPersistenceRecord run)
                => this.pendingRuns.Add(run);

            public async Task Commit(CancellationToken cancellationToken = default)
            {
                if (commitHandler is not null)
                {
                    await commitHandler(cancellationToken);
                }

                committedRuns.AddRange(this.pendingRuns);
                this.Committed = true;
            }
        }
    }
}
