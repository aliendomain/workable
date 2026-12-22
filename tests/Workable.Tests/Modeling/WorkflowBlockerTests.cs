using Microsoft.Extensions.DependencyInjection;
using Xunit.Sdk;

namespace Workable.Tests.Modeling;

[Trait("Category", "Workflows")]
public sealed class WorkflowBlockerTests
{
    [Theory]
    [InlineData(false, "c")]
    [InlineData(true, "c")]
    [InlineData(false, "finish")]
    [InlineData(true, "finish")]
    public async Task ParentCancellationWinsAgainstLateSuccess(bool durable, string hold)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var graph = new WorkflowBlockers(durable, expandRight: false)
        {
            BeforeSuccess = async (item, token) =>
            {
                if (item == hold)
                {
                    using var registration = token.Register(() => canceled.TrySetResult());
                    started.TrySetResult();
                    await release.Task.WaitAsync(TimeSpan.FromSeconds(10));
                }
            },
        };
        var services = new ServiceCollection();
        var store = new WorkflowRuntimeShould.TestWorkflowPersistenceStore();
        if (durable)
        {
            services.AddSingleton<IWorkPersistenceStore>(store);
        }
        services.AddWorkableSystem(durable ? "graphs" : null, graph.Register);
        await using var provider = services.BuildServiceProvider();
        var system = Assert.IsType<InMemoryWorkSystem>(provider.GetRequiredService<IWorkSystemRegistry>().Default);
        await system.Start();
        var runtime = system.WorkflowRuntime;
        var handle = await runtime.Start(WorkflowBlockers.Name, WorkflowBlockers.Maker);
        var run = handle.RunId!.Value;
        await runtime.WaitForExecutions(default).WaitAsync(TimeSpan.FromSeconds(10));
        await graph.Capture(system);
        await graph.Repair(system, "a");
        await graph.Repair(system, "b");
        await graph.Check(system, run, durable ? store : null);
        await runtime.WaitForExecutions(default).WaitAsync(TimeSpan.FromSeconds(10));
        WorkerId held;
        try
        {
            await graph.Repair(system, "c");
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            // The executor can start before Enqueue returns the handle to the workflow.
            await TestEventually.Until(() => runtime.Get(run)!.Steps.Single(step => step.Name == hold).WorkerIds.Count == 1,
                "Expected the workflow to register the held worker before cancellation.");
            var snapshot = runtime.Get(run)!;
            Assert.Equal(hold == "c" ? WorkflowRunStatus.Blocked : WorkflowRunStatus.Running, snapshot.Status);
            held = Assert.Single(snapshot.Steps.Single(step => step.Name == hold).WorkerIds);
            var cancel = await runtime.Execute(run, WorkflowAction.Cancel, WorkflowBlockers.Maker);
            Assert.True(cancel.IsAccepted);
            await canceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await TestEventually.Until(async () => (await system.Query.Worker(held))?.State == WorkerState.Canceling,
                "Expected the worker to remain canceling while cleanup is held.");
            Assert.False((await runtime.Execute(run, WorkflowAction.Start, WorkflowBlockers.Maker)).IsAccepted);
        }
        finally
        {
            release.TrySetResult();
        }

        Assert.Equal(WorkflowRunStatus.Canceled, (await handle.WaitForCompletion().WaitAsync(TimeSpan.FromSeconds(5))).Status);
        await TestEventually.Until(() => runtime.Get(run)!.ChildReceipts.Any(receipt =>
            receipt.WorkerId == held && receipt.State == WorkerState.Canceled),
            "Expected the late success to produce a canceled receipt.");
        var final = runtime.Get(run)!;
        Assert.Equal(WorkflowRunStatus.Canceled, final.Status);
        await TestEventually.Until(async () => (await system.Query.Worker(held))?.State == WorkerState.Canceled,
            "Expected the worker to finish cancellation after cleanup.");
        Assert.Equal(hold == "finish" ? 1 : 0, final.Steps.Single(step => step.Name == "finish").WorkerIds.Count);
        Assert.Equal(hold == "finish" ? 1 : 0, final.Steps.Single(step => step.Name == "right-output").WorkerIds.Count);
        if (durable)
        {
            await TestEventually.Until(() => store.GetWorkflowRun(run)?.ChildReceipts.Any(receipt =>
                receipt.WorkerId == held && receipt.State == WorkerState.Canceled) == true);
            Assert.Equal(WorkflowRunStatus.Canceled, store.GetWorkflowRun(run)!.Status);
        }
        await system.Stop();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RepairIndependentBranchesInEveryOrder(bool durable, bool expandRight)
    {
        foreach (var order in new[] { "abc", "bac", "acb", "bca", "cab", "cba" })
        {
            var graph = new WorkflowBlockers(durable, expandRight);
            var services = new ServiceCollection();
            var store = new WorkflowRuntimeShould.TestWorkflowPersistenceStore();
            if (durable)
            {
                services.AddSingleton<IWorkPersistenceStore>(store);
            }
            services.AddWorkableSystem(durable ? "graphs" : null, graph.Register);
            await using var provider = services.BuildServiceProvider();
            var system = Assert.IsType<InMemoryWorkSystem>(provider.GetRequiredService<IWorkSystemRegistry>().Default);
            await system.Start();
            var handle = await system.WorkflowRuntime.Start(WorkflowBlockers.Name, WorkflowBlockers.Maker);
            var run = handle.RunId!.Value;
            try
            {
                await system.WorkflowRuntime.WaitForExecutions(default).WaitAsync(TimeSpan.FromSeconds(10));
                await graph.Capture(system);
                await graph.Check(system, run, durable ? store : null);
                foreach (var key in order)
                {
                    await graph.Repair(system, key.ToString());
                    await graph.Check(system, run, durable ? store : null);
                }
                Assert.True((await handle.WaitForCompletion().WaitAsync(TimeSpan.FromSeconds(5))).IsCompletedSuccessfully);
            }
            catch (Exception error) when (WorkerLifecycleExceptions.IsNonCritical(error))
            {
                throw new XunitException($"Repair order {order}: {error}");
            }
            finally
            {
                await system.Stop();
            }
        }
    }
}
