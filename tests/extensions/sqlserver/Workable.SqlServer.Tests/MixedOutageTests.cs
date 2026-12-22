using System.Collections.Concurrent;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Workable.SqlServer;
using Workable.Tests.Modeling;

namespace Workable.Tests;

public sealed partial class WorkableSqlServerPersistenceTests
{
    private sealed class OutageGroups : IWorkAuthorizationGroupProvider
    {
        public ValueTask<IReadOnlySet<string>> GetGroups(WorkActor actor, string? systemName, CancellationToken token)
            => ValueTask.FromResult<IReadOnlySet<string>>(actor.Id switch
            {
                "workable.sqlserver.tests" or "operator" => new HashSet<string> { "ops" },
                "maker" or "checker" => new HashSet<string> { "ops", "reviewer" },
                "reader" => new HashSet<string> { "read" },
                _ => new HashSet<string>(),
            });
    }

    private sealed class OutageWorkload(WorkableSqlServerPersistenceTests test)
    {
        public readonly TaskCompletionSource Stale = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly ScheduleGate Slot = new();
        public readonly ConcurrentQueue<(WorkerId Id, string Host)> Attempted = new();
        public readonly ConcurrentDictionary<string, int> Calls = new();
        public readonly TaskCompletionSource<WorkerId> StaleRejected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int MaxRunning;
        public int Running;

        private int Count(string name) => Calls.AddOrUpdate(name, 1, (_, count) => count + 1);

        public ServiceProvider Host(string host, SqlTestTransport? wire = null) =>
            test.ScheduleStore(WorkerState.Paused, wire?.ConnectionString, autoDeploy: false)
                .AddSingleton<IWorkAuthorizationGroupProvider, OutageGroups>()
                .AddWorkableSystem("races", builder =>
                {
                    TransactionGraph(builder, test.ConnectionString, output: true, host: host);
                    builder.RequireAuthorization();
                    builder.ConfigureAuthorization(a => a.SystemAdministrators("ops")
                        .AllowControlSystemToGroups("ops").AllowOperateAllWorkToGroups("ops").AllowReadAllWorkToGroups("ops", "read"));
                    builder.AddWork(WorkDefinition.Create("retry"), (context, _, _) =>
                    {
                        if (Count("retry") == 1) context.Fail("transient", "Try again.", transient: true);
                        return Task.FromResult(WorkExecutionResult.Success());
                    }, c => c.QueueDurably().RetryTransientFailures(1, TimeSpan.FromMinutes(30), TimeSpan.Zero, TimeSpan.FromMinutes(30)));
                    builder.AddWork(WorkDefinition.Create("cycle"), (_, _, _) =>
                    {
                        Count("cycle");
                        return Task.FromResult(WorkExecutionResult.Success());
                    }, c => c.QueueDurably().UseRecurrence(WorkRecurrenceConfiguration.Every(TimeSpan.FromHours(1))));
                    builder.AddWork(WorkDefinition.Create("failure"), (_, _, _) =>
                    {
                        Count("failure");
                        return Task.FromResult(WorkExecutionResult.Failure([WorkMessage.Error("original", "Check manual recovery.")]));
                    }, c => c.QueueDurably().AutoCancelFailedWorkersAfter(TimeSpan.FromHours(1)));
                    builder.AddWork(WorkDefinition.Create("review"), (_, _, _) =>
                    {
                        Count("review");
                        return Task.FromResult(WorkExecutionResult.Success());
                    }, c => c.QueueDurably().RequireApproval(TimeSpan.FromHours(1)));
                    builder.AddWork(WorkDefinition.Create("external"), this.External,
                        c => c.QueueDurably().EnableSuspensions(),
                        auth => auth.AllowOperationsToGroups(["reviewer"], WorkOperationPermissions.Approve));
                    builder.AddWork(WorkDefinition.Create("limited"), (context, _, _) => this.Limited(host, context),
                        c => c.QueueDurably(TimeSpan.FromSeconds(1)).CompleteDurably()
                            .LimitConcurrency(1, scope: WorkConcurrencyScope.PerDefinition,
                                blockingMode: WorkConcurrencyBlockingMode.WhileExecuting,
                                limitReachedBehavior: WorkConcurrencyLimitReachedBehavior.DeferStart));
                }).BuildServiceProvider();

