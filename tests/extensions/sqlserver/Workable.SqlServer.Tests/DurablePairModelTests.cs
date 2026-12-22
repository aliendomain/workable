using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Workable.SqlServer;

namespace Workable.Tests;

public sealed partial class WorkableSqlServerPersistenceTests
{
    private enum StoreMove { Start, Pause, Fail, Transfer, Duplicate, Finish }
    private enum WriteFault { None, BeforeCommit, LostAcknowledgment }

    private sealed class DurableSubject(string subject)
    {
        public string Subject => subject;
        public WorkQueueDurabilityLease Lease { get; set; } = null!;
        public WorkRecovery? Saved { get; set; }
        public WorkerState State { get; set; } = WorkerState.Queued;
    }

    [Fact]
    public async Task TwoOwnersCompetingForTheLastSqlSlotHaveOneWinner()
    {
        const string name = "contenders";
        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using var provider = new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName).BuildServiceProvider();
        var store = provider.GetRequiredService<IWorkPersistenceStore>();
        var lifecycle = Assert.IsAssignableFrom<IWorkLifecycleStore>(store);
        await using var db = await this.OpenConnection();
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<bool> Compete(WorkQueueDurabilityLease lease)
        {
            await go.Task;
            return await lifecycle.TryReserveExecution(lease, default);
        }
        await store.Enqueue(PairRequest(name, "a"));
        var a = Assert.Single(await ClaimReady(store, "a", 1, name)).Lease;
        await store.Enqueue(PairRequest(name, "b"));
        var b = Assert.Single(await ClaimReady(store, "b", 1, name)).Lease;
        var race = Task.WhenAll(Compete(a), Compete(b));
        go.SetResult();
        var reserved = await race.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.NotEqual(reserved[0], reserved[1]);
        var winner = reserved[0] ? a : b;
        var other = reserved[0] ? b : a;
        Assert.Equal(1, await ActiveSlots(db));
        Assert.True(await lifecycle.TryReserveExecution(winner, default));
        Assert.False(await lifecycle.TryReserveExecution(other, default));
        await lifecycle.Save(winner, new WorkRecovery(1, State: WorkerState.Paused), null, default);
        Assert.Equal(0, await ActiveSlots(db));
        Assert.True(await lifecycle.TryReserveExecution(other, default));
        Assert.False(await lifecycle.TryReserveExecution(winner, default));
        Assert.Equal(1, await ActiveSlots(db));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task GeneratedSqlPairsFencePreviousOwnersAndPreserveReservations(int seed)
    {
        const string name = "sql-pair";
        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using var provider = new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName).BuildServiceProvider();
        var store = provider.GetRequiredService<IWorkPersistenceStore>();
        var lifecycle = Assert.IsAssignableFrom<IWorkLifecycleStore>(store);
        await using var db = await this.OpenConnection();
        var random = new Random(seed);
        DurableSubject[] subjects = [new("left"), new("right")];
        var owner = 0;

        async Task Enqueue(DurableSubject row)
        {
            var request = PairRequest(name, row.Subject);
            await store.Enqueue(request);
            var claimed = Assert.Single(await ClaimReady(store, $"owner-{++owner}", 1, name));
            Assert.Equal(request.WorkerId, claimed.Lease.WorkerId);
            Assert.Equal(new WorkRecovery(), claimed.Recovery);
            row.Lease = claimed.Lease;
            row.Saved = null;
            row.State = WorkerState.Queued;
        }

