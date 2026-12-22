using Workable;

namespace Workable.Tests;

[Trait("Category", "Workflows")]
public sealed class WorkflowRunStateShould
{
    [Theory]
    [InlineData(WorkflowRunStatus.Completed)]
    [InlineData(WorkflowRunStatus.Failed)]
    [InlineData(WorkflowRunStatus.Canceled)]
    public void StageFinalCompletionUntilItIsCommitted(WorkflowRunStatus finalStatus)
    {
        var workflow = CreateWorkflow(WorkflowDefinition.Create("workflow.staged-completion"));
        var run = WorkflowRunState.Create(
            workflow,
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        IReadOnlyList<WorkMessage> messages = finalStatus == WorkflowRunStatus.Failed
            ? new[] { WorkMessage.Error("workflow.failed", "Expected failure.") }
            : [];

        var completion = run.CreateFinalCompletion(
            finalStatus,
            messages,
            cancelOutstandingChildren: finalStatus == WorkflowRunStatus.Canceled);
        var visibleBeforeCommit = run.ToSnapshot();
        var ordinaryPersistence = run.ToPersistenceRecord("workflow-tests");
        var stagedPersistence = run.ToPersistenceRecord("workflow-tests", completion);

        Assert.Equal(WorkflowRunStatus.Running, visibleBeforeCommit.Status);
        Assert.Null(visibleBeforeCommit.CompletedAt);
        Assert.Equal(WorkflowRunStatus.Running, ordinaryPersistence.Status);
        Assert.Null(ordinaryPersistence.CompletedAt);
        Assert.Equal(finalStatus, completion.Status);
        Assert.Equal(finalStatus, stagedPersistence.Status);
        Assert.NotNull(stagedPersistence.CompletedAt);
        Assert.Equal(messages, stagedPersistence.Messages);

        var committed = run.CommitFinalCompletion(completion);

        Assert.Equal(finalStatus, committed.Status);
        Assert.Equal(finalStatus, run.ToSnapshot().Status);
        Assert.Equal(finalStatus == WorkflowRunStatus.Canceled, committed.CancelOutstandingChildren);
        Assert.Equal(finalStatus, run.CommitFinalCompletion(completion).Status);
    }

    [Fact]
    public void PreserveFinalCancellationWhenLatePauseAndCompletionRequestsArrive()
    {
        var changes = 0;
        var run = WorkflowRunState.Create(
            CreateWorkflow(WorkflowDefinition.Create("workflow.late-control-after-cancel")),
            WorkRequestContext.Create(WorkInvocationChannel.InProcess),
            onChanged: () => changes++);
        var canceled = run.Cancel();
        var completedAt = canceled.Run!.CompletedAt;

        var latePause = run.Pause([WorkMessage.Error("late.pause", "Must not replace cancellation.")]);
        var repeatedCancel = run.Cancel();
        var lateCompletion = run.Complete();
        var lateFailure = run.CreateFinalCompletion(WorkflowRunStatus.Failed, [WorkMessage.Error("late.failure", "Too late.")]);

        Assert.All(new[] { latePause, repeatedCancel, lateCompletion, lateFailure }, completion =>
        {
            Assert.Equal(WorkflowRunStatus.Canceled, completion.Status);
            Assert.Equal(completedAt, completion.Run!.CompletedAt);
            Assert.Empty(completion.Messages);
        });
        Assert.Equal(WorkflowRunStatus.Canceled, run.GetStatus());
        Assert.Equal(1, changes);
    }

    [Fact]
    public void RejectNonFinalStagedCompletions()
    {
        var workflow = CreateWorkflow(WorkflowDefinition.Create("workflow.invalid-staged-completion"));
        var run = WorkflowRunState.Create(
            workflow,
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        var nonFinal = new WorkflowRunCompletion(WorkflowRunStatus.Blocked, run.ToSnapshot(), []);

        Assert.Throws<ArgumentOutOfRangeException>(() => run.CreateFinalCompletion(WorkflowRunStatus.Blocked));
        Assert.Throws<ArgumentException>(() => run.CommitFinalCompletion(nonFinal));
        Assert.Throws<ArgumentException>(() => run.ToPersistenceRecord("workflow-tests", nonFinal));
    }

    [Fact]
    public void IncludeDispatchEachCanceledChildBehaviorInDefinitionFingerprint()
    {
        var definition = WorkflowDefinition.Create("workflow.dispatch-each.fingerprint");
        var source = new WorkflowStepReference<object?>("load");
        var selector = new WorkflowOutputSelector("/items");
        var continueWorkflow = CreateWorkflow(
            definition,
            Dispatch("load", "sample.load"),
            new DispatchEachWorkflowStepDefinition(
                "fan-out",
                source,
                WorkDefinition.Create("sample.process"),
                selector,
                WorkflowCanceledChildBehavior.Continue));
        var blockWorkflow = CreateWorkflow(
            definition,
            Dispatch("load", "sample.load"),
            new DispatchEachWorkflowStepDefinition(
                "fan-out",
                source,
                WorkDefinition.Create("sample.process"),
                selector,
                WorkflowCanceledChildBehavior.Block));

        Assert.NotEqual(
            WorkflowDefinitionFingerprint.Create(continueWorkflow),
            WorkflowDefinitionFingerprint.Create(blockWorkflow));
    }

    [Fact]
    public void IncludeBusinessKeysAndNormalizeOptionalIdentifiersInDefinitionFingerprint()
    {
        var definition = WorkflowDefinition.Create("workflow.input-fingerprint");
        string Fingerprint(WorkInput input)
            => WorkflowDefinitionFingerprint.Create(CreateWorkflow(definition, Dispatch("dispatch", "sample.dispatch", input)));
        var input = WorkInput.FromJson("{}");
        var original = Fingerprint(input);
        var withSubject = input.WithSubject(new WorkSubjectId("order", "42"));
        var withConcurrency = input.WithConcurrencyKey(new WorkConcurrencyKey("account", "73"));

        Assert.NotEqual(original, Fingerprint(withSubject));
        Assert.NotEqual(original, Fingerprint(withConcurrency));
        Assert.NotEqual(Fingerprint(withSubject), Fingerprint(withConcurrency));
        Assert.Equal(original, Fingerprint(input with { Identifiers = new HashSet<WorkIdentifier>() }));
        Assert.Equal(
            Fingerprint(input with { Identifiers = new HashSet<WorkIdentifier> { new("tag", "b"), new("tag", "a") } }),
            Fingerprint(input with { Identifiers = new HashSet<WorkIdentifier> { new("tag", "a"), new("tag", "b") } }));
    }

    [Fact]
    public void TrackOutstandingWorkersAcrossJoinBoundaries()
    {
        var workflow = CreateWorkflow(
            WorkflowDefinition.Create("workflow.outstanding"),
            Dispatch("prepare", "sample.prepare"),
            new ParallelWorkflowStepDefinition("notify",
            [
                Dispatch("email", "sample.email"),
                Dispatch("invoice", "sample.invoice"),
            ]),
            new JoinWorkflowStepDefinition("join-1"),
            Dispatch("archive", "sample.archive"),
            new JoinWorkflowStepDefinition("join-2"));
        var run = WorkflowRunState.Create(workflow, WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        var first = WorkerId.New();
        var second = WorkerId.New();
        var third = WorkerId.New();
        var fourth = WorkerId.New();

        run.MarkStepCompleted("prepare", [first]);
        run.MarkStepCompleted("notify", [second, third]);
        Assert.Equal([first, second, third], run.GetOutstandingWorkerIds());

        run.MarkStepCompleted("join-1");
        Assert.Empty(run.GetOutstandingWorkerIds());

        run.MarkStepCompleted("archive", [fourth]);
        Assert.Equal([fourth], run.GetOutstandingWorkerIds());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PageOnlyUnresolvedChildrenInTheSelectedJoinScope(bool restore)
    {
        var workflow = CreateWorkflow(WorkflowDefinition.Create("scope"),
            Dispatch("outside", "work"),
            new ParallelWorkflowStepDefinition("group",
            [
                new BranchWorkflowStepDefinition("left",
                [
                    Dispatch("previous", "work"),
                    new JoinWorkflowStepDefinition("first"),
                    Dispatch("local", "work"),
                    new JoinWorkflowStepDefinition("second"),
                ]),
                new BranchWorkflowStepDefinition("right",
                [
                    Dispatch("sibling", "work"),
                    new JoinWorkflowStepDefinition("third"),
                ]),
            ]),
            new JoinWorkflowStepDefinition("outer"));
        var run = WorkflowRunState.Create(workflow, WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        var outside = WorkerId.New();
        var local = WorkerId.New();
        var sibling = WorkerId.New();
        run.MarkStepCompleted("outside", [outside]);
        run.MarkStepCompleted("previous", [WorkerId.New()]);
        run.MarkStepCompleted("first");
        run.MarkStepCompleted("local", [local]);
        run.MarkStepCompleted("sibling", [sibling]);
        if (restore)
        {
            run = WorkflowRunState.Rehydrate(workflow, run.ToPersistenceRecord("graphs"));
        }

        var readable = new HashSet<string> { "outside", "previous", "local", "sibling" };
        Assert.Equal([local], run.GetStepWorkerIdsPage("second", readable, 0, 10).WorkerIds);
        Assert.Equal([sibling], run.GetStepWorkerIdsPage("third", readable, 0, 10).WorkerIds);
        Assert.Empty(run.GetStepWorkerIdsPage("first", readable, 0, 10).WorkerIds);
        readable.Remove("previous");
        var page = run.GetStepWorkerIdsPage("outer", readable, 1, 1);
        Assert.Equal(3, page.TotalCount);
        Assert.Equal([local], page.WorkerIds);
    }

    [Fact]
    public void KeepCompositeChildReadabilityIndexSynchronizedWithStepWorkers()
    {
        var workflow = CreateWorkflow(
            WorkflowDefinition.Create("workflow.child-readability-index"),
            new ParallelWorkflowStepDefinition("notify",
            [
                Dispatch("email", "sample.email"),
                Dispatch("invoice", "sample.invoice"),
            ]));
        var run = WorkflowRunState.Create(
            workflow,
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        var originalEmail = WorkerId.New();
        var replacementEmail = WorkerId.New();
        var invoice = WorkerId.New();
        run.MarkStepCompleted("email", [originalEmail]);
        run.MarkStepCompleted("invoice", [invoice]);
        run.MarkStepCompleted("notify", [originalEmail, replacementEmail, invoice]);

        var originalPage = run.GetStepWorkerIdsPage(
            "notify",
            new HashSet<string>(["email"], StringComparer.Ordinal),
            skip: 0,
            take: 10);
        run.MarkStepCompleted("email", [replacementEmail]);
        var replacementPage = run.GetStepWorkerIdsPage(
            "notify",
            new HashSet<string>(["email"], StringComparer.Ordinal),
            skip: 0,
            take: 10);
        run.RemoveStepWorkerId("email", replacementEmail);
        run.RemoveStepWorkerId("email", replacementEmail);
        var removedPage = run.GetStepWorkerIdsPage(
            "notify",
            new HashSet<string>(["email"], StringComparer.Ordinal),
            skip: 0,
            take: 10);

        Assert.Equal([originalEmail], originalPage.WorkerIds);
        Assert.Equal(1, originalPage.TotalCount);
        Assert.Equal([replacementEmail], replacementPage.WorkerIds);
        Assert.Equal(1, replacementPage.TotalCount);
        Assert.Empty(removedPage.WorkerIds);
        Assert.Equal(0, removedPage.TotalCount);
        var missingStep = run.GetStepWorkerIdsPage("missing", new HashSet<string>(["email"]), 0, 10);
        Assert.Empty(missingStep.WorkerIds);
        Assert.Equal(0, missingStep.TotalCount);
    }

    [Fact]
    public void BoundOperatorSnapshotsBeforeCopyingHighFanOutState()
    {
        var workflow = CreateWorkflow(
            WorkflowDefinition.Create("workflow.operator-snapshot-bound"),
            Dispatch("first", "sample.first"),
            Dispatch("second", "sample.second"));
        var run = WorkflowRunState.Create(
            workflow,
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        var workerIds = Enumerable.Range(0, WorkflowRunViewAdapter.MaximumWorkerReadsPerView + 50)
            .Select(_ => WorkerId.New())
            .ToArray();
        run.MarkStepCompleted("first", workerIds);
        run.MarkStepCompleted("second", workerIds);
        foreach (var workerId in workerIds)
        {
            Assert.True(run.RecordChildReceipt(new WorkflowChildReceipt(
                workerId,
                "first",
                "sample.first",
                WorkerState.Completed,
                DateTimeOffset.UtcNow,
                [],
                WorkOutput.Empty)));
        }

        var bounded = run.ToOperatorSnapshot(WorkflowRunViewAdapter.MaximumWorkerReadsPerView);
        var empty = run.ToOperatorSnapshot(0);

        Assert.All(
            bounded.Steps,
            step => Assert.Equal(WorkflowRunViewAdapter.MaximumWorkerReadsPerView, step.WorkerIds.Count));
        Assert.Equal(WorkflowRunViewAdapter.MaximumWorkerReadsPerView, bounded.ChildReceipts.Count);
        Assert.Equal(workerIds.Length, run.ToSnapshot().ChildReceipts.Count);
        Assert.All(empty.Steps, step => Assert.Empty(step.WorkerIds));
        Assert.Empty(empty.ChildReceipts);
        Assert.Throws<ArgumentOutOfRangeException>(() => run.ToOperatorSnapshot(-1));
    }

    [Fact]
    public void MaintainStepWorkerMembershipAcrossStateChangesAndRehydration()
    {
        var workflow = CreateWorkflow(
            WorkflowDefinition.Create("workflow.worker-membership"),
            Dispatch("dispatch", "sample.dispatch"),
            new JoinWorkflowStepDefinition("join"));
        var run = WorkflowRunState.Create(
            workflow,
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        var alpha = WorkerId.New();
        var beta = WorkerId.New();

        run.MarkStepCompleted("dispatch", [alpha, beta]);

        Assert.True(run.StepContainsWorker("dispatch", alpha));
        Assert.True(run.StepContainsWorker("dispatch", beta));
        Assert.False(run.StepContainsWorker("dispatch", WorkerId.New()));

        run.RemoveStepWorkerId("dispatch", alpha);

        Assert.False(run.StepContainsWorker("dispatch", alpha));
        Assert.True(run.StepContainsWorker("dispatch", beta));

        var rehydrated = WorkflowRunState.Rehydrate(
            workflow,
            run.ToPersistenceRecord("workflow-tests"));

        Assert.False(rehydrated.StepContainsWorker("dispatch", alpha));
        Assert.True(rehydrated.StepContainsWorker("dispatch", beta));
    }

    [Fact]
    public void RehydrateUsesDefinitionOrderAndRestoresPersistedStepState()
    {
        var definition = WorkflowDefinition.Create("workflow.rehydrate");
        var workflow = CreateWorkflow(
            definition,
            Dispatch("prepare", "sample.prepare"),
            new JoinWorkflowStepDefinition("join"),
            Dispatch("archive", "sample.archive"));
        var runId = WorkflowRunId.New();
        var workerId = WorkerId.New();
        var input = WorkInput.FromValue(new RehydrateInput("rehydrate-42"));
        var record = new WorkflowRunPersistenceRecord(
            "workflow-tests",
            runId,
            definition.Version,
            definition.Name,
            input,
            WorkRequestContext.Create(WorkInvocationChannel.InProcess),
            WorkflowRunStatus.Running,
            [
                new WorkflowStepPersistenceRecord(
                    "archive",
                    WorkflowStepKind.DispatchWork,
                    WorkflowStepRunStatus.Pending,
                    [],
                    null,
                    null,
                    []),
                new WorkflowStepPersistenceRecord(
                    "prepare",
                    WorkflowStepKind.DispatchWork,
                    WorkflowStepRunStatus.Completed,
                    [workerId],
                    DateTimeOffset.UtcNow.AddMinutes(-2),
                    DateTimeOffset.UtcNow.AddMinutes(-1),
                    []),
                new WorkflowStepPersistenceRecord(
                    "join",
                    WorkflowStepKind.Join,
                    WorkflowStepRunStatus.Running,
                    [],
                    DateTimeOffset.UtcNow.AddMinutes(-1),
                    null,
                    [WorkMessage.Info("workflow.join.waiting", "Waiting.")]),
            ],
            DateTimeOffset.UtcNow.AddMinutes(-3),
            DateTimeOffset.UtcNow.AddMinutes(-2),
            null,
            [],
            []);

        var run = WorkflowRunState.Rehydrate(workflow, record);
        var snapshot = run.ToSnapshot();
        var persisted = run.ToPersistenceRecord("workflow-tests");

        Assert.Equal(runId, snapshot.Id);
        Assert.Equal(input.Json, snapshot.Input?.Json);
        Assert.Equal(["prepare", "join", "archive"], snapshot.Steps.Select(step => step.Name).ToArray());
        Assert.Equal(WorkflowStepRunStatus.Completed, snapshot.Steps[0].Status);
        Assert.Equal([workerId], snapshot.Steps[0].WorkerIds);
        Assert.Equal(WorkflowStepRunStatus.Running, snapshot.Steps[1].Status);
        Assert.Equal(WorkflowStepRunStatus.Pending, snapshot.Steps[2].Status);
        Assert.Equal(WorkflowDefinitionFingerprint.Create(workflow), persisted.DefinitionFingerprint);
        Assert.Equal(input.Json, persisted.Input?.Json);
    }

    [Fact]
    public void RehydrateCreatesDefaultStepStateWhenNoPersistenceRecordExistsForAStep()
    {
        var definition = WorkflowDefinition.Create("workflow.rehydrate.missing-step");
        var workflow = CreateWorkflow(
            definition,
            Dispatch("prepare", "sample.prepare"),
            new JoinWorkflowStepDefinition("join"));
        var record = new WorkflowRunPersistenceRecord(
            "workflow-tests",
            WorkflowRunId.New(),
            definition.Version,
            definition.Name,
            null,
            WorkRequestContext.Create(WorkInvocationChannel.InProcess),
            WorkflowRunStatus.Running,
            [
                new WorkflowStepPersistenceRecord(
                    "prepare",
                    WorkflowStepKind.DispatchWork,
                    WorkflowStepRunStatus.Completed,
                    [WorkerId.New()],
                    DateTimeOffset.UtcNow.AddMinutes(-1),
                    DateTimeOffset.UtcNow,
                    []),
            ],
            DateTimeOffset.UtcNow.AddMinutes(-2),
            DateTimeOffset.UtcNow.AddMinutes(-1),
            null,
            [],
            []);

        var run = WorkflowRunState.Rehydrate(workflow, record);
        var join = run.ToSnapshot().Steps.Single(step => step.Name == "join");

        Assert.Equal(WorkflowStepRunStatus.Pending, join.Status);
        Assert.Empty(join.WorkerIds);
    }

    [Fact]
    public void FailStepSetsStartedAtWhenTheStepHadNotStartedYet()
    {
        var workflow = CreateWorkflow(
            WorkflowDefinition.Create("workflow.fail-step"),
            Dispatch("dispatch", "sample.dispatch"));
        var run = WorkflowRunState.Create(workflow, WorkRequestContext.Create(WorkInvocationChannel.InProcess));

        run.FailStep("dispatch", [WorkMessage.Error("workflow.dispatch.failed", "Dispatch failed.")]);

        var step = run.ToSnapshot().Steps.Single();
        Assert.Equal(WorkflowStepRunStatus.Failed, step.Status);
        Assert.NotNull(step.StartedAt);
        Assert.NotNull(step.CompletedAt);
        Assert.Contains(step.Messages, message => message.Code == "workflow.dispatch.failed");
    }

    [Fact]
    public void PersistAndRehydratePendingControlAction()
    {
        var definition = WorkflowDefinition.Create(
            "workflow.pending-control",
            coordination: WorkflowCoordinationConfiguration.Durable);
        var workflow = CreateWorkflow(
            definition,
            Dispatch("dispatch", "sample.dispatch"));
        var run = WorkflowRunState.Create(workflow, WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        var controlContext = WorkRequestContext.Create(
            WorkInvocationChannel.HttpApi,
            new WorkActor("workflow-operator", "Workflow Operator"),
            description: "Pause for maintenance",
            isAuthenticated: true) with
        {
            Authorization = WorkAuthorizationSnapshot.CreateForSystem(
                systemName: null,
                new WorkActor("workflow-operator", "Workflow Operator"),
                ["operators"],
                []),
        };

        Assert.True(run.TryRecordAcceptedControlAction(WorkflowAction.Pause, controlContext, out _));
        var persisted = run.ToPersistenceRecord("workflow-tests");
        var rehydrated = WorkflowRunState.Rehydrate(workflow, persisted);

        Assert.Equal(WorkflowAction.Pause.ToString(), persisted.PendingControlAction);
        Assert.Equal(WorkflowAction.Pause, rehydrated.GetPendingControlAction());
        Assert.Equal("workflow-operator", persisted.PendingControlRequestContext?.Actor.Id);
        Assert.Equal("Pause for maintenance", rehydrated.GetPendingControlRequestContext()?.Description);
        Assert.Null(persisted.PendingControlRequestContext?.Authorization);
    }

    [Fact]
    public void PersistAndRehydrateChildReceipts()
    {
        var definition = WorkflowDefinition.Create(
            "workflow.child-receipts",
            coordination: WorkflowCoordinationConfiguration.Durable);
        var workflow = CreateWorkflow(
            definition,
            Dispatch("dispatch", "sample.dispatch"),
            new JoinWorkflowStepDefinition("join"));
        var run = WorkflowRunState.Create(workflow, WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        var workerId = WorkerId.New();

        run.MarkStepCompleted("dispatch", [workerId]);
        Assert.True(run.RecordChildReceipt(new WorkflowChildReceipt(
            workerId,
            "dispatch",
            "sample.dispatch",
            WorkerState.Completed,
            DateTimeOffset.UtcNow,
            [WorkMessage.Info("workflow.child.completed", "Child completed.")],
            WorkOutput.Empty)));

        var persisted = run.ToPersistenceRecord("workflow-tests");
        var rehydrated = WorkflowRunState.Rehydrate(workflow, persisted);

        var receipt = Assert.Single(rehydrated.GetChildReceipts());
        Assert.Equal(workerId, receipt.WorkerId);
        Assert.Equal("dispatch", receipt.StepName);
        Assert.Equal("sample.dispatch", receipt.DefinitionName);
        Assert.Equal(WorkCompletionStatus.Completed, receipt.CompletionStatus);
    }

    [Fact]
    public void DoNotReplaceAChildReceiptWithAnOlderFinalState()
    {
        var workflow = CreateWorkflow(
            WorkflowDefinition.Create("workflow.child-receipt-order"),
            Dispatch("dispatch", "sample.dispatch"));
        var run = WorkflowRunState.Create(
            workflow,
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        var workerId = WorkerId.New();
        var failedAt = DateTimeOffset.UtcNow;
        var canceledAt = failedAt.AddMilliseconds(1);
        run.MarkStepCompleted("dispatch", [workerId]);
        var canceled = new WorkflowChildReceipt(
            workerId,
            "dispatch",
            "sample.dispatch",
            WorkerState.Canceled,
            canceledAt,
            [],
            null);
        var failed = canceled with
        {
            State = WorkerState.Failed,
            CompletedAt = failedAt,
        };

        Assert.True(run.RecordChildReceipt(canceled));
        Assert.False(run.RecordChildReceipt(failed));

        Assert.Equal(canceled, Assert.Single(run.GetChildReceipts()));
    }

    [Fact]
    public void FromPersistenceRecordFiltersOrphanReceiptsAndParsesControlActionForms()
    {
        var workerId = WorkerId.New();
        var orphanId = WorkerId.New();
        var now = DateTimeOffset.UtcNow;
        WorkflowRunPersistenceRecord Record(string? pendingControlAction) => new(
            "workflow-tests",
            WorkflowRunId.New(),
            WorkflowDefinition.Create("workflow.persistence.direct").Version,
            "workflow.persistence.direct",
            null,
            WorkRequestContext.Create(WorkInvocationChannel.InProcess),
            WorkflowRunStatus.Running,
            [
                new WorkflowStepPersistenceRecord(
                    "dispatch",
                    WorkflowStepKind.DispatchWork,
                    WorkflowStepRunStatus.Completed,
                    [workerId],
                    now,
                    now,
                    []),
            ],
            now,
            now,
            null,
            [],
            [
                new WorkflowChildReceipt(workerId, "dispatch", "work", WorkerState.Completed, now, [], null),
                new WorkflowChildReceipt(orphanId, "missing", "work", WorkerState.Completed, now, [], null),
            ],
            "fingerprint",
            pendingControlAction,
            null);

        var stop = WorkflowRunState.FromPersistenceRecord(Record("Stop"));
        var cancel = WorkflowRunState.FromPersistenceRecord(Record("Cancel"));
        var invalid = WorkflowRunState.FromPersistenceRecord(Record("cancel"));

        Assert.Equal(WorkflowAction.Pause, stop.GetPendingControlAction());
        Assert.Equal(WorkflowAction.Cancel, cancel.GetPendingControlAction());
        Assert.Null(invalid.GetPendingControlAction());
        Assert.Equal(workerId, Assert.Single(stop.GetChildReceipts()).WorkerId);
        Assert.True(stop.TryGetStepWorkerIds("dispatch", out var ids));
        Assert.Equal([workerId], ids);
        Assert.False(stop.TryGetStepWorkerIds("missing", out ids));
        Assert.Empty(ids);
    }

    [Fact]
    public void FinalTransitionsAreIdempotentAndRejectFurtherControlActions()
    {
        var context = WorkRequestContext.Create(WorkInvocationChannel.InProcess);
        WorkflowRunState Run(string suffix) => WorkflowRunState.Create(
            CreateWorkflow(WorkflowDefinition.Create($"workflow.final.{suffix}")),
            context);

        var completed = Run("completed");
        Assert.Equal(WorkflowRunStatus.Completed, completed.Complete().Status);
        Assert.Equal(WorkflowRunStatus.Completed, completed.Complete().Status);
        Assert.False(completed.TryRecordAcceptedControlAction(WorkflowAction.Cancel, context, out _));
        completed.MarkRunning();

        var failed = Run("failed");
        Assert.Equal(WorkflowRunStatus.Failed, failed.Fail([WorkMessage.Error("failed", "failed")]).Status);
        Assert.Equal(WorkflowRunStatus.Failed, failed.Fail([]).Status);
        Assert.False(failed.TryRecordAcceptedControlAction(WorkflowAction.Cancel, context, out _));

        var canceled = Run("canceled");
        Assert.Equal(WorkflowRunStatus.Canceled, canceled.Cancel().Status);
        Assert.Equal(WorkflowRunStatus.Canceled, canceled.Cancel().Status);
        Assert.False(canceled.TryRecordAcceptedControlAction(WorkflowAction.Cancel, context, out _));

        var paused = Run("paused");
        Assert.Equal(WorkflowRunStatus.Paused, paused.Pause().Status);
        Assert.Equal(WorkflowRunStatus.Paused, paused.Pause().Status);
        Assert.Equal(WorkflowRunStatus.Completed, paused.Complete().Status);

        var blocked = Run("blocked");
        Assert.Equal(WorkflowRunStatus.Blocked, blocked.Block([WorkMessage.Error("blocked", "blocked")]).Status);
        Assert.Equal(WorkflowRunStatus.Completed, blocked.Complete().Status);
    }

    [Fact]
    public void ChildReceiptValidationRejectsUnknownMembershipDuplicatesAndOlderStates()
    {
        var run = WorkflowRunState.Create(
            CreateWorkflow(
                WorkflowDefinition.Create("workflow.receipt.validation"),
                Dispatch("dispatch", "sample.dispatch")),
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        var workerId = WorkerId.New();
        var now = DateTimeOffset.UtcNow;
        run.MarkStepCompleted("dispatch", [workerId]);
        var receipt = new WorkflowChildReceipt(
            workerId, "dispatch", "sample.dispatch", WorkerState.Completed, now, [], null);

        Assert.False(run.RecordChildReceipt(receipt with { StepName = "missing" }));
        Assert.False(run.RecordChildReceipt(receipt with { WorkerId = WorkerId.New() }));
        Assert.True(run.RecordChildReceipt(receipt));
        Assert.False(run.RecordChildReceipt(receipt));
        Assert.True(run.RecordChildReceipt(receipt with
        {
            State = WorkerState.Failed,
            CompletedAt = now.AddSeconds(1),
        }));
    }

    [Fact]
    public void CommitAndPersistenceSupplyCompletionTimeWhenAStagedRunSnapshotIsAbsent()
    {
        var run = WorkflowRunState.Create(
            CreateWorkflow(WorkflowDefinition.Create("workflow.completion.without-run")),
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        var final = new WorkflowRunCompletion(
            WorkflowRunStatus.Completed,
            Run: null,
            Messages: []);

        var persisted = run.ToPersistenceRecord("workflow-tests", final);
        var committed = run.CommitFinalCompletion(final);

        Assert.NotNull(persisted.CompletedAt);
        Assert.NotNull(committed.Run?.CompletedAt);
    }

    private static RegisteredWorkflow CreateWorkflow(
        WorkflowDefinition definition,
        params WorkflowStepDefinition[] steps)
        => new(
            definition,
            steps,
            WorkOperateAuthorizationConfiguration.None);

    private static DispatchWorkflowStepDefinition Dispatch(
        string stepName,
        string workDefinitionName,
        WorkInput? input = null)
        => new(stepName, WorkDefinition.Create(workDefinitionName), input);

    private sealed record RehydrateInput(string Value);
}
