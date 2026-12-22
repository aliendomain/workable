using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;

namespace Workable.Tests.Modeling;

[Trait("Category", "Workflows")]
public sealed class WorkflowScheduleTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    // Replay by the five coordinates printed by xUnit. Both retries are live
    // before either finishes. Each release advances exactly one boundary.
    public static IEnumerable<object[]> Schedules() =>
        from nested in new[] { false, true }
        from first in new[] { "a", "b" }
        from manualFirst in new[] { false, true }
        from pauseBeforeExpansion in new[] { false, true }
        from purgeBeforeExpansion in new[] { false, true }
        select new object[] { nested, first, manualFirst, pauseBeforeExpansion, purgeBeforeExpansion };

    [Theory]
    [MemberData(nameof(Schedules))]
    public Task GeneratedWorkflowSchedulesSerializeResumeAndExpansion(
        bool nested, string first, bool manualFirst, bool pauseBeforeExpansion, bool purgeBeforeExpansion)
        => Run(nested, first, manualFirst, pauseBeforeExpansion, purgeBeforeExpansion);

    [Theory]
    [InlineData(false, "a")]
    [InlineData(true, "b")]
    public Task ShutdownDrainsBothCompetingReceipts(bool nested, string first)
        => Run(nested, first, shutdown: true);

    private static async Task Run(bool nested, string first, bool manualFirst = false,
        bool pauseBeforeExpansion = false, bool purgeBeforeExpansion = false, bool shutdown = false)
    {
        var receipt = new ScheduleGate();
        var secondReceipt = new ScheduleGate();
        var resume = new ScheduleGate();
        var joined = new ScheduleGate();
        var retries = new Dictionary<string, ScheduleGate> { ["a"] = new(), ["b"] = new() };
        var published = new Dictionary<string, ScheduleGate> { ["send-a"] = new(), ["send-b"] = new() };
        var calls = new ConcurrentDictionary<string, ConcurrentQueue<WorkerId>>();
        var armed = false;
        var store = new WorkflowRuntimeShould.TestWorkflowPersistenceStore
        {
            BeforeWorkflowUpsert = async (row, _) =>
            {
                if (!Volatile.Read(ref armed)) return;
                if (row.Status == WorkflowRunStatus.Blocked && row.ChildReceipts.Any(r => r.StepName == "items"))
                {
                    if (shutdown && row.ChildReceipts.Count(r => r.StepName == "items") == 2)
                    {
                        await secondReceipt.Hold();
                    }
                    else
                    {
                        await receipt.Hold();
                    }
                }
                if (row.Status == WorkflowRunStatus.Running && row.PendingControlAction is null)
                {
                    await resume.Hold();
                    if (row.Steps.Single(step => step.Name == "ready").Status == WorkflowStepRunStatus.Completed)
                    {
                        await joined.Hold();
                    }
                }
            },
        };
        var services = new ServiceCollection().AddSingleton<IWorkPersistenceStore>(store);
        services.AddWorkableSystem("races", builder =>
        {
            builder.RequireAuthorization(false);
            var work = WorkDefinition.Create("job");
            builder.AddWork(work, async (context, input, token) =>
            {
                var item = input!.ToValue<string>()!;
                var attempts = calls.GetOrAdd(item, _ => new());
                attempts.Enqueue(context.WorkerId);
                if (retries.TryGetValue(item, out var retry))
                {
                    if (attempts.Count == 1) return WorkExecutionResult.Failure([WorkMessage.Error("retry", item)]);
                    await retry.Hold();
                }
                if (published.TryGetValue(item, out var output))
                {
                    await output.Hold(token);
                }
                return WorkExecutionResult.Success(WorkOutput.FromValue(
                    item == "source" ? new[] { "a", "b" } : new[] { $"send-{item}" }));
            }, c => c.QueueDurably());

            void Batch(IWorkflowBuilder plan)
            {
                var source = plan.DispatchWork<string[]>("source", work, WorkInput.FromValue("source"));
                var outputs = plan.DispatchEach("items", source, work, x => x).Outputs<string[]>();
                plan.Join("ready").DispatchEach("publish", outputs, work, x => x);
            }
            builder.AddWorkflow(WorkflowDefinition.Create("schedule", coordination: WorkflowCoordinationConfiguration.Durable),
                plan =>
                {
                    if (nested)
                    {
                        plan.RunParallel("group", parallel => parallel.Branch("batch", Batch)
                            .Branch("other", branch => branch.DispatchWork("peer", work, WorkInput.FromValue("peer"))));
                    }
                    else
                    {
                        Batch(plan);
                    }
                    plan.Join("all").DispatchWork("finish", work, WorkInput.FromValue("finish"));
                });
        });
        await using var host = services.BuildServiceProvider();
        var system = Assert.IsType<InMemoryWorkSystem>(host.GetRequiredService<IWorkSystemRegistry>().Default);
        var runtime = system.WorkflowRuntime;
        var maker = WorkflowBlockers.Maker;
        await system.Start();
        var handle = await runtime.Start("schedule", maker);
        var run = handle.RunId!.Value;
        WorkflowRunPersistenceRecord Saved() => store.GetWorkflowRun(run)!;
        WorkerId Id(string item) => calls[item].First();
        async Task Purge()
        {
            var child = await system.Query.Worker(Id(first));
            Assert.Equal(WorkerState.Completed, child!.State);
            Assert.True((await system.Workers.Execute(child.Version, WorkAction.Purge)).IsAccepted);
            Assert.Null(await system.Query.Worker(child.Id));
        }
        try
        {
            await runtime.WaitForExecutions(default).WaitAsync(Timeout);
            var initial = nested ? 2 : 1;
            await TestEventually.Until(() => Saved().Status == WorkflowRunStatus.Blocked &&
                Saved().ChildReceipts.Count == initial && retries.Keys.All(calls.ContainsKey));
            foreach (var (item, gate) in retries)
            {
                await TestEventually.Until(async () => (await system.Query.Worker(Id(item)))?.State == WorkerState.Failed);
                var worker = (await system.Query.Worker(Id(item)))!;
                Assert.True((await system.Workers.Execute(worker.Version, WorkAction.Start)).IsAccepted);
                await gate.Entered;
            }

            Volatile.Write(ref armed, true);
            retries[first].Release();
            await receipt.Entered;
            retries[first == "a" ? "b" : "a"].Release();
            await TestEventually.Until(() => runtime.Get(run)!.ChildReceipts.Count == initial + 2,
                "Both children must finish while the first receipt write is held.");
            Assert.Equal(initial, Saved().ChildReceipts.Count);
            Assert.Equal(WorkflowRunStatus.Blocked, runtime.Get(run)!.Status);
            if (shutdown)
            {
                var stop = system.Stop();
                await WorkflowShutdownProbe.WaitForDrain(system, stop);
                receipt.Release();
                await secondReceipt.Entered;
                Assert.Equal(initial + 1, Saved().ChildReceipts.Count);
                Assert.False(stop.IsCompleted);
                secondReceipt.Release();
                await stop.WaitAsync(Timeout);
                Assert.Equal(WorkflowRunStatus.Blocked, Saved().Status);
                Assert.Equal(initial + 2, Saved().ChildReceipts.Count);
                Assert.Empty(Saved().Steps.Single(step => step.Name == "publish").WorkerIds);
                Assert.Equal(calls.Values.Select(q => q.First().Value).Order(), store.DeletedFinalWorkers.Select(id => id.Value).Order());
                return;
            }

            Task<WorkflowActionOutcome> start;
            if (manualFirst)
            {
                start = runtime.Execute(run, WorkflowAction.Start, maker);
                Assert.False(start.IsCompleted);
                receipt.Release();
                await resume.Entered;
            }
            else
            {
                receipt.Release();
                await resume.Entered;
                start = runtime.Execute(run, WorkflowAction.Start, maker);
            }

            Assert.False(start.IsCompleted);
            Assert.Equal(WorkflowRunStatus.Blocked, Saved().Status);
            Assert.False(calls.ContainsKey("send-a"));
            resume.Release();
            Assert.Equal(manualFirst, (await start.WaitAsync(Timeout)).IsAccepted);
            await joined.Entered;
            // Purge first reconciles the receipt, so it also waits on the run's
            // persistence gate. Let it compete with expansion when the join commits.
            var purge = purgeBeforeExpansion ? Purge() : null;
            if (purge is not null) Assert.False(purge.IsCompleted);
            if (!pauseBeforeExpansion)
            {
                joined.Release();
                await Task.WhenAll(published.Values.Select(gate => gate.Entered));
            }
            var pause = runtime.Execute(run, WorkflowAction.Pause, maker);
            if (pauseBeforeExpansion)
            {
                Assert.False(pause.IsCompleted);
                joined.Release();
            }
            Assert.True((await pause.WaitAsync(Timeout)).IsAccepted);
            if (purge is not null) await purge.WaitAsync(Timeout);
            await runtime.WaitForExecutions(default).WaitAsync(Timeout);
            Assert.Equal(WorkflowRunStatus.Paused, Saved().Status);
            Assert.Equal(WorkflowRunStatus.Paused, runtime.Get(run)!.Status);
            Assert.False(calls.ContainsKey("finish"));
            Assert.Equal(pauseBeforeExpansion ? 0 : 2, Saved().Steps.Single(s => s.Name == "publish").WorkerIds.Count);
            if (!pauseBeforeExpansion)
            {
                foreach (var item in published.Keys)
                {
                    await TestEventually.Until(async () => (await system.Query.Worker(Id(item)))?.State == WorkerState.Paused);
                }
            }

            Assert.True((await runtime.Execute(run, WorkflowAction.Start, maker)).IsAccepted);
            await Task.WhenAll(published.Values.Select(gate => gate.Entered));
            if (purge is null) await Purge();
            foreach (var gate in published.Values) gate.Release();
            Assert.True((await handle.WaitForCompletion().WaitAsync(Timeout)).IsCompletedSuccessfully);
            await TestEventually.Until(() => Saved().ChildReceipts.Count == initial + 5);
            Assert.Equal(WorkflowRunStatus.Completed, Saved().Status);
            Assert.Null(Saved().PendingControlAction);
            Assert.Equal(calls.Values.Select(q => q.First().Value).Order(), Saved().ChildReceipts.Select(r => r.WorkerId.Value).Order());
            Assert.Equal(new[] { Id("send-a"), Id("send-b") }, Saved().Steps.Single(s => s.Name == "publish").WorkerIds);
            foreach (var (item, attempts) in calls)
            {
                var count = retries.ContainsKey(item) || (!pauseBeforeExpansion && published.ContainsKey(item)) ? 2 : 1;
                Assert.Equal(Enumerable.Repeat(Id(item), count), attempts.ToArray());
            }
            Assert.True(calls.TryGetValue("finish", out var finishCalls));
            Assert.Single(finishCalls);
        }
        finally
        {
            receipt.Release();
            secondReceipt.Release();
            resume.Release();
            joined.Release();
            foreach (var gate in retries.Values.Concat(published.Values)) gate.Release();
            await system.Stop();
        }
    }
}