        async Task CheckRows()
        {
            Assert.Equal(2, await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkEntries;"));
            Assert.Equal(subjects.Count(row => row.Saved is not null),
                await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkRecovery;"));
            foreach (var row in subjects)
            {
                Assert.Equal(row.Saved, await lifecycle.Load(row.Lease, default));
                var expected = row.State switch
                {
                    WorkerState.Running => "Ready:Executing",
                    WorkerState.Failed => "Failed:free",
                    _ => "Ready:free",
                };
                Assert.Equal(expected, await Scalar<string>(db, $"""
                    SELECT CONCAT(Disposition, ':', COALESCE(ConcurrencyBucket, 'free'))
                    FROM workable.WorkQueueEntries WHERE WorkerId = '{row.Lease.WorkerId.Value}';
                    """));
            }
            Assert.Equal(subjects.Count(row => row.State == WorkerState.Running), await ActiveSlots(db));
        }

        async Task Apply(int index, StoreMove move, WriteFault fault = WriteFault.None)
        {
            var row = subjects[index];
            var peer = subjects[1 - index];
            var lease = row.Lease;
            var cleanup = new WorkQueueDurabilityCleanupRequest(lease.WorkerId, lease);
            this.output.WriteLine($"Seed {seed} {row.Subject} {row.State} -> {move} ({fault})");
            switch (move)
            {
                case StoreMove.Duplicate:
                    await Assert.ThrowsAsync<WorkQueueDurabilityDuplicateException>(
                        () => store.Enqueue(PairRequest(name, row.Subject)));
                    break;
                case StoreMove.Start:
                case StoreMove.Pause:
                    if (move == StoreMove.Start)
                    {
                        var allowed = peer.State != WorkerState.Running;
                        Assert.Equal(allowed, await lifecycle.TryReserveExecution(lease, default));
                        if (!allowed)
                        {
                            break;
                        }
                    }
                    var target = move == StoreMove.Start ? WorkerState.Running : WorkerState.Paused;
                    var next = new WorkRecovery(Generation: (row.Saved?.Generation ?? 0) + 1, State: target)
                        { WriteId = Guid.NewGuid() };
                    if (fault != WriteFault.None)
                    {
                        var after = fault == WriteFault.LostAcknowledgment;
                        var injected = new FaultingSqlLifecycleStore(store, target, after);
                        await Assert.ThrowsAsync<TimeoutException>(() => injected.Save(lease, next, null, default));
                        Assert.Equal(after ? next : row.Saved, await lifecycle.Load(lease, default));
                        // Start reserves first. Pause frees the slot only when its write commits.
                        Assert.Equal(after && target == WorkerState.Paused ? 0 : 1, await ActiveSlots(db));
                    }
                    if (fault != WriteFault.LostAcknowledgment)
                    {
                        await lifecycle.Save(lease, next, null, default);
                    }
                    await Assert.ThrowsAsync<WorkQueueDurabilityLeaseLostException>(
                        () => lifecycle.Save(lease, next with { WriteId = Guid.NewGuid() }, null, default));
                    row.State = target;
                    row.Saved = next;
                    break;
                case StoreMove.Fail:
                    await store.RetainFailed([new WorkQueueDurabilityFailureRequest(lease.WorkerId, lease,
                        DateTimeOffset.UtcNow, [WorkMessage.Error("model.failed", row.Subject)])]);
                    row.State = WorkerState.Failed;
                    break;
                case StoreMove.Transfer:
                    await ExpireLease(db, row.Subject);
                    var replacement = $"owner-{++owner}";
                    if (row.State == WorkerState.Failed)
                    {
                        var failed = Assert.Single(await ClaimFailed(store, replacement, 1, name));
                        Assert.Equal(row.Subject, Assert.Single(failed.Messages).Text);
                        row.Lease = failed.Lease;
                    }
                    else
                    {
                        var ready = Assert.Single(await ClaimReady(store, replacement, 1, name));
                        Assert.Equal(row.Saved ?? new WorkRecovery(), ready.Recovery);
                        row.Lease = ready.Lease;
                    }
                    Assert.Equal(lease.WorkerId, row.Lease.WorkerId);
                    Assert.NotEqual(lease.LeaseId, row.Lease.LeaseId);
                    await Assert.ThrowsAsync<WorkQueueDurabilityLeaseLostException>(() =>
                        lifecycle.Save(lease, new WorkRecovery((row.Saved?.Generation ?? 0) + 1, State: WorkerState.Paused), null, default));
                    await Assert.ThrowsAsync<WorkQueueDurabilityLeaseLostException>(() => lifecycle.TryReserveExecution(lease, default));
                    await Assert.ThrowsAsync<WorkQueueDurabilityLeaseLostException>(() => store.RetainFailed([cleanup]));
                    await Assert.ThrowsAsync<WorkQueueDurabilityLeaseLostException>(() => store.DeleteFinal([cleanup]));
                    break;
                case StoreMove.Finish:
                    await store.DeleteFinal([cleanup]);
                    await Enqueue(row);
                    Assert.NotEqual(lease.WorkerId, row.Lease.WorkerId);
                    break;
            }
            await CheckRows();
        }

        await Enqueue(subjects[0]);
        await Enqueue(subjects[1]);
        await CheckRows();
        // Guarantee each fault boundary and a failed-row takeover in every run.
        var first = seed % 2;
        await Apply(first, StoreMove.Start, WriteFault.BeforeCommit);
        await Apply(1 - first, StoreMove.Start);
        await Apply(first, StoreMove.Pause, WriteFault.LostAcknowledgment);
        await Apply(1 - first, StoreMove.Start);
        await Apply(1 - first, StoreMove.Fail);
        await Apply(1 - first, StoreMove.Transfer);
        await Apply(1 - first, StoreMove.Duplicate);
        await Apply(first, StoreMove.Start, WriteFault.LostAcknowledgment);
        await Apply(first, StoreMove.Transfer);
        await Apply(first, StoreMove.Pause, WriteFault.BeforeCommit);
        await Apply(1 - first, StoreMove.Start);
        await Apply(1 - first, StoreMove.Finish);

        for (var step = 0; step < 20; step++)
        {
            var index = random.Next(2);
            StoreMove[] choices = subjects[index].State == WorkerState.Running
                ? [StoreMove.Pause, StoreMove.Fail, StoreMove.Transfer, StoreMove.Duplicate, StoreMove.Finish]
                : [StoreMove.Start, StoreMove.Start, StoreMove.Transfer, StoreMove.Duplicate, StoreMove.Finish];
            var move = choices[random.Next(choices.Length)];
            var fault = move is StoreMove.Start or StoreMove.Pause ? (WriteFault)random.Next(3) : WriteFault.None;
            await Apply(index, move, fault);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StartHandoffExecutesOnlyCommittedIntentOnTheReplacement(bool committed)
    {
        const string work = "handoff";
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var acknowledge = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource<WorkerId>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new System.Collections.Concurrent.ConcurrentQueue<WorkerId>();
        var originalCalls = 0;
        static void Configure(IWorkConfigurationBuilder c) => c.QueueDurably().DoNotStart().RejectDuplicateSubjects()
            .LimitConcurrency(1, blockingMode: WorkConcurrencyBlockingMode.WhileExecuting,
                limitReachedBehavior: WorkConcurrencyLimitReachedBehavior.DeferStart);

        var services = new ServiceCollection().AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName);
        var factory = services.Last(d => d.ServiceType == typeof(IWorkPersistenceStore)).ImplementationFactory!;
        services.AddSingleton<IWorkPersistenceStore>(sp =>
            new FaultingSqlLifecycleStore((IWorkPersistenceStore)factory(sp), WorkerState.Running, committed));
        await using var provider = services.AddWorkableSystem(builder => builder.AddWork(WorkDefinition.Create(work),
            (_, _, _) =>
            {
                Interlocked.Increment(ref originalCalls);
                return Task.FromResult(WorkExecutionResult.Success());
            }, Configure)).BuildServiceProvider();
        var original = provider.GetRequiredService<IWorkSystemRegistry>().Default;
        var store = Assert.IsType<FaultingSqlLifecycleStore>(provider.GetRequiredService<IWorkPersistenceStore>());
        store.YieldToSecondHost = true;
        store.BeforeCommit = store.AfterCommit = () =>
        {
            reached.TrySetResult();
            return acknowledge.Task.WaitAsync(TimeSpan.FromSeconds(15));
        };
        await using var peer = this.CreateSystem(work, async (context, _, token) =>
        {
            calls.Enqueue(context.WorkerId);
            entered.TrySetResult(context.WorkerId);
            await release.Task.WaitAsync(token);
            return WorkExecutionResult.Success();
        }, Configure);
        await original.Start();
        try
        {
            var input = DurableConcurrencyInput("original");
            var handle = await original.Queue.Enqueue(work, input);
            var id = RequiredWorkerId(handle);
            await WaitForWorkerState(original, id, WorkerState.Queued);
            var start = original.Workers.Execute((await original.Query.Worker(id))!.Version, WorkAction.Start);
            await WaitWithTimeout(reached.Task);
            await using var db = await this.OpenConnection();
            Assert.False(start.IsCompleted);
            Assert.Equal(0, originalCalls);
            Assert.Equal(1, await ActiveSlots(db));
            Assert.Equal(committed ? 1 : 0, await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkRecovery;"));

            await ExpireLease(db, "original");
            await peer.Start();
            await WaitForWorkerState(peer, id, committed ? WorkerState.Running : WorkerState.Queued);
            var duplicate = await peer.Queue.Enqueue(work, input);
            Assert.False(duplicate.QueueOutcome.IsAccepted);
            Assert.Contains(duplicate.QueueOutcome.Messages, m => m.Code == "workable.queue_durability.duplicate");
            var second = RequiredWorkerId(await peer.Queue.Enqueue(work, DurableConcurrencyInput("second")));
            await WaitForWorkerState(peer, second, WorkerState.Queued);
            var blocked = committed ? second : id;
            var first = committed ? id : second;
            if (!committed)
            {
                Assert.Empty(calls);
                Assert.True((await peer.Workers.Execute((await peer.Query.Worker(second))!.Version, WorkAction.Start)).IsAccepted);
            }
            Assert.Equal(first, await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            var waiting = (await peer.Query.Worker(blocked))!.Version;
            var denied = await peer.Workers.Execute(waiting, WorkAction.Start);
            Assert.Contains(denied.Messages, m => m.Code == "workable.concurrency.capacity_reached");
            acknowledge.TrySetResult();
            await Assert.ThrowsAsync<WorkQueueDurabilityLeaseLostException>(() => start);
            Assert.Equal(WorkCompletionStatus.Interrupted, (await WaitForCompletion(handle)).Status);
            Assert.Equal(0, originalCalls);
            Assert.Equal(1, await ActiveSlots(db));
            Assert.Equal(first, Assert.Single(calls));
            release.TrySetResult();
            await WaitForEntryCount(db, committed ? "original" : "second", 0);
            Assert.True((await peer.Workers.Execute(waiting, WorkAction.Start)).IsAccepted);
            await WaitForWorkerState(peer, blocked, WorkerState.Completed);
            await WaitForEntryCount(db, committed ? "second" : "original", 0);
            Assert.Equal([first, blocked], calls.ToArray());
            Assert.Equal(0, await ActiveSlots(db));
            Assert.Equal(0, await Scalar<int>(db, "SELECT COUNT(*) FROM workable.WorkRecovery;"));
        }
        finally
        {
            acknowledge.TrySetResult();
            release.TrySetResult();
            await original.Stop();
        }
    }

    private static WorkQueueDurabilityEnqueueRequest PairRequest(string name, string subject)
        => CreateDurableEnqueueRequest(WorkSystemId.New(), name, WorkerId.New(), "limited", subject, null) with
        {
            Configuration = DurablePersistenceConcurrencyConfiguration(scope: WorkConcurrencyScope.PerDefinition) with
            {
                Start = WorkStartConfiguration.DoNotStart,
            },
        };

    [Theory]
    [InlineData("renew")]
    [InlineData("retain")]
    [InlineData("delete")]
    [InlineData("transaction")]
    public async Task ExpiredOwnerCannotMutateItsRowAfterPeerTakesCapacity(string lateOperation)
    {
        const string name = "late-owner";
        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using var provider = new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName).BuildServiceProvider();
        var store = provider.GetRequiredService<IWorkPersistenceStore>();
        var lifecycle = Assert.IsAssignableFrom<IWorkLifecycleStore>(store);
        await using var connection = await this.OpenConnection();
        await store.Enqueue(PairRequest(name, "first"));
        var first = Assert.Single(await ClaimReady(store, "first", 1, name)).Lease;
        Assert.True(await lifecycle.TryReserveExecution(first, default));
        var running = new WorkRecovery(Generation: 1, State: WorkerState.Running) { WriteId = Guid.NewGuid() };
        await lifecycle.Save(first, running, null, default);
        await store.Enqueue(PairRequest(name, "peer"));
        var peer = Assert.Single(await ClaimReady(store, "peer", 1, name)).Lease;
        Assert.False(await lifecycle.TryReserveExecution(peer, default));

        // The expired worker has not been reclaimed. Its lease ID still matches the SQL row.
        await ExpireLease(connection, "first");
        Assert.True(await lifecycle.TryReserveExecution(peer, default));
        var cleanup = new WorkQueueDurabilityCleanupRequest(first.WorkerId, first);
        async Task CompleteInTransaction()
        {
            await using var transaction = await connection.BeginTransactionAsync();
            await store.DeleteFinal([cleanup], new WorkableSqlServerQueueDurabilityTransaction(connection, transaction));
            await transaction.CommitAsync();
        }
        var lost = await Assert.ThrowsAsync<WorkQueueDurabilityLeaseLostException>(() => lateOperation switch
        {
            "renew" => store.RenewLeases([first, peer], TimeSpan.FromMinutes(2)),
            "retain" => store.RetainFailed([cleanup]),
            "transaction" => CompleteInTransaction(),
            _ => store.DeleteFinal([cleanup]),
        });
        Assert.Equal(first, Assert.Single(lost.Leases));
        Assert.Equal(1, await ActiveSlots(connection));
        Assert.Empty(await ClaimReady(store, "replacement", 1, name));
        await Assert.ThrowsAsync<WorkQueueDurabilityDuplicateException>(() => store.Enqueue(PairRequest(name, "first")));
        await store.DeleteFinal([new WorkQueueDurabilityCleanupRequest(peer.WorkerId, peer)]);
        var replacement = Assert.Single(await ClaimReady(store, "replacement", 1, name));
        Assert.Equal(first.WorkerId, replacement.Lease.WorkerId);
        Assert.NotEqual(first.LeaseId, replacement.Lease.LeaseId);
        Assert.Equal(running, replacement.Recovery);
        Assert.Equal(1, await ActiveSlots(connection));
    }

    private static Task<int> ActiveSlots(SqlConnection connection) => Scalar<int>(connection, """
        SELECT COUNT(*) FROM workable.WorkQueueEntries
        WHERE ConcurrencyBucket = N'Executing' AND LeaseExpiresAt > SYSDATETIMEOFFSET();
        """);
}
