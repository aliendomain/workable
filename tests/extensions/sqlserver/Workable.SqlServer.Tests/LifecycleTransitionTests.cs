using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Workable.SqlServer;

namespace Workable.Tests;

public sealed partial class WorkableSqlServerPersistenceTests
{
    [Fact]
    public async Task DurableCompletionWaitIsLocalWhenAnotherOwnerClaimsTheTransaction()
    {
        var localCalls = 0;
        var remoteCalls = 0;
        const string work = "transaction-owner";
        await using var local = this.CreateSystem(work, (_, _, _) =>
        {
            Interlocked.Increment(ref localCalls);
            return Task.FromResult(WorkExecutionResult.Success());
        }, c => c.QueueDurably(fallbackPollingInterval: TimeSpan.FromMinutes(1)).ReturnAfterCompleted());
        await using var remote = this.CreateSystem(work, (_, _, _) =>
        {
            Interlocked.Increment(ref remoteCalls);
            return Task.FromResult(WorkExecutionResult.Success());
        }, c => c.QueueDurably().ReturnAfterCompleted());
        await local.Start();
        await using var connection = await this.OpenConnection();
        await using var transaction = await connection.BeginTransactionAsync();
        var handle = await local.Queue.Enqueue(work, DurableConcurrencyInput("remote"),
            WorkerOptions.Default.WithSqlServerQueueDurabilityTransaction(connection, transaction))
            .WaitAsync(TimeSpan.FromSeconds(5));
        var id = RequiredWorkerId(handle);
        await transaction.CommitAsync();
        await remote.Start();
        await WaitForWorkerState(remote, id, WorkerState.Completed);
        await WaitForEntryCount(connection, "remote", 0);
        using var caller = new CancellationTokenSource();
        var wait = handle.WaitForCompletion(caller.Token);
        Assert.False(wait.IsCompleted);
        Assert.Equal(1, local.Diagnostics.Durability.AcceptedWaiterCount);
        caller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(0, local.Diagnostics.Durability.AcceptedWaiterCount);
        Assert.Null(await local.Query.Worker(id));
        Assert.Equal(0, localCalls);
        Assert.Equal(1, remoteCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RestartSerializesWithFailureRetentionAndRestoresLatestFailure(bool restartBeforeRetention)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failAgain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var services = new ServiceCollection().AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName);
        var factory = services.Last(d => d.ServiceType == typeof(IWorkPersistenceStore)).ImplementationFactory!;
        services.AddSingleton<IWorkPersistenceStore>(sp =>
            new FaultingSqlLifecycleStore((IWorkPersistenceStore)factory(sp), WorkerState.Suspended, false));
        await using var provider = services.AddWorkableSystem(builder => builder.AddWork(WorkDefinition.Create("limited"),
            async (_, _, token) =>
            {
                var attempt = Interlocked.Increment(ref calls);
                if (attempt == 2)
                {
                    running.TrySetResult();
                    await failAgain.Task.WaitAsync(token);
                }
                return WorkExecutionResult.Failure([WorkMessage.Error($"failure.{attempt}", "Failed")]);
            }, c => c.QueueDurably().AutoCancelFailedWorkersAfter(TimeSpan.FromHours(1))
                .LimitConcurrency(1, blockingMode: WorkConcurrencyBlockingMode.WhileExecuting,
                    limitReachedBehavior: WorkConcurrencyLimitReachedBehavior.DeferStart))).BuildServiceProvider();
        var store = Assert.IsType<FaultingSqlLifecycleStore>(provider.GetRequiredService<IWorkPersistenceStore>());
        store.BeforeRetention = async () =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(10));
        };
        var system = provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();
        await using var connection = await this.OpenConnection();
        try
        {
            var handle = await system.Queue.Enqueue("limited", DurableConcurrencyInput("failure"));
            var failed = (await WaitForCompletion(handle)).Worker!;
            Assert.Equal(WorkerState.Failed, failed.State);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (!restartBeforeRetention)
            {
                release.TrySetResult();
                await WaitForFailedEntryRetained(connection, "failure");
                Assert.Equal(0, await ExecutingSlots(connection));
            }
            else
            {
                using var caller = new CancellationTokenSource();
                var attempt = system.Workers.Execute(failed.Version, WorkAction.Start, caller.Token);
                caller.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => attempt.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.Equal(1, calls);
            }
            var restart = system.Workers.Execute(failed.Version, WorkAction.Start);
            if (restartBeforeRetention)
            {
                Assert.False(restart.IsCompleted);
                Assert.Equal(WorkerState.Failed, (await system.Query.Worker(failed.Id))!.State);
            }
            release.TrySetResult();
            Assert.True((await restart.WaitAsync(TimeSpan.FromSeconds(5))).IsAccepted);
            await running.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, await ExecutingSlots(connection));
            Assert.Equal("Ready", await Scalar<string>(connection, "SELECT Disposition FROM workable.WorkQueueEntries;"));
            failAgain.TrySetResult();
            await WaitForWorkerState(system, failed.Id, WorkerState.Failed);
            await WaitForFailedEntryRetained(connection, "failure");
            Assert.Equal(0, await ExecutingSlots(connection));
            var latest = (await system.Query.Worker(failed.Id))!;
            Assert.True(latest.StateChangedAt > failed.StateChangedAt);
            await system.Stop();
            await ExpireLease(connection, "failure");
            await system.Start();
            await WaitForWorkerState(system, failed.Id, WorkerState.Failed);
            var restored = (await system.Query.Worker(failed.Id))!;
            Assert.Equal(latest.StateChangedAt, restored.StateChangedAt);
            Assert.Equal("failure.2", Assert.Single(restored.Messages).Code);
            Assert.Equal(2, calls);
            Assert.True((await system.Workers.Execute(restored.Version, WorkAction.Cancel)).IsAccepted);
            await WaitForEntryCount(connection, "failure", 0);
        }
        finally
        {
            release.TrySetResult();
            failAgain.TrySetResult();
            await system.Stop();
        }
    }

    [Fact]
    public async Task RejectedHistoryInsertRollsBackApprovalAndAllowsFreshReview()
    {
        var calls = 0;
        await using var system = this.CreateSystem("review", (_, _, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(WorkExecutionResult.Success());
        }, c => c.QueueDurably().RequireApproval().LimitConcurrency(1,
            blockingMode: WorkConcurrencyBlockingMode.WhileExecuting, limitReachedBehavior: WorkConcurrencyLimitReachedBehavior.DeferStart));
        await system.Start();
        var maker = await system.CreateSession(Reviewer("maker"));
        var reviewer = await system.CreateSession(Reviewer("checker"));
        var handle = await maker.Queue.Enqueue("review", DurableConcurrencyInput("review"));
        var pending = (await WaitForCompletion(handle)).Worker!;
        await using var connection = await this.OpenConnection();
        const string recovery = "SELECT RecoveryJson FROM workable.WorkRecovery;";
        var before = await Scalar<string>(connection, recovery);
        var approve = new WorkerActionRequest(WorkAction.Approve, "checked");
        await Execute(connection, "ALTER TABLE workable.WorkApprovalHistory ADD CONSTRAINT RejectAudit CHECK (RequestId IS NULL);");
        var failure = await Assert.ThrowsAsync<SqlException>(() => reviewer.Workers.Execute(pending.Version, approve));
        Assert.Equal(547, failure.Number);
        Assert.Equal(before, await Scalar<string>(connection, recovery));
        Assert.Equal(0, await Scalar<int>(connection, "SELECT COUNT(*) FROM workable.WorkApprovalHistory;"));
        Assert.Equal(0, await ExecutingSlots(connection));
        Assert.Equal(0, calls);
        var current = (await system.Query.Worker(pending.Id))!;
        Assert.Equal(pending.Version, current.Version);
        Assert.Equal(pending.Suspension, current.Suspension);
        await Execute(connection, "ALTER TABLE workable.WorkApprovalHistory DROP CONSTRAINT RejectAudit;");
        Assert.True((await reviewer.Workers.Execute(current.Version, approve)).IsAccepted);
        await WaitForWorkerState(system, current.Id, WorkerState.Completed);
        await WaitForEntryCount(connection, "review", 0);
        var audit = Assert.Single(await reviewer.Workers.ApprovalHistory(current.Id));
        Assert.Equal(current.Suspension!.Id, audit.Request.Id);
        Assert.Equal("Approve", audit.Decision);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellationCommitFencesReplayDuringExecutorCleanup(bool transfer)
    {
        const string work = "limited";
        var calls = 0;
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleaning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var acknowledge = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        static void Configure(IWorkConfigurationBuilder c) => c.QueueDurably(fallbackPollingInterval: TimeSpan.FromMinutes(1))
            .LimitConcurrency(1, blockingMode: WorkConcurrencyBlockingMode.WhileExecuting,
                limitReachedBehavior: WorkConcurrencyLimitReachedBehavior.DeferStart);
        var services = new ServiceCollection().AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName);
        var factory = services.Last(d => d.ServiceType == typeof(IWorkPersistenceStore)).ImplementationFactory!;
        services.AddSingleton<IWorkPersistenceStore>(sp =>
            new FaultingSqlLifecycleStore((IWorkPersistenceStore)factory(sp), WorkerState.Canceled, true));
        await using var provider = services.AddWorkableSystem(builder => builder.AddWork(WorkDefinition.Create(work),
            async (_, _, token) =>
            {
                Interlocked.Increment(ref calls);
                running.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, token);
                }
                finally
                {
                    cleaning.TrySetResult();
                    await release.Task.WaitAsync(TimeSpan.FromSeconds(15));
                }
                return WorkExecutionResult.Success();
            }, Configure)).BuildServiceProvider();
        var system = provider.GetRequiredService<IWorkSystemRegistry>().Default;
        var store = Assert.IsType<FaultingSqlLifecycleStore>(provider.GetRequiredService<IWorkPersistenceStore>());
        store.YieldToSecondHost = true;
        store.AfterCommit = async () =>
        {
            committed.TrySetResult();
            await acknowledge.Task.WaitAsync(TimeSpan.FromSeconds(15));
        };
        var executions = new System.Collections.Concurrent.ConcurrentQueue<WorkerId>();
        await using var peer = this.CreateSystem(work, (ctx, _, _) =>
        {
            executions.Enqueue(ctx.WorkerId);
            return Task.FromResult(WorkExecutionResult.Success());
        }, Configure);
        await system.Start();
        try
        {
            var handle = await system.Queue.Enqueue(work, DurableConcurrencyInput("cancel"));
            await WaitWithTimeout(running.Task);
            var id = RequiredWorkerId(handle);
            var action = system.Workers.Execute((await system.Query.Worker(id))!.Version, WorkAction.Cancel);
            await WaitWithTimeout(Task.WhenAll(committed.Task, cleaning.Task));
            Assert.False(action.IsCompleted);
            await using var connection = await this.OpenConnection();
            Assert.Equal(1, await ExecutingSlots(connection));
            Assert.Equal("Canceled", await Scalar<string>(connection, "SELECT JSON_VALUE(RecoveryJson, '$.state') FROM workable.WorkRecovery;"));
            var next = CapacityEntry("default", "following");
            await store.Enqueue(next, default);
            await using var probe = new ServiceCollection().AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName).BuildServiceProvider();
            Assert.Empty(await ClaimReady(probe.GetRequiredService<IWorkPersistenceStore>(), "probe", 2));
            if (transfer)
            {
                await ExpireLease(connection, "cancel");
                await peer.Start();
                await WaitForWorkerState(peer, id, WorkerState.Canceled);
                acknowledge.TrySetResult();
                await Assert.ThrowsAsync<WorkQueueDurabilityLeaseLostException>(() => action);
            }
            else
            {
                acknowledge.TrySetResult();
                Assert.True((await action).IsAccepted);
                Assert.Equal(1, await ExecutingSlots(connection));
            }
            release.TrySetResult();
            Assert.Equal(WorkCompletionStatus.Canceled, (await WaitForCompletion(handle)).Status);
            await WaitForEntryCount(connection, "cancel", 0);
            if (!transfer)
            {
                await peer.Start();
            }
            await WaitForWorkerState(peer, next.WorkerId, WorkerState.Completed);
            await WaitForEntryCount(connection, "following", 0);
            Assert.Equal(next.WorkerId, Assert.Single(executions));
            Assert.Equal(1, calls);
            Assert.Equal(0, await ExecutingSlots(connection));
        }
        finally
        {
            acknowledge.TrySetResult();
            release.TrySetResult();
            await system.Stop();
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task RecoveredWorkflowKeepsSuspendedChildAndPurgedSibling(bool cancelFirst, bool localJoin)
    {
        const string name = "handoff";
        const string flow = "orders";
        var siblings = new System.Collections.Concurrent.ConcurrentQueue<WorkerId>();
        var decisions = new System.Collections.Concurrent.ConcurrentQueue<WorkerId>();
        var downstream = 0;
        ServiceProvider Host() => new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName)
            .AddWorkableSystem(name, builder =>
            {
                builder.RequireAuthorization(false);
                builder.AddWork(WorkDefinition.Create("sibling"), (context, _, _) =>
                {
                    siblings.Enqueue(context.WorkerId);
                    return Task.FromResult(WorkExecutionResult.Success());
                }, c => c.QueueDurably());
                builder.AddWork(WorkDefinition.Create("choice"), (context, _, _) =>
                {
                    decisions.Enqueue(context.WorkerId);
                    if (context.Resolution is null)
                    {
                        context.Suspend("Which order?");
                    }
                    Assert.Equal("twelve", context.Resolution!.Response);
                    return Task.FromResult(WorkExecutionResult.Success());
                }, c => c.QueueDurably().EnableSuspensions());
                builder.AddWork(WorkDefinition.Create("finish"), (_, _, _) =>
                {
                    Interlocked.Increment(ref downstream);
                    return Task.FromResult(WorkExecutionResult.Success());
                }, c => c.QueueDurably());
                builder.AddWorkflow(WorkflowDefinition.Create(flow, coordination: WorkflowCoordinationConfiguration.Durable),
                    plan => plan.RunParallel("children", p =>
                    {
                        if (localJoin)
                        {
                            p.DispatchWork("pending", WorkDefinition.Create("choice"))
                                .Branch("local", branch => branch.DispatchWork("done", WorkDefinition.Create("sibling"))
                                    .Join("local-join"));
                        }
                        else
                        {
                            p.DispatchWork("done", WorkDefinition.Create("sibling"))
                                .DispatchWork("pending", WorkDefinition.Create("choice"));
                        }
                    }).Join("joined").DispatchWork("downstream", WorkDefinition.Create("finish")));
            }).BuildServiceProvider();
        await using var firstHost = Host();
        var first = firstHost.GetRequiredService<IWorkSystemRegistry>().Default;
        await first.Start();
        var run = RequiredWorkflowRunId(await StartWorkflow(first, flow));
        await TestEventually.Until(() => WorkflowStatus(first, run) == "Blocked" && siblings.Count == 1, "Expected a blocked join.");
        var done = Assert.Single(siblings);
        var pending = Assert.Single(decisions);
        await WaitForWorkerState(first, done, WorkerState.Completed);
        var original = (await first.Query.Worker(pending))!;
        Assert.True((await first.Workers.Execute((await first.Query.Worker(done))!.Version, WorkAction.Purge)).IsAccepted);
        Assert.Null(await first.Query.Worker(done));
        await first.Stop();
        var runs = new List<WorkflowRunPersistenceRecord>();
        await foreach (var item in firstHost.GetRequiredService<IWorkPersistenceStore>().ListWorkflowRuns(new(name)))
        {
            runs.Add(item);
        }
        var saved = Assert.Single(runs);
        Assert.Equal(run, saved.RunId);
        Assert.Contains(saved.ChildReceipts, r => r.WorkerId == done && r.State == WorkerState.Completed);
        await using var connection = await this.OpenConnection();
        await Execute(connection, $"UPDATE workable.WorkQueueEntries SET LeaseExpiresAt = DATEADD(minute,-1,SYSDATETIMEOFFSET()) WHERE WorkerId = '{pending.Value:D}';");
        await using var secondHost = Host();
        var second = secondHost.GetRequiredService<IWorkSystemRegistry>().Default;
        await second.Start();
        await WaitForWorkerState(second, pending, WorkerState.Suspended);
        await TestEventually.Until(() => WorkflowStatus(second, run) == "Blocked", "Expected blocked recovery.");
        Assert.Equal(done, Assert.Single(WorkflowStepWorkerIds(second, run, "done")));
        Assert.Equal(pending, Assert.Single(WorkflowStepWorkerIds(second, run, "pending")));
        Assert.Equal(original.Suspension, (await second.Query.Worker(pending))!.Suspension);
        var detail = await new WorkflowRunViewAdapter().Run(second, Reviewer("checker"), run);
        Assert.Equal(1, detail!.OutstandingChildren.ByState[WorkerState.Suspended]);
        Assert.Equal(0, downstream);
        var reviewer = await second.CreateSession(Reviewer("checker"));
        if (cancelFirst)
        {
            Assert.True(WorkflowActionAccepted(await ExecuteWorkflowAction(second, run, "Cancel")));
        }
        var resolution = await reviewer.Workers.Execute(original.Version, new WorkerActionRequest(WorkAction.Resolve, "twelve"));
        Assert.Equal(!cancelFirst, resolution.IsAccepted);
        await TestEventually.Until(() => WorkflowStatus(second, run) == (cancelFirst ? "Canceled" : "Completed"), "Expected final workflow.");
        if (!cancelFirst)
        {
            Assert.False(WorkflowActionAccepted(await ExecuteWorkflowAction(second, run, "Cancel")));
        }
        await second.Stop();
        Assert.Equal(0, await Scalar<int>(connection, "SELECT COUNT(*) FROM workable.WorkQueueEntries;"));
        // Final runs are retained with their children. Recovery purges the orphaned run.
        Assert.Equal(1, await Scalar<int>(connection, "SELECT COUNT(*) FROM workable.WorkflowRuns;"));
        await second.Start();
        Assert.Equal(0, await Scalar<int>(connection, "SELECT COUNT(*) FROM workable.WorkflowRuns;"));
        Assert.Null(WorkflowStatus(second, run));
        Assert.Equal(done, Assert.Single(siblings));
        Assert.Equal(cancelFirst ? new[] { pending } : new[] { pending, pending }, decisions.ToArray());
        Assert.Equal(cancelFirst ? 0 : 1, downstream);
        await second.Stop();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task ReclaimedScheduleRespectsOnlyActiveSubjectReservations(bool protect, bool cleaned)
    {
        const string work = "scheduled";
        const string scope = "occurrence-replay";
        var input = DurableConcurrencyInput("order");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executions = new System.Collections.Concurrent.ConcurrentQueue<WorkerId>();
        ServiceProvider Host(bool scheduling) => new ServiceCollection()
            .AddWorkableSqlServerPersistence(this.ConnectionString, SchemaName, persistenceScope: scope)
            .AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName)
            .AddWorkableSystem(builder =>
            {
                builder.RequireAuthorization(false);
                if (scheduling)
                {
                    builder.EnableScheduling();
                }
                builder.AddWork(WorkDefinition.Create(work), async (context, _, token) =>
                {
                    executions.Enqueue(context.WorkerId);
                    await release.Task.WaitAsync(token);
                    return WorkExecutionResult.Success();
                }, c =>
                {
                    c.QueueDurably();
                    if (protect)
                    {
                        c.RejectDuplicateSubjects();
                    }
                });
            }).BuildServiceProvider();
        await using var firstHost = Host(false);
        var first = firstHost.GetRequiredService<IWorkSystemRegistry>().Default;
        await first.Start();
        var store = firstHost.GetRequiredService<IWorkScheduleStore>();
        await store.Initialize(new(null));
        var schedule = WorkScheduleId.New();
        var due = DateTimeOffset.UtcNow.AddMinutes(-1);
        var timing = WorkScheduleTiming.Every(TimeSpan.FromHours(1), due);
        var record = CreateSqlScheduleRecord(schedule, work, timing, due.AddMinutes(-1));
        Assert.Equal(WorkScheduleStoreCreationStatus.Accepted, await store.Create(CreateStoreRequest(record with
        {
            Schedule = record.Schedule with { Input = input },
        })));
        var claim = Assert.Single(await store.ClaimDue(new(null, due, TimeSpan.FromSeconds(5))));
        Assert.True(await store.BeginDispatch(new(null, schedule, claim.LeaseId, due, due.AddSeconds(5))));
        // Simulate an owner that committed enqueue, then vanished before CompleteClaim.
        var original = RequiredWorkerId(await first.Queue.Enqueue(work, input));
        await WaitForWorkerState(first, original, WorkerState.Running);
        await using var connection = await this.OpenConnection();
        if (cleaned)
        {
            release.TrySetResult();
            await WaitForEntryCount(connection, "order", 0);
        }
        await using var secondHost = Host(true);
        var second = secondHost.GetRequiredService<IWorkSystemRegistry>().Default;
        try
        {
            await second.Start();
            var occurrence = await WaitForSqlOccurrence(second.Schedules, schedule);
            var duplicate = protect && !cleaned;
            Assert.Equal(duplicate ? WorkScheduleOccurrenceStatus.Rejected : WorkScheduleOccurrenceStatus.Accepted, occurrence.Status);
            Assert.Equal(due, occurrence.ScheduledAt);
            if (duplicate)
            {
                Assert.Null(occurrence.WorkerId);
                Assert.Contains(occurrence.Messages, m => m.Code == "workable.queue_durability.duplicate");
            }
            else
            {
                var workerId = occurrence.WorkerId
                    ?? throw new Xunit.Sdk.XunitException("Expected the accepted occurrence to identify its worker.");
                Assert.NotEqual(original, workerId);
                await TestEventually.Until(() => executions.Contains(workerId), "Expected replayed execution.");
            }
            await store.CompleteClaim(new(null, schedule, claim.LeaseId, CreateSqlOccurrence(schedule, claim, due, original),
                WorkScheduleStatus.Completed, null, 100_000, 67_108_864));
            Assert.Equal(occurrence.OccurrenceId, Assert.Single(await store.ListOccurrences(new(null, schedule))).OccurrenceId);
            Assert.Equal(due.AddHours(1), (await store.Get(new(null, schedule)))!.Schedule.NextRunAt);
            release.TrySetResult();
            await WaitForEntryCount(connection, "order", 0);
            Assert.Equal(duplicate ? 1 : 2, executions.Count);
        }
        finally
        {
            release.TrySetResult();
            await second.Stop();
            await first.Stop();
        }
    }

    [Fact]
    public async Task SubjectReservationOutlivesReviewRetryHandoffAndFailure()
    {
        const string work = "reviewed";
        var input = DurableConcurrencyInput("held");
        var calls = 0;
        var firstRequest = Guid.Empty;
        var secondRequest = Guid.Empty;
        async Task<WorkExecutionResult> ExecuteStage(IWorkExecutionContext context, WorkInput? request, CancellationToken token)
        {
            if (request!.SubjectId != input.SubjectId)
            {
                return WorkExecutionResult.Success();
            }
            switch (Interlocked.Increment(ref calls))
            {
                case 1:
                    context.Suspend("Approve step one", 11, requireApproval: true);
                    break;
                case 2:
                case 3:
                    Assert.Equal(firstRequest, context.Resolution!.SuspensionId);
                    Assert.Equal("approved", context.Resolution.Response);
                    Assert.Equal("checker", context.Resolution.Actor.Id);
                    Assert.Equal(11, await context.Checkpoints.Load<int>(token));
                    if (calls == 2)
                    {
                        context.Fail("transient", "retry", transient: true);
                    }
                    else
                    {
                        context.Suspend("Choose destination", 22);
                    }
                    break;
                case 4:
                    Assert.Equal(secondRequest, context.Resolution!.SuspensionId);
                    Assert.Equal("south", context.Resolution.Response);
                    Assert.Equal(22, await context.Checkpoints.Load<int>(token));
                    return WorkExecutionResult.Failure([WorkMessage.Error("final.failure", "failed")]);
            }
            return WorkExecutionResult.Success();
        }
        static void Configure(IWorkConfigurationBuilder c) => c.QueueDurably(fallbackPollingInterval: TimeSpan.FromMinutes(1))
            .RejectDuplicateSubjects().EnableCheckpoints().EnableSuspensions()
            .RetryTransientFailures(1, TimeSpan.FromSeconds(30), TimeSpan.Zero)
            .LimitConcurrency(1, blockingMode: WorkConcurrencyBlockingMode.WhileExecuting,
                limitReachedBehavior: WorkConcurrencyLimitReachedBehavior.DeferStart);
        await using var first = this.CreateSystem(work, ExecuteStage, Configure);
        await using var peer = this.CreateSystem(work, ExecuteStage, Configure);
        await using var replacement = this.CreateSystem(work, ExecuteStage, Configure);
        await first.Start();
        await peer.Start();
        await using var connection = await this.OpenConnection();
        async Task AssertReserved()
        {
            var duplicate = await peer.Queue.Enqueue(work, input);
            Assert.False(duplicate.QueueOutcome.IsAccepted);
            Assert.Contains(duplicate.QueueOutcome.Messages, m => m.Code == "workable.queue_durability.duplicate");
            Assert.Equal(1, await CountRowsForSubject(connection, "held"));
        }
        var maker = await first.CreateSession(Reviewer("maker"));
        var handle = await maker.Queue.Enqueue(work, input);
        var pending = (await WaitForCompletion(handle)).Worker!;
        firstRequest = pending.Suspension!.Id;
        await AssertReserved();
        Assert.Equal(0, await ExecutingSlots(connection));
        var other = await peer.Queue.Enqueue(work, DurableConcurrencyInput("unrelated"));
        Assert.True((await WaitForCompletion(other)).IsCompletedSuccessfully);
        await WaitForEntryCount(connection, "unrelated", 0);
        var checker = await first.CreateSession(Reviewer("checker"));
        Assert.True((await checker.Workers.Execute(pending.Version, new WorkerActionRequest(WorkAction.Approve, "approved"))).IsAccepted);
        await WaitForWorkerState(first, pending.Id, WorkerState.Retrying);
        var retry = (await first.Query.Worker(pending.Id))!;
        await AssertReserved();
        Assert.Equal(1, await ExecutingSlots(connection));
        await first.Stop();
        await ExpireLease(connection, "held");
        await replacement.Start();
        await WaitForWorkerState(replacement, pending.Id, WorkerState.Retrying);
        var restored = (await replacement.Query.Worker(pending.Id))!;
        Assert.Equal(retry.NextRunAt, restored.NextRunAt);
        Assert.True((await replacement.Workers.Execute(restored.Version, WorkAction.Push)).IsAccepted);
        await WaitForWorkerState(replacement, pending.Id, WorkerState.Suspended);
        var next = (await replacement.Query.Worker(pending.Id))!;
        secondRequest = next.Suspension!.Id;
        Assert.NotEqual(firstRequest, secondRequest);
        Assert.Equal(0, await Scalar<int>(connection, "SELECT COUNT(*) FROM workable.WorkRecovery WHERE JSON_QUERY(RecoveryJson, '$.resolution') IS NOT NULL;"));
        await AssertReserved();
        var responder = await replacement.CreateSession(Reviewer("responder"));
        var resolve = new WorkerActionRequest(WorkAction.Resolve, "south");
        Assert.Equal(WorkActionStatus.Conflict, (await responder.Workers.Execute(pending.Version, resolve)).Status);
        Assert.True((await responder.Workers.Execute(next.Version, resolve)).IsAccepted);
        await WaitForFailedEntryRetained(connection, "held");
        await AssertReserved();
        var failed = (await replacement.Query.Worker(pending.Id))!;
        Assert.Equal("final.failure", Assert.Single(failed.Messages).Code);
        Assert.Equal(4, calls);
        Assert.Equal(firstRequest, Assert.Single(await responder.Workers.ApprovalHistory(pending.Id)).Request.Id);
        Assert.True((await replacement.Workers.Execute(failed.Version, WorkAction.Cancel)).IsAccepted);
        await WaitForEntryCount(connection, "held", 0);
        Assert.Equal(0, await Scalar<int>(connection, "SELECT COUNT(*) FROM workable.WorkRecovery;"));
        var fresh = await peer.Queue.Enqueue(work, input);
        Assert.NotEqual(pending.Id, RequiredWorkerId(fresh));
        Assert.True((await WaitForCompletion(fresh)).IsCompletedSuccessfully);
        Assert.Equal(5, calls);
    }

    [Theory]
    [InlineData(WorkflowCanceledChildBehavior.Continue, "Completed")]
    [InlineData(WorkflowCanceledChildBehavior.Block, "Blocked")]
    [InlineData(WorkflowCanceledChildBehavior.CancelWorkflow, "Canceled")]
    public async Task RecoveredApprovalExpiryAppliesFanOutPolicy(WorkflowCanceledChildBehavior policy, string expected)
    {
        var downstream = 0;
        var reviewed = 0;
        const string name = "expiry";
        await using var provider = new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName)
            .AddWorkableSystem(name, builder =>
            {
                builder.RequireAuthorization(false);
                builder.AddWork(WorkDefinition.Create("load"), (_, _, _) =>
                    Task.FromResult(WorkExecutionResult.Success(WorkOutput.FromValue(new[] { 1 }))), c => c.QueueDurably());
                builder.AddWork(WorkDefinition.Create("review"), (_, _, _) =>
                {
                    Interlocked.Increment(ref reviewed);
                    return Task.FromResult(WorkExecutionResult.Success());
                }, c => c.QueueDurably().RequireApproval(TimeSpan.FromDays(1)));
                builder.AddWork(WorkDefinition.Create("finish"), (_, _, _) =>
                {
                    Interlocked.Increment(ref downstream);
                    return Task.FromResult(WorkExecutionResult.Success());
                }, c => c.QueueDurably());
                builder.AddWorkflow(WorkflowDefinition.Create("review-flow", coordination: WorkflowCoordinationConfiguration.Durable),
                    plan =>
                    {
                        var load = plan.DispatchWork<int[]>("source", WorkDefinition.Create("load"));
                        plan.DispatchEach("children", load, WorkDefinition.Create("review"), output => output, policy)
                            .Join("join").DispatchWork("end", WorkDefinition.Create("finish"));
                    });
            }).BuildServiceProvider();
        var system = provider.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();
        var run = RequiredWorkflowRunId(await StartWorkflow(system, "review-flow"));
        await TestEventually.Until(() => WorkflowStatus(system, run) == "Blocked", "Expected approval to block the join.");
        var child = Assert.Single(WorkflowStepWorkerIds(system, run, "children"));
        var pending = (await system.Query.Worker(child))!.Suspension!;
        await system.Stop();
        await using var connection = await this.OpenConnection();
        await Execute(connection, $"""
            UPDATE workable.WorkQueueEntries SET LeaseExpiresAt = DATEADD(minute,-1,SYSDATETIMEOFFSET())
            WHERE WorkerId = '{child.Value:D}';
            UPDATE workable.WorkRecovery SET RecoveryJson =
                JSON_MODIFY(RecoveryJson, '$.suspension.expiresAt', '2001-01-01T00:00:00+00:00')
            WHERE WorkerId = '{child.Value:D}';
            """);
        await system.Start();
        await WaitForWorkerState(system, child, WorkerState.Canceled);
        await TestEventually.Until(() => WorkflowStatus(system, run) == expected, "Expected the configured cancellation outcome.");
        var audit = Assert.Single(await system.Workers.ApprovalHistory(child));
        Assert.Equal("Expired", audit.Decision);
        Assert.Equal(pending.Id, audit.Request.Id);
        Assert.Equal(child, Assert.Single(WorkflowStepWorkerIds(system, run, "children")));
        Assert.Equal(0, reviewed);
        Assert.Equal(policy == WorkflowCanceledChildBehavior.Continue ? 1 : 0, downstream);
        if (policy == WorkflowCanceledChildBehavior.Block)
        {
            Assert.True(WorkflowActionAccepted(await ExecuteWorkflowAction(system, run, "Cancel")));
        }
        await system.Stop();
    }

    [Theory]
    [InlineData(WorkerState.Queued, true)]
    [InlineData(WorkerState.Running, false)]
    [InlineData(WorkerState.Retrying, false)]
    [InlineData(WorkerState.Waiting, false)]
    public async Task ClaimUsesSavedStartPolicyWithoutBypassingCapacityForStartedWork(WorkerState state, bool peerCanClaim)
    {
        const string name = "manual-recovery";
        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using var provider = new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName).BuildServiceProvider();
        var store = provider.GetRequiredService<IWorkPersistenceStore>();
        var lifecycle = Assert.IsAssignableFrom<IWorkLifecycleStore>(store);
        await store.Enqueue(CapacityEntry(name, "recover"));
        var first = Assert.Single(await ClaimReady(store, "first", 1, name)).Lease;
        var saved = new WorkRecovery(Generation: 1, State: state, Configuration: new WorkerReconfiguration(Start: WorkStartConfiguration.DoNotStart));
        await lifecycle.Save(first, saved, null, default);
        await using var connection = await this.OpenConnection();
        await ExpireLease(connection, "recover");
        var other = CapacityEntry(name, "other");
        await store.Enqueue(other);
        var claimed = await ClaimReady(store, "next", 2, name);
        Assert.Contains(claimed, item => item.Lease.WorkerId == first.WorkerId);
        Assert.Equal(peerCanClaim, claimed.Any(item => item.Lease.WorkerId == other.WorkerId));
        Assert.Equal(1, await ExecutingSlots(connection));
        var recovered = claimed.Single(item => item.Lease.WorkerId == first.WorkerId);
        Assert.Equal(state, recovered.Recovery!.State);
        Assert.Equal(!peerCanClaim, await lifecycle.TryReserveExecution(recovered.Lease, default));
    }

    private static WorkRequestContext Reviewer(string name)
        => WorkRequestContext.Create(WorkInvocationChannel.InProcess, new WorkActor(name), isAuthenticated: true);

    private static Task<int> ExecutingSlots(SqlConnection connection)
        => Scalar<int>(connection, "SELECT COUNT(*) FROM workable.WorkQueueEntries WHERE ConcurrencyBucket = N'Executing';");

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ManualClaimWaitsForExecutionCapacityOnlyAtStart(bool approval, bool handoff)
    {
        const string name = "manual";
        var calls = 0;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scope = handoff ? WorkConcurrencyScope.PerConcurrencyKey : WorkConcurrencyScope.PerDefinition;
        ServiceProvider Host(bool manual) => new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName)
            .AddWorkableSystem(name, builder =>
            {
                builder.RequireAuthorization(false);
                builder.AddWork(WorkDefinition.Create("limited"), async (_, _, token) =>
                {
                    if (manual)
                    {
                        Interlocked.Increment(ref calls);
                    }
                    else
                    {
                        entered.TrySetResult();
                        await release.Task.WaitAsync(token);
                    }
                    return WorkExecutionResult.Success();
                }, config =>
                {
                    config.QueueDurably(fallbackPollingInterval: TimeSpan.FromMinutes(1))
                        .LimitConcurrency(1, scope: scope, blockingMode: WorkConcurrencyBlockingMode.WhileExecuting,
                            limitReachedBehavior: WorkConcurrencyLimitReachedBehavior.DeferStart);
                    if (manual)
                    {
                        config.DoNotStart();
                        if (approval)
                        {
                            config.RequireApproval();
                        }
                    }
                });
            }).BuildServiceProvider();
        await using var provider = Host(true);
        await using var other = Host(false);
        var system = provider.GetRequiredService<IWorkSystemRegistry>().Default;
        var peer = other.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();
        await using var connection = await this.OpenConnection();
        try
        {
            var maker = await system.CreateSession(Reviewer("maker"));
            var id = RequiredWorkerId(await maker.Queue.Enqueue("limited", DurableConcurrencyInput("manual")));
            if (approval)
            {
                await WaitForWorkerState(system, id, WorkerState.Suspended);
                var reviewer = await system.CreateSession(Reviewer("reviewer"));
                Assert.True((await reviewer.Workers.Execute((await system.Query.Worker(id))!.Version,
                    new WorkerActionRequest(WorkAction.Approve, "checked"))).IsAccepted);
            }
            await WaitForWorkerState(system, id, WorkerState.Queued);
            if (handoff)
            {
                await system.Stop();
                await ExpireLease(connection, "manual");
                await system.Start();
                await WaitForWorkerState(system, id, WorkerState.Queued);
            }

            Assert.Equal(0, calls);
            Assert.Equal(0, await ExecutingSlots(connection));
            await peer.Start();
            var active = await peer.Queue.Enqueue("limited", DurableConcurrencyInput("peer"));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var pending = (await system.Query.Worker(id))!;
            var denied = await system.Workers.Execute(pending.Version, WorkAction.Start);
            Assert.False(denied.IsAccepted);
            Assert.Contains(denied.Messages, m => m.Code == "workable.concurrency.capacity_reached");
            Assert.Equal(0, calls);
            Assert.Equal(1, await ExecutingSlots(connection));
            if (handoff)
            {
                var independent = await maker.Queue.Enqueue("limited", DurableConcurrencyInput("independent")
                    .WithConcurrencyKey(new WorkConcurrencyKey("persistent-concurrency", "different")));
                var independentId = RequiredWorkerId(independent);
                await WaitForWorkerState(system, independentId, approval ? WorkerState.Suspended : WorkerState.Queued);
                if (approval)
                {
                    var reviewer = await system.CreateSession(Reviewer("reviewer"));
                    Assert.True((await reviewer.Workers.Execute((await system.Query.Worker(independentId))!.Version,
                        new WorkerActionRequest(WorkAction.Approve, "checked"))).IsAccepted);
                }
                Assert.True((await system.Workers.Execute((await system.Query.Worker(independentId))!.Version, WorkAction.Start)).IsAccepted);
                await WaitForEntryCount(connection, "independent", 0);
                Assert.Equal(1, calls);
            }
            release.TrySetResult();
            Assert.True((await WaitForCompletion(active)).IsCompletedSuccessfully);
            await WaitForEntryCount(connection, "peer", 0);
            Assert.True((await system.Workers.Execute(pending.Version, WorkAction.Start)).IsAccepted);
            await WaitForWorkerState(system, id, WorkerState.Completed);
            await WaitForEntryCount(connection, "manual", 0);
            Assert.Equal(handoff ? 2 : 1, calls);
            Assert.Equal(0, await ExecutingSlots(connection));
        }
        finally
        {
            release.TrySetResult();
            await peer.Stop();
            await system.Stop();
        }
    }
}