        private async Task<WorkExecutionResult> External(IWorkExecutionContext context, WorkInput? input, CancellationToken token)
        {
            Count("external");
            // Model an external destination with its own autocommit connection.
            // No uniqueness constraint or Workable transaction protects this table.
            await using var destination = await test.OpenConnection();
            var effects = await Scalar<int>(destination, "SELECT COUNT(*) FROM dbo.ExternalEffects WHERE WorkerId = @id;",
                new SqlParameter("@id", context.WorkerId.Value));
            if (effects == 0)
            {
                await Execute(destination, "INSERT dbo.ExternalEffects VALUES (@id);",
                    new SqlParameter("@id", context.WorkerId.Value));
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            else if (context.Resolution is null)
            {
                context.Suspend("Confirm the existing external operation", requireApproval: true);
            }
            else if (effects != 1 || context.Resolution.Actor.Id != "checker" || context.Resolution.Response != "already applied")
            {
                context.Fail("reconcile", "Invalid external receipt.");
            }
            return WorkExecutionResult.Success();
        }

        private async Task<WorkExecutionResult> Limited(string host, IWorkExecutionContext context)
        {
            Attempted.Enqueue((context.WorkerId, host));
            if (host == "old") await Stale.Task;
            else
            {
                var current = Interlocked.Increment(ref Running);
                if (current > 1) Interlocked.Exchange(ref MaxRunning, current);
                else Interlocked.CompareExchange(ref MaxRunning, 1, 0);
            }
            try
            {
                if (host != "old") await Slot.Hold();
                await using var connection = await test.OpenConnection();
                await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = "INSERT dbo.Slots VALUES (@id, @host);";
                AddParameter(command, "@id", context.WorkerId.Value);
                AddParameter(command, "@host", host);
                await command.ExecuteNonQueryAsync();
                try
                {
                    await context.CompleteDurablyWithSqlServerTransaction(connection, transaction, CancellationToken.None);
                }
                catch (WorkQueueDurabilityLeaseLostException) when (host == "old")
                {
                    await transaction.RollbackAsync();
                    StaleRejected.TrySetResult(context.WorkerId);
                    throw;
                }
                await transaction.CommitAsync();
                return WorkExecutionResult.Success();
            }
            finally
            {
                if (host != "old") Interlocked.Decrement(ref Running);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MixedOutageRestoresBacklogWithoutRepeatingEffects(bool naturalExpiry)
    {
        await using var db = await this.OpenConnection();
        // Run schema installation once on the direct setup connection.
        // Only workload traffic belongs on the non-pooled fault relay.
        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await Execute(db, ExecutionLedger + """
            CREATE TABLE dbo.Slots (WorkerId uniqueidentifier, Host varchar(20));
            CREATE TABLE dbo.ExternalEffects (WorkerId uniqueidentifier);
            """);
        var workload = new OutageWorkload(this);
        await using var oldWire = new SqlTestTransport(this.ConnectionString);
        await using var newWire = new SqlTestTransport(this.ConnectionString);
        await using var old = workload.Host("old", oldWire);
        await using var seed = workload.Host("seed");
        await using var a = workload.Host("a", newWire);
        await using var b = workload.Host("b", newWire);
        var replacements = new[] { a, b };
        var original = SystemOf(old);
        var ready = new[] { new ScheduleGate(), new ScheduleGate() };
        try
        {
            await original.Start();
            var maker = await original.CreateSession(Reviewer("maker"));
            async Task<WorkerId> Enqueue(string work)
            {
                var handle = await maker.Queue.Enqueue(work, WorkInput.Empty);
                Assert.True(handle.QueueOutcome.IsAccepted, string.Join(",", handle.QueueOutcome.Messages.Select(m => m.Text)));
                return RequiredWorkerId(handle);
            }

            var retry = await Enqueue("retry");
            var cycle = await Enqueue("cycle");
            var failure = await Enqueue("failure");
            var review = await Enqueue("review");
            var external = await Enqueue("external");
            var limited = new List<WorkerId> { await Enqueue("limited") };
            await TestEventually.Until(async () => (await maker.Query.Worker(retry))?.State == WorkerState.Retrying &&
                (await maker.Query.Worker(cycle))?.State == WorkerState.Waiting &&
                (await maker.Query.Worker(review))?.State == WorkerState.Suspended);
            var request = (await maker.Query.Worker(review))!.Suspension!.Id;
            await TestEventually.Until(async () => workload.Attempted.Count == 1 &&
                await Scalar<int>(db, "SELECT COUNT(*) FROM dbo.ExternalEffects;") == 1);
            await TestEventually.Until(async () => await Scalar<int>(db,
                "SELECT COUNT(*) FROM workable.WorkQueueEntries WHERE Disposition = 'Failed';") == 1);
            // Close claims before adding the backlog. An in-flight limited
            // claim must not consume the one batch reserved for the charge.
            Store(seed).YieldNextClaim = Store(old).YieldNextClaim = Store(old).YieldToSecondHost = true;
            for (var i = 0; i < 4; i++) limited.Add(await Enqueue("limited"));

            await SystemOf(seed).Start();
            var charge = await StartCharge(seed);
            Store(old).YieldNextClaim = false;
            maker.Queue.NotifyDurableWorkAvailable();
            await TestEventually.Until(async () => (await ScheduleRow(Store(seed))).Steps.Single(s => s.Name == "send").WorkerIds.Count == 2,
                "Expected both downstream items to be ready.");
            await SystemOf(seed).Stop();
            var snapshot = await ScheduleRow(Store(seed));
            Assert.Equal(charge, Assert.Single(snapshot.ChildReceipts).WorkerId);
            Assert.Equal(1, await Scalar<int>(db, "SELECT COUNT(*) FROM dbo.Executions;"));
            Assert.Equal(1, await ExecutingSlots(db));
            Assert.Equal(12, await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkQueueEntries;"));
            oldWire.Offline = true;
            Store(old).YieldNextClaim = false;
            maker.Queue.NotifyDurableWorkAvailable();
            await TestEventually.Until(() => oldWire.Rejected > 0);
            Store(old).YieldNextClaim = true;
            await Execute(db, """
                UPDATE workable.WorkRecovery SET RecoveryJson = JSON_MODIFY(RecoveryJson, '$.dueAt', '2001-01-01T00:00:00+00:00')
                    WHERE JSON_VALUE(RecoveryJson,'$.state') IN ('Retrying', 'Waiting');
                UPDATE workable.WorkRecovery SET RecoveryJson = JSON_MODIFY(RecoveryJson, '$.suspension.expiresAt', '2001-01-01T00:00:00+00:00')
                    WHERE JSON_VALUE(RecoveryJson,'$.state') = 'Suspended';
                UPDATE workable.WorkEntries SET FailedAt = DATEADD(hour,-2,SYSDATETIMEOFFSET()) WHERE FailedAt IS NOT NULL;
                """);
            Assert.Equal(6, await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkQueueEntries WHERE LeaseId IS NOT NULL;"));
            if (naturalExpiry)
            {
                await TestEventually.Until(async () => await Scalar<int>(db,
                    "SELECT COUNT(*) FROM workable.WorkQueueEntries WHERE LeaseExpiresAt > SYSDATETIMEOFFSET();") == 0,
                    "Expected the entire original batch to expire.", timeout: TimeSpan.FromSeconds(85),
                    pollInterval: TimeSpan.FromMilliseconds(250));
                Assert.NotNull(maker.Diagnostics.Durability.LeaseRenewalFailureType);
            }
            else
            {
                await Execute(db, "UPDATE workable.WorkQueueEntries SET LeaseExpiresAt = DATEADD(minute,-1,SYSDATETIMEOFFSET()) WHERE LeaseId IS NOT NULL;");
            }

            // A brief reconnection lets initialization finish, then restore fails again.
            Store(a).BeforeWorkflowRead = r => newWire.Offline = r.RunId is null;
            await Assert.ThrowsAsync<WorkPersistenceStoreUnavailableException>(() => SystemOf(a).Start());
            Assert.Equal(WorkSystemState.Stopped, SystemOf(a).State);
            Assert.True(newWire.Rejected > 0);
            Assert.Equal(snapshot.RunRevision, (await ScheduleRow(Store(seed))).RunRevision);
            newWire.Offline = false;
            Store(a).BeforeWorkflowRead = null;
            var completed = new TaskCompletionSource<WorkflowRunPersistenceRecord>(TaskCreationOptions.RunContinuationsAsynchronously);
            for (var i = 0; i < 2; ++i)
            {
                var index = i;
                var store = Store(replacements[i]);
                store.WorkflowWriteBoundary = (row, saved) =>
                {
                    if (saved && row.Status == WorkflowRunStatus.Completed) completed.TrySetResult(row);
                    return Task.CompletedTask;
                };
                store.BeforeClaimReady = () =>
                {
                    store.BeforeClaimReady = null;
                    return ready[index].Hold();
                };
            }
            var start = Task.WhenAll(replacements.Select(p => SystemOf(p).Start()));
            await Task.WhenAll(ready.Select(g => g.Entered));
            foreach (var gate in ready) gate.Release();
            await start;
            await workload.Slot.Entered;
            Assert.Equal(1, await ExecutingSlots(db));
            Assert.Equal(2, workload.Attempted.Count);
            Assert.Equal(limited[0], workload.Attempted.Last().Id);

            async Task<(IWorkSystem System, WorkerSnapshot Worker)> Observe(WorkerId id, WorkerState state)
            {
                IWorkSystem? owner = null;
                WorkerSnapshot? current = null;
                await TestEventually.Until(async () =>
                {
                    foreach (var system in replacements.Select(SystemOf))
                    {
                        var worker = await (await system.CreateSession(Reviewer("checker"))).Query.Worker(id);
                        if (worker?.State != state) continue;
                        owner = system;
                        current = worker;
                        return true;
                    }
                    return false;
                }, $"Expected {id} to recover as {state}.");
                return (owner!, current!);
            }

            var expired = await Observe(review, WorkerState.Canceled);
            var decision = Assert.Single(await (await expired.System.CreateSession(Reviewer("checker"))).Workers.ApprovalHistory(review));
            Assert.Equal("Expired", decision.Decision);
            Assert.Equal(request, decision.Request.Id);
            Assert.False(workload.Calls.ContainsKey("review"));
            var canceled = (await Observe(failure, WorkerState.Canceled)).Worker;
            Assert.Contains(canceled.Messages, m => m.Code == "original");
            Assert.Equal(1, workload.Calls["failure"]);
            await Observe(retry, WorkerState.Completed);
            Assert.Equal(2, workload.Calls["retry"]);
            await TestEventually.Until(() => workload.Calls.GetValueOrDefault("cycle") == 2);
            var recurring = await Observe(cycle, WorkerState.Waiting);
            Assert.True(recurring.Worker.NextRunAt > DateTimeOffset.UtcNow);
            var admin = await recurring.System.CreateSession(Reviewer("checker"));
            Assert.True((await admin.Workers.Execute(recurring.Worker.Version, WorkAction.Cancel)).IsAccepted);

            var held = await Observe(external, WorkerState.Suspended);
            var approve = new WorkerActionRequest(WorkAction.Approve, "already applied");
            foreach (var actor in new[] { "outsider", "reader", "operator", "maker" })
            {
                var session = await held.System.CreateSession(Reviewer(actor));
                var response = await session.Workers.Execute(held.Worker.Version, approve);
                Assert.Equal(actor == "outsider" ? WorkActionStatus.NotFound : WorkActionStatus.Unauthorized, response.Status);
            }
            var checker = await held.System.CreateSession(Reviewer("checker"));
            Assert.Empty(await checker.Workers.ApprovalHistory(external));
            Assert.Equal(2, workload.Calls["external"]);
            var final = await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            // Both replacement hosts lose persistence again during a human decision.
            // A failed approval must stay pending until a fresh, authorized submission.
            var rejected = newWire.Rejected;
            var heldStore = Store(replacements.Single(p => SystemOf(p) == held.System));
            heldStore.ApprovalSaveBoundary = (audit, finished) =>
            {
                if (audit.WorkerId == external) newWire.Offline = !finished;
            };
            await Assert.ThrowsAsync<SqlException>(() => checker.Workers.Execute(held.Worker.Version, approve));
            heldStore.ApprovalSaveBoundary = null;
            Assert.True(newWire.Rejected > rejected);
            Assert.Empty(await checker.Workers.ApprovalHistory(external));
            Assert.Equal(held.Worker.Version, (await checker.Query.Worker(external))!.Version);
            Assert.Equal(2, workload.Calls["external"]);
            Assert.True((await checker.Workers.Execute(held.Worker.Version, approve)).IsAccepted);
            await Observe(external, WorkerState.Completed);
            Assert.Equal(3, workload.Calls["external"]);
            Assert.Equal(1, await Scalar<int>(db, "SELECT COUNT(*) FROM dbo.ExternalEffects;"));
            Assert.Equal(external.Value, await Scalar<Guid>(db, "SELECT WorkerId FROM dbo.ExternalEffects;"));
            var accepted = Assert.Single(await checker.Workers.ApprovalHistory(external));
            Assert.Equal("Approve", accepted.Decision);
            Assert.Equal("checker", accepted.Reviewer.Id);
            Assert.Equal(held.Worker.Suspension!.Id, accepted.Request.Id);
            Assert.Equal(1, await ExecutingSlots(db));

            // The business connection is independent of the old host's offline
            // renewal path. Attempt the stale commit before reconnecting renewal.
            workload.Stale.TrySetResult();
            Assert.Equal(limited[0], await workload.StaleRejected.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            oldWire.Offline = false;
            Assert.Equal(0, await Scalar<int>(db, "SELECT COUNT(*) FROM dbo.Slots;"));
            Assert.Equal(1, await ExecutingSlots(db));
            workload.Slot.Release();
            await TestEventually.Until(async () => await Scalar<int>(db,
                "SELECT COUNT(*) FROM workable.WorkQueueEntries;") == 0, "Waiting for the limited backlog to drain.",
                timeout: TimeSpan.FromSeconds(15), pollInterval: TimeSpan.FromMilliseconds(100));
            await AssertChargeResult(final, db, charge, output: true);
            Assert.Equal(snapshot.Steps.Single(s => s.Name == "send").WorkerIds,
                final.Steps.Single(s => s.Name == "send").WorkerIds);
            Assert.Equal("old", await Scalar<string>(db, "SELECT Host FROM dbo.Executions WHERE Step = 'charge';"));
            Assert.Equal(5, await Scalar<int>(db, "SELECT COUNT(*) FROM dbo.Slots;"));
            Assert.Equal(5, await Scalar<int>(db, "SELECT COUNT(DISTINCT WorkerId) FROM dbo.Slots;"));
            Assert.Equal(limited.OrderBy(id => id.Value), workload.Attempted.Skip(1).Select(x => x.Id).OrderBy(id => id.Value));
            foreach (var id in limited) await Observe(id, WorkerState.Completed);

            // A fresh enqueue checks both admission and execution after cleanup.
            var probe = RequiredWorkerId(await checker.Queue.Enqueue("limited", WorkInput.Empty));
            await Observe(probe, WorkerState.Completed);
            Assert.Equal(1, await Scalar<int>(db, "SELECT COUNT(*) FROM dbo.Slots WHERE WorkerId = @id;",
                new SqlParameter("@id", probe.Value)));
            Assert.Equal(1, workload.MaxRunning);
            Assert.Equal(0, workload.Running);
            Assert.Equal(0, await ExecutingSlots(db));
            Assert.Equal(0, await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkQueueEntries;"));
            Assert.Equal(0, await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkEntries;"));
            Assert.Equal(0, await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkRecovery;"));
            Assert.Equal(2, await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkApprovalHistory;"));
            await TestEventually.Until(async () => (await maker.Query.Worker(external))?.State == WorkerState.Interrupted,
                "Expected the stale owner to observe lease loss on reconnect.", timeout: TimeSpan.FromSeconds(18));
            foreach (var id in new[] { retry, cycle, review, external, limited[0] })
            {
                await TestEventually.Until(async () => (await maker.Query.Worker(id))?.State == WorkerState.Interrupted,
                    $"Stale worker {id} should have been interrupted.");
                Assert.Equal(WorkInterruptionReason.LeaseLost, (await maker.Query.Worker(id))!.InterruptionReason);
            }
            await TestEventually.Until(async () => await maker.Query.Worker(failure) is null);
        }
        finally
        {
            oldWire.Offline = newWire.Offline = false;
            workload.Stale.TrySetResult();
            workload.Slot.Release();
            foreach (var gate in ready) gate.Release();
            await StopStartedSystems(new[] { old, seed, a, b }.Select(SystemOf));
        }
    }
}
