using Microsoft.Extensions.DependencyInjection;
using Xunit.Sdk;

namespace Workable.Tests.Modeling;

[Trait("Category", "Workflows")]
public sealed class WorkflowTopologyTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GeneratedTopologiesRespectJoinScope(bool durable)
    {
        var first = int.Parse(Environment.GetEnvironmentVariable("WORKABLE_MODEL_FIRST_SEED") ?? "0");
        var count = int.Parse(Environment.GetEnvironmentVariable("WORKABLE_MODEL_SEEDS") ?? "24");
        Assert.True(first >= 0 && count > 0);
        for (var i = 0; i < count; i++)
        {
            var seed = checked(first + i);
            var graph = new WorkflowTopology(seed);
            try
            {
                await Verify(graph, durable);
            }
            catch (Exception error) when (WorkerLifecycleExceptions.IsNonCritical(error))
            {
                throw new XunitException($"Topology seed {seed}, durable={durable}: {graph}\n{error}");
            }
        }
    }

    private static async Task Verify(WorkflowTopology graph, bool durable)
    {
        var services = new ServiceCollection();
        var store = new WorkflowRuntimeShould.TestWorkflowPersistenceStore();
        if (durable)
        {
            services.AddSingleton<IWorkPersistenceStore>(store);
        }
        services.AddWorkableSystem(durable ? "graphs" : null, builder => graph.Register(builder, durable));
        await using var provider = services.BuildServiceProvider();
        var system = Assert.IsType<InMemoryWorkSystem>(provider.GetRequiredService<IWorkSystemRegistry>().Default);
        await system.Start();
        var handle = await system.WorkflowRuntime.Start(WorkflowTopology.Workflow,
            WorkRequestContext.Create(WorkInvocationChannel.InProcess));
        var run = handle.RunId!.Value;

        async Task Check(bool repaired)
        {
            await system.WorkflowRuntime.WaitForExecutions(default).WaitAsync(TimeSpan.FromSeconds(10));
            var status = repaired ? WorkflowRunStatus.Completed : WorkflowRunStatus.Blocked;
            Assert.Equal(status, system.WorkflowRuntime.Get(run)!.Status);
            var receipts = repaired ? graph.Completed.Dispatched.Count : graph.Blocked.Dispatched.Count - 1;
            await TestEventually.Until(() => system.WorkflowRuntime.Get(run)!.ChildReceipts.Count == receipts &&
                (!durable || store.GetWorkflowRun(run)?.ChildReceipts.Count == receipts),
                $"Expected {receipts} settled children.");
            await graph.Check(system, run, repaired);
            if (durable)
            {
                var saved = store.GetWorkflowRun(run)!;
                Assert.Equal(status, saved.Status);
                Assert.Equal(graph.FailedWorker, Assert.Single(saved.Steps.Single(step => step.Name == WorkflowTopology.Fault).WorkerIds));
            }
        }

        await Check(false);
        var sibling = system.WorkflowRuntime.Get(run)!.ChildReceipts
            .OrderBy(receipt => receipt.StepName, StringComparer.Ordinal).First().WorkerId;
        Assert.True((await system.Workers.Execute((await system.Query.Worker(sibling))!.Version, WorkAction.Purge)).IsAccepted);
        Assert.Null(await system.Query.Worker(sibling));
        var failed = await system.Query.Worker(graph.FailedWorker);
        Assert.Equal(WorkerState.Failed, failed!.State);
        Assert.True((await system.Workers.Execute(failed.Version, WorkAction.Start)).IsAccepted);
        var result = await handle.WaitForCompletion().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(WorkflowRunStatus.Completed, result.Status);
        await Check(true);
        await system.Stop();
    }
}
