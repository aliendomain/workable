using Microsoft.Extensions.DependencyInjection;
using Workable.SqlServer;

namespace Workable.Tests;

public sealed partial class WorkableSqlServerPersistenceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisabledRecurrenceRetainsFailureUntilExplicitRestart(bool restoreBeforeDisable)
    {
        var calls = 0;
        const string name = "failed-occurrence";
        await using var system = this.CreateSystem(name, (_, _, _) =>
            Task.FromResult(Interlocked.Increment(ref calls) == 1
                ? WorkExecutionResult.Failure([WorkMessage.Error("occurrence", "Failed")])
                : WorkExecutionResult.Success()),
            c => c.QueueDurably().UseRecurrence(WorkRecurrenceConfiguration.Every(TimeSpan.FromHours(1)) with
            {
                ContinueAfterFailure = true, CircuitBreakerFailureThreshold = 2,
            }).LimitConcurrency(1, blockingMode: WorkConcurrencyBlockingMode.WhileExecuting,
                limitReachedBehavior: WorkConcurrencyLimitReachedBehavior.DeferStart));
        await system.Start();
        await using var connection = await this.OpenConnection();
        var id = RequiredWorkerId(await system.Queue.Enqueue(name, DurableConcurrencyInput("recurring")));
        await WaitForWorkerState(system, id, WorkerState.Waiting);
        if (restoreBeforeDisable)
        {
            await system.Stop();
            await ExpireLease(connection, "recurring");
            await system.Start();
            await WaitForWorkerState(system, id, WorkerState.Waiting);
        }

        var before = (await system.Query.Worker(id))!;
        var outcome = await system.Workers.Reconfigure(before.Version,
            new WorkerReconfiguration(Recurrence: WorkRecurrenceConfiguration.Disabled));
        Assert.True(outcome.IsAccepted);
        if (restoreBeforeDisable) Assert.Equal(WorkerState.Failed, outcome.Worker!.State);
        await WaitForFailedEntryRetained(connection, "recurring");
        Assert.Equal(0, await ExecutingSlots(connection));
        var failed = (await system.Query.Worker(id))!;
        Assert.Equal(WorkerState.Failed, failed.State);
        await system.Stop();
        await ExpireLease(connection, "recurring");
        await system.Start();
        var retained = (await system.Query.Worker(id))!;
        Assert.Equal(WorkerState.Failed, retained.State);
        Assert.Equal(failed.StateChangedAt, retained.StateChangedAt);
        Assert.Equal(1, retained.LastIterationSequence);
        Assert.Null(retained.NextRunAt);
        if (!restoreBeforeDisable) Assert.Equal("occurrence", Assert.Single(retained.Messages).Code);
        Assert.Equal(1, calls);
        Assert.True((await system.Workers.Execute(retained.Version, WorkAction.Start)).IsAccepted);
        await WaitForWorkerState(system, id, WorkerState.Completed);
        await WaitForEntryCount(connection, "recurring", 0);
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData(WorkerState.Waiting)]
    [InlineData(WorkerState.Failed)]
    public async Task DisabledRecurrenceRecoversBeforeFailureCleanup(WorkerState state)
    {
        const string name = "stopped-wait";
        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        await using var provider = new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName).BuildServiceProvider();
        var store = provider.GetRequiredService<IWorkPersistenceStore>();
        var lifecycle = Assert.IsAssignableFrom<IWorkLifecycleStore>(store);
        await store.Enqueue(CapacityEntry(name, "interrupted"));
        var lease = Assert.Single(await ClaimReady(store, "first", 1, name)).Lease;
        // The previous owner committed the setting or the stop outcome, then died
        // before the separate RetainFailed write could release the execution slot.
        await lifecycle.Save(lease, new WorkRecovery(Generation: 1, State: state, Iteration: 1, Failures: 1,
            DueAt: state == WorkerState.Waiting ? DateTimeOffset.UtcNow.AddHours(1) : null,
            Configuration: new WorkerReconfiguration(Recurrence: WorkRecurrenceConfiguration.Disabled)), null, default);
        await using var connection = await this.OpenConnection();
        await ExpireLease(connection, "interrupted");
        var calls = 0;
        await using var replacement = new ServiceCollection()
            .AddWorkableSqlServerDurableQueue(this.ConnectionString, SchemaName)
            .AddWorkableSystem(name, builder => builder.AddWork(WorkDefinition.Create("limited"), (_, _, _) =>
            {
                Interlocked.Increment(ref calls);
                return Task.FromResult(WorkExecutionResult.Success());
            }, c => c.QueueDurably().LimitConcurrency(1, blockingMode: WorkConcurrencyBlockingMode.WhileExecuting,
                limitReachedBehavior: WorkConcurrencyLimitReachedBehavior.DeferStart))).BuildServiceProvider();
        var system = replacement.GetRequiredService<IWorkSystemRegistry>().Default;
        await system.Start();
        var failed = (await system.Query.Worker(lease.WorkerId))!;
        Assert.Equal(WorkerState.Failed, failed.State);
        Assert.Null(failed.NextRunAt);
        await WaitForFailedEntryRetained(connection, "interrupted");
        Assert.Equal(0, await ExecutingSlots(connection));
        Assert.Equal(0, calls);
        Assert.True((await system.Workers.Execute(failed.Version, WorkAction.Cancel)).IsAccepted);
        await WaitForEntryCount(connection, "interrupted", 0);
    }
}
